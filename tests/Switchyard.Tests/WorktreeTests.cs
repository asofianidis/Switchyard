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
