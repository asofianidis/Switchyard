using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class SidebarTests
{
    static string Order(MainViewModel model) => string.Join(' ', model.Projects[0].Threads.Where(t => t.IsListed).Select(t => t.Title));

    [Fact]
    public async Task Threads_go_by_last_message_and_pinned_ones_stay_on_top()
    {
        await using var host = new TestHost();
        for (var i = 0; i < 3; i++) { host.Thread("acp").Rename($"t{i}"); await Task.Delay(20); }
        var model = new MainViewModel(host.Workspace);
        ThreadViewModel Of(string title) => model.Projects[0].Threads.Single(t => t.Title == title);
        Assert.Equal("t2 t1 t0", Order(model));
        Of("t0").Controller.Send(new Prompt("hello", []));
        await WaitAsync(() => { model.Flush(); return !Of("t0").IsBusy && Said(Of("t0").Controller).Length > 0; });
        Assert.Equal("t0 t2 t1", Order(model));
        model.TogglePinCommand.Execute(Of("t1"));
        model.Flush();
        Assert.Equal("t1 t0 t2", Order(model));
        Of("t2").Controller.Rename("t2b"); // Not a message, so it stays where it is.
        model.Flush();
        Assert.Equal("t1 t0 t2b", Order(model));

        await host.ReopenAsync();
        model = new MainViewModel(host.Workspace);
        Assert.Equal("t1 t0 t2b", Order(model));
        model.TogglePinCommand.Execute(Of("t1"));
        model.Flush();
        Assert.Equal("t0 t2b t1", Order(model));
    }

    [Fact]
    public async Task The_list_can_be_narrowed_to_what_matters_now()
    {
        await using var host = new TestHost();
        foreach (var title in (string[])["asks", "works", "rests"]) host.Thread("acp").Rename(title);
        var model = new MainViewModel(host.Workspace);
        ThreadViewModel Of(string title) => model.Projects[0].Threads.Single(t => t.Title == title);
        model.Select(Of("rests"));
        Of("asks").Controller.Send(new Prompt("write", []));
        Of("works").Controller.Send(new Prompt("slow", []));
        await WaitAsync(() => { model.Flush(); return Of("asks").Status == ThreadStatus.NeedsInput && Of("works").Status == ThreadStatus.Running; });
        void Pick(ThreadFilter filter) => model.Filter = MainViewModel.Filters.Single(f => f.Filter == filter);
        Pick(ThreadFilter.Unread);
        model.Select(Of("asks"));
        Pick(ThreadFilter.NeedsYou);
        model.Select(Of("works"));
        Assert.Equal("asks", Order(model));
        Pick(ThreadFilter.Working);
        Assert.Contains("works", Order(model));
        model.Select(Of("rests"));
        await Of("works").Controller.StopAsync();
        await WaitAsync(() => { model.Flush(); return Of("works").Unread; });
        Pick(ThreadFilter.Unread);
        Assert.Equal("works", Order(model));
        model.Select(Of("works"));
        model.Flush();
        Assert.Equal("works", Order(model)); // Read now, but it does not vanish under the user's eyes.
        model.Select(Of("rests"));
        Assert.Equal("", Order(model));
        Assert.True(model.NothingListed);
        Pick(ThreadFilter.All);
        Assert.Equal(3, model.Projects[0].Threads.Count(t => t.IsListed));
    }

    [Fact]
    public async Task New_threads_start_with_the_last_chosen_model()
    {
        await using var host = new TestHost();
        host.Workspace.Settings.LastProviderId = "claude";
        var model = new MainViewModel(host.Workspace);
        model.NewThreadCommand.Execute(null);
        var first = model.Selected!;
        first.Model = first.Models.Single(m => m.Id == "opus");
        first.Effort = "high";
        first.Controller.Send(new Prompt("hello", []));
        await WaitAsync(() => { model.Flush(); return !first.IsEmpty; });
        model.NewThreadCommand.Execute(null);
        var second = model.Selected!;
        Assert.NotSame(first, second);
        Assert.Equal(("opus", "high"), (second.Controller.Record.Model, second.Controller.Record.Effort));

        second.Provider = second.Providers.Single(p => p.Id == "acp");
        Assert.NotEqual("opus", second.Controller.Record.Model);
        second.Provider = second.Providers.Single(p => p.Id == "claude"); // Each agent has its own.
        Assert.Equal(("opus", "high"), (second.Controller.Record.Model, second.Controller.Record.Effort));
        Assert.Equal("opus", second.Model!.Id);
    }

    [Fact]
    public void Panes_share_the_width_by_weight_and_never_get_too_narrow()
    {
        Assert.Equal([600, 300], PaneGrid.Widths(900, [2, 1], 280));
        Assert.Equal([620, 280], PaneGrid.Widths(900, [9, 1], 280));
        Assert.Equal([280, 280, 440], PaneGrid.Widths(1000, [1, 1, 8], 280));
        Assert.Equal([250, 250], PaneGrid.Widths(500, [9, 1], 280)); // Too little room for all.
    }
}
