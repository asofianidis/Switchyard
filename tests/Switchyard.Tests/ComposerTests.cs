using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class ComposerTests
{
    static async Task<RequestViewModel> AskedAsync(ThreadViewModel view)
    {
        await WaitAsync(() => view.Controller.Status == ThreadStatus.NeedsInput);
        view.Sync(true);
        return view.Requests[0];
    }

    [Theory, InlineData("claude", "echo: image only"), InlineData("codex", "echo: 1 image"), InlineData("acp", "echo: Attached image: ")]
    public async Task An_image_can_be_sent_alone_and_stays_in_the_transcript(string provider, string expected)
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread(provider));
        Assert.False(view.SendCommand.CanExecute(null));
        view.AttachNew(path => File.WriteAllBytes(path, [1, 2, 3]));
        var image = view.Attachments[0].Path;
        Assert.True(view.SendCommand.CanExecute(null));
        view.SendCommand.Execute(null);
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.StartsWith(expected, Said(view.Controller));
        Assert.Equal("Image", view.Controller.Record.Title);

        await host.ReopenAsync();
        var thread = Assert.Single(host.Workspace.Threads);
        Assert.Equal([image], thread.Snapshot().Entries[0].Images);
        Assert.True(File.Exists(image));
        await host.Workspace.DeleteThreadAsync(thread);
        Assert.False(File.Exists(image));
    }

    [Fact]
    public async Task A_note_reaches_claude_with_the_denial()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("claude", PermissionMode.Plan));
        view.Controller.Send(new Prompt("plan", []));
        var request = await AskedAsync(view);
        request.Note = " use the old API ";
        await request.ChooseCommand.ExecuteAsync(request.Choices.Single(c => c.Choice.Kind == ChoiceKind.Deny));
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Contains("said:\nuse the old API", Said(view.Controller));
        Assert.Equal(["plan", "use the old API"], view.Controller.Snapshot().Entries.Where(e => e.Kind == EntryKind.User).Select(e => e.Text));
    }

    [Theory, InlineData("acp", ChoiceKind.Deny), InlineData("codex", ChoiceKind.Deny), InlineData("acp", ChoiceKind.Allow)]
    public async Task Otherwise_a_note_follows_as_a_message(string provider, ChoiceKind kind)
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread(provider));
        view.Controller.Send(new Prompt("write", []));
        var request = await AskedAsync(view);
        request.Note = "note";
        await request.ChooseCommand.ExecuteAsync(request.Choices.First(c => c.Choice.Kind == kind));
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.EndsWith("echo: note", Said(view.Controller));
    }

    [Fact]
    public async Task A_note_for_a_withdrawn_request_becomes_a_draft()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("acp"));
        view.Controller.Send(new Prompt("write", []));
        (await AskedAsync(view)).Note = "half a thought";
        await view.Controller.StopAsync();
        view.Sync(true);
        Assert.Empty(view.Requests);
        Assert.Equal("half a thought", view.Draft);
    }

    [Fact]
    public async Task Forms_from_mcp_servers_are_shown_and_checked()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("codex"));
        view.Controller.Send(new Prompt("form", []));
        var request = await AskedAsync(view);
        Assert.Equal("tracker: Details", request.Heading);
        QuestionViewModel Field(string id) => request.Questions.Single(q => q.Question.Id == id);
        void Pick(string id, string label) => Field(id).PickCommand.Execute(Field(id).Options.Single(o => o.Option.Label == label));

        await request.SubmitCommand.ExecuteAsync(null);
        Assert.StartsWith("Answer every question", request.Problem);
        Field("count").Other = "three";
        Pick("size", "Large");
        await request.SubmitCommand.ExecuteAsync(null);
        Assert.Contains("whole number", request.Problem);
        Field("count").Other = "3";
        Pick("urgent", "No");
        Pick("tags", "a");
        Pick("tags", "c");
        await request.SubmitCommand.ExecuteAsync(null);
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Equal("""{"action":"accept","content":{"count":3,"urgent":false,"size":"l","tags":["a","c"]}}""", Said(view.Controller));

        view.Controller.Send(new Prompt("form", []));
        await (await AskedAsync(view)).SkipCommand.ExecuteAsync(null);
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.EndsWith("""{"action":"decline","content":null}""", Said(view.Controller));

        view.Controller.Send(new Prompt("link", []));
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Contains(view.Controller.Snapshot().Entries, e => e.Kind == EntryKind.Notice && e.Text.Contains("https://example.com/x"));
    }

    [Fact]
    public void Commands_split_like_a_shell_and_join_back()
    {
        Assert.Equal(["my tool", "--name", "a b", "", @"C:\x"], CommandLine.Split("""  "my tool" --name 'a b' "" C:\x """));
        Assert.Null(CommandLine.Split("tool \"open"));
        string[] words = ["/a b/tool", "", "say \"hi\"", "it's", "both \" and '", "plain"];
        Assert.Equal(words, CommandLine.Split(CommandLine.Join(words)));
    }

    [Fact]
    public async Task Custom_agents_can_be_changed_and_removed()
    {
        await using var host = new TestHost();
        var workspace = host.Workspace;
        workspace.AddCustomAgent("Mine", "missing-tool", []);
        var id = workspace.Settings.CustomAgents[0].Id;
        var thread = host.Thread(id);
        thread.Send(new Prompt("one", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(ThreadStatus.Failed, thread.Status);

        await workspace.UpdateCustomAgentAsync(id, "Better", FakeAgent, ["acp"]);
        Assert.Equal("Better", workspace.Catalog.Get(id).Info.Name);
        thread.Send(new Prompt("two", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.EndsWith("two", Said(thread));

        await workspace.RemoveCustomAgentAsync(id);
        Assert.DoesNotContain(workspace.Catalog.Drivers, d => d.Info.Id == id);
        var view = new ThreadViewModel(workspace, thread);
        Assert.Null(view.Provider);
        thread.Send(new Prompt("three", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Contains("no longer configured", thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.Error).Text);
    }

    [Fact]
    public async Task Limits_show_when_they_reset_and_costs_are_estimates()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        var later = DateTimeOffset.Now.AddDays(3);
        thread.Record.Usage = new TokenUsage(50, 100, 1.234m);
        host.Workspace.ReportLimits("claude", [new("5-hour", 0.4, DateTimeOffset.Now.AddHours(2)), new("Weekly", 0.9, DateTimeOffset.Now.AddMinutes(-1)), new("Monthly", 0.1, later)]);
        var view = new ThreadViewModel(host.Workspace, thread);
        Assert.Contains(", resets ", view.LimitsLabel);
        Assert.EndsWith($"resets {later.LocalDateTime:ddd} {later.LocalDateTime:t}", view.LimitsLabel);
        Assert.DoesNotContain("Weekly", view.LimitsLabel); // It has reset since.
        Assert.Equal("about $1.23 at API prices", view.CostLabel);
    }
}
