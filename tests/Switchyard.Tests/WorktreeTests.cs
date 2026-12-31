using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class WorktreeTests
{
    static async Task<ThreadController> StartAsync(TestHost host, string? from = null)
    {
        var thread = host.Thread("codex", worktree: true);
        thread.Record.WorktreeBase = from;
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(ThreadStatus.Idle, thread.Status);
        await thread.CloseSessionAsync();
        return thread;
    }

    static async Task<string> GitAsync(string path, params string[] args) => (await ProcessRunner.RunAsync("git", args, path)).Output.Trim();

    [Fact]
    public async Task A_worktree_starts_from_the_chosen_branch_without_tracking_it()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await git.CreateBranchAsync(path, "other");
        await File.WriteAllTextAsync(Path.Combine(path, "other.txt"), "x\n");
        await host.CommitAllAsync("on other");
        await git.CheckoutAsync(path, new Branch("main", false, false));

        var view = new ThreadViewModel(host.Workspace, host.Thread("codex"));
        await view.LoadBasesAsync();
        Assert.Equal(["From current commit", "From other", "From main"], view.Bases.Select(b => b.Name).OrderBy(n => n switch { "From current commit" => 0, "From other" => 1, _ => 2 }));

        var saved = host.Thread("codex", worktree: true);
        saved.Record.WorktreeBase = "refs/heads/other";
        var reopened = new ThreadViewModel(host.Workspace, saved);
        await WaitAsync(() => reopened.Base?.Name == "From other");
        Assert.Equal("refs/heads/other", saved.Record.WorktreeBase);

        var thread = await StartAsync(host, "refs/heads/other");
        Assert.True(File.Exists(Path.Combine(thread.WorkingDirectory, "other.txt")));
        Assert.Null((await git.GetStatusAsync(thread.WorkingDirectory)).Upstream);
        Assert.False(File.Exists(Path.Combine((await StartAsync(host)).WorkingDirectory, "other.txt")));
    }

    [Fact]
    public async Task Only_listed_ignored_files_are_copied()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var path = host.Project.Path;
        Directory.CreateDirectory(Path.Combine(path, "app"));
        await File.WriteAllTextAsync(Path.Combine(path, ".gitignore"), ".env\nsecret.txt\n");
        await File.WriteAllTextAsync(Path.Combine(path, ".worktreeinclude"), ".env\nloose.txt\n");
        await host.CommitAllAsync("rules");
        foreach (var file in (string[])[".env", "app/.env", "secret.txt", "loose.txt"]) await File.WriteAllTextAsync(Path.Combine(path, file), file);

        var folder = (await StartAsync(host)).WorkingDirectory;
        Assert.Equal("app/.env", await File.ReadAllTextAsync(Path.Combine(folder, "app", ".env")));
        Assert.True(File.Exists(Path.Combine(folder, ".env")));
        Assert.False(File.Exists(Path.Combine(folder, "secret.txt"))); // Ignored, but not listed.
        Assert.False(File.Exists(Path.Combine(folder, "loose.txt"))); // Listed, but not ignored.
    }

    [Fact]
    public async Task A_failed_copy_leaves_nothing_behind()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses Unix file permissions.");
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (path, folder) = (host.Project.Path, Path.Combine(host.Root, "new"));
        await File.WriteAllTextAsync(Path.Combine(path, ".gitignore"), ".env\n");
        await File.WriteAllTextAsync(Path.Combine(path, ".worktreeinclude"), ".env\n");
        await host.CommitAllAsync("rules");
        var env = Path.Combine(path, ".env");
        await File.WriteAllTextAsync(env, "x");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(env, UnixFileMode.None);
        await Assert.ThrowsAsync<GitException>(() => host.Workspace.Git.CreateWorktreeAsync(path, folder, "switchyard/new"));
        Assert.False(Directory.Exists(folder));
        File.Delete(env);
        await host.Workspace.Git.CreateWorktreeAsync(path, folder, "switchyard/new");
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task A_folder_that_Windows_still_holds_does_not_stop_the_removal()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Other systems remove folders that are in use.");
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var folder = (await StartAsync(host)).WorkingDirectory;
        using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", ["-n", "2", "127.0.0.1"]) { WorkingDirectory = folder, RedirectStandardOutput = true })!;
        await host.Workspace.Git.RemoveWorktreeAsync(host.Project.Path, folder);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(await GitAsync(host.Project.Path, "branch", "--list", "switchyard/*"));
    }

    [Fact]
    public async Task Removing_a_worktree_never_loses_work()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);

        var clean = (await StartAsync(host)).WorkingDirectory;
        await git.RemoveWorktreeAsync(path, clean);
        Assert.False(Directory.Exists(clean));
        Assert.Empty(await GitAsync(path, "branch", "--list", "switchyard/*"));

        var dirty = (await StartAsync(host)).WorkingDirectory;
        await File.WriteAllTextAsync(Path.Combine(dirty, "new.txt"), "x");
        await Assert.ThrowsAsync<GitException>(() => git.RemoveWorktreeAsync(path, dirty));
        Assert.True(File.Exists(Path.Combine(dirty, "new.txt")));

        // Committed but not merged: the folder can go, the branch has to stay.
        await git.CommitAsync(dirty, (await git.GetStatusAsync(dirty)).Files, "work");
        var branch = (await git.GetStatusAsync(dirty)).Branch;
        await git.RemoveWorktreeAsync(path, dirty);
        Assert.Contains(branch!, await GitAsync(path, "branch", "--list", "switchyard/*"));

        var detached = Path.Combine(host.Root, "detached");
        await git.CreateDetachedWorktreeAsync(path, detached);
        await File.WriteAllTextAsync(Path.Combine(detached, "loose.txt"), "x");
        await git.CommitAsync(detached, (await git.GetStatusAsync(detached)).Files, "on no branch");
        await Assert.ThrowsAsync<GitException>(() => git.RemoveWorktreeAsync(path, detached));
        Assert.True(Directory.Exists(detached));
    }

    [Fact]
    public async Task Worktrees_of_deleted_threads_are_listed_and_shared_ones_are_kept()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var thread = await StartAsync(host);
        var folder = thread.WorkingDirectory;
        Assert.Empty(host.Workspace.GetUnusedWorktrees());
        Assert.True(host.Workspace.CanRemoveWorktree(thread.Record));
        var second = host.Workspace.CreateThread(host.Project.Id, "codex", null, null, PermissionMode.Ask, true, folder);
        Assert.False(host.Workspace.CanRemoveWorktree(thread.Record));
        await host.Workspace.DeleteThreadAsync(second);
        await host.Workspace.DeleteThreadAsync(thread);
        Assert.Equal(Path.GetFileName(folder), Path.GetFileName(Assert.Single(host.Workspace.GetUnusedWorktrees()).Path));

        var outside = host.Workspace.CreateThread(host.Project.Id, "codex", null, null, PermissionMode.Ask, true, Path.Combine(host.Root, "mine"));
        Assert.False(host.Workspace.CanRemoveWorktree(outside.Record)); // Not made by Switchyard.
    }

    [Fact]
    public async Task Switching_to_a_branch_that_a_worktree_has_offers_to_open_it()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var works = await StartAsync(host);
        var folder = works.WorkingDirectory;
        var main = host.Thread("codex");
        var model = new MainViewModel(host.Workspace);
        ThreadViewModel View(ThreadController thread) => model.Projects[0].Threads.Single(t => t.Controller == thread);
        async Task PickAsync(string name)
        {
            await model.Repository.ShowAsync(model.Selected);
            await model.Repository.CheckoutCommand.ExecuteAsync((await git.GetBranchesAsync(path)).Single(b => b.Name == name));
            Assert.Null(model.Message);
        }
        var branch = (await git.GetStatusAsync(folder)).Branch!;

        model.Select(View(main));
        await PickAsync(branch);
        Assert.Contains(folder, model.ConfirmText);
        Assert.Equal(("Open thread", main), (model.ConfirmAction, model.Selected!.Controller));
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(works, model.Selected!.Controller);

        // The other way round, the project folder has the branch.
        await PickAsync("main");
        Assert.Contains("the project folder", model.ConfirmText);
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(main, model.Selected!.Controller);

        model.ArchiveThreadCommand.Execute(View(works));
        await PickAsync(branch);
        Assert.Contains("archived", model.ConfirmText);
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal((works, false), (model.Selected!.Controller, works.Record.Archived));

        // Without a thread, a new one starts there, under the same path, so that the worktree counts as used.
        model.Select(View(main));
        model.DeleteThreadCommand.Execute(View(works));
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Single(host.Workspace.GetUnusedWorktrees());
        await PickAsync(branch);
        Assert.Equal("Start thread", model.ConfirmAction);
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(folder, model.Selected!.Controller.Record.WorktreePath);
        Assert.Empty(host.Workspace.GetUnusedWorktrees());

        // Other branches are still switched to.
        model.Select(View(main));
        await GitAsync(path, "branch", "free");
        await PickAsync("free");
        Assert.Null(model.ConfirmText);
        Assert.Equal("free", (await git.GetStatusAsync(path)).Branch);
    }

    [Fact]
    public async Task No_worktree_is_offered_once_another_thread_is_selected()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        await GitAsync(host.Project.Path, "worktree", "add", "-b", "feat", Path.Combine(host.Root, "feat"));
        var (first, second) = (host.Thread("codex"), host.Thread("codex"));
        var model = new MainViewModel(host.Workspace);
        ThreadViewModel View(ThreadController thread) => model.Projects[0].Threads.Single(t => t.Controller == thread);
        model.Select(View(first));
        await model.Repository.ShowAsync(model.Selected);
        var picked = model.Repository.CheckoutCommand.ExecuteAsync(new Branch("feat", false, false));
        model.Select(View(second));
        await picked;
        Assert.Null(model.ConfirmText);
        Assert.Null(model.Message);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task The_main_checkout_is_not_taken_for_a_worktree(bool isProject)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var linked = Path.Combine(host.Root, "linked");
        await GitAsync(host.Project.Path, "worktree", "add", "-b", "feat", linked);
        var project = host.Workspace.AddProject(linked);
        var thread = host.Workspace.CreateThread(project.Id, "codex", null, null, PermissionMode.Ask, false);
        if (!isProject) await host.Workspace.RemoveProjectAsync(host.Project.Id);
        var model = new MainViewModel(host.Workspace);
        model.Select(model.Projects.Single(p => p.Project == project).Threads.Single(t => t.Controller == thread));
        await model.Repository.ShowAsync(model.Selected);
        await model.Repository.CheckoutCommand.ExecuteAsync(new Branch("main", false, false));
        if (!isProject)
        {
            Assert.Null(model.ConfirmText);
            Assert.Contains("add that folder as a project", model.Message);
            return;
        }
        Assert.Contains($"the folder of the project {host.Project.Name}", model.ConfirmText);
        await model.ConfirmCommand.ExecuteAsync(null);
        var started = model.Selected!.Controller;
        Assert.Equal((host.Project.Id, null, host.Project.Path), (started.Record.ProjectId, started.Record.WorktreePath, started.WorkingDirectory));
    }

    [Fact]
    public async Task What_is_left_of_a_worktree_inside_the_repository_is_not_offered()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var (nested, other) = (Path.Combine(path, "nested"), Path.Combine(host.Root, "other"));
        await GitAsync(path, "worktree", "add", "-b", "feat", nested);
        await GitAsync(path, "worktree", "add", "-b", "other", other);
        var feat = new Branch("feat", false, false);
        Assert.Equal(await git.GetRootAsync(nested), await git.FindWorktreeAsync(other, feat));
        File.Delete(Path.Combine(nested, ".git"));
        Assert.Null(await git.FindWorktreeAsync(other, feat));
    }

    [Fact]
    public async Task All_worktrees_of_a_project_are_listed_with_their_threads()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (workspace, path) = (host.Workspace, host.Project.Path);
        var thread = await StartAsync(host);
        var waiting = host.Thread("codex", worktree: true); // Has no folder yet.
        var inFolder = host.Thread("codex");
        string Made(string name) => Path.Combine(host.Root, name);
        await GitAsync(path, "worktree", "add", "-b", "by-hand", Made("by hand"));
        await GitAsync(path, "worktree", "add", "--detach", Made("detached"));
        await GitAsync(path, "worktree", "add", "-b", "locked", Made("locked"));
        await GitAsync(path, "worktree", "lock", "--reason", "on a disk", Made("locked"));
        await GitAsync(path, "worktree", "add", "-b", "gone", Made("gone"));
        await Workspace.DeleteAsync(Made("gone"));
        await GitAsync(path, "worktree", "add", "-b", "other-project", Made("other"));
        var other = workspace.AddProject(Made("other"));

        var all = await workspace.ListWorktreesAsync(host.Project);
        Assert.Equal(7, all.Count);
        Assert.Equal((path, "main", true), (all[0].Path, all[0].Git.Branch, all[0].IsProjectFolder));
        Assert.Equal([inFolder], all[0].Threads);
        Assert.DoesNotContain(all, w => w.Threads.Contains(waiting));
        var own = Assert.Single(all, w => w.Threads.Contains(thread));
        Assert.Equal(thread.Record.WorktreePath, own.Path); // Not as git spells it, or a second thread there would not count as sharing it.
        Assert.Null(own.Kept);
        ProjectWorktree Named(string? branch) => Assert.Single(all, w => w.Git.Branch == branch);
        Assert.Null(Named("by-hand").Kept);
        Assert.Null(Named(null).Kept);
        Assert.NotNull(Named(null).Git.Head);
        Assert.Contains("locked", Named("locked").Kept);
        Assert.True(Named("gone") is { Kept: null, Git.IsMissing: true });
        Assert.Contains(other.Name, Named("other-project").Kept);

        // From a project that is a linked worktree itself.
        var there = await workspace.ListWorktreesAsync(other);
        Assert.Equal((other.Path, true), (there[0].Path, there[0].IsProjectFolder));
        Assert.True(there[1] is { Git.IsMain: true, IsProjectFolder: false, Kept: not null });
        Assert.Contains(inFolder, there[1].Threads);

        await workspace.DeleteThreadAsync(thread);
        foreach (var left in (await workspace.ListWorktreesAsync(host.Project)).Where(w => w.Kept is null)) await workspace.Git.RemoveWorktreeAsync(path, left.Path);
        Assert.Equal(["locked", "main", "other-project"], (await workspace.ListWorktreesAsync(host.Project)).Select(w => w.Git.Branch).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_worktree_can_be_removed_while_threads_work_in_it(bool delete)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var first = await StartAsync(host);
        var path = first.WorkingDirectory;
        ThreadController Join() => host.Workspace.CreateThread(host.Project.Id, "codex", null, null, PermissionMode.Ask, true, path);
        var (archived, busy) = (Join(), Join());
        archived.SetArchived(true);
        busy.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(busy).Contains("working"));
        var model = new MainViewModel(host.Workspace);
        model.Select(model.ViewOf(first)!);
        model.ShowWorktreesOfCommand.Execute(model.Projects[0]);
        await model.Worktrees.RefreshAsync();
        WorktreeViewModel Item() => model.Worktrees.Items.Single(i => i.Path == path);
        async Task RemoveAsync()
        {
            model.Worktrees.RemoveCommand.Execute(Item());
            Assert.Contains("3 threads", model.ConfirmText);
            Assert.NotNull(model.ConfirmOption);
            model.ConfirmOptionChosen = delete;
            await model.ConfirmCommand.ExecuteAsync(null);
        }

        // Nothing is stopped or deleted for a worktree that stays.
        var file = Path.Combine(path, "new.txt");
        await File.WriteAllTextAsync(file, "x");
        await RemoveAsync();
        Assert.Contains("uncommitted changes", model.Message);
        Assert.True(busy.IsBusy);
        Assert.Equal(3, host.Workspace.Threads.Count());
        File.Delete(file);
        model.DismissMessageCommand.Execute(null);

        // One that started while the question was open was not part of it.
        model.Worktrees.RemoveCommand.Execute(Item());
        var late = Join();
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Contains("in the meantime", model.Message);
        Assert.True(Directory.Exists(path));
        await host.Workspace.DeleteThreadAsync(late);
        await model.Worktrees.RefreshAsync();
        model.DismissMessageCommand.Execute(null);

        await RemoveAsync();
        Assert.Null(model.Message);
        Assert.False(Directory.Exists(path));
        Assert.False(busy.IsBusy);
        Assert.True(model.ShowWorktrees);
        Assert.DoesNotContain(model.Worktrees.Items, i => i.Path == path);
        Assert.Equal(delete ? 0 : 3, host.Workspace.Threads.Count());
        Assert.Equal(delete, model.ViewOf(first) is null);
        if (!delete) Assert.False(host.Workspace.CanRemoveWorktree(first.Record)); // There is nothing left to offer.
    }

    [Fact]
    public async Task Cleaning_up_keeps_worktrees_of_threads_that_work_or_wait_for_the_user()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (busy, waiting, settled, archived, changed, reopened) = (await StartAsync(host), await StartAsync(host), await StartAsync(host), await StartAsync(host), await StartAsync(host), await StartAsync(host));
        // Called agents wait for the one that called them, and not for the user.
        async Task<ThreadController> CallAsync(ThreadController by) { var called = await StartAsync(host); (called.Record.ParentId, called.Record.ByAgent) = (by.Record.Id, true); return called; }
        var (calledByWaiting, calledBySettled) = (await CallAsync(waiting), await CallAsync(settled));
        var empty = Path.Combine(host.Root, "by hand");
        await GitAsync(host.Project.Path, "worktree", "add", "-b", "by-hand", empty);
        await File.WriteAllTextAsync(Path.Combine(changed.WorkingDirectory, "new.txt"), "x");
        foreach (var thread in (ThreadController[])[busy, settled, changed, reopened]) thread.SetSettled(true);
        archived.SetArchived(true);
        busy.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(busy).Contains("working"));

        var model = new MainViewModel(host.Workspace);
        model.ShowWorktreesOfCommand.Execute(model.Projects[0]);
        await model.Worktrees.RefreshAsync();
        model.Worktrees.CleanUpCommand.Execute(null);
        Assert.Contains("the 5 worktrees", model.ConfirmText);
        Assert.Contains("• by-hand", model.ConfirmText);
        Assert.Contains("One more has uncommitted changes and stays", model.ConfirmText);
        Assert.True(Directory.Exists(empty)); // Not before the user agrees.
        reopened.SetSettled(false);
        await model.ConfirmCommand.ExecuteAsync(null);

        foreach (var thread in (ThreadController[])[busy, waiting, changed, reopened, calledByWaiting]) Assert.True(Directory.Exists(thread.WorkingDirectory));
        foreach (var path in (string[])[settled.WorkingDirectory, archived.WorkingDirectory, calledBySettled.WorkingDirectory, empty]) Assert.False(Directory.Exists(path));
        Assert.True(busy.IsBusy);
        Assert.Equal(8, host.Workspace.Threads.Count());
        Assert.Contains("in use again", model.Message);
        Assert.Contains(reopened.WorkingDirectory, model.Message);
        Assert.Equal(6, model.Worktrees.Items.Count);

        model.DismissMessageCommand.Execute(null);
        model.Worktrees.CleanUpCommand.Execute(null);
        Assert.Null(model.ConfirmText);
        Assert.Contains("nothing to clean up", model.Message);
        await busy.StopAsync();
    }

    [Fact]
    public async Task A_thread_that_starts_during_the_removal_keeps_the_worktree()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var first = await StartAsync(host);
        var path = first.WorkingDirectory;
        var late = host.Workspace.CreateThread(host.Project.Id, "codex", null, null, PermissionMode.Ask, true, path);
        var model = new MainViewModel(host.Workspace);
        await model.RemoveWorktreeAsync(host.Project.Path, path, [first], true); // As it was before the other one started.
        Assert.Contains("in the meantime", model.Message);
        Assert.True(Directory.Exists(path));
        Assert.Equal([first, late], host.Workspace.Threads.OrderBy(t => t.Record.CreatedAt));
    }

    [Theory]
    [InlineData("commits")]
    [InlineData("submodule")]
    public async Task Agents_go_on_when_git_would_keep_the_worktree(string reason)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var thread = await StartAsync(host);
        var path = thread.WorkingDirectory;
        if (reason == "commits")
        {
            await GitAsync(path, "checkout", "--detach");
            await GitAsync(path, "commit", "--allow-empty", "-m", "on no branch");
        }
        else
        {
            await GitAsync(path, "update-index", "--add", "--cacheinfo", $"160000,{await GitAsync(path, "rev-parse", "HEAD")},lib");
            Directory.CreateDirectory(Path.Combine(path, "lib"));
            await GitAsync(path, "commit", "-m", "a submodule");
        }
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread).Contains("working"));
        var model = new MainViewModel(host.Workspace);
        await model.RemoveWorktreeAsync(host.Project.Path, path, [thread], true);
        Assert.Contains(reason, model.Message);
        Assert.True(thread.IsBusy);
        Assert.True(Directory.Exists(path));
        await thread.StopAsync();
    }

    [Fact]
    public async Task Deleting_a_thread_can_clear_the_entry_of_its_missing_worktree()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var thread = await StartAsync(host);
        await Workspace.DeleteAsync(thread.WorkingDirectory);
        Assert.True(host.Workspace.CanRemoveWorktree(thread.Record));
        var model = new MainViewModel(host.Workspace);
        model.DeleteThreadCommand.Execute(model.ViewOf(thread)!);
        Assert.Contains("already gone", model.ConfirmOption);
        model.ConfirmOptionChosen = true;
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Null(model.Message);
        Assert.Single(await host.Workspace.Git.ListWorktreesAsync(host.Project.Path));
        Assert.False(host.Workspace.CanRemoveWorktree(thread.Record));
    }

    [Fact]
    public async Task The_question_tells_of_called_agents_that_work_elsewhere()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var thread = await StartAsync(host);
        var called = host.Thread("codex");
        called.Record.ParentId = thread.Record.Id;
        called.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(called).Contains("working"));
        var model = new MainViewModel(host.Workspace);
        model.ShowWorktreesOfCommand.Execute(model.Projects[0]);
        await model.Worktrees.RefreshAsync();
        model.Worktrees.RemoveCommand.Execute(model.Worktrees.Items.Single(i => i.Path == thread.WorkingDirectory));
        Assert.DoesNotContain("still working", model.ConfirmText);
        Assert.Contains("still working in another folder", model.ConfirmOption);
        await called.StopAsync();
    }

    [Fact]
    public async Task What_is_left_of_a_worktree_is_not_taken_for_the_project_folder()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (workspace, path) = (host.Workspace, host.Project.Path);
        var nested = Path.Combine(path, "nested");
        await GitAsync(path, "worktree", "add", "-b", "feat", nested);
        File.Delete(Path.Combine(nested, ".git"));
        var left = Assert.Single(await workspace.ListWorktreesAsync(host.Project), w => w.Git.Branch == "feat");
        Assert.True(left is { IsProjectFolder: false, CanStart: false, Git.IsBroken: true });
        Assert.Contains(".git file is gone", left.Kept);

        var model = new MainViewModel(workspace);
        model.ShowWorktreesOfCommand.Execute(model.Projects[0]);
        for (var i = 0; i < 2; i++) await model.Worktrees.RefreshAsync();
        Assert.Equal(["main", "feat"], model.Worktrees.Items.Select(i => i.Name));

        await Workspace.DeleteAsync(nested);
        Assert.Null(Assert.Single(await workspace.ListWorktreesAsync(host.Project), w => w.Git.Branch == "feat").Kept);
        await workspace.Git.RemoveWorktreeAsync(path, left.Path);
        Assert.Single(await workspace.ListWorktreesAsync(host.Project));
    }

    [Fact]
    public async Task Commits_of_a_missing_worktree_are_not_lost()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var folder = Path.Combine(host.Root, "detached");
        await git.CreateDetachedWorktreeAsync(path, folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "new.txt"), "x");
        await git.CommitAsync(folder, (await git.GetStatusAsync(folder)).Files, "on no branch");
        var commit = (await git.GetHeadAsync(folder)).Commit!;
        await Workspace.DeleteAsync(folder);
        Assert.Contains(commit[..10], (await Assert.ThrowsAsync<GitException>(() => git.RemoveWorktreeAsync(path, folder))).Message);
        Assert.Equal(2, (await git.ListWorktreesAsync(path)).Count);
        await GitAsync(path, "branch", "kept", commit);
        await git.RemoveWorktreeAsync(path, folder);
        Assert.Single(await git.ListWorktreesAsync(path));
    }

    [Fact]
    public void Checkouts_with_the_same_relative_path_are_told_apart()
    {
        var root = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try
        {
            string Make(string name)
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, name, "lib")).FullName;
                File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: ../.git/modules/lib\n");
                return folder;
            }
            var (one, other) = (Make("one"), Make("other"));
            Assert.NotEqual(GitService.GetCheckoutKey(one), GitService.GetCheckoutKey(other));
            Assert.Equal(GitService.GetCheckoutKey(one), GitService.GetCheckoutKey(Directory.CreateDirectory(Path.Combine(one, "src")).FullName));
            if (OperatingSystem.IsWindows()) return; // Links need a permission there.
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "one"));
            Assert.Equal(GitService.GetCheckoutKey(one), GitService.GetCheckoutKey(Path.Combine(root, "link", "lib")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_thread_in_the_folder_of_another_project_belongs_to_that_project()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var linked = Path.Combine(host.Root, "linked");
        await GitAsync(host.Project.Path, "worktree", "add", "-b", "feat", linked);
        var project = host.Workspace.AddProject(linked);
        var model = new MainViewModel(host.Workspace);
        var view = model.Projects.Single(p => p.Project == project);
        async Task<ProjectWorktree> MainAsync() => (await host.Workspace.ListWorktreesAsync(project)).Single(w => w.Git.IsMain);

        var main = await MainAsync();
        Assert.True(main.CanStart);
        model.StartIn(view, main);
        var started = model.Selected!.Controller.Record;
        // Without a worktree of its own, so the branch there is not taken for the thread's.
        Assert.Equal((host.Project.Id, null, host.Project.Path), (started.ProjectId, started.WorktreePath, model.Selected.Controller.WorkingDirectory));

        await host.Workspace.RemoveProjectAsync(host.Project.Id);
        Assert.True(await MainAsync() is { CanStart: false, Owner: null });
    }

    [Fact]
    public async Task A_thread_on_a_pull_request_goes_to_the_worktree_that_has_its_branch()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var other = host.Thread("codex");
        var checkouts = 0;
        host.Workspace.GitHub = new GitHubService(async (path, args, _) =>
        {
            if (args is not ["pr", "checkout", ..]) return new ProcessResult(1, "", "not asked for");
            checkouts++;
            return await ProcessRunner.RunAsync("git", ["switch", "-c", "feat"], path);
        });
        var model = new MainViewModel(host.Workspace);
        var pr = new PullRequest(7, "Feature", "https://github.com/o/r/pull/7", "OPEN", false, "feat", "main", "sam");
        async Task<ThreadController> StartOnAsync()
        {
            await model.PullRequests.StartThreadCommand.ExecuteAsync(new ListedPullRequest(model.Projects[0], new PullRequestViewModel(pr)));
            Assert.Null(model.PullRequests.Problem);
            return model.Selected!.Controller;
        }

        var first = await StartOnAsync();
        var folder = first.Record.WorktreePath;
        Assert.NotNull(folder);
        model.Select(model.Projects[0].Threads.Single(t => t.Controller == other));
        Assert.Equal(first, await StartOnAsync());

        model.ArchiveThreadCommand.Execute(model.Selected);
        Assert.Equal((first, false), (await StartOnAsync(), first.Record.Archived));

        // Without its thread, a new one starts in the same worktree.
        model.DeleteThreadCommand.Execute(model.Selected);
        await model.ConfirmCommand.ExecuteAsync(null);
        var second = await StartOnAsync();
        Assert.NotEqual(first, second);
        Assert.Equal((folder, 1), (second.Record.WorktreePath, checkouts));
        Assert.Equal("#7 Feature", second.Record.Title);
    }

    [Fact]
    public async Task A_worktree_gets_the_latest_commits_of_its_pull_request_unless_there_is_work_in_it()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (path, linked) = (host.Project.Path, Path.Combine(host.Root, "linked"));
        await GitAsync(path, "worktree", "add", "-b", "feat", linked);
        await GitAsync(path, "switch", "-c", "pushed");
        await File.WriteAllTextAsync(Path.Combine(path, "new.txt"), "new\n");
        await host.CommitAllAsync("pushed later");
        host.Workspace.GitHub = new GitHubService((folder, args, _) => args is ["pr", "checkout", ..]
            ? ProcessRunner.RunAsync("git", ["merge", "--ff-only", "pushed"], folder) : Task.FromResult(new ProcessResult(1, "", "not asked for")));
        var model = new MainViewModel(host.Workspace);
        var pr = new PullRequest(7, "Feature", "https://github.com/o/r/pull/7", "OPEN", false, "feat", "main", "sam") { HeadCommit = await GitAsync(path, "rev-parse", "HEAD") };
        async Task StartOnAsync()
        {
            model.DismissMessageCommand.Execute(null);
            await model.PullRequests.StartThreadCommand.ExecuteAsync(new ListedPullRequest(model.Projects[0], new PullRequestViewModel(pr)));
            Assert.Null(model.PullRequests.Problem);
            Assert.True(File.Exists(Path.Combine(model.Selected!.Controller.WorkingDirectory, "a.txt")));
        }

        var mine = Path.Combine(linked, "mine.txt");
        await File.WriteAllTextAsync(mine, "mine\n");
        await StartOnAsync();
        Assert.Contains("uncommitted changes", model.Message);
        Assert.False(File.Exists(Path.Combine(linked, "new.txt")));

        File.Delete(mine);
        await StartOnAsync();
        Assert.Null(model.Message);
        Assert.True(File.Exists(Path.Combine(linked, "new.txt")));

        // With a commit of its own, it is left as it is.
        await GitAsync(linked, "reset", "--hard", "HEAD~1");
        await GitAsync(linked, "commit", "--allow-empty", "-m", "mine");
        var own = await GitAsync(linked, "rev-parse", "HEAD");
        await StartOnAsync();
        Assert.Contains("does not have the latest commits of #7", model.Message);
        Assert.Equal(own, await GitAsync(linked, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task The_worktree_of_another_pull_request_is_not_taken_for_a_branch_of_the_same_name()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var path = host.Project.Path;
        var branch = "patch-1";
        host.Workspace.GitHub = new GitHubService((folder, _, _) => ProcessRunner.RunAsync("git", ["switch", "-c", branch], folder));
        var fork = new PullRequest(8, "Fix", "https://github.com/o/r/pull/8", "OPEN", false, branch, "main", "sam") { IsFromFork = true, HeadOwner = "acme", HeadCommit = new string('a', 40) };
        Task<ProjectWorktree?> FindAsync(PullRequest pr) => host.Workspace.FindPullRequestWorktreeAsync(host.Project, pr);
        await host.Workspace.CheckoutPullRequestAsync(host.Project, fork);
        Assert.NotNull(await FindAsync(fork));
        Assert.Null(await FindAsync(fork with { Number = 9, IsFromFork = false }));

        // The owner of the fork is in the name, not the author.
        branch = "acme/main";
        await host.Workspace.CheckoutPullRequestAsync(host.Project, fork with { Number = 10 });
        Assert.Equal(branch, (await FindAsync(fork with { Number = 10, HeadBranch = "main" }))?.Git.Branch);

        // Checked out from a fork by hand.
        await GitAsync(path, "worktree", "add", "-b", "patch-2", Path.Combine(host.Root, "linked"));
        var own = fork with { Number = 11, IsFromFork = false, HeadBranch = "patch-2" };
        Assert.NotNull(await FindAsync(own));
        await GitAsync(path, "config", "branch.patch-2.merge", "refs/pull/12/head");
        Assert.Null(await FindAsync(own));
        await GitAsync(path, "config", "branch.patch-2.merge", "refs/heads/patch-2");
        await GitAsync(path, "config", "branch.patch-2.remote", "https://github.com/acme/r.git");
        Assert.Null(await FindAsync(own));
    }

    [Fact]
    public async Task A_branch_that_is_only_called_like_the_one_of_a_fork_is_not_taken_for_it()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var linked = Path.Combine(host.Root, "linked");
        await GitAsync(host.Project.Path, "worktree", "add", "-b", "patch-1", linked);
        var pr = new PullRequest(8, "Fix", "https://github.com/o/r/pull/8", "OPEN", false, "patch-1", "main", "sam") { IsFromFork = true, HeadCommit = new string('a', 40) };
        Task<ProjectWorktree?> FindAsync(PullRequest pr) => host.Workspace.FindPullRequestWorktreeAsync(host.Project, pr);
        Assert.Null(await FindAsync(pr));
        Assert.Equal("patch-1", (await FindAsync(pr with { HeadCommit = await GitAsync(linked, "rev-parse", "HEAD") }))?.Git.Branch);
        Assert.Equal("patch-1", (await FindAsync(pr with { IsFromFork = false }))?.Git.Branch);
        Assert.Null(await FindAsync(pr with { IsFromFork = false, HeadBranch = "main" })); // The project's own folder has it.
        Directory.Delete(linked, true);
        Assert.Null(await FindAsync(pr with { IsFromFork = false }));
    }

    [Fact]
    public async Task A_new_thread_does_not_start_in_a_worktree_that_waits_for_another()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        await GitAsync(host.Project.Path, "worktree", "add", "-b", "feat", Path.Combine(host.Root, "feat"));
        var model = new MainViewModel(host.Workspace);
        var project = model.Projects[0];
        model.StartIn(project, (await host.Workspace.ListWorktreesAsync(host.Project)).Single(w => w.Git.Branch == "feat"));
        var waiting = model.Selected!;
        Assert.NotNull(waiting.Controller.Record.WorktreePath);
        model.NewThreadCommand.Execute(project);
        Assert.NotEqual(waiting, model.Selected);
        Assert.Null(model.Selected!.Controller.Record.WorktreePath);
        model.SplitCommand.Execute(null);
        Assert.All(model.Panes, p => Assert.Null(p.Selected!.Controller.Record.WorktreePath));
    }

    [Fact]
    public async Task A_project_that_was_moved_keeps_its_threads_and_worktrees()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var model = new MainViewModel(host.Workspace);
        var project = Assert.Single(model.Projects);
        project.Name = " Mine ";
        project.Name = "";
        Assert.Equal("Mine", project.Name);

        var thread = await StartAsync(host);
        await WaitAsync(() => !thread.IsBusy);
        var moved = Path.Combine(host.Root, "moved");
        await host.Workspace.DisposeAsync(); // Windows does not move a folder that something still works in.
        for (var i = 0; ; i++) // It can hold the folder for a moment after the program has ended.
        {
            try { Directory.Move(host.Project.Path, moved); break; }
            catch (IOException) when (OperatingSystem.IsWindows() && i < 50) { await Task.Delay(100); }
        }
        await host.ReopenAsync();
        model = new MainViewModel(host.Workspace);
        project = Assert.Single(model.Projects);
        Assert.True(project.IsLost);
        thread = Assert.Single(host.Workspace.Threads, t => t.Record.WorktreePath is not null);
        await Assert.ThrowsAsync<GitException>(() => host.Workspace.Git.GetStatusAsync(thread.WorkingDirectory));

        await model.MoveProjectToAsync(project, Path.Combine(host.Root, "nowhere"));
        Assert.Contains("does not exist", model.Message);
        await model.MoveProjectToAsync(project, moved);
        Assert.False(project.IsLost);
        Assert.Equal((moved, "Mine"), (host.Workspace.Store.LoadProjects()[0].Path, host.Workspace.Store.LoadProjects()[0].Name));
        Assert.StartsWith("switchyard/", (await host.Workspace.Git.GetStatusAsync(thread.WorkingDirectory)).Branch);
    }

    [Fact]
    public async Task Worktrees_of_removed_projects_can_still_be_removed()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var folder = (await StartAsync(host)).WorkingDirectory;
        Assert.Equal(1, host.Workspace.CountWorktrees(host.Project));
        await host.Workspace.RemoveProjectAsync(host.Project.Id);

        var left = Assert.Single(host.Workspace.GetUnusedWorktrees());
        Assert.Equal("repo", left.ProjectName);
        host.Workspace.Store.Unreadable.Add("projects.json"); // Then nobody knows whether it is really unused.
        Assert.Empty(host.Workspace.GetUnusedWorktrees());
        host.Workspace.Store.Unreadable.Clear();

        await host.Workspace.Git.RemoveWorktreeAsync(left.Repository, left.Path);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(host.Workspace.GetUnusedWorktrees());
        Assert.Single((await GitAsync(host.Project.Path, "worktree", "list")).Trim().Split('\n')); // Only the repository itself.
    }
}
