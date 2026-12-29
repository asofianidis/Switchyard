using System.Diagnostics;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class SavingTests
{
    [Fact]
    public async Task A_failed_save_is_reported_and_tried_again()
    {
        await using var host = new TestHost();
        host.Workspace.SaveRetry = TimeSpan.FromMilliseconds(100);
        var reports = new List<string?>();
        host.Workspace.SavingChanged += reports.Add;
        var (home, threads) = (Path.Combine(host.Root, "home"), Path.Combine(host.Root, "home", "threads"));
        Directory.Move(threads, threads + "-away"); // As with a drive that went missing.
        var settings = Path.Combine(home, "settings.json");
        File.Delete(settings);
        Directory.CreateDirectory(Path.Combine(settings, "in the way"));

        var thread = host.Thread("acp");
        thread.Send(new Prompt("hello", []));
        host.Workspace.SaveSettings(); // Used to throw at whoever changed a preference.
        await WaitAsync(() => !thread.IsBusy);
        await WaitAsync(() => host.Workspace.IsUnsaved(thread.Record.Id)); // It is saved a moment after a change, which can take longer on a busy computer.
        Assert.NotNull(Assert.Single(reports));

        Directory.Move(threads + "-away", threads);
        Directory.Delete(settings, true);
        await WaitAsync(() => reports.Count == 2);
        Assert.Null(reports[1]);
        Assert.True(File.Exists(settings));
        Assert.Contains("hello", File.ReadAllText(Path.Combine(threads, thread.Record.Id + ".json")));
        await WaitAsync(() => Directory.GetFiles(home, "*.tmp", SearchOption.AllDirectories).Length == 0); // Another save may be under way.
    }

    [Fact]
    public async Task Files_that_cannot_be_read_are_named_and_kept()
    {
        await using var host = new TestHost();
        await host.Workspace.DisposeAsync();
        var file = Path.Combine(host.Root, "home", "threads", "broken.json");
        File.WriteAllText(file, "{ half");
        await host.ReopenAsync();
        _ = host.Workspace.Threads.Count();
        Assert.Equal("{ half", File.ReadAllText(file + ".unreadable"));
        Assert.Contains("broken.json.unreadable", new MainViewModel(host.Workspace).Message);
    }

    /// <summary>Says only what the test tells it to.</summary>
    sealed class Puppet : IAgentDriver, IAgentSession
    {
        public Action<AgentEvent> Emit { get; private set; } = _ => { };
        public volatile bool Told;
        public DriverInfo Info { get; } = new("puppet", "Puppet", "", "");
        public Task<ProviderStatus> ProbeAsync(CancellationToken ct = default) => Task.FromResult(new ProviderStatus(true));
        public Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default) { Emit = emit; return Task.FromResult<IAgentSession>(this); }
        public Task SendAsync(Prompt prompt) { Told = true; return Task.CompletedTask; }
        public Task InterruptAsync() => Task.CompletedTask;
        public Task AnswerAsync(string requestId, InputAnswer answer) => Task.CompletedTask;
        public ValueTask DisposeAsync() => default;
    }

    [Fact]
    public async Task A_large_thread_is_saved_less_often_but_soon_when_it_matters()
    {
        await using var host = new TestHost();
        var agent = new Puppet();
        await using var workspace = new Workspace(new AppStore(Path.Combine(host.Root, "other")), new ProviderCatalog([agent])) { SaveRetry = TimeSpan.FromMilliseconds(100) };
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "puppet", null, null, PermissionMode.Ask, false);
        thread.Record.Entries.Add(new ThreadEntry { Id = "large", Kind = EntryKind.Assistant, Text = new string('x', 4_000_000) });
        var path = Path.Combine(host.Root, "other", "threads", thread.Record.Id + ".json");
        // Only the size is looked at, because Windows does not replace a file that is being read.
        long Size() => new FileInfo(path) is { Exists: true } file ? file.Length : 0;

        async Task<TimeSpan> SaveAsync(Action? moment)
        {
            var before = Size();
            var clock = Stopwatch.StartNew();
            agent.Emit(new TextDelta("m", new string('y', 10_000)));
            moment?.Invoke();
            await WaitAsync(() => Size() >= before + 10_000);
            return clock.Elapsed;
        }

        thread.Send(new Prompt("go", []));
        await WaitAsync(() => agent.Told);
        agent.Emit(new TextDelta("m", new string('y', 20_000)));
        await WaitAsync(() => Size() > 4_020_000); // From here on its size is known, and no save is planned.

        Assert.True(await SaveAsync(null) > TimeSpan.FromSeconds(4));
        foreach (var moment in new Action[]
        {
            () => thread.SetDraft("a draft", []),
            () => thread.Send(new Prompt("next", [])),
            () => agent.Emit(new SessionStarted("s1")),
            () => agent.Emit(new InputRequested(new InputRequest("r", "May I?", null, null, [], []))),
            () => agent.Emit(new TurnCompleted(TurnOutcome.Completed)),
        })
            Assert.True(await SaveAsync(moment) < TimeSpan.FromSeconds(4));
    }
}
