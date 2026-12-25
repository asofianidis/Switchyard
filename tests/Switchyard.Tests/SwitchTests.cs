using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Another agent or model in the middle of a conversation.</summary>
public class SwitchTests
{
    static List<ThreadEntry> Switches(ThreadController t) => [.. t.Snapshot().Entries.Where(e => e.Switch is not null)];
    static string Last(ThreadController t) => t.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text;

    static async Task SendAsync(ThreadController thread, string text)
    {
        thread.Send(new Prompt(text, []));
        await WaitAsync(() => !thread.IsBusy);
    }

    [Fact]
    public async Task A_switch_is_announced_once_and_taken_back()
    {
        await using var host = new TestHost();
        await host.Workspace.ProbeAsync("claude");
        var thread = host.Thread("acp");
        thread.Configure("claude", null, null, PermissionMode.Ask);
        Assert.Empty(thread.Snapshot().Entries); // There is no conversation yet.
        await SendAsync(thread, "hello");

        thread.Configure("claude", "sonnet", null, PermissionMode.Ask);
        Assert.Equal("Model changed from Default (Opus 5.6) to Sonnet 5.6.", Assert.Single(Switches(thread)).Text);
        thread.Configure("acp", null, null, PermissionMode.Ask);
        Assert.StartsWith("Switched from Claude (Default (Opus 5.6)) to Fake (Default).", Assert.Single(Switches(thread)).Text);
        thread.Configure("claude", "default", "high", PermissionMode.Plan); // Effort and permissions are not another model.
        Assert.Empty(Switches(thread));

        thread.Configure("claude", "sonnet", null, PermissionMode.Ask);
        await SendAsync(thread, "which model");
        Assert.Equal([EntryKind.User, EntryKind.Assistant, EntryKind.Notice, EntryKind.User, EntryKind.Assistant], thread.Snapshot().Entries.Select(e => e.Kind));
        Assert.False(Assert.Single(Switches(thread)).Switch!.Pending);
        Assert.Equal("sonnet", Last(thread)); // Only what was typed: its session knows the conversation.
        await SendAsync(thread, "again");
        Assert.Single(Switches(thread));
    }

    [Fact]
    public async Task A_switch_during_a_turn_waits_for_the_next_message()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        thread.Send(new Prompt("fail later", []));
        await WaitAsync(() => Said(thread) == "working");
        thread.Configure("codex", null, null, PermissionMode.Ask);
        Assert.Contains("this turn goes on", Assert.Single(Switches(thread)).Text);
        await WaitAsync(() => !thread.IsBusy);
        Assert.DoesNotContain("this turn goes on", Assert.Single(Switches(thread)).Text);
        string[] Workers() => [.. host.Workspace.GetUsage().Where(d => d.Turns > 0).Select(d => d.ProviderId).Order()];
        await WaitAsync(() => Workers().Length > 0);
        Assert.Equal(["claude"], Workers()); // It did the work.
        Assert.DoesNotContain(host.Workspace.GetModels("codex"), m => m.Id == "opus");

        // The notice came before the error, but belongs to the message that the other agent gets.
        await SendAsync(thread, "go on");
        Assert.Equal([EntryKind.Error, EntryKind.Notice, EntryKind.User, EntryKind.Assistant], thread.Snapshot().Entries.TakeLast(4).Select(e => e.Kind));
        Assert.Contains("fail later", Last(thread));
        await WaitAsync(() => Workers().Length > 1);
        Assert.Equal(["claude", "codex"], Workers());
    }

    [Fact]
    public async Task Sending_a_queued_message_now_gives_it_to_the_new_agent()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        thread.Send(new Prompt("later", []));
        thread.Send(new Prompt("now", []));
        thread.Configure("acp", null, null, PermissionMode.Ask);
        await thread.SendNowAsync(thread.Snapshot().Queued[1]);
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("acp", thread.Record.NativeProviderId);
        Assert.DoesNotContain("steered", Said(thread)); // Codex would have taken it.
        Assert.Equal(["slow", "now", "later"], thread.Snapshot().Entries.Where(e => e.Kind == EntryKind.User).Select(e => e.Text));
        Assert.False(Assert.Single(Switches(thread)).Switch!.Pending);
    }

    [Fact]
    public async Task A_queued_message_goes_to_the_new_agent()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        thread.Send(new Prompt("wake later", []));
        thread.Send(new Prompt("queued", []));
        thread.Configure("codex", null, null, PermissionMode.Ask); // Right after sending, so only for what waits.
        await WaitAsync(() => !thread.IsBusy);
        Assert.DoesNotContain("woken", Said(thread)); // What the first one still did in the background does not end the turn.
        Assert.EndsWith("queued", Last(thread));
        var entries = thread.Snapshot().Entries.Where(e => e.Kind == EntryKind.User || e.Switch is not null).ToList();
        Assert.Equal([EntryKind.User, EntryKind.Notice, EntryKind.User], entries.Select(e => e.Kind));
        Assert.DoesNotContain("this turn goes on", entries[1].Text);
    }

    /// <summary>Fails to open, or fails its first turn, as an agent does that is not signed in.</summary>
    sealed class Reluctant(string id, bool opens) : IAgentDriver, IAgentSession
    {
        Action<AgentEvent> _emit = _ => { };
        public bool Ready;
        public bool Hangs;
        public decimal? Cost;
        public List<string> Got { get; } = [];
        public List<string?> Resumed { get; } = [];
        public TaskCompletionSource? Hold;
        public DriverInfo Info { get; } = new(id, id, "", "");
        public Task<ProviderStatus> ProbeAsync(CancellationToken ct = default) => Task.FromResult(new ProviderStatus(true));
        public async Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default)
        {
            if (Hold is not null) await Hold.Task;
            if (!Ready && !opens) throw new AgentException("Not installed.");
            Resumed.Add(options.ResumeId);
            _emit = emit;
            if (Hangs) return this; // As Claude, which tells its session only after the first message.
            emit(new SessionStarted(options.ResumeId ?? $"{id}-{Resumed.Count}"));
            return this;
        }
        public Task SendAsync(Prompt prompt)
        {
            Got.Add(prompt.Text);
            if (Hangs) return Task.CompletedTask;
            _emit(new UsageUpdated(new TokenUsage(1000, 2000, Cost)));
            if (Ready) _emit(new TextCompleted($"m{Got.Count}", $"{id} answers"));
            _emit(new TurnCompleted(Ready ? TurnOutcome.Completed : TurnOutcome.Failed, Ready ? null : "Sign in first."));
            return Task.CompletedTask;
        }
        public Task InterruptAsync() => Hangs ? throw new AgentException("No answer.") : Task.CompletedTask;
        public Task AnswerAsync(string requestId, InputAnswer answer) => Task.CompletedTask;
        public ValueTask DisposeAsync() => default;
    }

    static async Task<(TestHost Host, Workspace Workspace, ThreadController Thread)> StartAsync(Reluctant a, Reluctant b)
    {
        var host = new TestHost();
        var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "other")), new ProviderCatalog([a, b]));
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "a", null, null, PermissionMode.Ask, false);
        await SendAsync(thread, "remember 42");
        return (host, workspace, thread);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task The_conversation_is_told_again_after_a_failed_switch(bool opens)
    {
        Reluctant a = new("a", true) { Ready = true }, b = new("b", opens);
        var (host, workspace, thread) = await StartAsync(a, b);
        await using var _ = host;
        await using var __ = workspace;
        thread.Configure("b", null, null, PermissionMode.Ask);
        await SendAsync(thread, "first try");
        Assert.Equal(ThreadStatus.Failed, thread.Status);

        b.Ready = true;
        await SendAsync(thread, "second try");
        Assert.Contains("remember 42", b.Got[^1]);
        await SendAsync(thread, "third");
        Assert.Equal("third", b.Got[^1]); // Once is enough.
        Assert.All(b.Resumed, Assert.Null); // Never with a session of the other agent.
    }

    [Fact]
    public async Task The_conversation_is_told_again_after_a_forced_stop()
    {
        Reluctant a = new("a", true) { Ready = true }, b = new("b", true) { Hangs = true };
        var (host, workspace, thread) = await StartAsync(a, b);
        await using var _ = host;
        await using var __ = workspace;
        thread.Configure("b", null, null, PermissionMode.Ask);
        thread.Send(new Prompt("first try", []));
        await WaitAsync(() => b.Got.Count == 1);
        await thread.StopAsync(); // It does not answer, so its process is ended.
        Assert.Equal((ThreadStatus.Idle, null), (thread.Status, thread.Record.NativeSessionId));

        (b.Hangs, b.Ready) = (false, true);
        await SendAsync(thread, "second try");
        Assert.Contains("remember 42", b.Got[^1]);
        await SendAsync(thread, "third");
        Assert.Equal("third", b.Got[^1]);
    }

    [Fact]
    public async Task What_the_thread_cost_adds_up_across_agents()
    {
        Reluctant a = new("a", true) { Ready = true, Cost = 4 }, b = new("b", true) { Ready = true };
        var (host, workspace, thread) = await StartAsync(a, b);
        await using var _ = host;
        await using var __ = workspace;
        thread.Configure("b", null, null, PermissionMode.Ask);
        await SendAsync(thread, "go"); // This one does not tell what it costs.
        Assert.Equal(new TokenUsage(1000, 2000, 4), thread.Record.Usage);
        b.Cost = 1;
        await SendAsync(thread, "go");
        b.Cost = 2; // For all of its session.
        await SendAsync(thread, "go");
        Assert.Equal(6, thread.Record.Usage!.CostUsd);
        thread.Configure("a", null, null, PermissionMode.Ask);
        await SendAsync(thread, "back");
        Assert.Equal(10, thread.Record.Usage!.CostUsd);
    }

    [Fact]
    public async Task Going_back_after_a_failed_switch_keeps_the_conversation()
    {
        Reluctant a = new("a", true) { Ready = true }, b = new("b", false);
        var (host, workspace, thread) = await StartAsync(a, b);
        await using var _ = host;
        await using var __ = workspace;
        thread.Configure("b", null, null, PermissionMode.Ask);
        await SendAsync(thread, "try");
        thread.Configure("a", null, null, PermissionMode.Ask);
        await SendAsync(thread, "back");
        Assert.Contains("remember 42", a.Got[^1]);
        Assert.Equal(["Switched from a (Default) to b", "Switched from b (Default) to a"], Switches(thread).Select(e => e.Text.Split(" (Default). ")[0]));
    }

    [Fact]
    public async Task A_switch_while_the_agent_starts_leaves_that_turn_alone()
    {
        Reluctant a = new("a", true) { Ready = true }, b = new("b", true) { Ready = true };
        var (host, workspace, thread) = await StartAsync(a, b);
        await using var _ = host;
        await using var __ = workspace;
        await thread.CloseSessionAsync();
        a.Hold = new();
        thread.Send(new Prompt("more", []));
        thread.Configure("b", null, null, PermissionMode.Ask);
        a.Hold.SetResult();
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(("more", 0), (a.Got[^1], b.Got.Count));
        await SendAsync(thread, "now you");
        Assert.Contains("remember 42", Assert.Single(b.Got));
        Assert.All(b.Resumed, Assert.Null);
    }

    [Fact]
    public async Task A_pending_switch_survives_a_restart()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        await SendAsync(thread, "hello");
        await host.Workspace.ProbeAsync("codex");
        thread.Configure("codex", null, null, PermissionMode.Ask);
        await host.ReopenAsync();
        var restored = Assert.Single(host.Workspace.Threads);
        restored.Configure("codex", "g", null, PermissionMode.Ask);
        Assert.Contains("to Codex (G)", Assert.Single(Switches(restored)).Text);
        restored.Configure("acp", null, null, PermissionMode.Ask);
        Assert.Empty(Switches(restored));
        await SendAsync(restored, "more");
        Assert.Equal("echo: hello|echo: more", Said(restored));
    }

    [Fact]
    public async Task The_window_follows_the_notice_and_the_export_names_both()
    {
        await using var host = new TestHost();
        var controller = host.Thread("claude");
        await SendAsync(controller, "which model");
        var view = new ThreadViewModel(host.Workspace, controller);
        void Same() { view.Sync(true); Assert.Equal(controller.Snapshot().Entries, view.Entries.Select(e => e.Entry)); }
        Same();
        view.Choose("codex", "g");
        Same();
        Assert.IsType<SwitchEntry>(view.Entries[^1]);
        view.Choose("claude", "default");
        Same();

        controller.Send(new Prompt("fail later", []));
        await WaitAsync(() => Said(controller).EndsWith("working"));
        view.Choose("codex", "g");
        Same();
        await WaitAsync(() => !controller.IsBusy);
        Same();
        Assert.True(view.CanRetry); // With the other agent.
        view.RetryCommand.Execute(null);
        await WaitAsync(() => !controller.IsBusy);
        Same(); // The notice has moved.
        var text = view.ToMarkdown();
        Assert.True(text.IndexOf("## Claude", StringComparison.Ordinal) is > 0 and var first && text.IndexOf("## Codex", StringComparison.Ordinal) > first);
    }
}
