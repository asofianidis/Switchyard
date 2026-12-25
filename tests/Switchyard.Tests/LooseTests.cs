using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Threads without a project.</summary>
public class LooseTests
{
    static ThreadController Start(TestHost host) => host.Workspace.CreateThread(host.Workspace.Loose.Id, "claude", null, null, PermissionMode.Ask, true);

    [Fact]
    public async Task A_thread_works_without_a_project_in_a_folder_of_its_own()
    {
        await using var host = new TestHost();
        var (thread, unused) = (Start(host), Start(host));
        var folder = thread.WorkingDirectory;
        Assert.NotEqual(folder, unused.WorkingDirectory);
        Assert.True(Directory.Exists(folder));
        Directory.Delete(folder); // Made again when it is needed.
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy && Said(thread).Length > 0);
        Assert.Null(thread.Record.WorktreePath);
        Assert.DoesNotContain(host.Workspace.Loose, host.Workspace.Projects);
        Assert.Equal("No project", Assert.Single(host.Workspace.GetUsage()).ProjectName);
        Assert.Equal(folder, host.Workspace.Fork(thread, thread.Snapshot().Entries[0]).WorkingDirectory);

        var orphan = Directory.CreateDirectory(Path.Combine(host.Workspace.Loose.Path, "orphan")).FullName;
        var left = Directory.CreateDirectory(Path.Combine(host.Workspace.Loose.Path, "left")).FullName;
        File.WriteAllText(Path.Combine(left, "a.txt"), "x");
        await host.ReopenAsync();
        Assert.Equal(folder, host.Workspace.Threads.Single(t => t.Record.Id == thread.Record.Id).WorkingDirectory);
        Assert.True(Directory.Exists(folder));
        Assert.True(Directory.Exists(host.Workspace.FolderOf(unused.Record))); // Its thread comes back too.
        Assert.False(Directory.Exists(orphan));
        Assert.True(Directory.Exists(left)); // Has files, so it is for the user to delete.
        Assert.DoesNotContain(host.Workspace.Store.LoadProjects(), p => p.Id == host.Workspace.Loose.Id);
        Assert.Contains(new MainViewModel(host.Workspace).Loose.Threads, t => t.Controller.Record.Id == thread.Record.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Its_files_only_go_when_the_user_says_so(bool delete)
    {
        await using var host = new TestHost();
        var model = new MainViewModel(host.Workspace);
        model.NewThreadCommand.Execute(model.Loose);
        var thread = model.Selected!;
        Assert.False(thread.InProject || thread.CanChooseWorktree);
        var folder = thread.Controller.WorkingDirectory;
        File.WriteAllText(Path.Combine(folder, "kept.txt"), "x");
        model.DeleteThreadCommand.Execute(thread);
        Assert.Contains(folder, model.ConfirmText);
        Assert.NotNull(model.ConfirmOption);
        model.ConfirmOptionChosen = delete;
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Empty(model.Loose.Threads);
        Assert.Equal(!delete, Directory.Exists(folder));
    }

    [Fact]
    public async Task A_folder_that_a_fork_uses_or_that_is_not_ours_is_never_deleted()
    {
        await using var host = new TestHost();
        var thread = Start(host);
        Assert.True(host.Workspace.CanDeleteFolder(thread.Record));
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        host.Workspace.Fork(thread, thread.Snapshot().Entries[0]);
        await host.Workspace.DeleteFolderAsync(thread.Record);
        Assert.True(Directory.Exists(thread.WorkingDirectory));
        var other = Start(host);
        other.Record.Folder = host.Project.Path;
        await host.Workspace.DeleteFolderAsync(other.Record);
        Assert.True(Directory.Exists(host.Project.Path));
        other.Record.Folder = "..";
        Assert.False(host.Workspace.CanDeleteFolder(other.Record));
    }

    [Theory]
    [InlineData("")]
    [InlineData("site")]
    public async Task A_folder_that_became_a_project_is_never_deleted(string inside)
    {
        await using var host = new TestHost();
        var thread = Start(host);
        Assert.True(host.Workspace.CanDeleteFolder(thread.Record));
        host.Workspace.AddProject(Directory.CreateDirectory(Path.Combine(thread.WorkingDirectory, inside)).FullName);
        Assert.False(host.Workspace.CanDeleteFolder(thread.Record));
        await host.Workspace.DeleteThreadAsync(thread);
        await host.ReopenAsync();
        Assert.True(Directory.Exists(Path.Combine(host.Workspace.Loose.Path, thread.Record.Folder!, inside)));
    }

    [Fact]
    public async Task A_repository_around_the_data_folder_is_not_the_threads()
    {
        await using var host = new TestHost();
        await host.Workspace.Git.InitializeAsync(host.Root);
        var folder = Start(host).WorkingDirectory;
        Assert.True(Switchyard.Core.Git.GitService.LooksLikeRepository(host.Project.Path));
        Assert.True(await host.Workspace.Git.IsRepositoryAsync(host.Project.Path));
        Assert.False(Switchyard.Core.Git.GitService.LooksLikeRepository(folder));
        Assert.False(await host.Workspace.Git.IsRepositoryAsync(folder));
        await host.Workspace.Git.InitializeAsync(folder);
        Assert.True(Switchyard.Core.Git.GitService.LooksLikeRepository(folder));
        Assert.True(await host.Workspace.Git.IsRepositoryAsync(folder));
    }

    [Fact]
    public async Task A_used_folder_that_is_gone_is_not_replaced_in_silence()
    {
        await using var host = new TestHost();
        var thread = Start(host);
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind == EntryKind.Notice);
        await thread.CloseSessionAsync();
        await Workspace.DeleteAsync(thread.WorkingDirectory); // Windows still keeps it for a moment.
        thread.Send(new Prompt("again", []));
        await WaitAsync(() => !thread.IsBusy && Said(thread).Contains("again"));
        Assert.Contains(thread.Snapshot().Entries, e => e.Kind == EntryKind.Notice && e.Text.Contains(thread.WorkingDirectory));
        Assert.Contains("Note from Switchyard", Said(thread));
    }

    [Fact]
    public async Task A_folder_that_Windows_still_holds_is_deleted_all_the_same()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Other systems remove folders that are in use.");
        await using var host = new TestHost();
        var thread = Start(host);
        var folder = thread.WorkingDirectory;
        using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", ["-n", "2", "127.0.0.1"]) { WorkingDirectory = folder, RedirectStandardOutput = true })!;
        await host.Workspace.DeleteFolderAsync(thread.Record);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void The_data_folder_is_spelled_in_full()
    {
        var root = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try
        {
            using var store = new AppStore($"{root}{Path.AltDirectorySeparatorChar}{Path.AltDirectorySeparatorChar}x{Path.AltDirectorySeparatorChar}..{Path.AltDirectorySeparatorChar}home{Path.AltDirectorySeparatorChar}");
            Assert.Equal(Path.Combine(root, "home"), store.Home);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Terminals_close_with_the_last_thread_of_a_folder()
    {
        await using var host = new TestHost();
        var model = new MainViewModel(host.Workspace);
        model.NewThreadCommand.Execute(model.Loose);
        var thread = model.Selected!;
        File.WriteAllText(Path.Combine(thread.Controller.WorkingDirectory, "kept.txt"), "x");
        model.ShowTerminal = true;
        var tabs = model.TerminalTabs!;
        Assert.Equal(thread.Controller.WorkingDirectory, Assert.Single(tabs).Session.Folder);
        model.DeleteThreadCommand.Execute(thread);
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.True(Directory.Exists(tabs[0].Session.Folder));
        model.NewThreadCommand.Execute(model.Loose);
        host.Workspace.Threads.Single(t => t == model.Selected!.Controller).Record.Folder = thread.Controller.Record.Folder;
        model.ShowTerminal = false;
        model.ShowTerminal = true;
        Assert.NotSame(tabs, model.TerminalTabs); // The old ones are gone, not only hidden.
        model.CloseTerminals();
    }

    [Fact]
    public async Task A_task_can_be_scheduled_without_a_project()
    {
        await using var host = new TestHost();
        var model = new MainViewModel(host.Workspace);
        model.Schedule.AddCommand.Execute(null);
        Assert.Equal(["repo", "No project"], model.Schedule.Projects.Select(p => p.Name));
        Assert.Equal("repo", model.Schedule.Project?.Name);
        (model.Schedule.Project, model.Schedule.Text) = (model.Loose, "hello");
        model.Schedule.SaveCommand.Execute(null);
        Assert.Contains("No project", Assert.Single(model.Schedule.Tasks).Detail);
        model.Schedule.RunNowCommand.Execute(model.Schedule.Tasks[0]);
        var thread = Assert.Single(model.Loose.Threads).Controller;
        await WaitAsync(() => !thread.IsBusy && Said(thread).Length > 0);
    }
}
