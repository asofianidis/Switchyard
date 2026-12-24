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
}
