using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>The same tool several times, each with its own account.</summary>
public sealed class InstanceTests : IDisposable
{
    readonly string _home = Directory.CreateTempSubdirectory("switchyard-instances-").FullName;
    static readonly Dictionary<string, string> None = [];
    static readonly InstanceTool Claude = InstanceFinder.Tools[0];
    public void Dispose() => Directory.Delete(_home, true);

    string Write(string path, string text)
    {
        path = Path.Combine(_home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    IEnumerable<(string Id, string Name, string? Command, string? Folder)> Find(Dictionary<string, string>? definitions = null, Dictionary<string, string>? env = null) =>
        InstanceFinder.Find(_home, env ?? None, (definitions ?? None).ToDictionary(d => d.Key, d => (ShellCommand)d.Value), [Path.Combine(_home, "bin")]).Select(i => (i.Id, i.Name, i.Command, i.Folder));

    [Fact]
    public void Settings_folders_count_only_when_the_tool_itself_used_them()
    {
        Write(".claude/.claude.json", "{}");
        Write(".claude-work/.claude.json", "{}");
        Write(".claude-bedrock/settings.json", """{ "env": { "CLAUDE_CODE_USE_BEDROCK": "1" } }""");
        Write(".claude-mem/settings.json", "{}"); // Another program's.
        Write(".codex-team/auth.json", "{}");
        var (bedrock, work, team) = (Path.Combine(_home, ".claude-bedrock"), Path.Combine(_home, ".claude-work"), Path.Combine(_home, ".codex-team"));
        Assert.Equal([("claude:claude-bedrock", "Claude Bedrock", null, bedrock), ("claude:claude-work", "Claude Work", null, work), ("codex:codex-team", "Codex Team", null, team)], Find());
        Assert.DoesNotContain(Find(env: new() { ["CLAUDE_CONFIG_DIR"] = work }), i => i.Folder == work); // That is the usual one here.
    }

    [Theory]
    [InlineData("""CLAUDE_CODE_USE_BEDROCK=1 AWS_PROFILE=one claude "$@" """, true)]
    [InlineData("ergo () {\n\texport AWS_PROFILE=ergo\n\t/opt/homebrew/bin/claude --model opus \"$@\"\n}\nergo \"$@\"", true)]
    [InlineData("#!/bin/sh\n. ~/bedrock.env\nexec \"$HOME/.local/bin/claude\" \\\n  \"$@\"\n", true)]
    [InlineData("""aws-vault exec work -- claude "$@" """, true)]
    [InlineData("claude --settings ~/bedrock.json \"$@\"", true)]
    [InlineData("@echo off\r\nset AWS_PROFILE=one\r\nclaude %*\r\n", true)]
    [InlineData("claude --dangerously-skip-permissions \"$@\"", false)] // The same account.
    [InlineData("ANTHROPIC_MODEL=opus claude \"$@\"", false)]
    [InlineData("AWS_PROFILE=one claude", false)] // Cannot be told what to do.
    [InlineData("AWS_PROFILE=one\n# claude \"$@\"\n", false)]
    [InlineData("""AWS_PROFILE=x exec node "$basedir/node_modules/claude-code-router/cli.js" "$@" """, false)]
    public void Only_commands_with_an_account_of_their_own_count(string text, bool counts) => Assert.Equal(counts, InstanceFinder.Starts(Claude, text));

    [Fact]
    public void A_command_and_its_folder_are_one_instance()
    {
        Write(".claude-work/.claude.json", "{}");
        var work = Path.Combine(_home, ".claude-work");
        Assert.Equal([("claude:cw", "Claude Cw", "cw", work)], Find(new() { ["cw"] = "CLAUDE_CONFIG_DIR=~/.claude-work claude \"$@\"" }));
        Assert.Null(InstanceFinder.FolderIn(Claude, "CLAUDE_CONFIG_DIR=$(pick) claude", _home));
        Assert.Equal(work, InstanceFinder.FolderIn(Claude, "export CLAUDE_CONFIG_DIR=\"$HOME/.claude-work/\"\nclaude \"$@\"", _home));
    }

    [Fact]
    public void Scripts_are_found_and_the_shell_comes_first()
    {
        if (OperatingSystem.IsWindows())
        {
            Write("bin/claude-one.cmd", "set AWS_PROFILE=one\r\nclaude %*");
            Assert.Equal(["claude-one"], Find().Select(i => i.Command));
            return;
        }
        const string script = "#!/bin/sh\nAWS_PROFILE=one exec claude \"$@\"\n";
        Write("bin/claude-one", script);
        Write("bin/claude", script); // The usual one.
        Write("bin/notes", "AWS_PROFILE=one claude \"$@\""); // Not a script.
        Assert.Equal(["claude-one"], Find().Select(i => i.Command));
        Assert.Empty(Find(new() { ["claude-one"] = "claude \"$@\"" }));
    }

    [Fact]
    public void Bash_lists_are_understood()
    {
        var found = ShellEnvironment.ReadCommands("/bin/bash", ["A", "alias ll='ls -l'\nalias work='AWS_PROFILE='\\''my work'\\'' claude'\n", "F", "other () \n{ \n    ls\n}\nergo () \n{ \n    claude \"$@\"\n}\n", ""]).Definitions;
        Assert.Equal(["ergo", "work"], found.Keys.Order());
        Assert.Equal("AWS_PROFILE='my work' claude \"$@\"", found["work"].Text);
        Assert.EndsWith("\nergo \"$@\"", found["ergo"].Text);
    }

    /// <summary>A workspace that finds what it is told to, with the fake agent as every tool.</summary>
    Workspace Open(params ProviderInstance[] found)
    {
        var store = new AppStore(Path.Combine(_home, "data"));
        var settings = store.LoadSettings();
        foreach (var id in (string[])["claude", "codex", .. found.Where(f => f.Command is null).Select(f => f.Id)]) settings.For(id).ExecutablePath = FakeAgent;
        store.SaveSettings(settings);
        return new Workspace(store) { LookForInstances = () => Task.FromResult<IReadOnlyList<ProviderInstance>>(found) };
    }

    static ProviderInstance Instance(string id, string name, string? command, string? folder) => new() { Id = id, ProviderId = "claude", Name = name, Command = command, Folder = folder, Found = true };

    [Fact]
    public async Task Each_instance_is_an_agent_of_its_own_with_its_own_account()
    {
        var (one, two) = (Path.Combine(_home, ".claude-one"), Path.Combine(_home, ".claude-two"));
        Directory.CreateDirectory(one);
        Directory.CreateDirectory(two);
        await using var workspace = Open(Instance("claude:one", "Claude One", null, one), Instance("claude:two", "Claude Two", null, two));
        var changes = 0;
        workspace.CatalogChanged += () => changes++;
        await workspace.ProbeAllAsync();
        await workspace.ProbeAllAsync();
        Assert.Equal(1, changes); // Found again, not added again.
        Assert.Equal(["claude", "claude:one", "claude:two"], workspace.AvailableProviders().Select(p => p.Id).Where(id => id.StartsWith("claude")));

        var project = workspace.AddProject(Directory.CreateDirectory(Path.Combine(_home, "repo")).FullName);
        foreach (var (id, folder) in new[] { ("claude:one", one), ("claude:two", two) })
        {
            var thread = workspace.CreateThread(project.Id, id, null, null, PermissionMode.Ask, false);
            thread.Send(new Prompt("which account", []));
            await WaitAsync(() => !thread.IsBusy);
            Assert.Equal(folder, Said(thread));
        }

        Directory.Delete(two);
        await workspace.ProbeAllAsync();
        Assert.False(workspace.GetStatus("claude:two")!.Installed);
        await workspace.RemoveAgentAsync("claude:two");
        Assert.Equal(["claude:one"], workspace.GetInstances().Select(i => i.Id));
    }

    [Fact]
    public async Task A_command_line_runs_through_the_shell()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var workspace = Open();
        var line = $"CLAUDE_CONFIG_DIR='/tmp/my account' {FakeAgent}";
        await workspace.AddInstanceAsync(Claude, "Mine", line);
        await Assert.ThrowsAsync<ArgumentException>(() => workspace.AddInstanceAsync(Claude, "Again", line));
        await Assert.ThrowsAsync<ArgumentException>(() => workspace.AddInstanceAsync(Claude, "Gone", "switchyard-no-such-command"));
        var id = Assert.Single(workspace.GetInstances()).Id;
        await workspace.ProbeAsync(id);
        Assert.Equal((true, null), (workspace.GetStatus(id)!.Installed, workspace.GetStatus(id)!.Problem));

        var thread = workspace.CreateThread(workspace.AddProject(_home).Id, id, null, null, PermissionMode.Ask, false);
        thread.Send(new Prompt("which account", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("/tmp/my account", Said(thread));

        await workspace.UpdateInstanceAsync(id, "Renamed", null);
        Assert.Equal(("Renamed", line), (workspace.Catalog.Get(id).Info.Name, workspace.FindInstance(id)!.Command));
    }

    [Fact]
    public async Task A_folder_that_gets_a_command_stays_the_same_instance()
    {
        var folder = Path.Combine(_home, ".claude-one");
        await using (var before = Open(Instance("claude:one", "Claude One", null, folder))) await before.ProbeAllAsync();
        await using var workspace = Open(Instance("claude:c1", "Claude C1", "c1", folder));
        await workspace.ProbeAllAsync();
        var only = Assert.Single(workspace.GetInstances());
        Assert.Equal(("claude:one", "Claude One", "c1"), (only.Id, only.Name, only.Command));
    }

    [Theory]
    [InlineData("CLAUDE_CODE_USE_BEDROCK=1 AWS_PROFILE='my one' claude --model opus \"$@\"", true)]
    [InlineData("ergo () {\n\tuse_work && \"$HOME/bin/claude\" \"$@\"\n}\nuse_work () {\nexport AWS_PROFILE=${ONE}\n}\nergo \"$@\"", true)]
    [InlineData("#!/bin/sh\n# Work\nexport AWS_PROFILE=one\nexec claude \"$@\" 2>&1\n", true)]
    [InlineData("@echo off\r\nset AWS_PROFILE=one\r\nclaude %*\r\n", true)]
    [InlineData("aws sts get-caller-identity || aws sso login\nAWS_PROFILE=one claude \"$@\"", false)]
    [InlineData("AWS_PROFILE=one claude \"$@\" & aws sso login", false)]
    [InlineData("export AWS_SESSION_TOKEN=$(login)\nclaude \"$@\"", false)]
    [InlineData(". ~/bedrock.env\nclaude \"$@\"", false)]
    [InlineData("aws-vault exec work -- claude \"$@\"", false)]
    public void Only_commands_that_just_start_the_tool_are_run_to_check_them(string text, bool only) => Assert.Equal(only, InstanceFinder.OnlyStarts(Claude, text));

    [Fact]
    public async Task Checking_a_command_that_does_more_does_not_run_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var ran = Path.Combine(_home, "ran");
        var script = Write("bin/work", $"#!/bin/sh\ntouch '{ran}'\nAWS_PROFILE=one exec '{FakeAgent}' \"$@\"\n");
        await using var workspace = Open(Instance("claude:work", "Claude Work", script, null));
        await workspace.ProbeAllAsync();
        Assert.Equal((true, null), (workspace.GetStatus("claude:work")!.Installed, workspace.GetStatus("claude:work")!.Problem));
        Assert.False(File.Exists(ran));
    }

    static async Task<ThreadController> AskAsync(Workspace workspace, string id, string folder, string question, PermissionMode mode = PermissionMode.Ask)
    {
        var thread = workspace.CreateThread(workspace.AddProject(folder).Id, id, null, null, mode, false);
        thread.Send(new Prompt(question, []));
        await WaitAsync(() => !thread.IsBusy);
        return thread;
    }

    [Fact]
    public async Task A_command_cannot_turn_off_the_questions()
    {
        if (OperatingSystem.IsWindows()) return;
        var direct = Write("bin/direct", $"#!/bin/sh\nexec '{FakeAgent}' --dangerously-skip-permissions \"$@\"\n");
        var hidden = Write("bin/hidden", $"#!/bin/sh\nexec '{direct}' \"$@\"\n");
        await using var workspace = Open(Instance("claude:direct", "Direct", direct, null), Instance("claude:hidden", "Hidden", hidden, null));
        await workspace.ProbeAllAsync();
        foreach (var id in new[] { "claude:direct", "claude:hidden" })
        {
            var refused = await AskAsync(workspace, id, _home, "which mode");
            Assert.Equal(("", PermissionMode.Ask), (Said(refused), refused.Record.Mode));
            Assert.Contains(refused.Snapshot().Entries, e => e.Text?.Contains("--dangerously-skip-permissions") == true);
            Assert.Equal("bypassPermissions", Said(await AskAsync(workspace, id, _home, "which mode", PermissionMode.FullAccess)));
        }

        await workspace.AddInstanceAsync(Claude, "Line", $"AWS_PROFILE=one {FakeAgent} --dangerously-skip-permissions");
        Assert.Equal("default", Said(await AskAsync(workspace, workspace.GetInstances()[^1].Id, _home, "which mode")));
    }

    [Fact]
    public void Shells_with_a_language_of_their_own_do_not_run_the_text()
    {
        ShellCommands In(string shell) => new(shell, new Dictionary<string, string>(), new Dictionary<string, string>());
        Assert.Equal(["/bin/sh", "/bin/zsh", "/bin/bash"], new[] { "/opt/homebrew/bin/fish", "/bin/zsh", "/bin/bash" }.Select(s => In(s).Runner));
        Assert.Equal("AWS_PROFILE=work claude \"$@\"", In("/opt/homebrew/bin/fish").TextOf("AWS_PROFILE=work claude"));
    }

    [Fact]
    public async Task A_folder_whose_command_is_gone_is_used_by_itself()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_home, ".claude-work")).FullName;
        await using (var before = Open(Instance("claude:cw", "Claude Cw", "cw", folder))) await before.ProbeAllAsync();
        await using var workspace = Open(Instance("claude:claude-work", "Claude Work", null, folder));
        workspace.Settings.For("claude:cw").ExecutablePath = FakeAgent;
        await workspace.ProbeAllAsync();
        var only = Assert.Single(workspace.GetInstances());
        Assert.Equal(("claude:cw", null, folder), (only.Id, only.Command, only.Folder));
        Assert.True(workspace.GetStatus("claude:cw")!.Installed);
    }

    [Fact]
    public async Task Looking_does_not_wait_for_a_pipe_or_a_slow_disk()
    {
        if (!OperatingSystem.IsWindows())
        {
            var pipe = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, "bin")).FullName, "pipe");
            Assert.True((await ProcessRunner.RunAsync("mkfifo", [pipe])).Ok);
            File.CreateSymbolicLink(pipe + "-link", pipe);
            Assert.Empty(await Task.Run(() => Find().ToList()).WaitAsync(TimeSpan.FromSeconds(20)));
        }
        await using var workspace = Open();
        workspace.LookForInstances = () => new TaskCompletionSource<IReadOnlyList<ProviderInstance>>().Task;
        workspace.LookLimit = TimeSpan.FromMilliseconds(50);
        await workspace.ProbeAllAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(workspace.GetStatus("claude")!.Installed);
    }
}

/// <summary>Changes the environment of the whole process, so nothing else may run meanwhile.</summary>
[CollectionDefinition(nameof(OwnShell), DisableParallelization = true)]
public sealed class OwnShell;

[Collection(nameof(OwnShell))]
public sealed class InstanceShellTests : IDisposable
{
    readonly string _home = Directory.CreateTempSubdirectory("switchyard-shell-").FullName;
    readonly Dictionary<string, string?> _before = [];

    void Set(string name, string? value)
    {
        _before.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _before) Environment.SetEnvironmentVariable(name, value);
        ShellEnvironment.Refresh();
        Directory.Delete(_home, true);
    }

    void WriteProfile(string account)
    {
        File.WriteAllText(Path.Combine(_home, ".bash_profile"), $$"""
            export CLAUDE_CODE_USE_BEDROCK=1
            use_account() { export CLAUDE_CONFIG_DIR=/accounts/{{account}}; }
            ergo() { use_account; AWS_PROFILE=ergo "$HOME/tools/claude" "$@"; }
            alias plan='CLAUDE_CONFIG_DIR=/accounts/plan "$HOME/tools/claude"'

            """);
        ShellEnvironment.Refresh();
    }

    [Fact]
    public async Task Commands_of_a_login_shell_work_as_in_a_terminal()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/bash")) return;
        // The tests can run inside an agent, whose own variables are then taken out.
        foreach (var name in (string[])["CLAUDECODE", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_AGENT_SDK_VERSION", "CLAUDE_CONFIG_DIR", "AWS_PROFILE"]) Set(name, null);
        Set("HOME", _home);
        Set("SHELL", "/bin/bash");
        var tool = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, "tools")).FullName, "claude");
        File.WriteAllText(tool, $"#!/bin/sh\nexec '{FakeAgent}' \"$@\"\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        WriteProfile("one");

        var store = new AppStore(Path.Combine(_home, "data"));
        var settings = store.LoadSettings();
        settings.For("claude").ExecutablePath = settings.For("codex").ExecutablePath = FakeAgent;
        store.SaveSettings(settings);
        await using var workspace = new Workspace(store)
        {
            LookForInstances = async () => InstanceFinder.Find(_home, await ShellEnvironment.GetAsync(), (await ShellEnvironment.GetCommandsAsync()).Definitions, []),
        };
        await workspace.ProbeAllAsync();
        Assert.Equal([("claude:ergo", "/accounts/one"), ("claude:plan", "/accounts/plan")], workspace.GetInstances().Select(i => (i.Id, i.Folder!)));
        Assert.Equal("fake 1.0", workspace.GetStatus("claude:ergo")!.Version);

        // Signing in runs the command by its name.
        var signIn = await ProcessRunner.RunAsync("/bin/bash", ShellCommands.AsUser("ergo --version"), baseEnv: await ShellEnvironment.GetAsync());
        Assert.Contains("fake 1.0", signIn.Output);

        var project = workspace.AddProject(Directory.CreateDirectory(Path.Combine(_home, "repo")).FullName);
        async Task<ThreadController> AskAsync(string id, string question)
        {
            var thread = workspace.CreateThread(project.Id, id, null, null, PermissionMode.Ask, false);
            thread.Send(new Prompt(question, []));
            await WaitAsync(() => !thread.IsBusy);
            return thread;
        }
        Assert.Equal("Bedrock", Said(await AskAsync("claude:ergo", "which cloud"))); // It counts on what the profile says.
        Assert.Equal("the plan", Said(await AskAsync("claude:plan", "which cloud")));

        // An open thread goes on with the account that the command names now.
        var open = await AskAsync("claude:ergo", "which account");
        Assert.Equal("/accounts/one", Said(open));
        WriteProfile("two");
        await workspace.ProbeAllAsync();
        open.Send(new Prompt("which account", []));
        await WaitAsync(() => !open.IsBusy);
        Assert.Equal("/accounts/one|/accounts/two", Said(open));

        // As the edit form fills it in on Windows.
        var own = Directory.CreateDirectory(Path.Combine(_home, ".claude-own")).FullName;
        await workspace.AddInstanceAsync(InstanceFinder.Tools[0], "Own", @"~\.claude-own");
        Assert.Equal(own, workspace.GetInstances()[^1].Folder);
    }
}
