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
}
