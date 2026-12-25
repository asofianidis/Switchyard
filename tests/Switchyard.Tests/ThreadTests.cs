using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class ThreadTests
{
    [Theory, InlineData("acp"), InlineData("codex")]
    public async Task A_turn_streams_text_and_settles(string provider)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("echo: hello", Said(thread));
        Assert.Equal(ThreadStatus.Idle, thread.Status);
        Assert.Equal("hello", thread.Record.Title);
        Assert.All(thread.Snapshot().Entries, e => Assert.False(e.Streaming));
    }

    [Theory, InlineData("acp", "yes"), InlineData("codex", "accept")]
    public async Task An_approval_waits_for_the_user(string provider, string choice)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("write", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        var request = Assert.Single(thread.Snapshot().Requests);
        await thread.AnswerAsync(request.Id, new InputAnswer(request.Choices.First(c => c.Kind == ChoiceKind.Allow).Id));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal($"outcome {choice}", Said(thread));
        Assert.Equal(ToolStatus.Completed, thread.Snapshot().Entries.Single(e => e.Kind == EntryKind.Tool).Tool!.Status);
    }

    [Theory, InlineData(PermissionMode.FullAccess), InlineData(PermissionMode.AutoEdit)]
    public async Task Acp_edits_in_the_folder_pass_without_asking_when_allowed(PermissionMode mode)
    {
        await using var host = new TestHost();
        // macOS temp folders are symlinks, and the fake agent reports real paths.
        var real = new DirectoryInfo(host.Project.Path).FullName;
        host.Project.Path = OperatingSystem.IsMacOS() && real.StartsWith("/var/") ? "/private" + real : real;
        var thread = host.Thread("acp", mode);
        thread.Send(new Prompt("write", []));
        await WaitAsync(() => !thread.IsBusy || thread.Status == ThreadStatus.NeedsInput);
        Assert.Equal("outcome yes", Said(thread));
    }

    [Theory, InlineData("acp"), InlineData("codex")]
    public async Task Stop_ends_the_turn_and_drops_the_queue(string provider)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("slow", []));
        thread.Send(new Prompt("queued", []));
        await WaitAsync(() => Said(thread) == "working");
        await thread.StopAsync();
        Assert.False(thread.IsBusy);
        Assert.Equal(ThreadStatus.Idle, thread.Status);
        Assert.Equal("working", Said(thread));
    }

    [Theory, InlineData("acp"), InlineData("codex")]
    public async Task A_crash_is_reported_and_the_thread_recovers(string provider)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("crash", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(ThreadStatus.Failed, thread.Status);
        Assert.Contains("boom from stderr", thread.Snapshot().Entries.Single(e => e.Kind == EntryKind.Error).Text);
        thread.Send(new Prompt("again", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Contains("echo: again", Said(thread));
    }

    [Fact]
    public async Task Stopping_right_after_sending_works()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        for (var i = 0; i < 3; i++)
        {
            thread.Send(new Prompt("slow", []));
            await thread.StopAsync(); // Before the turn has got anywhere.
            await WaitAsync(() => !thread.IsBusy, 5);
            Assert.Equal(ThreadStatus.Idle, thread.Status);
        }
        thread.Send(new Prompt("hello", [])); // An earlier stop does not carry over.
        await WaitAsync(() => !thread.IsBusy);
        Assert.Contains("echo: hello", Said(thread));
    }

    [Fact]
    public async Task Queued_messages_run_in_order()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        foreach (var text in (string[])["one", "two", "three"]) thread.Send(new Prompt(text, []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("echo: one|echo: two|echo: three", Said(thread));
    }

    [Fact]
    public async Task Threads_on_different_providers_run_at_the_same_time()
    {
        await using var host = new TestHost();
        var threads = new[] { "acp", "codex", "acp", "codex" }.Select(p => host.Thread(p)).ToList();
        threads.ForEach(t => t.Send(new Prompt("slow", [])));
        await WaitAsync(() => threads.All(t => Said(t) == "working" && t.Status == ThreadStatus.Running));
        await Task.WhenAll(threads.Select(t => t.StopAsync()));
        Assert.All(threads, t => Assert.False(t.IsBusy));
    }

    [Fact]
    public async Task Switching_provider_carries_the_conversation_over()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        thread.Send(new Prompt("remember 42", []));
        await WaitAsync(() => !thread.IsBusy);
        thread.Configure("codex", null, null, PermissionMode.Ask);
        thread.Send(new Prompt("what number", []));
        await WaitAsync(() => !thread.IsBusy);
        var reply = thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text;
        Assert.Contains("remember 42", reply);
        Assert.EndsWith("what number", reply);
        Assert.Equal("what number", thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.User).Text);
    }

    [Fact]
    public async Task Threads_survive_a_restart_and_resume_without_replayed_history()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        await host.ReopenAsync();
        var restored = Assert.Single(host.Workspace.Threads);
        Assert.Equal("echo: hello", Said(restored));
        restored.Send(new Prompt("more", []));
        await WaitAsync(() => !restored.IsBusy);
        Assert.DoesNotContain("REPLAYED", Said(restored));
        Assert.Equal("echo: hello|echo: more", Said(restored)); // A message of its own, not added to the old one.
        Assert.DoesNotContain(restored.Snapshot().Entries, e => e.Kind is EntryKind.Notice or EntryKind.Error);
    }

    [Fact]
    public async Task Codex_probe_reads_account_and_models()
    {
        await using var host = new TestHost();
        await host.Workspace.ProbeAsync("codex");
        var status = host.Workspace.GetStatus("codex")!;
        Assert.Equal((AuthState.SignedIn, "ChatGPT plus"), (status.Auth, status.Account));
        // The user's own settings say "high", which only one of the models has.
        Assert.Equal([("default", "low,high", "high"), ("g", "low", "low"), ("h", "low,high", "high")], host.Workspace.GetModels("codex").Select(m => (m.Id, string.Join(",", m.Efforts), m.DefaultEffort)));
    }

    [Fact]
    public async Task Claude_probe_reads_exact_and_older_models()
    {
        await using var host = new TestHost();
        await host.Workspace.ProbeAsync("claude");
        Assert.Equal([("Default (recommended)", "Opus 5.6", false), ("Opus 5.6", "Opus 5.6", false), ("Sonnet 5.6", "Sonnet 5.6", false), ("Opus 5.5", "Opus 5.5", true), ("Opus 4.6", "Opus 4.6", true), ("Sonnet 4.6", "Sonnet 4.6", true)],
            host.Workspace.GetModels("claude").Select(m => (m.Name, m.Version, m.Older)));
    }

    /// <summary>Counts its open sessions.</summary>
    sealed class CountingDriver : IAgentDriver, IAgentSession
    {
        public int Open;
        public DriverInfo Info { get; } = new("counting", "Counting", "", "");
        public Task<ProviderStatus> ProbeAsync(CancellationToken ct = default) => Task.FromResult(new ProviderStatus(true));
        public Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default) { Interlocked.Increment(ref Open); return Task.FromResult<IAgentSession>(this); }
        public Task SendAsync(Prompt prompt) => Task.CompletedTask;
        public Task InterruptAsync() => Task.CompletedTask;
        public Task AnswerAsync(string requestId, InputAnswer answer) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Interlocked.Decrement(ref Open); return default; }
    }

    [Fact]
    public async Task No_agent_is_left_behind_when_a_thread_goes_as_it_starts()
    {
        await using var host = new TestHost();
        var driver = new CountingDriver();
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "counting")), new ProviderCatalog([driver]));
        var project = workspace.AddProject(host.Project.Path);
        for (var i = 0; i < 200; i++)
        {
            var thread = workspace.CreateThread(project.Id, "counting", null, null, PermissionMode.Ask, false);
            thread.Send(new Prompt("hello", []));
            if (i % 2 == 0) await Task.Yield();
            await workspace.DeleteThreadAsync(thread);
        }
        await Task.Delay(300);
        Assert.Equal(0, driver.Open);
    }
}
