using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class WorktreeNameTests
{
    const string Long = "can you please look at why the sidebar jumps around when a thread finishes";

    static async Task<string> BranchAsync(TestHost host, ThreadController thread, string text)
    {
        thread.Send(new Prompt(text, []));
        await WaitAsync(() => !thread.IsBusy);
        var branch = (await host.Workspace.Git.GetHeadAsync(thread.Record.WorktreePath!)).Branch!;
        Assert.Equal($"switchyard/{Path.GetFileName(thread.Record.WorktreePath)}", branch);
        Assert.EndsWith($"-{thread.Record.Id[..5]}", branch);
        return branch["switchyard/".Length..^6];
    }

    [Theory, InlineData("claude", null), InlineData("codex", null), InlineData("acp", null), InlineData("acp", "claude")]
    public async Task A_model_names_the_worktree(string agent, string? writer)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        host.Workspace.SetTextModel(writer, null);
        var thread = host.Thread(agent, worktree: true);
        Assert.Equal("written-name", await BranchAsync(host, thread, Long));
        Assert.Contains("echo: " + Long, Said(thread)); // The question is no part of the conversation.
    }

    [Theory, InlineData("Fix the login page", "fix-the-login-page"), InlineData(Long + ", no name please", "can-you-please-look-at-why-the-sidebar"), InlineData("修复登录页面", "written-name")]
    public async Task A_short_message_or_a_useless_answer_leaves_the_title(string text, string name)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        Assert.Equal(name, await BranchAsync(host, host.Thread("acp", worktree: true), text));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_slow_model_does_not_hold_up_the_thread(bool stop)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        // Without the stop, it would go on for the whole minute that the agent hangs.
        host.Workspace.BranchNamePatience = stop ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(3);
        // The thread's own title comes from another agent, which would hang as well.
        host.Workspace.SetTextModel("claude", null);
        var thread = host.Thread("acp", worktree: true);
        thread.Record.Title = "The sidebar jumps around when any thread finishes";
        var file = Path.Combine(host.Root, "pid");
        var text = $"{Long}\nhang: {file}";
        if (!stop) { Assert.Equal("the-sidebar-jumps-around-when-any-thread", await BranchAsync(host, thread, text)); return; }
        thread.Send(new Prompt(text, []));
        await WaitAsync(() => File.Exists(file) && new FileInfo(file).Length > 0);
        await thread.StopAsync();
        await WaitAsync(() => !thread.IsBusy, 45); // The worktree is still made, which takes many programs, and Windows can be slow to start them.
        Assert.Equal(TurnOutcome.Interrupted, thread.LastOutcome);
    }

    [Fact]
    public async Task A_thread_deleted_while_it_is_named_leaves_no_worktree()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var thread = host.Thread("claude", worktree: true);
        var file = Path.Combine(host.Root, "pid");
        thread.Send(new Prompt($"{Long}\nhang: {file}", []));
        await WaitAsync(() => File.Exists(file) && new FileInfo(file).Length > 0);
        using var writer = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(file)));
        await host.Workspace.DeleteThreadAsync(thread);
        Assert.True(writer.WaitForExit(2000));
        await Task.Delay(500);
        Assert.Empty(host.Workspace.GetUnusedWorktrees());
        Assert.DoesNotContain(await host.Workspace.Git.GetBranchesAsync(host.Project.Path), b => b.Name.StartsWith("switchyard/"));
    }

    [Theory, InlineData("fix-sidebar", "fix-sidebar"), InlineData("`feat/Fix sidebar`", "fix-sidebar"), InlineData("\"fix_sidebar\"\nBecause it jumps.", "fix-sidebar"),
        InlineData("I would name this branch fix-sidebar, because it jumps", null), InlineData("修复", null)]
    public void Only_a_name_is_taken_from_an_answer(string answer, string? name) => Assert.Equal(name, AgentWriter.BranchFrom(answer));

    [Theory, InlineData("fix/sidebar-flicker", "fix/sidebar-flicker"), InlineData("`feat/Add CSV export`", "feature/add-csv-export"), InlineData("\"chore/update_packages\"\nBecause.", "chore/update-packages"),
        InlineData("sidebar-flicker", null), InlineData("release/sidebar", null), InlineData("fix/", null), InlineData("fix", null)]
    public void A_branch_for_changes_needs_a_kind(string answer, string? name) => Assert.Equal(name, AgentWriter.KindAndBranchFrom(answer));

    [Theory, InlineData("Don't crash on start", "dont-crash-on-start"), InlineData("...", "thread"), InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa b", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Names_keep_whole_words(string text, string name) => Assert.Equal(name, GitService.BranchSlug(text));
}
