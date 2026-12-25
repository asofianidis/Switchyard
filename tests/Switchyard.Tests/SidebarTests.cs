using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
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

    static string Titles(InboxGroup group) => string.Join(' ', group.Threads.Select(t => t.Title));
    static string Inbox(MainViewModel model) => string.Join(" | ", model.InboxFoot.Prepend(model.Waiting).Select(Titles));

    [Fact]
    public async Task The_inbox_groups_threads_by_what_they_wait_for()
    {
        await using var host = new TestHost();
        var other = host.Workspace.AddProject(Directory.CreateDirectory(Path.Combine(host.Root, "other")).FullName);
        foreach (var title in (string[])["asks", "works"]) { host.Thread("acp").Rename(title); await Task.Delay(20); }
        host.Workspace.CreateThread(other.Id, "acp", null, null, PermissionMode.Ask, false).Rename("rests");
        var model = new MainViewModel(host.Workspace);
        ThreadViewModel Of(string title) => model.Projects.SelectMany(p => p.Threads).Single(t => t.Title == title);
        Of("rests").Controller.Send(new Prompt("hello", []));
        await WaitAsync(() => { model.Flush(); return !Of("rests").IsBusy && Said(Of("rests").Controller).Length > 0; });
        model.Filter = MainViewModel.Filters.Single(f => f.Filter == ThreadFilter.Working);
        model.InboxSidebar = true;
        Assert.Equal("rests works asks |  | ", Inbox(model));
        Assert.All(model.Waiting.Threads, t => Assert.True(t.IsListed)); // The filter belongs to the other sidebar.

        Of("asks").Controller.Send(new Prompt("write", []));
        Of("works").Controller.Send(new Prompt("slow", []));
        await WaitAsync(() => { model.Flush(); return Of("asks").Status == ThreadStatus.NeedsInput && Of("works").Status == ThreadStatus.Running; });
        Assert.Equal("asks rests | works | ", Inbox(model));
        Assert.False(Of("asks").CanSettle);
        Assert.False(Of("works").CanSettle);

        Of("rests").ToggleSettledCommand.Execute(null);
        model.Flush();
        Assert.Equal("asks | works | rests", Inbox(model));
        await Of("works").Controller.StopAsync();
        await Of("asks").Controller.StopAsync();
        await WaitAsync(() => { model.Flush(); return model.Working.Threads.Count == 0; });

        await host.ReopenAsync();
        model = new MainViewModel(host.Workspace);
        Assert.True(model.InboxSidebar);
        Assert.Equal("rests", Titles(model.Settled));
        Of("rests").Controller.Send(new Prompt("slow", []));
        await WaitAsync(() => { model.Flush(); return Titles(model.Working) == "rests"; });
        await Of("rests").Controller.StopAsync();
        await WaitAsync(() => { model.Flush(); return model.Waiting.Threads.Count == 3; }); // A message reopens it.
        model.ArchiveThreadCommand.Execute(Of("asks"));
        Assert.Equal(2, model.Waiting.Threads.Count);
    }

    [Fact]
    public async Task A_merged_pull_request_settles_its_thread()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var threads = new[] { host.Thread("acp", worktree: true), host.Thread("acp", worktree: true), host.Thread("acp") };
        foreach (var thread in threads) thread.Send(new Prompt("hello", []));
        await WaitAsync(() => threads.All(t => !t.IsBusy && Said(t).Length > 0));
        var (merged, open, shared) = (threads[0], threads[1], threads[2]);
        await merged.FindBranchAsync();
        await shared.FindBranchAsync();
        Assert.StartsWith("switchyard/", merged.Record.Branch);
        Assert.Null(shared.Record.Branch); // On main, which is nobody's own.

        DateTimeOffset at = DateTimeOffset.Now.AddHours(-1);
        host.Workspace.GitHub = new GitHubService((_, args, _) =>
        {
            if (args[0] == "repo") return Task.FromResult(new ProcessResult(0, """{"defaultBranchRef":{"name":"main"}}""", ""));
            Assert.Contains("merged", args);
            return Task.FromResult(new ProcessResult(0, $$"""[{"number":1,"state":"MERGED","headRefName":"{{merged.Record.Branch}}","baseRefName":"main","mergedAt":"{{at:O}}"},{"number":2,"state":"MERGED","headRefName":"main","baseRefName":"live","mergedAt":"{{at:O}}"}]""", ""));
        });
        await host.Workspace.SettleMergedAsync();
        Assert.Null(merged.Record.SettledAt); // The user wrote after that merge.
        at = DateTimeOffset.Now.AddSeconds(1);
        await host.Workspace.SettleMergedAsync();
        Assert.NotNull(merged.Record.SettledAt);
        Assert.Null(open.Record.SettledAt);
        Assert.Null(shared.Record.SettledAt);

        at = DateTimeOffset.Now.AddSeconds(-1);
        await Task.Delay(20);
        merged.SetSettled(false);
        await host.Workspace.SettleMergedAsync();
        Assert.Null(merged.Record.SettledAt); // The user's word stands.
    }

    [Fact]
    public async Task A_new_thread_is_listed_whatever_the_filter()
    {
        await using var host = new TestHost();
        host.Thread("acp").Send(new Prompt("hello", []));
        await WaitAsync(() => host.Workspace.Threads.All(t => !t.IsBusy && Said(t).Length > 0));
        var model = new MainViewModel(host.Workspace);
        model.Filter = MainViewModel.Filters.Single(f => f.Filter == ThreadFilter.Working);
        model.NewThreadCommand.Execute(null);
        Assert.True(model.Selected is { IsEmpty: true, IsListed: true });
    }

    [Fact]
    public async Task An_agent_that_wakes_up_reopens_a_settled_thread()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        thread.Send(new Prompt("wake later", []));
        await WaitAsync(() => !thread.IsBusy);
        thread.SetSettled(true);
        Assert.NotNull(thread.Record.SettledAt);
        await WaitAsync(() => !thread.IsBusy && Said(thread).Contains("woken"));
        Assert.Null(thread.Record.SettledAt);
        Assert.NotNull(thread.Record.ReopenedAt); // Or the merge that settled it would do so again.
    }

    [Fact]
    public async Task In_a_shared_folder_only_a_branch_that_the_turn_worked_on_counts()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var thread = host.Thread("acp");
        async Task TurnAsync(Func<Task> work)
        {
            thread.Send(new Prompt("slow", []));
            await WaitAsync(() => thread.Status == ThreadStatus.Running && Said(thread).EndsWith("working"));
            await work();
            await thread.StopAsync();
            await WaitAsync(() => !thread.IsBusy);
            await thread.CloseSessionAsync(); // The fake agent can be stopped only once.
        }
        await TurnAsync(() => git.CreateBranchAsync(path, "mine"));
        await WaitAsync(() => thread.Record.Branch == "mine");

        await git.CreateBranchAsync(path, "theirs");
        await TurnAsync(() => Task.CompletedTask); // Only a question, while the folder is on another branch.
        await Task.Delay(500);
        Assert.Equal("mine", thread.Record.Branch);

        await TurnAsync(async () => { await File.WriteAllTextAsync(Path.Combine(path, "b.txt"), "b"); await host.CommitAllAsync("more"); });
        await WaitAsync(() => thread.Record.Branch == "theirs");
    }

    [Fact]
    public async Task GitHub_tells_the_default_branch_when_git_does_not_know_it()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var path = host.Project.Path;
        await ProcessRunner.RunAsync("git", ["remote", "add", "origin", "https://example.com/x.git"], path);
        host.Workspace.GitHub = new GitHubService((_, _, _) => Task.FromResult(new ProcessResult(1, "", "offline")));
        Assert.False(await host.Workspace.IsWorkBranchAsync(host.Project, path, "develop")); // Not known, so nothing is claimed.
        host.Workspace.GitHub = new GitHubService((_, _, _) => Task.FromResult(new ProcessResult(0, """{"defaultBranchRef":{"name":"develop"}}""", "")));
        Assert.False(await host.Workspace.IsWorkBranchAsync(host.Project, path, "develop"));
        Assert.True(await host.Workspace.IsWorkBranchAsync(host.Project, path, "feature"));
        await ProcessRunner.RunAsync("git", ["symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/trunk"], path);
        Assert.False(await host.Workspace.IsWorkBranchAsync(host.Project, path, "trunk"));
        Assert.True(await host.Workspace.IsWorkBranchAsync(host.Project, path, "develop"));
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
