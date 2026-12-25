using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Nothing the user typed may disappear.</summary>
public class KeepingInputTests
{
    [Fact]
    public async Task Queued_messages_go_back_to_the_composer_when_a_turn_fails()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        var view = new ThreadViewModel(host.Workspace, thread) { Draft = "half typed" };
        thread.Send(new Prompt("fail later", []));
        thread.Send(new Prompt("one", []));
        thread.Send(new Prompt("two", ["/tmp/a.png"]));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(ThreadStatus.Failed, thread.Status);
        view.Sync(true);
        Assert.Equal("half typed\n\none\n\ntwo", view.Draft);
        Assert.Equal("a.png", Assert.Single(view.Attachments).Name);
        view.Sync(true);
        Assert.Equal("half typed\n\none\n\ntwo", view.Draft);
    }

    [Theory, InlineData("acp"), InlineData("claude")]
    public async Task Queued_messages_go_back_to_the_composer_when_stopped(string provider)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("slow", []));
        thread.Send(new Prompt("later", []));
        await WaitAsync(() => Said(thread) == "working");
        await thread.StopAsync();
        Assert.Equal("later", new ThreadViewModel(host.Workspace, thread).Draft);
        Assert.Equal("working", Said(thread));
    }

    [Fact]
    public async Task Drafts_and_queued_messages_survive_a_restart()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        thread.Send(new Prompt("slow", []));
        thread.Send(new Prompt("queued", []));
        await WaitAsync(() => Said(thread) == "working");
        _ = new ThreadViewModel(host.Workspace, thread) { Draft = "unsent" };
        await host.ReopenAsync();
        var restored = Assert.Single(host.Workspace.Threads);
        Assert.False(restored.IsBusy);
        Assert.Equal("unsent\n\nqueued", new ThreadViewModel(host.Workspace, restored).Draft);
    }

    [Fact]
    public async Task The_side_panel_keeps_unsent_text_for_each_thread()
    {
        await using var host = new TestHost();
        var a = new ThreadViewModel(host.Workspace, host.Thread("acp"));
        var b = new ThreadViewModel(host.Workspace, host.Thread("acp"));
        var panel = new RepositoryViewModel(host.Workspace, _ => { }, (_, _, _) => { });
        await panel.ShowAsync(a);
        (panel.CommitMessage, panel.NewTitle, panel.NewBody, panel.NewDraft) = ("commit", "title", "body", true);
        await panel.ShowAsync(b);
        Assert.Equal(("", "", "", false), (panel.CommitMessage, panel.NewTitle, panel.NewBody, panel.NewDraft));
        await panel.ShowAsync(a);
        Assert.Equal(("commit", "title", "body", true), (panel.CommitMessage, panel.NewTitle, panel.NewBody, panel.NewDraft));
    }

    [Fact]
    public async Task Asking_the_agent_to_fix_checks_keeps_the_draft()
    {
        await using var host = new TestHost();
        var thread = new ThreadViewModel(host.Workspace, host.Thread("acp")) { Draft = "mine" };
        var panel = new RepositoryViewModel(host.Workspace, _ => { }, (_, _, _) => { });
        await panel.ShowAsync(thread);
        panel.PullRequest = new PullRequestViewModel(new PullRequest(7, "T", "u", "OPEN", false, "f", "main", "me") { Checks = [new("build", CheckState.Failed, null)] });
        panel.FixChecksCommand.Execute(null);
        Assert.StartsWith("mine\n\nThese checks failed", thread.Draft);
        panel.AddressReviewCommand.Execute(null);
        Assert.StartsWith("mine\n\nThese checks failed", thread.Draft);
        Assert.Contains("Read the review comments", thread.Draft);
        panel.ResolveConflictCommand.Execute(null);
        Assert.StartsWith("mine\n\nThese checks failed", thread.Draft);
        Assert.Contains("Fetch main, merge it into f and resolve", thread.Draft);
    }

    [Fact]
    public async Task Renaming_survives_updates_and_can_be_cancelled()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("acp"));
        view.BeginRenameCommand.Execute(null);
        view.RenameText = "half typ";
        view.Sync(true);
        Assert.Equal("half typ", view.RenameText);
        view.CancelRenameCommand.Execute(null);
        view.EndRenameCommand.Execute(null); // Losing focus comes after Escape.
        Assert.Equal("New thread", view.Controller.Record.Title);
        view.BeginRenameCommand.Execute(null);
        view.RenameText = "Better name";
        view.EndRenameCommand.Execute(null);
        Assert.Equal("Better name", view.Controller.Record.Title);
    }

    [Fact]
    public async Task Only_one_copy_can_claim_the_data_folder()
    {
        await using var host = new TestHost();
        // Released before the host deletes the folder, which Windows refuses while the lock is held.
        using var first = new AppStore(host.Workspace.Store.Home);
        Assert.True(first.TryLock());
        Assert.True(first.TryLock());
        Assert.False(new AppStore(host.Workspace.Store.Home).TryLock());
    }
}
