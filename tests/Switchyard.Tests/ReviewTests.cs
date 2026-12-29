using Switchyard.App.Controls;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class ReviewTests
{
    static async Task<string> GitAsync(TestHost host, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, host.Project.Path);
        Assert.True(result.Ok, result.Message);
        return result.Output;
    }

    static async Task<(FileChange File, string Diff)> ChangeAsync(TestHost host, string name)
    {
        var file = (await host.Workspace.Git.GetStatusAsync(host.Project.Path)).Files.Single(f => f.Path == name);
        return (file, await host.Workspace.Git.GetDiffAsync(host.Project.Path, file));
    }

    static DiffPart Pick(string diff, Func<string, bool> wanted) =>
        new(diff, DiffPart.Split(diff).Select((line, i) => (line, i)).Where(l => (l.line.StartsWith('+') || l.line.StartsWith('-')) && wanted(l.line)).Select(l => l.i).ToHashSet());

    [Fact]
    public async Task Only_the_chosen_lines_are_committed()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (git, repo) = (host.Workspace.Git, host.Project.Path);
        await GitAsync(host, "config", "diff.noprefix", "true"); // A setting that changes what a patch looks like.
        string At(string name) => Path.Combine(repo, name);
        File.WriteAllText(At("sub dir é.txt"), string.Concat(Enumerable.Range(1, 30).Select(i => $"line {i}\r\n")));
        await host.CommitAllAsync("start");
        File.WriteAllText(At("sub dir é.txt"), File.ReadAllText(At("sub dir é.txt")).Replace("line 3\r", "early\r").Replace("line 28\r", "late\r"));
        File.WriteAllText(At("new.txt"), "keep\nleave\n");
        File.WriteAllText(At("whole.txt"), "whole\n");
        File.WriteAllText(At("staged.txt"), "staged\n");
        await GitAsync(host, "add", "staged.txt");
        var before = File.ReadAllText(At("sub dir é.txt"));

        var (file, diff) = await ChangeAsync(host, "sub dir é.txt");
        var (added, addedDiff) = await ChangeAsync(host, "new.txt");
        var (whole, _) = await ChangeAsync(host, "whole.txt");
        await git.CommitPartsAsync(repo, [whole], [(file, Pick(diff, l => l.Contains("line 3\r") || l.Contains("early"))), (added, Pick(addedDiff, l => l.Contains("keep")))], "part");

        var committed = await GitAsync(host, "show", "HEAD:sub dir é.txt");
        Assert.Contains("early", committed);
        Assert.Contains("line 28", committed);
        Assert.DoesNotContain("late", committed);
        Assert.Equal("keep\n", await GitAsync(host, "show", "HEAD:new.txt"));
        Assert.Equal("whole\n", await GitAsync(host, "show", "HEAD:whole.txt"));
        Assert.Equal(before, File.ReadAllText(At("sub dir é.txt")));
        Assert.Equal("staged.txt", (await GitAsync(host, "diff", "--cached", "--name-only")).Trim()); // Still staged, and nothing else is.
        Assert.Equal(["new.txt", "staged.txt", "sub dir é.txt"], (await git.GetStatusAsync(repo)).Files.Select(f => f.Path).Order(StringComparer.Ordinal));

        var (rest, restDiff) = await ChangeAsync(host, "sub dir é.txt");
        File.AppendAllText(At("sub dir é.txt"), "more\r\n");
        var head = await GitAsync(host, "rev-parse", "HEAD");
        var error = await Assert.ThrowsAsync<GitException>(() => git.CommitPartsAsync(repo, [], [(rest, Pick(restDiff, _ => true))], "stale"));
        Assert.Contains("has changed since", error.Message);
        Assert.Equal(head, await GitAsync(host, "rev-parse", "HEAD"));
    }

    [Fact]
    public Task Any_choice_of_lines_makes_a_patch_that_git_accepts() => Task.WhenAll(Enumerable.Range(0, 5).Select(async seed =>
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var random = new Random(seed);
        var file = Path.Combine(host.Project.Path, "r.txt");
        for (var round = 0; round < 5; round++)
        {
            var old = Enumerable.Range(0, random.Next(0, 40)).Select(i => $"{round}.{i}").ToList();
            File.WriteAllText(file, string.Concat(old.Select(l => l + "\n")) + "end\n"); // Never empty, so there is always a file to change.
            await host.CommitAllAsync($"old {round}");
            var now = old.SelectMany(l => random.Next(5) switch { 0 => [], 1 => [$"{l} changed"], 2 => [l, $"after {l}"], _ => (string[])[l] }).ToList();
            now.Insert(random.Next(now.Count + 1), "always");
            File.WriteAllText(file, string.Concat(now.Select(l => l + "\n")) + "end\n");
            var (change, diff) = await ChangeAsync(host, "r.txt");
            var lines = DiffPart.Split(diff);
            var part = Pick(diff, _ => random.Next(2) == 0);
            if (part.Lines.Count == 0) part = Pick(diff, _ => true);
            await host.Workspace.Git.CommitPartsAsync(host.Project.Path, [], [(change, part)], $"part {round}");

            // The old file with the chosen removals gone, and the chosen additions present.
            var expected = old.Append("end").Except(part.Lines.Where(i => lines[i][0] == '-').Select(i => lines[i][1..])).Concat(part.Lines.Where(i => lines[i][0] == '+').Select(i => lines[i][1..])).Order();
            Assert.Equal(expected, (await GitAsync(host, "show", "HEAD:r.txt")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order());
        }
    }));

    [Fact]
    public async Task A_missing_last_line_break_is_handled_or_refused()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var file = Path.Combine(host.Project.Path, "n.txt");
        File.WriteAllText(file, "a\nb");
        await host.CommitAllAsync("no break");
        File.WriteAllText(file, "A\nb\nc");
        var (change, diff) = await ChangeAsync(host, "n.txt");
        await Assert.ThrowsAsync<GitException>(() => host.Workspace.Git.CommitPartsAsync(host.Project.Path, [], [(change, Pick(diff, l => l == "+c"))], "x"));
        await host.Workspace.Git.CommitPartsAsync(host.Project.Path, [], [(change, Pick(diff, l => l is "-a" or "+A"))], "first line");
        Assert.Equal("A\nb", await GitAsync(host, "show", "HEAD:n.txt"));
    }

    [Fact]
    public async Task A_line_replaced_next_to_another_change_keeps_its_place()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var file = Path.Combine(host.Project.Path, "p.txt");
        File.WriteAllText(file, "a\nb\nc\nd\n");
        await host.CommitAllAsync("start");
        File.WriteAllText(file, "a\nB\nC\nd\n");
        var (change, diff) = await ChangeAsync(host, "p.txt");
        await host.Workspace.Git.CommitPartsAsync(host.Project.Path, [], [(change, Pick(diff, l => l is "-b" or "+B"))], "b only");
        Assert.Equal("a\nB\nc\nd\n", await GitAsync(host, "show", "HEAD:p.txt"));
    }

    static string Tokens(string name, string code)
    {
        var inBlock = false;
        return string.Join(' ', code.Split('\n').SelectMany(l => Highlighter.For(name)!.Scan(l, ref inBlock).Select(t => $"{t.Kind.ToString()[0]}:{l.Substring(t.Start, t.Length)}")));
    }

    [Theory]
    [InlineData("a.cs", "var url = \"http://x\"; // done 1", "K:var S:\"http://x\" C:// done 1")]
    [InlineData("js", "a /* one\ntwo */ return 1.5", "C:/* one C:two */ K:return N:1.5")]
    [InlineData("x.py", "if a: print('it\\'s') # don't", "K:if S:'it\\'s' C:# don't")]
    [InlineData("sh", "echo $# it's # note", "C:# note")]
    [InlineData("q.sql", "SELECT 1 -- all", "K:SELECT N:1 C:-- all")]
    [InlineData("v.axaml", "<A B=\"c\" /> <!-- d", "S:\"c\" C:<!-- d")]
    public void Code_is_coloured(string name, string code, string expected) => Assert.Equal(expected, Tokens(name, code));

    [Fact]
    public void Unknown_languages_stay_plain() => Assert.Null(Highlighter.For("notes.txt") ?? Highlighter.For("") ?? Highlighter.For(null));

    [Theory, InlineData("echo ready > setup.txt", ToolStatus.Completed), InlineData("echo \"quoted text\" && exit 3", ToolStatus.Failed)]
    public async Task A_new_worktree_is_set_up_before_the_agent_starts(string command, ToolStatus expected)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        host.Workspace.SetSetupCommand(host.Project, command);
        await host.ReopenAsync(); // The command is remembered.
        var thread = host.Thread("acp", worktree: true);
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        var entries = thread.Snapshot().Entries;
        var setup = entries.Single(e => e.Kind == EntryKind.Tool);
        Assert.Equal(expected, setup.Tool!.Status);
        Assert.True(entries.ToList().IndexOf(setup) < entries.ToList().FindIndex(e => e.Kind == EntryKind.Assistant));
        if (expected == ToolStatus.Failed) { Assert.Contains("quoted text", setup.Tool.Output); Assert.Contains("exit code 3", setup.Tool.Output); }
        else { Assert.True(File.Exists(Path.Combine(thread.WorkingDirectory, "setup.txt"))); Assert.False(File.Exists(Path.Combine(host.Project.Path, "setup.txt"))); }
        Assert.Contains("hello", Said(thread));
        Assert.Equal(expected == ToolStatus.Failed, Said(thread).Contains("setup command failed") && Said(thread).Contains("quoted text")); // The agent repeats what it was told.
        Assert.Equal("hello", entries.First(e => e.Kind == EntryKind.User).Text);
        thread.Send(new Prompt("again", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Single(thread.Snapshot().Entries, e => e.Kind == EntryKind.Tool);
    }

    [Fact]
    public async Task Stopping_ends_the_setup()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        host.Workspace.SetSetupCommand(host.Project, OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1" : "sleep 60");
        var thread = host.Thread("acp", worktree: true);
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => thread.Snapshot().Entries.Any(e => e.Kind == EntryKind.Tool));
        await thread.StopAsync();
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(ToolStatus.Cancelled, thread.Snapshot().Entries.Single(e => e.Kind == EntryKind.Tool).Tool!.Status);
        Assert.Equal("", Said(thread));
    }
}
