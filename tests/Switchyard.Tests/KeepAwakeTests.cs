using Switchyard.App;
using Switchyard.Core;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class KeepAwakeTests
{
    [Fact]
    public async Task Agents_work_until_they_are_done_or_wait_for_the_user()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        Assert.False(host.Workspace.AgentsWork);
        thread.Send(new Prompt("slow", []));
        Assert.True(host.Workspace.AgentsWork);
        await WaitAsync(() => Said(thread) == "working");
        Assert.True(host.Workspace.AgentsWork);
        await thread.StopAsync();
        await WaitAsync(() => !host.Workspace.AgentsWork);

        thread.Send(new Prompt("question", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        Assert.False(host.Workspace.AgentsWork);
    }

    [Fact]
    public async Task An_agent_that_waits_for_a_called_one_that_needs_the_user_does_not_work()
    {
        await using var host = new TestHost();
        host.Workspace.OfferTools(Path.Combine(AppContext.BaseDirectory, "Switchyard" + (OperatingSystem.IsWindows() ? ".exe" : "")), []);
        var parent = host.Thread("claude");
        parent.Send(new Prompt("""call run_agent {"agent":"claude","task":"question"}""", []));
        await WaitAsync(() => host.Workspace.ChildrenOf(parent.Record.Id).Any(c => c.Status == ThreadStatus.NeedsInput));
        Assert.True(parent.IsBusy);
        Assert.False(host.Workspace.AgentsWork);
    }

    [Fact]
    public async Task MacOS_stays_awake_only_while_it_is_asked_to()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Other systems do not tell who keeps them awake in the same way.");
        // The command line names this process, so that the same request by another program does not count.
        async Task<bool> Awake() => (await ProcessRunner.RunAsync("ps", ["-axo", "pid=,command="])).Output.Split('\n').FirstOrDefault(l => l.EndsWith($"caffeinate -i -w {Environment.ProcessId}")) is { } line
            && (await ProcessRunner.RunAsync("pmset", ["-g", "assertions"])).Output.Contains($"pid {line.Trim().Split(' ')[0]}(caffeinate)");
        async Task Until(bool awake) { for (var i = 0; i < 100 && await Awake() != awake; i++) await Task.Delay(50); Assert.Equal(awake, await Awake()); }
        var blocker = new SleepBlocker();
        Assert.False(await Awake());
        blocker.Set(true);
        blocker.Set(true);
        await Until(true);
        blocker.Set(false);
        await Until(false);
    }
}
