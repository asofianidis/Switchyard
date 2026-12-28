using Switchyard.App.ViewModels;
using Switchyard.Core;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class BranchFromChangesTests
{
    static async Task<string> GitAsync(TestHost host, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, host.Project.Path);
        Assert.True(result.Ok, result.Message);
        return result.Output.Trim();
    }

    static async Task<(RepositoryViewModel Panel, List<string> Said)> OpenAsync(TestHost host, string provider, params string[] files)
    {
        await host.InitRepoAsync();
        foreach (var file in files) await File.WriteAllTextAsync(Path.Combine(host.Project.Path, file), "changed\n");
        var said = new List<string>();
        var panel = new RepositoryViewModel(host.Workspace, said.Add, (_, _, _) => { });
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread(provider)));
        return (panel, said);
    }

    [Theory, InlineData("claude"), InlineData("codex"), InlineData("acp")]
    public async Task The_changes_come_along_uncommitted(string provider)
    {
        await using var host = new TestHost();
        var (panel, said) = await OpenAsync(host, provider, "a.txt", "bug.txt");
        panel.Files.Single(f => f.Change.Path == "a.txt").Included = false; // Not in the name, but still brought along.
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal("fix/change-bug-txt", await GitAsync(host, "branch", "--show-current"));
        Assert.Equal("fix/change-bug-txt", panel.BranchName);
        Assert.Equal(2, panel.Files.Count);
        Assert.Equal("first", await GitAsync(host, "log", "-1", "--format=%s"));
        Assert.False(panel.NamingBranch || panel.Working);
    }

    [Fact]
    public async Task A_name_that_is_taken_gets_a_number()
    {
        await using var host = new TestHost();
        var (panel, said) = await OpenAsync(host, "claude", "a.txt");
        await GitAsync(host, "branch", "feature/change-a-txt");
        await GitAsync(host, "update-ref", "refs/remotes/origin/feature/change-a-txt-2", "HEAD");
        panel.Files.Single().Included = false; // With nothing selected, all changes count.
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal("feature/change-a-txt-3", panel.BranchName);
    }

    [Theory, InlineData("feature", "feature-change-a-txt"), InlineData("feature/change-a-txt/more", "feature/change-a-txt-2")]
    public async Task A_name_that_git_cannot_have_beside_another_is_avoided(string existing, string expected)
    {
        await using var host = new TestHost();
        var (panel, said) = await OpenAsync(host, "claude", "a.txt");
        await GitAsync(host, "branch", existing);
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal(expected, panel.BranchName);
    }

    [Theory, InlineData("branch"), InlineData("commit")]
    public async Task A_switch_that_the_panel_has_not_shown_yet_stops_it(string what)
    {
        await using var host = new TestHost();
        var (panel, said) = await OpenAsync(host, "claude", "a.txt");
        if (what == "branch") await GitAsync(host, "switch", "-c", "experiment");
        else await GitAsync(host, "commit", "--allow-empty", "-m", "second");
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Contains("no new branch was created", Assert.Single(said));
        Assert.Equal("", await GitAsync(host, "branch", "--list", "feature/*"));
        Assert.Equal(what == "branch" ? "experiment" : "main", panel.BranchName); // Shown now, so a second click works.
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Equal("feature/change-a-txt", panel.BranchName);
    }

    [Fact]
    public async Task A_repository_without_commits_works_too()
    {
        await using var host = new TestHost();
        await GitAsync(host, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, "a.txt"), "new\n");
        var said = new List<string>();
        var panel = new RepositoryViewModel(host.Workspace, said.Add, (_, _, _) => { });
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("claude")));
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal("feature/change-a-txt", await GitAsync(host, "branch", "--show-current"));
    }

    [Fact]
    public async Task A_useless_answer_creates_nothing()
    {
        await using var host = new TestHost();
        var (panel, said) = await OpenAsync(host, "claude", "unnamed.txt");
        await panel.BranchFromChangesCommand.ExecuteAsync(null);
        Assert.Contains("no branch was created", Assert.Single(said));
        Assert.Equal("main", await GitAsync(host, "branch", "--format=%(refname:short)"));
    }

    [Theory, InlineData("thread"), InlineData("branch"), InlineData("commit")]
    public async Task What_happens_meanwhile_stops_it(string what)
    {
        await using var host = new TestHost();
        var (panel, said) = await OpenAsync(host, "claude", "slow.txt");
        var run = panel.BranchFromChangesCommand.ExecuteAsync(null);
        await WaitAsync(() => panel.NamingBranch);
        if (what == "thread") await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("claude")));
        else if (what == "branch") await GitAsync(host, "switch", "-c", "elsewhere");
        else { await GitAsync(host, "add", "."); await GitAsync(host, "commit", "-m", "second"); }
        await run;
        Assert.Contains("it was not created", Assert.Single(said));
        Assert.Equal("", await GitAsync(host, "branch", "--list", "feature/*"));
    }
}
