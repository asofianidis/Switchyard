using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class CompareTests
{
    static async Task<(MainViewModel Model, ThreadViewModel[] Threads)> SeveralAsync(TestHost host, string task)
    {
        await host.InitRepoAsync();
        host.Workspace.Settings.LastProviderId = "acp";
        var model = new MainViewModel(host.Workspace);
        model.NewThreadCommand.Execute(null);
        model.Selected!.Draft = task;
        model.LoadAgentOptionsCommand.Execute(model.Selected);
        foreach (var option in model.AgentOptions.DistinctBy(o => o.Provider.Id)) option.Chosen = true;
        model.SendToSeveralCommand.Execute(model.Selected);
        await WaitAsync(() => { model.Flush(); return host.Workspace.Threads.All(t => !t.IsBusy && Said(t).Length > 0); }, 30);
        return (model, [.. model.Projects[0].Threads]);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task One_agent_is_kept_and_the_others_go_away(bool delete)
    {
        await using var host = new TestHost();
        var (model, threads) = await SeveralAsync(host, "edit files");
        Assert.Equal(3, threads.Length);
        Assert.All(threads, t => Assert.Equal("One of 3 agents on this task", t.GroupLabel));
        var kept = threads.Single(t => t.Controller.Record.ProviderId == "acp");
        var losers = threads.Where(t => t != kept).ToList();
        var folders = losers.Select(t => t.Controller.WorkingDirectory).ToList();
        File.WriteAllText(Path.Combine(folders[0], "uncommitted.txt"), "x");

        model.KeepThreadCommand.Execute(kept);
        Assert.Contains(losers[0].Title, model.ConfirmText);
        model.ConfirmOptionChosen = delete;
        await model.ConfirmCommand.ExecuteAsync(null);
        model.Flush();
        Assert.Equal([kept], model.Projects[0].Threads);
        Assert.Same(kept, model.Selected);
        Assert.Null(kept.GroupLabel);
        Assert.Equal(delete ? 1 : 3, host.Workspace.Threads.Count());
        Assert.All(folders, f => Assert.Equal(!delete, Directory.Exists(f)));
        Assert.Equal(delete ? 1 : 3, (await host.Workspace.Git.GetBranchesAsync(host.Project.Path)).Count(b => b.Name.StartsWith("switchyard/")));
        Assert.True(File.Exists(Path.Combine(kept.Controller.WorkingDirectory, "made", "deep", "new.txt")));
    }

    [Fact]
    public async Task Results_are_shown_side_by_side()
    {
        await using var host = new TestHost();
        var (model, threads) = await SeveralAsync(host, "edit files");
        var quiet = threads.Single(t => t.Controller.Record.ProviderId == "codex");
        var folder = quiet.Controller.WorkingDirectory;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "one\nthree\n"); // One agent committed its work, and the project moved on.
        await host.Workspace.Git.CommitAsync(folder, (await host.Workspace.Git.GetStatusAsync(folder)).Files, "work");
        File.WriteAllText(Path.Combine(host.Project.Path, "later.txt"), "x");
        await host.CommitAllAsync("later");

        await model.CompareThreadsCommand.ExecuteAsync(threads[0]);
        var comparison = model.Comparison!;
        Assert.Null(comparison.Problem);
        Assert.Equal(3, comparison.Agents.Count);
        Assert.DoesNotContain(comparison.Files, f => f.Path == "later.txt");
        comparison.SelectedFile = comparison.Files.Single(f => f.Path == "a.txt");
        var agent = comparison.Agents.Single(a => a.Thread == quiet);
        await WaitAsync(() => agent.Diff?.Contains("+three") == true);
        Assert.All(comparison.Agents, a => Assert.True(a.Diff is null != a.DiffNote is null));
        Assert.Equal("Finished", agent.Status);

        comparison.KeepCommand.Execute(agent);
        Assert.Null(model.Comparison);
        Assert.StartsWith($"Keep “{quiet.Title}”", model.ConfirmText);
    }

    [Fact]
    public async Task A_worktree_is_copied_to_the_project_completely_or_not_at_all()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var git = host.Workspace.Git;
        var project = host.Project.Path;
        var thread = host.Thread("acp", worktree: true);
        thread.Send(new Prompt("edit files", []));
        await WaitAsync(() => !thread.IsBusy);
        var folder = thread.WorkingDirectory;
        await git.CommitAsync(folder, (await git.GetStatusAsync(folder)).Files, "by the agent");
        byte[] binary = [0, 1, 2, 255, 254, 10, 13, 10, 0];
        File.WriteAllBytes(Path.Combine(folder, "picture.bin"), binary); // Not committed.
        File.WriteAllBytes(Path.Combine(folder, "latin.txt"), [0xE9, 0x0A]);

        File.WriteAllText(Path.Combine(project, "a.txt"), "my own\n");
        var error = await Assert.ThrowsAsync<GitException>(() => git.CopyChangesAsync(folder, project));
        Assert.Contains("Nothing was copied", error.Message);
        Assert.Equal("my own\n", File.ReadAllText(Path.Combine(project, "a.txt")));
        Assert.False(File.Exists(Path.Combine(project, "picture.bin")));

        File.WriteAllText(Path.Combine(project, "a.txt"), "one\ntwo\n");
        File.WriteAllText(Path.Combine(project, "mine.txt"), "mine\n");
        Assert.Equal(4, await git.CopyChangesAsync(folder, project));
        Assert.Equal("agent\n", File.ReadAllText(Path.Combine(project, "a.txt")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(project, "made", "deep", "new.txt")));
        Assert.Equal(binary, File.ReadAllBytes(Path.Combine(project, "picture.bin")));
        Assert.Equal([0xE9, 0x0A], File.ReadAllBytes(Path.Combine(project, "latin.txt")));
        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(project, "mine.txt")));
        Assert.Equal("first", Assert.Single(await git.GetHistoryAsync(project)).Subject);
    }

    [Fact]
    public void A_conversation_becomes_markdown()
    {
        ThreadEntry Entry(EntryKind kind, string text = "") => new() { Id = Guid.NewGuid().ToString(), Kind = kind, Text = text };
        var tool = Entry(EntryKind.Tool);
        tool.Tool = new ToolCall("1", ToolKind.Execute, "Run `it`") { Detail = "echo `date`", Output = "TOKEN=secret", Status = ToolStatus.Failed };
        var plan = Entry(EntryKind.Plan);
        plan.Plan = [new("first", StepStatus.Completed), new("second", StepStatus.Pending)];
        var text = Transcript.ToMarkdown("My talk", "Claude", [Entry(EntryKind.User, "do it"), Entry(EntryKind.Reasoning, "hmm"), Entry(EntryKind.Assistant, "sure"), tool, plan, Entry(EntryKind.Error, "a\nb"), Entry(EntryKind.User, "thanks")]);
        Assert.StartsWith("# My talk\n\n## You, ", text);
        Assert.Contains("\n## Claude\n\nsure\n\n- Run `it`: `` echo `date` `` (failed)\n\n- [x] first\n- [ ] second\n\n> a\n> b\n\n## You, ", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("hmm", text);
    }
}
