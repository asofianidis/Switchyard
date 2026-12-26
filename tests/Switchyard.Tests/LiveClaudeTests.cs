using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Uses a real, signed-in Claude Code and a little of its plan. Runs only when SWITCHYARD_LIVE_CLAUDE names the executable.</summary>
public class LiveClaudeTests
{
    [Fact]
    public async Task Approval_denial_resume_and_stop_work_against_the_real_cli()
    {
        var executable = Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CLAUDE");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "SWITCHYARD_LIVE_CLAUDE is not set.");
        await using var host = new TestHost();
        var settings = new AppSettings();
        settings.For("claude").ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog([new ClaudeDriver(settings)]));
        var project = workspace.AddProject(host.Project.Path);

        await workspace.ProbeAsync("claude");
        Assert.Equal(AuthState.SignedIn, workspace.GetStatus("claude")!.Auth);

        var thread = workspace.CreateThread(project.Id, "claude", "haiku", "low", PermissionMode.Ask, false);
        thread.Send(new Prompt("Use the Write tool to create hello.txt containing exactly: hi. Then reply with the single word done.", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput || !thread.IsBusy, 90);
        var request = Assert.Single(thread.Snapshot().Requests);
        Assert.Contains("+hi", request.Diff);
        await thread.AnswerAsync(request.Id, new InputAnswer("allow"));
        await WaitAsync(() => !thread.IsBusy, 90);
        Assert.Equal("hi", (await File.ReadAllTextAsync(Path.Combine(project.Path, "hello.txt"))).Trim());
        Assert.Contains("done", Said(thread), StringComparison.OrdinalIgnoreCase);
        Assert.True(thread.Record.Usage!.ContextWindow > 0);
        Assert.Contains(workspace.GetModels("claude"), m => m.Id == "opus");

        // A new mode reopens the process, so this also proves that resume keeps the conversation.
        thread.Configure("claude", "haiku", "low", PermissionMode.AutoEdit);
        thread.Send(new Prompt("What file name did you create? Reply with only the name.", []));
        await WaitAsync(() => !thread.IsBusy, 90);
        Assert.Contains("hello.txt", thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text);
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind is EntryKind.Notice or EntryKind.Error);

        thread.Send(new Prompt("Count from 1 to 400 in words, one per line, without tools.", []));
        await WaitAsync(() => thread.Snapshot().Entries[^1] is { Kind: EntryKind.Assistant, Text.Length: > 20 }, 90);
        await thread.StopAsync();
        Assert.Equal(ThreadStatus.Idle, thread.Status);

        // A session id that Claude does not know must fall back to a fresh session.
        await thread.CloseSessionAsync();
        thread.Record.NativeSessionId = Guid.NewGuid().ToString();
        thread.Send(new Prompt("Reply with the single word ok.", []));
        await WaitAsync(() => !thread.IsBusy, 90);
        Assert.Contains("ok", thread.Snapshot().Entries.Last(e => e.Kind is EntryKind.Assistant or EntryKind.Error).Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ThreadStatus.Idle, thread.Status);
        Assert.Single(thread.Snapshot().Entries, e => e.Kind == EntryKind.Notice && e.Text.StartsWith("The earlier session"));
    }

    [Fact]
    public async Task A_continued_conversation_keeps_its_model_and_configured_models_are_listed()
    {
        var executable = Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CLAUDE");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "SWITCHYARD_LIVE_CLAUDE is not set.");
        await using var host = new TestHost();
        var settings = new AppSettings();
        settings.For("claude").ExecutablePath = executable;
        ProviderCatalog Catalog() => new([new ClaudeDriver(settings)]);
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(host.Project.Path, ".claude")).FullName, "settings.json"), """{"model":"opusplan"}""");

        await using var first = new Workspace(new AppStore(Path.Combine(host.Root, "first")), Catalog());
        var earlier = first.CreateThread(first.AddProject(host.Project.Path).Id, "claude", "haiku", "low", PermissionMode.Ask, false);
        earlier.Send(new Prompt("Reply with the single word ok.", []));
        await WaitAsync(() => !earlier.IsBusy, 90);
        Assert.Contains(first.GetModels("claude"), m => m.Id == "opusplan");
        await earlier.CloseSessionAsync();

        await using var second = new Workspace(new AppStore(Path.Combine(host.Root, "second")), Catalog());
        await second.ProbeAsync("claude");
        var project = second.AddProject(host.Project.Path);
        var past = Assert.Single(await second.ListSessionsAsync(project, "claude"));
        var thread = await second.ContinueSessionAsync(project, "claude", past, PermissionMode.Ask);
        Assert.Equal("haiku", thread.Record.Model);
        thread.Send(new Prompt("Reply with only your exact model ID.", []));
        await WaitAsync(() => !thread.IsBusy, 90);
        Assert.Contains("haiku", thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_commit_message_is_written()
    {
        var executable = Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CLAUDE");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "SWITCHYARD_LIVE_CLAUDE is not set.");
        await using var host = new TestHost();
        await host.InitRepoAsync();
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, "a.txt"), "one\ntwo\nthree\n");
        var settings = new AppSettings();
        settings.For("claude").ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog([new ClaudeDriver(settings)]));
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "claude", "haiku", null, PermissionMode.Ask, false);
        var files = (await workspace.Git.GetStatusAsync(host.Project.Path)).Files;
        var message = await workspace.WriteCommitMessageAsync(thread.Record, host.Project.Path, [.. files.Select(f => (f, (Switchyard.Core.Git.DiffPart?)null))]);
        TestContext.Current.TestOutputHelper?.WriteLine(message);
        Assert.InRange(message.Split('\n')[0].Length, 5, 100);
        Assert.DoesNotContain("```", message);
    }

    [Fact]
    public async Task Commands_are_listed_without_a_message()
    {
        var executable = Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CLAUDE");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "SWITCHYARD_LIVE_CLAUDE is not set.");
        await using var host = new TestHost();
        host.Workspace.Settings.For("claude").ExecutablePath = executable;
        Assert.True(await host.Workspace.LoadCommandsAsync("claude", host.Project.Id, host.Project.Path));
        Assert.Contains(host.Workspace.GetCommands("claude", host.Project.Id), c => c.Name == "compact");
    }

    static async Task WithClaudeAsync(string model, PermissionMode mode, Func<ThreadController, Task> test)
    {
        var executable = Environment.GetEnvironmentVariable("SWITCHYARD_LIVE_CLAUDE");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "SWITCHYARD_LIVE_CLAUDE is not set.");
        await using var host = new TestHost();
        var settings = new AppSettings();
        settings.For("claude").ExecutablePath = executable;
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "live")), new ProviderCatalog([new ClaudeDriver(settings)]));
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "claude", model, "low", mode, false);
        await test(thread);
        if (TestContext.Current.TestOutputHelper is { } output)
            foreach (var e in thread.Snapshot().Entries) output.WriteLine($"{e.Kind}: {e.Text} {e.Tool?.Title} {e.Tool?.Detail} {e.Tool?.Status} {(e.Plan is null ? "" : string.Join("; ", e.Plan))}");
    }

    static bool RunningCommand(ThreadController t) => t.Snapshot().Entries.Any(e => e.Tool is { Kind: ToolKind.Execute, Status: ToolStatus.Running, Detail: not null });
    static bool Paused(ThreadController t) => t.Status == ThreadStatus.NeedsInput || !t.IsBusy;

    [Fact]
    public Task A_long_message_gets_a_short_title() => WithClaudeAsync("haiku", PermissionMode.Ask, async thread =>
    {
        thread.Send(new Prompt("When I click the save button on the settings page twice in a row, the whole page freezes. Do not look at any files, only reply with the word OK.", []));
        await WaitAsync(() => !thread.IsBusy, 90);
        await WaitAsync(() => !thread.Record.Title.StartsWith("When I click"), 20);
        TestContext.Current.TestOutputHelper?.WriteLine($"Title: {thread.Record.Title}");
        Assert.InRange(thread.Record.Title.Length, 3, 60);
    });

    [Fact]
    public Task A_worktree_is_named_after_its_task() => WithClaudeAsync("haiku", PermissionMode.Ask, async thread =>
    {
        await GitAsync(thread, "init");
        await GitAsync(thread, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "first");
        thread.Record.UseWorktree = true;
        thread.Send(new Prompt("can you please fix it, when I click the save button on the settings page twice in a row, the whole page freezes. Do not look at any files, only reply with the word OK.", []));
        await WaitAsync(() => !thread.IsBusy, 90);
        TestContext.Current.TestOutputHelper?.WriteLine($"Worktree: {thread.Record.WorktreePath}");
        Assert.Matches("^[a-z0-9]+(-[a-z0-9]+){1,6}-[0-9a-f]{5}$", Path.GetFileName(thread.Record.WorktreePath));
        Assert.DoesNotContain("can-you", thread.Record.WorktreePath);
    });

    static async Task GitAsync(ThreadController thread, params string[] args) => Assert.True((await ProcessRunner.RunAsync("git", args, thread.WorkingDirectory)).Ok);

    [Fact]
    public Task Leaving_full_access_mid_turn_makes_the_next_action_ask() => WithClaudeAsync("haiku", PermissionMode.FullAccess, async thread =>
    {
        thread.Send(new Prompt("Do these two steps strictly one after the other, never in parallel. 1: run the shell command `sleep 8` in the foreground. 2: after it has finished, use the Write tool to create after.txt containing hi.", []));
        await WaitAsync(() => RunningCommand(thread) || !thread.IsBusy, 90);
        Assert.True(thread.IsBusy);
        thread.Configure("claude", "haiku", "low", PermissionMode.Ask);
        await WaitAsync(() => Paused(thread), 90);
        Assert.Equal(ThreadStatus.NeedsInput, thread.Status);
        Assert.False(File.Exists(Path.Combine(thread.WorkingDirectory, "after.txt")));
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind == EntryKind.Notice);
        await thread.StopAsync();
        Assert.Equal(PermissionMode.Ask, thread.Record.Mode);
    });

    [Fact]
    public Task Full_access_waits_for_the_next_message() => WithClaudeAsync("haiku", PermissionMode.Ask, async thread =>
    {
        thread.Send(new Prompt("Count from 1 to 400 in words, one per line, without tools.", []));
        await WaitAsync(() => thread.Snapshot().Entries[^1] is { Kind: EntryKind.Assistant, Text.Length: > 20 }, 90);
        thread.Configure("claude", "haiku", "low", PermissionMode.FullAccess);
        await WaitAsync(() => thread.Snapshot().Entries.Any(e => e.Kind == EntryKind.Notice), 20);
        Assert.Contains("starts with your next message", thread.Snapshot().Entries.First(e => e.Kind == EntryKind.Notice).Text);
        await thread.StopAsync();
        thread.Send(new Prompt("Use the Write tool to create full.txt containing hi.", []));
        await WaitAsync(() => Paused(thread), 90);
        Assert.Equal(ThreadStatus.Idle, thread.Status);
        Assert.True(File.Exists(Path.Combine(thread.WorkingDirectory, "full.txt")));
        Assert.Equal(PermissionMode.FullAccess, thread.Record.Mode);
    });

    [Fact]
    public Task An_approved_plan_stays_and_edits_ask_first() => WithClaudeAsync("haiku", PermissionMode.Plan, async thread =>
    {
        thread.Send(new Prompt("Plan this and nothing more: use the Write tool to create planned.txt containing hi. Do not explore or ask questions. Present the plan for approval with ExitPlanMode straight away, and once it is approved carry it out.", []));
        await WaitAsync(() => Paused(thread), 120);
        // Newer versions may write the plan to a file of their own first.
        var plan = Assert.Single(thread.Snapshot().Requests);
        Assert.True(plan.IsPlan, plan.Title);
        Assert.False(string.IsNullOrWhiteSpace(plan.Detail));
        await thread.AnswerAsync(plan.Id, new InputAnswer("allow"));
        await WaitAsync(() => Paused(thread), 120);
        Assert.Equal(PermissionMode.Ask, thread.Record.Mode);
        Assert.Contains(thread.Snapshot().Entries, e => e.Kind == EntryKind.Assistant && e.Text == $"**Approved plan**\n\n{plan.Detail}");
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Tool?.Title is "Tool" or "ExitPlanMode");
        var write = Assert.Single(thread.Snapshot().Requests);
        Assert.Contains("+hi", write.Diff);
        await thread.AnswerAsync(write.Id, new InputAnswer("allow"));
        await WaitAsync(() => Paused(thread), 120);
        Assert.True(File.Exists(Path.Combine(thread.WorkingDirectory, "planned.txt")));
    });

    [Fact]
    public Task Task_tools_fill_the_checklist() => WithClaudeAsync("claude-haiku-4-5", PermissionMode.Ask, async thread =>
    {
        thread.Send(new Prompt("Use your task tools: create two tasks with the subjects alpha and beta, then mark alpha as completed. Do nothing else.", []));
        await WaitAsync(() => Paused(thread), 120);
        var plan = thread.Snapshot().Entries.LastOrDefault(e => e.Kind == EntryKind.Plan)?.Plan;
        Assert.NotNull(plan);
        Assert.Equal([new PlanStep("alpha", StepStatus.Completed), new PlanStep("beta", StepStatus.Pending)], plan);
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Tool?.Title.StartsWith("Task") == true);
    });
}
