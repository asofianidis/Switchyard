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

    [Fact]
    public async Task Other_files_are_named_and_images_attached()
    {
        await using var host = new TestHost();
        var (log, image) = (Path.Combine(host.Root, "build.log"), Path.Combine(host.Root, "p.png"));
        await File.WriteAllTextAsync(log, "x");
        await File.WriteAllBytesAsync(image, [1]);
        var thread = host.Thread("acp");
        thread.Send(new Prompt("look", [log, image]));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Contains(log, Said(thread));
        Assert.DoesNotContain("Attached file, to be read from disk:\n" + image, Said(thread));
        Assert.Equal([log, image], thread.Snapshot().Entries[0].Images);
        Assert.Equal("look", thread.Snapshot().Entries[0].Text);
    }

    [Theory]
    [InlineData("src/a b.cs", null)]
    [InlineData("src/a b.cs:12", 12)]
    [InlineData("src/a b.cs:12:5", 12)]
    [InlineData("src/a b.cs:12-20", 12)]
    [InlineData("src/a b.cs#L3-L9", 3)]
    public void Mentioned_files_are_found(string text, int? line)
    {
        var folder = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "src")).FullName, "a b.cs");
            File.WriteAllText(file, "");
            Assert.Equal(new FileLink(file, line), FileLink.Find(text, folder));
            Assert.Equal(new FileLink(file, line), FileLink.FindTarget(text.Replace(" ", "%20"), folder));
            Assert.Equal(new FileLink(file, 4), FileLink.FindTarget(new Uri(file).AbsoluteUri + "#L4", folder));
            Assert.Null(FileLink.Find("src", folder));
            Assert.Null(FileLink.Find("src/none.cs:1", folder));
            Assert.Null(FileLink.Find("a\nb", folder));
        }
        finally { Directory.Delete(folder, true); }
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
    public async Task A_question_that_the_agent_takes_back_goes_away()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("acp"));
        view.Controller.Send(new Prompt("take back", []));
        await AskedAsync(view);
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Equal((0, "taken back"), (view.Controller.Snapshot().Requests.Count, Said(view.Controller)));

        view.Controller.Send(new Prompt("form", []));
        await AskedAsync(view);
        await view.Controller.StopAsync();
        Assert.Empty(view.Controller.Snapshot().Requests);
        Assert.EndsWith("""{"action":"cancel"}""", Said(view.Controller));
    }

    [Theory, InlineData("codex", "tracker"), InlineData("acp", "Fake")]
    public async Task Forms_from_servers_and_agents_are_shown_and_checked(string agent, string asks)
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread(agent));
        view.Controller.Send(new Prompt("form", []));
        var request = await AskedAsync(view);
        Assert.Equal($"{asks}: Details", request.Heading);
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
        await AllowPageAsync(view);
        Assert.EndsWith("accept", Said(view.Controller));
    }

    static async Task AllowPageAsync(ThreadViewModel view)
    {
        string? opened = null;
        var page = await AskedAsync(view);
        page.OpenPage = address => opened = address;
        Assert.Equal("https://example.com/x", page.Request.Detail); // The whole address, before anything opens.
        Assert.False(page.TakesNote);
        await page.ChooseCommand.ExecuteAsync(page.Choices.Single(c => c.IsPrimary));
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Equal("https://example.com/x", opened);
    }

    [Fact]
    public async Task Claude_relays_forms_and_pages_too()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("claude"));
        view.Controller.Send(new Prompt("form", []));
        var request = await AskedAsync(view);
        Assert.Equal("tracker: Details", request.Heading);
        request.Questions[0].Other = "3";
        await request.SubmitCommand.ExecuteAsync(null);
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Equal("""{"action":"accept","content":{"count":3}}""", Said(view.Controller));

        view.Controller.Send(new Prompt("link", []));
        await AllowPageAsync(view);
        Assert.EndsWith("""{"action":"accept","content":null}""", Said(view.Controller));

        view.Controller.Send(new Prompt("bad link", [])); // Never opened, and not offered either.
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.EndsWith("""{"action":"decline","content":null}""", Said(view.Controller));
        Assert.Contains(view.Controller.Snapshot().Entries, e => e.Kind == EntryKind.Notice && e.Text.Contains("file:///etc/hosts"));
    }

    [Fact]
    public async Task Codex_shows_what_it_wants_to_change()
    {
        await using var host = new TestHost();
        var view = new ThreadViewModel(host.Workspace, host.Thread("codex"));
        view.Controller.Send(new Prompt("patch", []));
        var request = await AskedAsync(view);
        Assert.Equal("Change a.txt", request.Request.Title);
        Assert.Contains("+two", request.Request.Diff);
        await request.ChooseCommand.ExecuteAsync(request.Choices[0]);
        await WaitAsync(() => !view.Controller.IsBusy);
        Assert.Equal("accept", Said(view.Controller));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("\u001b[1;32mok\u001b[0m done", "ok done")]
    [InlineData("\u001b]0;title\u0007a\u001b]8;;https://x.y\u001b\\link\u001b]8;;\u001b\\", "alink")]
    [InlineData("10%\r50%\r100%\nnext\r\nlast\r", "100%\nnext\nlast")]
    [InlineData("cut off \u001b[3", "cut off ")]
    public void Terminal_codes_are_taken_out(string raw, string expected) => Assert.Equal(expected, Ansi.Plain(raw));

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
