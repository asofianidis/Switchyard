using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>
/// The basics against real, signed-in agents other than Claude, with a little of their plans. Each runs only when its variable,
/// such as SWITCHYARD_LIVE_CODEX, names the executable.
/// </summary>
public class LiveAgentTests
{
    [Fact]
    public async Task Codex_carries_out_an_approved_plan()
    {
        var executable = Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CODEX");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "SWITCHYARD_LIVE_CODEX is not set.");
        await using var host = new TestHost();
        host.Workspace.Settings.For("codex").ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog(host.Workspace.Settings));
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "codex", null, null, PermissionMode.Plan, false);
        thread.Send(new Prompt("Plan to create a file named hello.txt that contains exactly the two letters hi and no punctuation. Ask no questions; propose the plan now.", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
        Assert.True(Assert.Single(thread.Snapshot().Requests).IsPlan);
        Assert.False(File.Exists(Path.Combine(host.Project.Path, "hello.txt")));
        while (thread.Snapshot().Requests is [var request, ..])
        {
            await thread.AnswerAsync(request.Id, new InputAnswer(request.IsPlan ? "allow" : "accept"));
            await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
        }
        Assert.Equal("hi", (await File.ReadAllTextAsync(Path.Combine(host.Project.Path, "hello.txt"))).Trim());
        Assert.Equal(PermissionMode.Ask, thread.Record.Mode);
    }

    [Theory, InlineData("claude"), InlineData("codex")]
    public async Task An_image_that_the_agent_looks_at_is_shown(string agent)
    {
        var variable = $"SWITCHYARD_LIVE_{agent.ToUpperInvariant()}";
        var executable = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(executable), $"{variable} is not set.");
        await using var host = new TestHost();
        host.Workspace.Settings.For(agent).ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog(host.Workspace.Settings));
        var fake = host.Thread("claude");
        fake.Send(new Prompt("picture", [])); // Only to get a picture.
        await WaitAsync(() => !fake.IsBusy);
        File.Copy(fake.Snapshot().Entries.Single(e => e.Tool is not null).Tool!.Images![0], Path.Combine(host.Project.Path, "shot.png"));
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, agent, null, null, PermissionMode.Ask, false);
        thread.Send(new Prompt("Look at the image shot.png in this folder with your own tool for images, not with a script. Which color is it? Answer with one word.", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
        var shown = thread.Snapshot().Entries.SelectMany(e => e.Tool?.Images ?? []).ToList();
        Assert.True(File.Exists(Assert.Single(shown)));
    }

    [Theory, InlineData("claude"), InlineData("codex")]
    public async Task In_auto_the_agent_reviews_for_itself(string agent)
    {
        var variable = $"SWITCHYARD_LIVE_{agent.ToUpperInvariant()}";
        var executable = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(executable), $"{variable} is not set.");
        await using var host = new TestHost();
        host.Workspace.Settings.For(agent).ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog(host.Workspace.Settings));
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, agent, null, null, PermissionMode.Auto, false);
        thread.Send(new Prompt("Run this shell command: touch hello.txt . Then reply with the single word done.", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
        Assert.Empty(thread.Snapshot().Requests);
        Assert.True(File.Exists(Path.Combine(host.Project.Path, "hello.txt")));
        Assert.Equal(PermissionMode.Auto, thread.Record.Mode);
    }

    [Theory]
    [InlineData("claude", PermissionMode.Ask), InlineData("claude", PermissionMode.FullAccess)]
    [InlineData("codex", PermissionMode.Ask), InlineData("codex", PermissionMode.Plan), InlineData("codex", PermissionMode.FullAccess)]
    [InlineData("antigravity", PermissionMode.Ask), InlineData("grok", PermissionMode.Ask)]
    public async Task An_agent_calls_another(string agent, PermissionMode mode)
    {
        var variable = $"SWITCHYARD_LIVE_{agent.ToUpperInvariant()}";
        var executable = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(executable), $"{variable} is not set.");
        await using var host = new TestHost();
        var settings = new AppSettings();
        settings.For(agent).ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog(settings));
        workspace.OfferTools(Path.Combine(AppContext.BaseDirectory, "Switchyard" + (OperatingSystem.IsWindows() ? ".exe" : "")), []);
        await workspace.ProbeAsync(agent);
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, agent, null, null, mode, false);
        thread.Send(new Prompt($"Use Switchyard's run_agent tool once to call the agent \"{agent}\" with this task: Reply with the word pineapple, and nothing else. Then tell me in one word what it said. Do not use any other tool.", []));
        var asked = 0;
        while (true)
        {
            await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
            if (thread.Snapshot().Requests is not [var request, ..]) break;
            asked++;
            TestContext.Current.TestOutputHelper?.WriteLine($"{request.Title} | {request.Detail}");
            await thread.AnswerAsync(request.Id, new InputAnswer(request.Choices.First(c => c.Kind == ChoiceKind.Allow).Id));
            await WaitAsync(() => thread.Snapshot().Requests.All(r => r.Id != request.Id), 20);
        }
        foreach (var e in thread.Snapshot().Entries) TestContext.Current.TestOutputHelper?.WriteLine($"{e.Kind}: {e.Text} {e.Tool?.Title} {e.Tool?.Detail} {e.Tool?.Status} {e.Tool?.Output}");
        var child = Assert.Single(workspace.ChildrenOf(thread.Record.Id));
        Assert.Equal(mode, child.Record.Mode);
        Assert.Contains("pineapple", TestHost.Said(child), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pineapple", TestHost.Said(thread), StringComparison.OrdinalIgnoreCase);
        if (agent != "antigravity") Assert.Equal(mode == PermissionMode.Ask, asked > 0);
    }

    [Fact]
    public async Task Claude_calls_two_models_of_Codex_by_name()
    {
        var (claude, codex) = (Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CLAUDE"), Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CODEX"));
        Assert.SkipWhen(string.IsNullOrEmpty(claude) || string.IsNullOrEmpty(codex), "SWITCHYARD_LIVE_CLAUDE and SWITCHYARD_LIVE_CODEX are not both set.");
        await using var host = new TestHost();
        var settings = new AppSettings();
        (settings.For("claude").ExecutablePath, settings.For("codex").ExecutablePath) = (claude, codex);
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog(settings));
        workspace.OfferTools(Path.Combine(AppContext.BaseDirectory, "Switchyard" + (OperatingSystem.IsWindows() ? ".exe" : "")), []);
        await Task.WhenAll(workspace.ProbeAsync("claude"), workspace.ProbeAsync("codex"));
        var names = workspace.GetModels("codex").Where(m => m is { Older: false, Id: not "default" }).Take(2).ToList();
        Assert.Equal(2, names.Count);
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "claude", "opus", null, PermissionMode.FullAccess, false);
        // Says nothing about the tools, because a user would not either.
        thread.Send(new Prompt($"Ask Codex {names[0].Name} what 17 times 3 is, and at the same time ask Codex {names[1].Name} what 19 times 3 is. Tell them to answer with the number only and to run nothing. Then tell me both answers.", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
        foreach (var e in thread.Snapshot().Entries) TestContext.Current.TestOutputHelper?.WriteLine($"{e.Kind}: {e.Text} {e.Tool?.Title} {e.Tool?.Detail} {e.Tool?.Status} {e.Tool?.Output}");
        Assert.Equal(names.Select(n => n.Id).Order(), workspace.ChildrenOf(thread.Record.Id).Select(c => c.Record.Model).Order());
        Assert.Contains("51", TestHost.Said(thread));
        Assert.Contains("57", TestHost.Said(thread));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("antigravity")]
    [InlineData("grok")]
    public async Task Approval_resume_and_stop_work_against_the_real_cli(string agent)
    {
        var variable = $"SWITCHYARD_LIVE_{agent.ToUpperInvariant()}";
        var executable = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(executable), $"{variable} is not set.");
        await using var host = new TestHost();
        var settings = new AppSettings();
        settings.For(agent).ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog(settings));
        await workspace.ProbeAsync(agent);
        Assert.True(workspace.GetStatus(agent)!.Installed);
        Assert.NotEqual(AuthState.SignedOut, workspace.GetStatus(agent)!.Auth);
        if (agent != "antigravity") Assert.True(workspace.GetModels(agent).Count > 1, "It did not list its models."); // That one tells them in a conversation.

        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, agent, null, null, PermissionMode.Ask, false);
        string Last() => thread.Snapshot().Entries.LastOrDefault(e => e.Kind is EntryKind.Assistant or EntryKind.Error)?.Text ?? "";
        async Task<int> RunAsync(string text)
        {
            thread.Send(new Prompt(text, []));
            for (var asked = 0; ; asked++)
            {
                await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 180);
                if (thread.Snapshot().Requests is not [var request, ..]) return asked;
                await thread.AnswerAsync(request.Id, new InputAnswer(request.Choices.First(c => c.Kind == ChoiceKind.Allow).Id));
                await WaitAsync(() => thread.Snapshot().Requests.All(r => r.Id != request.Id), 20);
            }
        }
        try
        {
            Assert.True(await RunAsync("Create a file named hello.txt that contains exactly the two letters hi and no punctuation. Then reply with the single word done.") > 0, "It did not ask before it wrote a file.");
            Assert.Equal("hi", (await File.ReadAllTextAsync(Path.Combine(host.Project.Path, "hello.txt"))).Trim());
            Assert.Contains("done", Last(), StringComparison.OrdinalIgnoreCase);

            await thread.CloseSessionAsync(); // The next message has to pick up the same conversation.
            await RunAsync("What file name did you create? Reply with only the name, and use no tools.");
            Assert.Contains("hello.txt", Last());
            Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind == EntryKind.Error);

            thread.Send(new Prompt("Count from 1 to 400 in words, one per line, without tools.", []));
            await WaitAsync(() => thread.Snapshot().Entries[^1] is { Kind: EntryKind.Assistant, Text.Length: > 20 }, 180);
            await thread.StopAsync();
            Assert.Equal(ThreadStatus.Idle, thread.Status);
        }
        finally
        {
            if (TestContext.Current.TestOutputHelper is { } output)
                foreach (var e in thread.Snapshot().Entries) output.WriteLine($"{e.Kind}: {e.Text} {e.Tool?.Title} {e.Tool?.Detail} {e.Tool?.Status}");
        }
    }
}
