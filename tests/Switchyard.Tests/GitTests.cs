using System.Text.Json.Nodes;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class GitTests
{
    [Fact]
    public async Task Status_covers_every_kind_of_change_and_odd_names()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var odd = OperatingSystem.IsWindows() ? "ünï [glob].txt" : "ünï :(glob)*.txt"; // Windows forbids ":" and "*" in names.
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await File.WriteAllTextAsync(Path.Combine(path, "gone.txt"), "x\n");
        await File.WriteAllTextAsync(Path.Combine(path, "old name.txt"), "a\nb\nc\nd\n");
        await host.CommitAllAsync("second");

        await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "one\nTWO\nthree\n");
        File.Delete(Path.Combine(path, "gone.txt"));
        await ProcessRunner.RunAsync("git", ["mv", "old name.txt", "new name.txt"], path);
        await File.WriteAllTextAsync(Path.Combine(path, odd), "1\n2\n3");

        var status = await git.GetStatusAsync(path);
        Assert.Equal(("main", "main", false), (status.Branch, status.DefaultBranch, status.HasRemote));
        var files = status.Files.ToDictionary(f => f.Path);
        Assert.Equal((ChangeKind.Modified, 2, 1), (files["a.txt"].Kind, files["a.txt"].Added, files["a.txt"].Removed));
        Assert.Equal(ChangeKind.Deleted, files["gone.txt"].Kind);
        Assert.Equal((ChangeKind.Renamed, "old name.txt"), (files["new name.txt"].Kind, files["new name.txt"].OriginalPath));
        Assert.Equal((ChangeKind.Untracked, 3), (files[odd].Kind, files[odd].Added));

        Assert.StartsWith("@@", await git.GetDiffAsync(path, files["a.txt"]));
        Assert.Contains("+2", await git.GetDiffAsync(path, files[odd]));

        // Committing a selection leaves the rest in place.
        await git.CommitAsync(path, [files[odd], files["new name.txt"]], "partial");
        Assert.Equal(["a.txt", "gone.txt"], (await git.GetStatusAsync(path)).Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Threads_in_worktrees_do_not_touch_the_open_folder()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var a = host.Thread("acp", worktree: true);
        var b = host.Thread("codex", worktree: true);
        a.Send(new Prompt("same title", []));
        b.Send(new Prompt("same title", []));
        await WaitAsync(() => !a.IsBusy && !b.IsBusy);
        Assert.NotEqual(a.WorkingDirectory, b.WorkingDirectory);
        await File.WriteAllTextAsync(Path.Combine(a.WorkingDirectory, "new.txt"), "x");
        Assert.Single((await host.Workspace.Git.GetStatusAsync(a.WorkingDirectory)).Files);
        Assert.Empty((await host.Workspace.Git.GetStatusAsync(host.Project.Path)).Files);
        Assert.StartsWith("switchyard/same-title-", (await host.Workspace.Git.GetStatusAsync(a.WorkingDirectory)).Branch);
        await Assert.ThrowsAsync<GitException>(() => host.Workspace.Git.RemoveWorktreeAsync(host.Project.Path, a.WorkingDirectory));
    }

    [Fact]
    public async Task Push_sets_the_upstream_and_reports_ahead()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        var remote = Path.Combine(host.Root, "remote.git");
        await ProcessRunner.RunAsync("git", ["init", "--bare", remote]);
        await ProcessRunner.RunAsync("git", ["remote", "add", "origin", remote], path);
        await git.PushAsync(path);
        await git.CreateBranchAsync(path, "feature/x");
        await File.AppendAllTextAsync(Path.Combine(path, "a.txt"), "more\n");
        await host.CommitAllAsync("feature work");
        Assert.Equal(["feature work"], await git.GetBranchCommitsAsync(path, "main"));
        await git.PushAsync(path);
        await File.AppendAllTextAsync(Path.Combine(path, "a.txt"), "again\n");
        await host.CommitAllAsync("next");
        var status = await git.GetStatusAsync(path);
        Assert.Equal(("origin/feature/x", 1, 0), (status.Upstream, status.Ahead, status.Behind));
        await Assert.ThrowsAsync<GitException>(() => git.CreateBranchAsync(path, "--force"));
    }

    [Fact]
    public void Copied_environments_follow_the_system_rule_for_names()
    {
        var copy = ShellEnvironment.Copy(ShellEnvironment.Copy([new("Path", "tools")]));
        Assert.Equal(OperatingSystem.IsWindows(), copy.ContainsKey("PATH"));
    }

    [Fact]
    public void Pull_requests_read_both_kinds_of_check()
    {
        var pr = GitHubService.Read((JsonObject)JsonNode.Parse("""
            {"number":7,"title":"T","url":"u","state":"OPEN","isDraft":false,"headRefName":"f","baseRefName":"main","author":{"login":"me"},
             "statusCheckRollup":[{"__typename":"CheckRun","name":"build","status":"COMPLETED","conclusion":"SUCCESS"},
              {"__typename":"CheckRun","name":"test","status":"IN_PROGRESS","conclusion":""},{"__typename":"StatusContext","context":"ci","state":"FAILURE"}]}
            """)!);
        Assert.Equal([CheckState.Passed, CheckState.Pending, CheckState.Failed], pr.Checks.Select(c => c.State));
        Assert.Equal(CheckState.Failed, pr.Overall);
    }
}
