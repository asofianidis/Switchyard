using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class CommitMessageTests
{
    static async Task<string> GitAsync(string path, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, path);
        Assert.True(result.Ok, result.Message);
        return result.Output.Trim();
    }

    static Task WriteAsync(TestHost host, string name, string text) => File.WriteAllTextAsync(Path.Combine(host.Project.Path, name), text);

    static async Task<(RepositoryViewModel Panel, List<string> Said, string Remote)> OpenAsync(TestHost host, string provider = "claude")
    {
        await host.InitRepoAsync();
        var remote = Path.Combine(host.Root, "remote.git");
        await GitAsync(host.Root, "init", "--bare", "-b", "main", remote);
        await GitAsync(host.Project.Path, "remote", "add", "origin", remote);
        var said = new List<string>();
        return (new RepositoryViewModel(host.Workspace, said.Add, (_, _, _) => { }), said, remote);
    }

    [Theory, InlineData("claude"), InlineData("codex"), InlineData("acp")]
    public async Task Every_agent_writes_a_message_for_the_selected_files(string provider)
    {
        await using var host = new TestHost();
        var (panel, said, _) = await OpenAsync(host, provider);
        await WriteAsync(host, "a.txt", "one\n2\n");
        await WriteAsync(host, "b.txt", "new\n");
        await WriteAsync(host, "private.txt", "not this\n");
        var thread = host.Thread(provider);
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, thread));
        panel.Files.Single(f => f.Change.Path == "private.txt").Included = false;
        await panel.GenerateMessageCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal("Change a.txt and b.txt\n\nWith a body.", panel.CommitMessage);
        Assert.Equal(3, panel.Files.Count); // Nothing was committed.
        Assert.Empty(thread.Snapshot().Entries);
        Assert.False(panel.Generating || panel.Working);
    }

    [Fact]
    public async Task One_click_writes_commits_and_pushes()
    {
        await using var host = new TestHost();
        var (panel, said, remote) = await OpenAsync(host);
        await WriteAsync(host, "a.txt", "staged\n");
        await GitAsync(host.Project.Path, "add", "a.txt");
        await WriteAsync(host, "b.txt", "new\n");
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("claude")));
        Assert.Equal("Generate message, commit and push", panel.PushLabel);
        await panel.CommitAndPushCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal("Change a.txt and b.txt\n\nWith a body.", await GitAsync(remote, "log", "-1", "--format=%B", "main"));
        Assert.Equal(("", false), (panel.CommitMessage, panel.HasChanges));

        await WriteAsync(host, "b.txt", "newer\n");
        await panel.RefreshAsync();
        panel.CommitMessage = "Mine";
        Assert.Equal("Commit and push", panel.PushLabel);
        await panel.CommitAndPushCommand.ExecuteAsync(null);
        Assert.Equal("Mine", await GitAsync(remote, "log", "-1", "--format=%B", "main"));
    }

    [Fact]
    public async Task A_failed_agent_commits_nothing()
    {
        await using var host = new TestHost();
        var (panel, said, _) = await OpenAsync(host);
        await WriteAsync(host, "fail.txt", "x\n");
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("claude")));
        await panel.CommitAndPushCommand.ExecuteAsync(null);
        Assert.Equal("limit reached", Assert.Single(said));
        Assert.Equal("first", await GitAsync(host.Project.Path, "log", "-1", "--format=%s"));
        Assert.True(panel.HasChanges);
    }

    [Fact]
    public async Task Typing_or_leaving_meanwhile_loses_nothing_and_commits_nothing()
    {
        await using var host = new TestHost();
        var (panel, said, _) = await OpenAsync(host);
        await WriteAsync(host, "slow.txt", "x\n");
        var (a, b) = (new ThreadViewModel(host.Workspace, host.Thread("claude")), new ThreadViewModel(host.Workspace, host.Thread("claude")));
        await panel.ShowAsync(a);
        var run = panel.CommitAndPushCommand.ExecuteAsync(null);
        await WaitAsync(() => panel.Generating);
        panel.CommitMessage = "typed";
        await run;
        Assert.Equal("typed", panel.CommitMessage);

        panel.CommitMessage = "";
        run = panel.CommitAndPushCommand.ExecuteAsync(null);
        await WaitAsync(() => panel.Generating);
        await panel.ShowAsync(b);
        await run;
        Assert.Equal("", panel.CommitMessage);
        await panel.ShowAsync(a);
        Assert.StartsWith("Change slow.txt", panel.CommitMessage);

        panel.CommitMessage = "";
        run = panel.CommitAndPushCommand.ExecuteAsync(null);
        await WaitAsync(() => panel.Generating);
        await WriteAsync(host, "later.txt", "x\n");
        await panel.RefreshAsync();
        await run;
        Assert.Equal(3, said.Count);
        Assert.Equal("first", await GitAsync(host.Project.Path, "log", "-1", "--format=%s"));
    }

    [Theory, InlineData("codex"), InlineData("acp")]
    public async Task An_agent_that_uses_a_tool_is_not_believed(string provider)
    {
        await using var host = new TestHost();
        var (panel, said, remote) = await OpenAsync(host);
        await WriteAsync(host, "tool.txt", "read the config\n");
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread(provider)));
        await panel.CommitAndPushCommand.ExecuteAsync(null);
        Assert.StartsWith("The agent used a tool", Assert.Single(said));
        Assert.Equal("", panel.CommitMessage);
        Assert.Equal("", await GitAsync(remote, "branch"));
    }

    [Theory, InlineData("edit"), InlineData("lines"), InlineData("branch")]
    public async Task What_changes_meanwhile_is_not_committed(string what)
    {
        await using var host = new TestHost();
        var (panel, said, remote) = await OpenAsync(host);
        await WriteAsync(host, "slow.txt", "x\ny\n");
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("claude")));
        var file = panel.Files.Single();
        var diff = await host.Workspace.Git.GetDiffAsync(host.Project.Path, file.Change);
        if (what == "lines") file.Part = new DiffPart(diff, new HashSet<int> { 1 });
        var run = panel.CommitAndPushCommand.ExecuteAsync(null);
        await WaitAsync(() => panel.Generating);
        if (what == "edit") await WriteAsync(host, "slow.txt", "x\nz\n"); // As long as before, and the panel has not seen it.
        else if (what == "lines") file.Part = null;
        else await GitAsync(host.Project.Path, "switch", "-c", "elsewhere");
        await run;
        Assert.Contains(what == "branch" ? "changed to elsewhere" : "files to commit changed", Assert.Single(said));
        Assert.StartsWith("Change slow.txt", panel.CommitMessage);
        Assert.Equal("first", await GitAsync(host.Project.Path, "log", "-1", "--format=%s"));
        Assert.Equal("", await GitAsync(remote, "branch"));
    }

    [Fact]
    public async Task Huge_diffs_are_not_read_whole()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await WriteAsync(host, "a.txt", string.Concat(Enumerable.Repeat("0123456789\n", 500_000)));
        await WriteAsync(host, "b.txt", string.Concat(Enumerable.Repeat("0123456789\n", 500_000)));
        foreach (var file in (await git.GetStatusAsync(path)).Files) // One tracked, one new.
        {
            Assert.InRange((await git.GetDiffStartAsync(path, file, 8_000)).Length, 8_000, 28_000);
            Assert.True((await git.GetDiffAsync(path, file)).Length > 5_000_000);
        }
    }

    [Fact]
    public async Task Only_chosen_lines_and_not_too_many_are_sent()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, path) = (host.Workspace.Git, host.Project.Path);
        await WriteAsync(host, "a.txt", "ONE\ntwo\nthree\n");
        await WriteAsync(host, "long.txt", string.Concat(Enumerable.Repeat("0123456789\n", 20_000)));
        var files = (await git.GetStatusAsync(path)).Files;
        var diff = await git.GetDiffAsync(path, files[0]);
        var added = Array.IndexOf(DiffPart.Split(diff), "+three");
        var question = await AgentWriter.DescribeCommitAsync(git, path, [(files[0], new DiffPart(diff, new HashSet<int> { added })), (files[1], null)], amend: true);
        Assert.Contains("+three", question);
        Assert.DoesNotContain("ONE", question);
        Assert.Contains("- first", question);
        Assert.Contains("Its message was:\nfirst", question);
        Assert.InRange(question.Length, 8_000, 11_000);
    }

    [Theory, InlineData("Add x", "Add x"), InlineData("```text\r\nAdd x\r\n\r\nBody\r\n```\r\n", "Add x\n\nBody"), InlineData("```", "```"), InlineData("```\n```", "```\n```")]
    public void Code_blocks_are_taken_off(string text, string expected) => Assert.Equal(expected, AgentWriter.Clean(text));
}
