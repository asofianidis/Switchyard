using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class UndoTests
{
    static async Task<string> GitAsync(string path, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, path);
        Assert.True(result.Ok, result.Message);
        return result.Output;
    }

    static async Task<(string Folder, ThreadController Thread, ThreadEntry Turn)> EditedAsync(TestHost host)
    {
        var folder = host.Project.Path;
        var thread = host.Thread("acp");
        thread.Send(new Prompt("edit files", []));
        ThreadEntry Turn() => thread.Snapshot().Entries.First(e => e.Kind == EntryKind.User);
        await WaitAsync(() => !thread.IsBusy && Turn().Changes is not null);
        return (folder, thread, Turn());
    }

    [Fact]
    public async Task A_turn_is_undone_and_redone_without_touching_anything_else()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var path = host.Project.Path;
        File.WriteAllText(Path.Combine(path, "mine.txt"), "mine\n");
        File.WriteAllText(Path.Combine(path, "a.txt"), "one\ntwo\nmy own edit\n");
        await GitAsync(path, "add", "a.txt");
        var before = await GitAsync(path, "status", "--porcelain", "-uall");
        var (folder, thread, turn) = await EditedAsync(host);
        Assert.Equal(2, turn.Changes!.Count);
        Assert.Equal(["a.txt", "made/deep/new.txt"], turn.Changes.Names);

        await thread.ToggleChangesAsync(turn);
        Assert.True(turn.Changes!.Undone);
        Assert.Equal("one\ntwo\nmy own edit\n", File.ReadAllText(Path.Combine(folder, "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(folder, "made")));
        Assert.Equal(before, await GitAsync(path, "status", "--porcelain", "-uall")); // Staged as it was, too.
        Assert.Single((await GitAsync(path, "for-each-ref")).Trim().Split('\n'));

        File.WriteAllText(Path.Combine(folder, "mine.txt"), "changed since\n");
        await thread.ToggleChangesAsync(turn);
        Assert.False(turn.Changes!.Undone);
        Assert.Equal("agent\n", File.ReadAllText(Path.Combine(folder, "a.txt")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(folder, "made", "deep", "new.txt")));
        Assert.Equal("changed since\n", File.ReadAllText(Path.Combine(folder, "mine.txt")));
    }

    [Fact]
    public async Task Later_edits_are_never_lost()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (folder, thread, turn) = await EditedAsync(host);
        File.WriteAllText(Path.Combine(folder, "made", "deep", "new.txt"), "improved\n");
        var error = await Assert.ThrowsAsync<GitException>(() => thread.ToggleChangesAsync(turn));
        Assert.Contains("made/deep/new.txt", error.Message);
        Assert.DoesNotContain("a.txt", error.Message);
        Assert.Equal("agent\n", File.ReadAllText(Path.Combine(folder, "a.txt"))); // All or nothing.
        Assert.False(turn.Changes!.Undone);
    }

    [Fact]
    public async Task Nothing_is_undone_under_another_agent_at_work()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (folder, thread, turn) = await EditedAsync(host);
        var other = host.Thread("acp");
        other.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(other) == "working");
        var error = await Assert.ThrowsAsync<GitException>(() => thread.ToggleChangesAsync(turn));
        Assert.Contains("slow", error.Message);
        Assert.Equal("agent\n", File.ReadAllText(Path.Combine(folder, "a.txt")));
        await other.StopAsync();
        await WaitAsync(() => !other.IsBusy);
        await thread.ToggleChangesAsync(turn);
        Assert.True(turn.Changes!.Undone);
    }

    [Fact]
    public async Task Work_done_next_to_another_thread_says_so_and_asks_first()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var other = host.Thread("acp");
        other.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(other) == "working");
        var (folder, thread, turn) = await EditedAsync(host);
        Assert.True(turn.Changes!.Shared);
        await other.StopAsync();
        ThreadEntry Slow() => other.Snapshot().Entries[0];
        await WaitAsync(() => !other.IsBusy && Slow().Changes is not null);
        Assert.True(Slow().Changes!.Shared);

        var model = new MainViewModel(host.Workspace);
        var view = model.Projects[0].Threads.Single(t => t.Controller == thread);
        await model.ToggleChangesAsync(view);
        Assert.Contains("Another thread", model.ConfirmText);
        Assert.Equal("agent\n", File.ReadAllText(Path.Combine(folder, "a.txt")));
        await model.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal("one\ntwo\n", File.ReadAllText(Path.Combine(folder, "a.txt")));

        thread.Send(new Prompt("edit files", []));
        await WaitAsync(() => !thread.IsBusy && thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.User).Changes is not null);
        Assert.False(thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.User).Changes!.Shared); // Alone again.
    }

    [Fact]
    public async Task Ignored_files_survive_a_changed_gitignore()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        void Write(string name, string text) => File.WriteAllText(Path.Combine(path, name), text);
        Write(".gitignore", ".env\n");
        Write(".env", "secret");
        Write("notes", "early");
        var before = (await git.SnapshotAsync(path))!;
        Write(".gitignore", "notes\n"); // .env is no longer ignored, and notes now is.
        var after = (await git.SnapshotAsync(path))!;
        Write("notes", "late");
        if (!OperatingSystem.IsWindows()) Write(":odd [x]*", "new");
        after = (await git.SnapshotAsync(path))!;
        await git.RestoreSnapshotAsync(path, after, before);
        Assert.Equal(".env\n", File.ReadAllText(Path.Combine(path, ".gitignore")));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(path, ".env")));
        Assert.False(File.Exists(Path.Combine(path, ":odd [x]*")));
        Assert.Equal("late", File.ReadAllText(Path.Combine(path, "notes")));
    }

    [Fact]
    public async Task Each_queued_turn_keeps_its_own_changes()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var thread = host.Thread("acp");
        thread.Send(new Prompt("edit files", []));
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        var turns = thread.Snapshot().Entries.Where(e => e.Kind == EntryKind.User).ToList();
        await WaitAsync(() => turns[0].Changes is not null);
        await Task.Delay(300);
        Assert.Null(turns[1].Changes);

        var view = new ThreadViewModel(host.Workspace, thread);
        view.Sync(true);
        Assert.Null(view.LastChangesLabel);
        Assert.Equal("Undo changes", ((UserEntry)view.Entries[0]).ChangesAction);
        await host.ReopenAsync(); // Still there after a restart.
        Assert.Equal(2, host.Workspace.Threads.Single().Snapshot().Entries[0].Changes!.Count);
    }

    [Fact]
    public async Task Nothing_is_offered_outside_a_repository()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        thread.Send(new Prompt("edit files", []));
        await WaitAsync(() => !thread.IsBusy);
        await Task.Delay(300);
        Assert.Equal("edited", Said(thread));
        Assert.Null(thread.Snapshot().Entries[0].Changes);
    }
}
