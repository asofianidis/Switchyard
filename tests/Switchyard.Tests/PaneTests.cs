using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Threads;

namespace Switchyard.Tests;

public class PaneTests
{
    static (MainViewModel Model, ThreadViewModel[] Threads) Open(TestHost host, int count)
    {
        for (var i = 0; i < count; i++) host.Thread("acp").Rename($"t{i}");
        var model = new MainViewModel(host.Workspace);
        return (model, [.. model.Projects[0].Threads.OrderBy(t => t.Title)]);
    }

    static string Shown(MainViewModel model) => string.Join(' ', model.Panes.Select(p => p.Selected?.Title + (p.IsActive ? "*" : "")));

    [Fact]
    public async Task A_thread_is_shown_once_and_the_active_pane_leads()
    {
        await using var host = new TestHost();
        var (model, t) = Open(host, 6);
        model.Select(t[0]);
        model.OpenBeside(t[1]);
        Assert.Equal("t0 t1*", Shown(model));
        Assert.Same(t[1], model.Selected);
        model.Select(t[0]); // Already on screen, so that side becomes active.
        Assert.Equal("t0* t1", Shown(model));
        model.Repository.NewComment = "half written";
        model.Select(t[1]);
        Assert.Equal("", model.Repository.NewComment);
        model.Select(t[0]);
        Assert.Equal("half written", model.Repository.NewComment);
        model.OpenBeside(t[2]);
        Assert.Equal("t0 t2* t1", Shown(model));
        model.Select(t[3]);
        Assert.Equal("t0 t3* t1", Shown(model));
        Assert.Equal([true, true, false, true, false, false], t.Select(x => x.IsShown));
        Assert.Equal([t[3]], t.Where(x => x.IsSelected));

        model.OpenBeside(t[2]);
        model.OpenBeside(t[4]);
        Assert.Equal(4, model.Panes.Count);
        Assert.Contains("side by side", model.Message);
    }

    [Fact]
    public async Task Closing_and_archiving_keep_the_other_side_open()
    {
        await using var host = new TestHost();
        var (model, t) = Open(host, 4);
        model.Select(t[0]);
        model.OpenBeside(t[1]);
        model.OpenBeside(t[2]);
        model.ClosePane(model.Panes[0]);
        Assert.Equal("t1 t2*", Shown(model));
        model.ArchiveThreadCommand.Execute(t[2]);
        Assert.Equal("t1*", Shown(model));
        Assert.False(model.Panes[0].IsSplit);
        model.ClosePane(model.Panes[0]); // The last one stays.
        Assert.Equal("t1*", Shown(model));
        foreach (var thread in t.Where(x => x != t[2])) model.ArchiveThreadCommand.Execute(thread);
        Assert.Null(model.Selected);
        Assert.Single(model.Panes);
    }

    [Fact]
    public async Task Panes_come_back_after_a_restart()
    {
        await using var host = new TestHost();
        var (model, t) = Open(host, 3);
        model.Select(t[2]);
        model.OpenBeside(t[0]);
        model.Select(t[2]);
        Assert.Equal("t2* t0", Shown(new MainViewModel(host.Workspace)));
        host.Workspace.Settings.OpenThreadIds = ["gone", t[1].Controller.Record.Id];
        Assert.Equal("t2*", Shown(new MainViewModel(host.Workspace)));
    }

    [Fact]
    public async Task The_side_panel_shows_the_thread_that_was_picked_last()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (model, t) = Open(host, 2);
        var copy = Path.Combine(host.Root, "copy");
        await host.Workspace.Git.CreateWorktreeAsync(host.Project.Path, copy, "other", null);
        t[1].Controller.Record.WorktreePath = copy;
        for (var i = 0; i < 3; i++) // Quicker than git can answer.
        {
            model.Select(t[1]);
            model.Select(t[0]);
        }
        await TestHost.WaitAsync(() => model.Repository.BranchName == "main");
        model.Select(t[0]);
        model.Select(t[1]);
        await TestHost.WaitAsync(() => model.Repository.BranchName == "other");
    }

    [Fact]
    public async Task Splitting_an_empty_thread_starts_another()
    {
        await using var host = new TestHost();
        var (model, _) = Open(host, 1);
        var first = model.Selected;
        model.Split();
        Assert.Equal(2, model.Panes.Count);
        Assert.NotSame(first, model.Selected);
        Assert.Equal(2, host.Workspace.Threads.Count());
    }
}
