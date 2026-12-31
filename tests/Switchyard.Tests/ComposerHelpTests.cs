using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class ComposerHelpTests
{
    [Theory]
    [InlineData("/com", 4, 0, "com", true)]
    [InlineData("/", 1, 0, "", true)]
    [InlineData("look at @src/a now", 14, 8, "src/a", false)]
    [InlineData("look at @src/a now", 11, 8, "sr", false)]
    [InlineData("run /com", 8, -1, "", false)]
    [InlineData("mail me@example.com", 19, -1, "", false)]
    [InlineData("/compact and", 12, -1, "", false)]
    public void Tokens_are_found_at_the_caret(string text, int caret, int start, string query, bool command) =>
        Assert.Equal(start < 0 ? null : new CompletionToken(start, query, command), Completion.At(text, caret));

    [Fact]
    public async Task Saved_prompts_are_kept_and_found_with_a_slash()
    {
        await using var host = new TestHost();
        string? problem = null;
        var prompts = new PromptsViewModel(host.Workspace, p => problem = p);
        void Save(string name, string text) { (prompts.Name, prompts.Text) = (name, text); prompts.SaveCommand.Execute(null); }
        prompts.AddCommand.Execute(null);
        Save("Review it", "Look for bugs.\nThen fix them.");
        Save("review  IT", "Again");
        Assert.Contains("already has that name", problem);
        prompts.CancelCommand.Execute(null);
        prompts.EditCommand.Execute(Assert.Single(prompts.Prompts));
        Save("Review it", "Look for bugs."); // Its own name is not taken.
        Assert.Equal(new SavedPrompt("Review it", "Look for bugs."), Assert.Single(host.Workspace.Store.LoadSettings().Prompts));

        host.Workspace.Settings.CommandCache[$"acp/{host.Project.Id}"] = [new("review", "The agent's own")];
        var thread = new ThreadViewModel(host.Workspace, host.Thread("acp")) { Draft = "/rev" };
        await thread.SuggestAsync(thread.Draft, 4, loadCommands: false);
        Assert.Equal(["/review", "/review-it"], thread.Suggestions.Select(s => s.Text));
        Assert.Equal("Look for bugs. ".Length, thread.Accept(thread.Suggestions[1]));
        Assert.Equal("Look for bugs. ", thread.Draft);
        prompts.RemoveCommand.Execute(prompts.Prompts[0]);
        Assert.Empty(host.Workspace.GetPrompts());
    }

    [Fact]
    public void Files_with_a_matching_name_come_first()
    {
        string[] files = ["model/readme.md", "src/deep/Model.cs", "src/MyModel.cs", "Model.cs", "a b/other.txt"];
        Assert.Equal(["@Model.cs", "@src/deep/Model.cs", "@src/MyModel.cs", "@model/readme.md"], Completion.Files(files, "model").Select(s => s.Text));
        Assert.Equal(["@\"a b/other.txt\""], Completion.Files(files, "other").Select(s => s.Text));
    }

    [Theory]
    [InlineData("acp", "/review")]
    [InlineData("claude", "/compact")]
    public async Task Commands_come_from_the_agent_and_are_remembered(string provider, string expected)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        await host.ReopenAsync();
        var view = new ThreadViewModel(host.Workspace, host.Thread(provider)) { Draft = "/" };
        await view.SuggestAsync("/", 1);
        Assert.Equal([expected], view.Suggestions.Select(s => s.Text));
        Assert.Equal(expected.Length + 1, view.Accept(view.Suggestions[0]));
        Assert.Equal(expected + " ", view.Draft);
        Assert.Empty(view.Suggestions);
    }

    [Theory]
    [InlineData("claude", "/compact")]
    [InlineData("codex", "/compact /review /tidy")]
    public async Task Commands_are_known_before_the_first_message(string provider, string expected)
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread(provider)) { Draft = "/" };
        await view.SuggestAsync("/", 1);
        await WaitAsync(() => view.Suggestions.Count > 0);
        Assert.Equal(expected, string.Join(' ', view.Suggestions.Select(s => s.Text)));
        Assert.Empty(view.Controller.Snapshot().Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_agent_brings_its_own_commands_before_the_first_message(bool known)
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("claude")) { Draft = "/" };
        view.LoadChoices();
        await view.SuggestAsync("/", 1);
        if (known) await WaitAsync(() => view.Suggestions.Count > 0); // Otherwise the first agent is still being asked.
        async Task Switch(string provider, string expected)
        {
            view.Provider = view.Providers.First(p => p.Id == provider);
            await WaitAsync(() => string.Join(' ', view.Suggestions.Select(s => s.Text)) == expected, 20);
        }
        await Switch("codex", "/compact /review /tidy");
        await Switch("claude", "/compact");
        Assert.Empty(view.Controller.Snapshot().Entries);
    }

    [Fact]
    public async Task Sending_right_after_a_switch_leaves_no_commands_on_offer()
    {
        await using var host = new TestHost();
        host.Workspace.Settings.CommandCache[$"claude/{host.Project.Id}"] = [new("compact", null)];
        host.Workspace.Settings.CommandCache[$"codex/{host.Project.Id}"] = [new("review", null)];
        var view = new ThreadViewModel(host.Workspace, host.Thread("claude")) { Draft = "/rev" };
        view.LoadChoices();
        await view.SuggestAsync("/rev", 4);
        Assert.Empty(view.Suggestions);
        view.Provider = view.Providers.First(p => p.Id == "codex");
        Assert.Equal("/review", Assert.Single(view.Suggestions).Text);
        view.SendCommand.Execute(null);
        Assert.Empty(view.Suggestions);
        await WaitAsync(() => !view.Controller.IsBusy);
    }

    [Fact]
    public async Task Codex_commands_become_its_own_requests()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        async Task<string> Ask(string text)
        {
            var before = thread.Snapshot().Entries.Count;
            thread.Send(new Prompt(text, []));
            await WaitAsync(() => !thread.IsBusy);
            return string.Join('|', thread.Snapshot().Entries.Skip(before + 1).Select(e => e.Text));
        }
        await Ask("hello");
        await WaitAsync(() => host.Workspace.GetCommands("codex", host.Project.Id).Count == 3);
        Assert.Contains("compacted", await Ask("/compact"));
        Assert.Contains("uncommittedChanges", await Ask("/review"));
        Assert.Contains("only the tests", await Ask("/review only the tests"));
        Assert.Equal("""{"type":"text","text":"$tidy the docs"} {"type":"skill","name":"tidy","path":"/skills/tidy/SKILL.md"}""", await Ask("/tidy the docs"));
        Assert.Equal("echo: /unknown thing", await Ask("/unknown thing"));
    }

    [Fact]
    public async Task Files_leave_out_ignored_ones_and_fit_into_the_text()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        File.WriteAllText(Path.Combine(host.Project.Path, ".gitignore"), "secret*\n");
        File.WriteAllText(Path.Combine(host.Project.Path, "secret-a.txt"), "");
        File.WriteAllText(Path.Combine(host.Project.Path, "new-a.txt"), "");
        var view = new ThreadViewModel(host.Workspace, host.Thread("acp")) { Draft = "see @a.t please" };
        await view.SuggestAsync(view.Draft, 8);
        Assert.Equal(["@a.txt", "@new-a.txt"], view.Suggestions.Select(s => s.Text));
        Assert.Equal(11, view.Accept(view.Suggestions[0]));
        Assert.Equal("see @a.txt please", view.Draft);
    }

    [Fact]
    public async Task A_failed_turn_can_be_tried_again()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        var view = new ThreadViewModel(host.Workspace, thread);
        thread.Send(new Prompt("crash", []));
        await WaitAsync(() => !thread.IsBusy);
        view.Sync(true);
        Assert.True(view.CanRetry);
        view.RetryCommand.Execute(null);
        view.Sync(true);
        Assert.False(view.CanRetry);
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(["crash", "crash"], thread.Snapshot().Entries.Where(e => e.Kind == EntryKind.User).Select(e => e.Text));
    }

    [Fact]
    public async Task A_fork_has_the_earlier_conversation_and_leaves_the_original_alone()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        thread.Send(new Prompt("first", []));
        await WaitAsync(() => !thread.IsBusy);
        var image = host.Workspace.Store.NewImagePath(thread.Record.Id);
        File.WriteAllBytes(image, [1]);
        thread.Send(new Prompt("second", [image]));
        await WaitAsync(() => !thread.IsBusy);
        var before = thread.Snapshot().Entries.Count;

        var fork = host.Workspace.Fork(thread, thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.User));
        Assert.Equal("second", fork.Record.Draft);
        Assert.Equal(["first", "echo: first"], fork.Snapshot().Entries.Select(e => e.Text));
        await host.Workspace.DeleteThreadAsync(thread);
        Assert.True(File.Exists(Assert.Single(fork.Record.DraftImages)));
        fork.Send(new Prompt("changed", []));
        await WaitAsync(() => !fork.IsBusy);
        Assert.Contains("User:\nfirst", Said(fork));
        Assert.DoesNotContain("second", Said(fork));
        Assert.Equal(before, thread.Snapshot().Entries.Count);
    }

    [Fact]
    public async Task One_task_goes_to_several_agents_in_their_own_worktrees()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        host.Thread("acp");
        var model = new MainViewModel(host.Workspace);
        var first = model.Selected!;
        first.Draft = "do it";
        model.LoadAgentOptionsCommand.Execute(first);
        Assert.Single(model.AgentOptions, o => o.Chosen);
        model.SendToSeveralCommand.Execute(first);
        Assert.Contains("two to", model.Message);
        Assert.Single(host.Workspace.Threads);

        var others = model.AgentOptions.Where(o => !o.Chosen).DistinctBy(o => o.Provider.Id).ToList();
        foreach (var option in others) option.Chosen = true;
        var chosen = model.AgentOptions.Count(o => o.Chosen);
        model.SendToSeveralCommand.Execute(first);
        await WaitAsync(() => host.Workspace.Threads.All(t => !t.IsBusy), 30);
        Assert.Equal(chosen, host.Workspace.Threads.Count());
        Assert.Equal(chosen, model.Panes.Count);
        Assert.Same(first, model.Selected);
        Assert.All(host.Workspace.Threads, t => { Assert.Contains("do it", Said(t)); Assert.NotNull(t.Record.WorktreePath); });
        Assert.Equal(chosen, host.Workspace.Threads.Select(t => t.Record.WorktreePath).Distinct().Count());
        Assert.Equal(chosen, host.Workspace.Threads.Select(t => t.Record.ProviderId).Distinct().Count());
    }
}
