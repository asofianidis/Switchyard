using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class UsageTests
{
    /// <summary>Ends each turn at once with the next totals.</summary>
    sealed class Spender(string session, params decimal[] costs) : IAgentDriver, IAgentSession
    {
        Action<AgentEvent> _emit = _ => { };
        int _turn;
        public DriverInfo Info { get; } = new("spender", "Spender", "", "");
        public Task<ProviderStatus> ProbeAsync(CancellationToken ct = default) => Task.FromResult(new ProviderStatus(true));
        public Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default)
        {
            _emit = emit;
            emit(new SessionStarted(session));
            return Task.FromResult<IAgentSession>(this);
        }
        public Task SendAsync(Prompt prompt)
        {
            var cost = costs[_turn++];
            _emit(new TotalsUpdated(new SessionTotals((long)(cost * 1000), (long)(cost * 100), cost)));
            _emit(new TurnCompleted(TurnOutcome.Completed));
            return Task.CompletedTask;
        }
        public Task InterruptAsync() => Task.CompletedTask;
        public Task AnswerAsync(string requestId, InputAnswer answer) => Task.CompletedTask;
        public ValueTask DisposeAsync() => default;
    }

    static async Task SendAsync(ThreadController thread)
    {
        thread.Send(new Prompt("go", []));
        await WaitAsync(() => !thread.IsBusy);
    }

    [Fact]
    public async Task Only_what_is_new_counts_when_a_session_goes_on()
    {
        await using var host = new TestHost();
        var store = new AppStore(Path.Combine(host.Root, "other"));
        string project;
        await using (var workspace = new Workspace(store, new ProviderCatalog([new Spender("s1", 1m, 3m, 3.5m, 0.25m)])))
        {
            project = workspace.AddProject(host.Project.Path).Id;
            var thread = workspace.CreateThread(project, "spender", null, null, PermissionMode.Ask, false);
            await SendAsync(thread);
            await SendAsync(thread);
            await thread.CloseSessionAsync();
            await SendAsync(thread); // Resumed, and the total goes on.
            await thread.CloseSessionAsync();
            await SendAsync(thread); // The process had crashed, so it starts from zero.
            await workspace.DeleteThreadAsync(thread);
        }
        var day = Assert.Single(store.LoadUsage());
        Assert.Equal((4, 3.75m, 3750L, 375L), (day.Turns, day.CostUsd, day.Input, day.Output));

        await using var later = new Workspace(store, new ProviderCatalog([new Spender("s1", 9m, 10m), ]));
        var continued = later.CreateThread(project, "spender", null, null, PermissionMode.Ask, false);
        continued.Load("s1", []); // Began outside of Switchyard, where it had used an unknown part of the 9.
        await SendAsync(continued);
        await SendAsync(continued);
        Assert.Equal((6, 4.75m), (later.GetUsage().Sum(d => d.Turns), later.GetUsage().Sum(d => d.CostUsd)));

        // A thread from before usage was counted. What it used earlier is not today's.
        await using var old = new ThreadController(later, new ThreadRecord { ProjectId = project, ProviderId = "spender", NativeProviderId = "spender", NativeSessionId = "s1" });
        Assert.True(old.Record.CountsFromNext);
    }

    [Fact]
    public async Task Usage_is_added_up_for_a_period()
    {
        await using var host = new TestHost();
        var today = DateOnly.FromDateTime(DateTime.Now);
        host.Workspace.Store.SaveUsage(
        [
            new() { Date = today, ProviderId = "claude", ProjectId = host.Project.Id, Turns = 2, Input = 1_500_000, CostUsd = 1.5m },
            new() { Date = today.AddDays(-6), ProviderId = "codex", ProjectId = "gone", ProjectName = "Old", Turns = 1, Output = 900 },
            new() { Date = today.AddDays(-7), ProviderId = "claude", ProjectId = host.Project.Id, Turns = 5 },
        ]);
        await using var workspace = new Workspace(host.Workspace.Store, new ProviderCatalog(host.Workspace.Settings));
        var usage = new UsageViewModel(workspace);
        usage.Sync();
        Assert.Equal(new UsageRow("Total", "3 turns", "1.5M tokens", "about $1.50"), usage.Total);
        Assert.Equal(["Claude", "Codex"], usage.Tables[0].Rows.Select(r => r.Name));
        Assert.Equal(["repo", "Old (removed)"], usage.Tables[1].Rows.Select(r => r.Name));
        Assert.Equal(new UsageRow("Codex", "1 turn", "900 tokens", ""), usage.Tables[0].Rows[1]);
        usage.Period = UsageViewModel.Periods[^1];
        Assert.Equal("8 turns", usage.Total?.Turns);
    }
}
