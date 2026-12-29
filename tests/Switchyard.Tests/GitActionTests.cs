using System.Text.Json.Nodes;
using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;

namespace Switchyard.Tests;

public class GitActionTests
{
    static async Task<string> GitAsync(string path, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, path);
        Assert.True(result.Ok, result.Message);
        return result.Output.Trim();
    }

    static Task WriteAsync(string path, string name, string text) => File.WriteAllTextAsync(Path.Combine(path, name), text);
    static async Task<string> ReadAsync(string path, string name) => await File.ReadAllTextAsync(Path.Combine(path, name));

    static async Task CommitAsync(GitService git, string path, string message, bool amend = false) =>
        await git.CommitAsync(path, (await git.GetStatusAsync(path)).Files, message, amend);

    /// <summary>A second clone that has pushed a change to a.txt, or to another file.</summary>
    static async Task<string> UpstreamMovesAsync(TestHost host, string file, string text)
    {
        var (path, remote, other) = (host.Project.Path, Path.Combine(host.Root, "remote.git"), Path.Combine(host.Root, "other"));
        await GitAsync(host.Root, "init", "--bare", "-b", "main", remote);
        await GitAsync(path, "remote", "add", "origin", remote);
        await host.Workspace.Git.PushAsync(path);
        await GitAsync(host.Root, "-c", "core.autocrlf=false", "clone", remote, other);
        foreach (var (key, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.com"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") }) await GitAsync(other, "config", key, value);
        await WriteAsync(other, file, text);
        await CommitAsync(host.Workspace.Git, other, "theirs");
        await host.Workspace.Git.PushAsync(other);
        return other;
    }

    [Fact]
    public async Task Branches_and_stashes_can_be_deleted()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var home = (await git.GetStatusAsync(path)).Branch!;
        await GitAsync(path, "branch", "same");
        await git.CreateBranchAsync(path, "ahead");
        await WriteAsync(path, "b.txt", "b\n");
        await CommitAsync(git, path, "only here");
        async Task<Branch> Find(string name) => (await git.GetBranchesAsync(path)).Single(b => b.Name == name);
        await Assert.ThrowsAsync<GitException>(async () => await git.DeleteBranchAsync(path, await Find("ahead"))); // Checked out.
        await GitAsync(path, "switch", home);
        Assert.True(await git.IsHeldElsewhereAsync(path, await Find("same")));
        Assert.False(await git.IsHeldElsewhereAsync(path, await Find("ahead")));
        await git.DeleteBranchAsync(path, await Find("same"));
        await git.DeleteBranchAsync(path, await Find("ahead"));
        Assert.Equal(home, Assert.Single(await git.GetBranchesAsync(path)).Name);

        foreach (var name in new[] { "first", "second" })
        {
            await WriteAsync(path, "a.txt", name);
            await git.StashAsync(path, name);
        }
        var stashes = await git.GetStashesAsync(path);
        await git.DropStashAsync(path, stashes[1]);
        Assert.Equal(stashes[0].Id, Assert.Single(await git.GetStashesAsync(path)).Id);
        await Assert.ThrowsAsync<GitException>(() => git.DropStashAsync(path, stashes[1]));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Diverged_branches_join_or_go_back(bool rebase)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var other = await UpstreamMovesAsync(host, "theirs.txt", "x\n");
        await WriteAsync(path, "mine.txt", "y\n");
        await CommitAsync(git, path, "mine");
        await git.FetchAsync(path);
        Assert.True((await git.GetStatusAsync(path)).Diverged);

        await WriteAsync(path, "a.txt", "unsaved\n");
        await Assert.ThrowsAsync<GitException>(() => git.PullDivergedAsync(path, rebase));
        await GitAsync(path, "checkout", "a.txt");
        await git.PullDivergedAsync(path, rebase);
        Assert.True(File.Exists(Path.Combine(path, "theirs.txt")) && File.Exists(Path.Combine(path, "mine.txt")));
        Assert.Equal(0, (await git.GetStatusAsync(path)).Behind);
        await git.PushAsync(path);

        await git.PullAsync(other);
        await WriteAsync(other, "a.txt", "theirs\n");
        await CommitAsync(git, other, "conflict");
        await git.PushAsync(other);
        await WriteAsync(path, "a.txt", "mine\n");
        await CommitAsync(git, path, "mine too");
        var before = await GitAsync(path, "rev-parse", "HEAD");
        var error = await Assert.ThrowsAsync<GitException>(() => git.PullDivergedAsync(path, rebase));
        Assert.Contains("a.txt", error.Message);
        Assert.Equal(before, await GitAsync(path, "rev-parse", "HEAD"));
        var after = await git.GetStatusAsync(path);
        Assert.Equal(("main", 0), (after.Branch, after.Files.Count));
        Assert.Equal("mine\n", await ReadAsync(path, "a.txt"));
    }

    [Fact]
    public async Task A_merge_the_user_began_is_left_alone()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await UpstreamMovesAsync(host, "theirs.txt", "x\n");
        await git.FetchAsync(path);
        await WriteAsync(path, "mine.txt", "y\n");
        await CommitAsync(git, path, "mine");
        await GitAsync(path, "merge", "--no-commit", "-s", "ours", "origin/main");
        await Assert.ThrowsAsync<GitException>(() => git.PullDivergedAsync(path, false));
        await GitAsync(path, "rev-parse", "--verify", "MERGE_HEAD");
    }

    [Fact]
    public async Task Discard_restores_every_kind_of_change()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await WriteAsync(path, "gone.txt", "gone\n");
        await WriteAsync(path, "old.txt", "1\n2\n3\n4\n");
        await host.CommitAllAsync("more");
        await WriteAsync(path, "a.txt", "changed\n");
        await GitAsync(path, "add", "a.txt");
        File.Delete(Path.Combine(path, "gone.txt"));
        await GitAsync(path, "mv", "old.txt", "new.txt");
        await WriteAsync(path, "staged.txt", "s\n");
        await GitAsync(path, "add", "staged.txt");
        await WriteAsync(path, "loose.txt", "l\n");

        var files = (await git.GetStatusAsync(path)).Files;
        Assert.Equal(5, files.Count);
        await git.DiscardAsync(path, files.Single(f => f.Path == "a.txt"));
        Assert.Equal(4, (await git.GetStatusAsync(path)).Files.Count); // Only that one.
        foreach (var file in files.Where(f => f.Path != "a.txt")) await git.DiscardAsync(path, file);
        Assert.Empty((await git.GetStatusAsync(path)).Files);
        Assert.Equal("one\ntwo\n", await ReadAsync(path, "a.txt"));
        Assert.True(File.Exists(Path.Combine(path, "old.txt")) && File.Exists(Path.Combine(path, "gone.txt")));
    }

    [Fact]
    public async Task Discard_asks_first()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        await WriteAsync(host.Project.Path, "new.txt", "x\n");
        Func<Task>? confirmed = null;
        var panel = new RepositoryViewModel(host.Workspace, m => Assert.Fail(m), (_, _, action) => confirmed = action);
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("acp")));
        panel.DiscardCommand.Execute(panel.Files.Single());
        Assert.True(File.Exists(Path.Combine(host.Project.Path, "new.txt")));
        await confirmed!();
        Assert.False(File.Exists(Path.Combine(host.Project.Path, "new.txt")));
        Assert.Empty(panel.Files);
    }

    [Fact]
    public async Task The_panel_follows_stashes_made_elsewhere()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var path = host.Project.Path;
        var panel = new RepositoryViewModel(host.Workspace, m => Assert.Fail(m), (_, _, _) => { });
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("acp")));
        Assert.Empty(panel.Stashes);
        await WriteAsync(path, "a.txt", "first\n");
        await GitAsync(path, "stash");
        await panel.RefreshAsync();
        Assert.Single(panel.Stashes);
        await GitAsync(path, "stash", "drop");
        await panel.RefreshAsync();
        Assert.Empty(panel.Stashes);
    }

    [Fact]
    public async Task Stashes_are_found_again_when_their_positions_shift()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await WriteAsync(path, "a.txt", "first\n");
        await git.StashAsync(path, "one");
        var first = Assert.Single(await git.GetStashesAsync(path));
        Assert.EndsWith("one", first.Text);
        await WriteAsync(path, "new.txt", "second\n");
        await WriteAsync(path, "b.txt", "third\n");
        await GitAsync(path, "add", "b.txt");
        await git.StashAsync(path, "");
        Assert.Empty((await git.GetStatusAsync(path)).Files);

        await git.RestoreStashAsync(path, first);
        Assert.Equal("first\n", await ReadAsync(path, "a.txt"));
        Assert.False(File.Exists(Path.Combine(path, "new.txt")));
        await Assert.ThrowsAsync<GitException>(() => git.RestoreStashAsync(path, first));
        await CommitAsync(git, path, "first");
        await git.RestoreStashAsync(path, Assert.Single(await git.GetStashesAsync(path)));
        Assert.Equal(("second\n", "third\n"), (await ReadAsync(path, "new.txt"), await ReadAsync(path, "b.txt")));
    }

    [Fact]
    public async Task Amend_only_rewrites_commits_of_this_branch()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await git.CreateBranchAsync(path, "work");
        await WriteAsync(path, "b.txt", "b\n");
        Assert.Contains("also on main", (await Assert.ThrowsAsync<GitException>(() => CommitAsync(git, path, "x", amend: true))).Message);
        await CommitAsync(git, path, "mine");
        await WriteAsync(path, "c.txt", "c\n");
        await CommitAsync(git, path, "", amend: true);
        var history = await git.GetHistoryAsync(path);
        Assert.Equal(["mine", "first"], history.Select(c => c.Subject));
        await git.CommitAsync(path, [], "renamed", amend: true);
        var changes = await git.GetChangesAsync(path, await git.GetParentAsync(path, "HEAD"), "HEAD");
        Assert.Equal(["b.txt", "c.txt"], changes.Select(f => f.Path));
        Assert.Equal("renamed", (await git.GetHistoryAsync(path))[0].Subject);
    }

    [Fact]
    public async Task The_panel_shows_commits_and_the_whole_branch()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await git.CreateBranchAsync(path, "work");
        await WriteAsync(path, "b.txt", "b\n");
        await CommitAsync(git, path, "second");
        await GitAsync(path, "mv", "a.txt", "z.txt");
        await CommitAsync(git, path, "third");
        var panel = new RepositoryViewModel(host.Workspace, m => Assert.Fail(m), (_, _, _) => { });
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("acp")));
        Assert.Equal(["Uncommitted changes", "All commits on this branch", "third", "second", "first"], panel.Sources.Select(s => s.Name));

        async Task<string> FilesOf(int source)
        {
            panel.Source = panel.Sources[source];
            await TestHost.WaitAsync(() => panel.CommittedFiles.Count > 0);
            return string.Join(' ', panel.CommittedFiles.Select(f => f.Letter + f.Change.Path));
        }
        Assert.Equal("Ab.txt Rz.txt", await FilesOf(1));
        Assert.Equal("Rz.txt", await FilesOf(2));
        Assert.Equal("Aa.txt", await FilesOf(4)); // The first commit has no parent.
        panel.SelectedCommittedFile = panel.CommittedFiles[0];
        await TestHost.WaitAsync(() => panel.Diff?.Contains("+one") == true);
        await panel.RefreshAsync();
        Assert.False(panel.ShowsUncommitted);
        Assert.Contains("+one", panel.Diff);
    }

    [Fact]
    public async Task Remotes_with_other_names_work()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        foreach (var name in (string[])["upstream", "mine"])
        {
            await GitAsync(host.Root, "init", "--bare", "-b", "main", Path.Combine(host.Root, name));
            await GitAsync(path, "remote", "add", name, Path.Combine(host.Root, name));
        }
        await GitAsync(path, "config", "remote.pushDefault", "mine");
        Assert.Equal("mine", (await git.GetStatusAsync(path)).Remote);
        await git.PushAsync(path);
        var status = await git.GetStatusAsync(path);
        Assert.Equal(("mine/main", "main"), (status.Upstream, status.DefaultBranch));
    }

    [Fact]
    public void Diff_lines_are_numbered()
    {
        string[] diff = ["@@ -9,3 +9,4 @@ class A", " same", "-old", "+new", "+-- more", " end", "\\ No newline at end of file", "@@ -40 +41 @@", "--- x", "+++ y", "diff --git a b"];
        Assert.Equal(["", "9", "10", "10", "11", "12", "", "", "40", "41", ""], DiffView.Numbers(diff));
        Assert.All(DiffView.Numbers(["+plain", "text"]), n => Assert.Empty(n));
    }
}
