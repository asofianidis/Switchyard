using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class TextModelTests
{
    const string Long = "Please look at why the sidebar jumps around when a thread finishes";

    static async Task GitAsync(string path, params string[] args) => Assert.True((await ProcessRunner.RunAsync("git", args, path)).Ok);

    static async Task SendAsync(ThreadController thread, string text)
    {
        thread.Send(new Prompt(text, []));
        await WaitAsync(() => !thread.IsBusy);
    }

    /// <summary>A branch with a commit that the default branch on the remote does not have.</summary>
    static async Task<RepositoryViewModel> OnBranchAsync(TestHost host, List<string> said, string file = "b.txt")
    {
        await host.InitRepoAsync();
        var remote = Path.Combine(host.Root, "remote.git");
        await GitAsync(host.Root, "init", "--bare", "-b", "main", remote);
        await GitAsync(host.Project.Path, "remote", "add", "origin", remote);
        await GitAsync(host.Project.Path, "push", "-u", "origin", "main");
        await GitAsync(host.Project.Path, "switch", "-c", "work");
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, file), "new\n");
        await host.CommitAllAsync("second");
        host.Workspace.GitHub = new GitHubService((_, args, _) => Task.FromResult(args.Contains("view") ? new ProcessResult(1, "", "no pull requests found") : new ProcessResult(0, "[]", "")));
        return new RepositoryViewModel(host.Workspace, said.Add, (_, _, _) => { });
    }

    [Theory, InlineData("claude"), InlineData("codex"), InlineData("acp")]
    public async Task The_chosen_model_names_threads(string writer)
    {
        await using var host = new TestHost();
        host.Workspace.SetTextModel(writer, null);
        var thread = host.Thread(writer == "acp" ? "codex" : "acp");
        await SendAsync(thread, Long);
        await WaitAsync(() => thread.Record.Title == "Written title");
        Assert.Null(thread.Record.AutoTitle); // So the thread's own agent does not replace it.
    }

    [Fact]
    public async Task Without_a_written_title_the_first_words_stay()
    {
        await using var host = new TestHost();
        host.Workspace.SetTextModel("codex", null);
        var thread = host.Thread("acp");
        await SendAsync(thread, Long + ", no title please");
        await Task.Delay(1500);
        Assert.StartsWith("Please look at why", thread.Record.Title);
        Assert.NotNull(thread.Record.AutoTitle);
    }

    [Fact]
    public async Task The_chosen_model_writes_commit_messages()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, "fail.txt"), "x\n");
        var files = (await host.Workspace.Git.GetStatusAsync(host.Project.Path)).Files.Select(f => (f, (DiffPart?)null)).ToList();
        Task<string> WriteAsync(string agent) => host.Workspace.WriteCommitMessageAsync(host.Thread(agent).Record, host.Project.Path, files);
        // Only the fake Claude fails on this file, which shows who was asked.
        await Assert.ThrowsAsync<AgentException>(() => WriteAsync("claude"));
        host.Workspace.SetTextModel("codex", null);
        Assert.StartsWith("Change fail.txt", await WriteAsync("claude"));
        host.Workspace.SetTextModel("claude", "haiku");
        await Assert.ThrowsAsync<AgentException>(() => WriteAsync("codex"));
        // Turned off, it is not used, and the choice is kept.
        host.Workspace.Settings.For("claude").Enabled = false;
        Assert.StartsWith("Change fail.txt", await WriteAsync("codex"));
        Assert.Equal("claude", host.Workspace.Settings.TextProviderId);
    }

    [Theory, InlineData(null), InlineData("claude"), InlineData("codex")]
    public async Task A_pull_request_is_described_from_its_commits(string? writer)
    {
        await using var host = new TestHost();
        var said = new List<string>();
        var panel = await OnBranchAsync(host, said);
        host.Workspace.SetTextModel(writer, null);
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, "uncommitted.txt"), "x\n");
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("acp")));
        Assert.Equal("second", panel.NewTitle);
        await panel.DescribePullRequestCommand.ExecuteAsync(null);
        Assert.Empty(said);
        Assert.Equal(("Change b.txt", "With a description."), (panel.NewTitle, panel.NewBody));
    }

    [Fact]
    public async Task What_was_typed_meanwhile_stays_and_another_thread_is_left_alone()
    {
        await using var host = new TestHost();
        var said = new List<string>();
        var panel = await OnBranchAsync(host, said);
        var (a, b) = (new ThreadViewModel(host.Workspace, host.Thread("acp")), new ThreadViewModel(host.Workspace, host.Thread("acp")));
        await panel.ShowAsync(a);
        var run = panel.DescribePullRequestCommand.ExecuteAsync(null);
        panel.NewTitle = "typed";
        await run;
        Assert.Equal("typed", panel.NewTitle);
        Assert.Contains("yours were kept", Assert.Single(said));

        run = panel.DescribePullRequestCommand.ExecuteAsync(null);
        await panel.ShowAsync(b);
        await run;
        Assert.Equal("second", panel.NewTitle);
        await panel.ShowAsync(a);
        Assert.Equal("Change b.txt", panel.NewTitle);
    }

    [Fact]
    public async Task Going_away_and_back_does_not_lose_what_was_written()
    {
        await using var host = new TestHost();
        var said = new List<string>();
        var panel = await OnBranchAsync(host, said, "slow.txt");
        var (a, b) = (new ThreadViewModel(host.Workspace, host.Thread("acp")), new ThreadViewModel(host.Workspace, host.Thread("acp")));
        await panel.ShowAsync(a);
        var run = panel.DescribePullRequestCommand.ExecuteAsync(null);
        await panel.ShowAsync(b);
        var answer = new TaskCompletionSource<ProcessResult>();
        host.Workspace.GitHub = new GitHubService((_, _, _) => answer.Task); // Slower than the agent.
        var back = panel.ShowAsync(a);
        Assert.Equal("", panel.NewTitle);
        await WaitAsync(() => !panel.Describing);
        Assert.Equal(("Change slow.txt", "With a description."), (panel.NewTitle, panel.NewBody));
        Assert.Empty(said);
        answer.SetResult(new ProcessResult(1, "", "offline"));
        await Task.WhenAll(run, back);
    }

    [Fact]
    public async Task A_title_alone_leaves_the_description()
    {
        await using var host = new TestHost();
        var said = new List<string>();
        var panel = await OnBranchAsync(host, said, "short.txt");
        await panel.ShowAsync(new ThreadViewModel(host.Workspace, host.Thread("acp")));
        panel.NewBody = "typed";
        await panel.DescribePullRequestCommand.ExecuteAsync(null);
        Assert.Equal(("Change short.txt", "typed"), (panel.NewTitle, panel.NewBody));
        Assert.StartsWith("Only a title", Assert.Single(said));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_title_is_not_written_for_a_thread_that_is_gone(bool delete)
    {
        await using var host = new TestHost();
        host.Workspace.SetTextModel("claude", null);
        var thread = host.Thread("acp");
        var file = Path.Combine(host.Root, "pid");
        thread.Send(new Prompt($"{Long}\nhang: {file}", []));
        await WaitAsync(() => File.Exists(file) && new FileInfo(file).Length > 0);
        using var writer = System.Diagnostics.Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(file)));
        if (delete) await host.Workspace.DeleteThreadAsync(thread);
        else await host.Workspace.DisposeAsync();
        Assert.True(writer.WaitForExit(2000));
    }

    [Fact]
    public async Task New_levels_of_the_same_models_are_shown()
    {
        await using var host = new TestHost();
        host.Workspace.SetTextModel("acp", null);
        var setting = new TextModelViewModel(host.Workspace);
        setting.Sync();
        Assert.Empty(setting.Efforts);
        host.Workspace.ReportModels("acp", [new("default", "Default", ["low", "high"])]);
        setting.Sync();
        Assert.Equal(["low", "high"], setting.Efforts.Select(e => e.Id));
    }

    [Fact]
    public async Task The_choice_is_saved_and_shown_again()
    {
        await using var host = new TestHost();
        var setting = new TextModelViewModel(host.Workspace);
        setting.Sync();
        Assert.Equal((null, false), (setting.Agent!.Id, setting.HasModels));
        Assert.Equal([null, "acp", "codex", "claude"], setting.Agents.Select(a => a.Id));
        setting.Agent = setting.Agents.Single(a => a.Id == "claude");
        Assert.Equal("default", setting.Model!.Id);
        setting.Model = setting.Models.Single(m => m.Id == "haiku");
        Assert.Equal("low", setting.Effort!.Id);
        setting.Effort = setting.Efforts.Single(e => e.Id == "high");
        setting.Model = setting.Models.Single(m => m.Id == "sonnet");
        Assert.Equal("high", setting.Effort!.Id);
        setting.Model = setting.Models.Single(m => m.Id == "haiku");
        await host.ReopenAsync();
        Assert.Equal(("claude", "haiku", "high"), host.Workspace.GetTextModel());

        host.Workspace.Settings.For("claude").Enabled = false;
        setting = new TextModelViewModel(host.Workspace);
        setting.Sync();
        Assert.EndsWith("(not available)", setting.Agent!.Name);
        Assert.Equal(("haiku", "high"), (setting.Model!.Id, setting.Effort!.Id));
        Assert.Null(host.Workspace.GetTextModel());
        setting.Agent = setting.Agents[0];
        Assert.Null(host.Workspace.Settings.TextProviderId);
    }

    [Fact]
    public async Task Only_levels_that_the_model_has_are_offered()
    {
        await using var host = new TestHost();
        host.Workspace.ReportModels("acp", [new("default", "Default", []), new("deep", "Deep", ["medium", "high"]), new("wide", "Wide", ["low", "high"])]);
        host.Workspace.SetTextModel("acp", "deep", "high");
        var setting = new TextModelViewModel(host.Workspace);
        setting.Sync();
        Assert.Equal([null, "medium", "high"], setting.Efforts.Select(e => e.Id));
        Assert.Equal("high", setting.Effort!.Id);
        setting.Model = setting.Models.Single(m => m.Id == "default");
        Assert.Empty(setting.Efforts);
        Assert.Equal(("acp", null, null), host.Workspace.GetTextModel());
        setting.Model = setting.Models.Single(m => m.Id == "wide");
        Assert.Equal(("acp", "wide", "low"), host.Workspace.GetTextModel());
    }

    [Theory, InlineData(null, "low"), InlineData("high", "high"), InlineData("gone", "low")]
    public async Task The_chosen_effort_is_used(string? chosen, string used)
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, "effort.txt"), "x\n");
        var files = (await host.Workspace.Git.GetStatusAsync(host.Project.Path)).Files.Select(f => (f, (DiffPart?)null)).ToList();
        host.Workspace.SetTextModel("claude", null, chosen);
        Assert.Equal($"Effort {used}", await host.Workspace.WriteCommitMessageAsync(host.Thread("acp").Record, host.Project.Path, files));
    }

    [Theory, InlineData("Add x", "Add x", ""), InlineData("# Add x\n\nBody\n\nMore", "Add x", "Body\n\nMore"), InlineData("#12 is fixed\nBody", "#12 is fixed", "Body")]
    public void The_title_is_the_first_line(string text, string title, string body) => Assert.Equal((title, body), AgentWriter.Split(text));
}
