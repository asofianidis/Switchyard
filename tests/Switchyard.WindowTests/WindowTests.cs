using Avalonia.Automation;
using Avalonia;
using Avalonia.Headless;
using Switchyard.App.Controls;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Switchyard.Core.Terminal;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Switchyard.App;
using Switchyard.App.ViewModels;
using Switchyard.App.Views;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;

namespace Switchyard.WindowTests;

public class WindowTests
{
    [Fact]
    public Task A_message_is_sent_and_answered() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "an answer");
        Assert.Equal("", w.Thread.Draft);
        Assert.Equal("hello", w.Thread.Title);
        w.Shot("answered");
    });

    [Fact]
    public Task Nothing_covers_the_buttons_of_a_message() => WindowHost.RunAsync(async w =>
    {
        w.Window.Width = 1360; // Leaves the transcript no more room than its margins.
        w.Thread.Controller.Send(new Prompt(string.Join("\n\n", Enumerable.Repeat("hello", 40)), []));
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        var scroller = w.Named<ScrollViewer>("Scroller");
        Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
        foreach (var name in (string[])["Use again", "Copy"])
        {
            var button = w.All<Button>().First(b => (b.Content as string == name || AutomationProperties.GetName(b) == name) && b.FindAncestorOfType<StackPanel>()!.Classes.Contains("actions"));
            button.BringIntoView();
            await w.PumpAsync();
            var bar = scroller.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().First(b => b.Orientation == Avalonia.Layout.Orientation.Vertical && b.FindAncestorOfType<ScrollViewer>() == scroller);
            w.Window.MouseMove(bar.TranslatePoint(new Point(bar.Bounds.Width / 2, 40), w.Window)!.Value); // It is widest under the pointer.
            await w.PumpAsync(600);
            foreach (var (x, y) in new[] { (1, button.Bounds.Height / 2), (button.Bounds.Width - 1, button.Bounds.Height / 2), (button.Bounds.Width / 2, 1), (button.Bounds.Width / 2, button.Bounds.Height - 1) })
            {
                var hit = w.Window.InputHitTest(button.TranslatePoint(new Point(x, y), w.Window)!.Value) as Visual;
                Assert.True(hit == button || hit?.FindAncestorOfType<Button>() == button, $"{hit} covers {name} at {x}, {y}.");
            }
        }
        w.Shot("message-buttons");
    });

    [Fact]
    public Task A_thread_shows_how_long_its_agent_has_been_working() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("slow");
        await w.UntilAsync(() => w.All<TextBlock>().Any(t => t is { Name: "Worked", Text: "2s" }), "two seconds of work");
        w.Shot("working");
        var thread = w.Thread;
        w.Model.NewThreadCommand.Execute(w.Model.Projects[0]);
        await w.UntilAsync(() => w.Thread != thread, "another thread");
        // The list goes on counting for a thread that is not open.
        await w.UntilAsync(() => w.All<TextBlock>().Any(t => t is { Name: "ListedWorked", Text: "4s" }), "four seconds in the sidebar");
        w.Model.InboxSidebar = true;
        await w.PumpAsync();
        Assert.Contains(w.All<TextBlock>(), t => t.Name == "ListedWorked");
        w.Shot("working-inbox");
        await thread.Controller.StopAsync();
        await w.UntilAsync(() => !thread.IsBusy, "the end");
        Assert.DoesNotContain(w.All<TextBlock>(), t => t.Name is "Worked" or "ListedWorked");
    });

    [Fact]
    public Task The_lamp_of_a_working_agent_pulses_in_steps_and_only_while_it_is_seen() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("slow");
        await w.UntilAsync(() => w.All<PulsingLamp>().Any(), "a lamp");
        var lamp = w.All<PulsingLamp>().Single();
        Assert.Equal(7, lamp.Bounds.Width); // It has the look of the other lamps.
        var steps = 0;
        lamp.PropertyChanged += (_, e) => { if (e.Property == Visual.OpacityProperty) steps++; };
        await w.UntilAsync(() => steps >= 3, "a pulse");
        async Task<int> StepsAsync() { steps = 0; await w.PumpAsync(1000); return steps; }
        Assert.InRange(await StepsAsync(), 1, 10); // An animation makes some 60.
        w.Model.ShowSettings = true; // Hides what the lamp is in, not the lamp.
        Assert.Equal(0, await StepsAsync());
        w.Model.ShowSettings = false;
        await w.UntilAsync(() => steps > 0, "a pulse after the settings");
        var parent = (Panel)lamp.Parent!;
        parent.Children.Remove(lamp);
        Assert.Equal(0, await StepsAsync());
        parent.Children.Insert(0, lamp);
        await w.UntilAsync(() => steps > 0, "a pulse once it is back");
        await w.Thread.Controller.StopAsync();
        await w.UntilAsync(() => !w.Thread.IsBusy, "the end");
        Assert.Equal(0, await StepsAsync());
    });

    [Fact]
    public Task New_messages_do_not_move_what_is_being_read_in_a_long_thread() => WindowHost.RunAsync(async w =>
    {
        void Add(int count) { for (var i = 0; i < count; i++) w.Thread.Controller.Record.Entries.Add(new() { Id = $"{w.Thread.Controller.Record.Entries.Count}", Kind = EntryKind.User, Text = "some text" }); w.Thread.Sync(true); }
        Add(100);
        await w.PumpAsync();
        var scroller = w.Named<ScrollViewer>("Scroller");
        double End() => scroller.Extent.Height - scroller.Viewport.Height;
        Add(10);
        await w.PumpAsync();
        Assert.Equal(End(), scroller.Offset.Y, 1.0); // At the end it follows.
        scroller.Offset = scroller.Offset.WithY(End() / 2);
        await w.PumpAsync();
        var read = w.Named<ItemsControl>("Transcript").GetRealizedContainers().First(c => c.TranslatePoint(default, scroller)!.Value.Y >= 0);
        var at = read.TranslatePoint(default, scroller);
        Add(10);
        await w.PumpAsync();
        Assert.Equal(at, read.TranslatePoint(default, scroller));
    });

    [Fact]
    public Task Earlier_messages_go_above_what_is_being_read() => WindowHost.RunAsync(async w =>
    {
        var entries = w.Thread.Controller.Record.Entries;
        void Add(int count) { for (var i = 0; i < count; i++) entries.Add(new() { Id = $"{entries.Count}", Kind = EntryKind.User, Text = "some text" }); }
        Add(100);
        w.Thread.Sync(true);
        await w.PumpAsync();
        var scroller = w.Named<ScrollViewer>("Scroller");
        foreach (var first in (string[])["22", "0"]) // The second time the button goes away, because nothing is left to show.
        {
            scroller.Offset = default;
            await w.PumpAsync();
            var row = w.Named<ItemsControl>("Transcript").ContainerFromIndex(0)!;
            var at = row.TranslatePoint(default, scroller)!.Value;
            Add(2); // New output arrives together with the earlier messages.
            await w.ClickAsync(w.Button("Show earlier messages"));
            Assert.Equal((first, entries[^1]), (w.Thread.Entries[0].Entry.Id, w.Thread.Entries[^1].Entry));
            Assert.Equal(at.Y, row.TranslatePoint(default, scroller)!.Value.Y, 1.0);
        }
        Assert.False(w.Thread.HasEarlier);
        double End() => scroller.Extent.Height - scroller.Viewport.Height;
        scroller.ScrollToEnd();
        await w.PumpAsync();
        Add(5);
        w.Thread.Sync(true);
        await w.PumpAsync();
        Assert.Equal(End(), scroller.Offset.Y, 1.0); // It still follows at the end.
    });

    [Fact]
    public Task What_runs_in_the_background_shows_in_the_thread_and_the_sidebar() => WindowHost.RunAsync(async w =>
    {
        string? Text(string name) => w.All<Border>().FirstOrDefault(b => b.Name == name)?.GetVisualDescendants().OfType<TextBlock>().First().Text;
        await w.SendAsync("background");
        await w.UntilAsync(() => w.Thread is { HasBackground: true, IsBusy: false }, "tasks in the background");
        Assert.Equal(("1 shell", "2 subagents", "1 shell and 2 subagents still running"), (Text("ListedShells"), Text("ListedSubagents"), Text("BackgroundTasks")));
        Assert.Contains(w.All<TextBlock>(), t => t.Text?.StartsWith("1m 1", StringComparison.Ordinal) == true);
        w.Shot("background");
        var thread = w.Thread;
        w.Model.NewThreadCommand.Execute(w.Model.Projects[0]);
        await w.UntilAsync(() => w.Thread != thread, "another thread");
        Assert.Equal((null, "Waiting", "1 shell"), (Text("BackgroundTasks"), thread.StatusLabel, Text("ListedShells")));
        w.Model.Filter = MainViewModel.Filters.Single(f => f.Filter == ThreadFilter.Working);
        Assert.True(thread.IsListed);
        w.Model.InboxSidebar = true;
        await w.PumpAsync();
        Assert.Contains(thread, w.Model.Working.Threads); // Nothing is asked of the user yet.
        w.Shot("background-inbox");
        thread.Controller.Send(new Prompt("background done", []));
        await w.UntilAsync(() => !thread.HasBackground && !thread.IsBusy, "the end of the tasks");
        Assert.Equal((null, null, ""), (Text("ListedShells"), Text("ListedSubagents"), thread.StatusLabel));
        Assert.Contains(thread, w.Model.Waiting.Threads);
    });

    /// <summary>Made-up pull requests, by the folder of their project.</summary>
    static readonly (string Project, string List, int Number, string Title, string Author, double Hours, string More)[] MockPullRequests =
    [
        ("web-shop", "mine", 214, "Add a search box to the product list", "alex-doe", 0.4, """ "reviewDecision":"APPROVED","statusCheckRollup":[{"name":"build","conclusion":"SUCCESS"},{"name":"test","conclusion":"SUCCESS"}] """),
        ("payments-api", "mine", 87, "Retry payments that time out", "alex-doe", 5, """ "reviewDecision":"CHANGES_REQUESTED","statusCheckRollup":[{"name":"build","conclusion":"SUCCESS"},{"name":"test","conclusion":"FAILURE"}] """),
        ("mobile-app", "mine", 42, "Try out the new navigation", "alex-doe", 50, """ "isDraft":true,"mergeable":"CONFLICTING" """),
        ("payments-api", "asked", 91, "Fix rounding of refunds in other currencies", "sam-lee", 1, """ "reviewDecision":"REVIEW_REQUIRED","statusCheckRollup":[{"name":"build","conclusion":"SUCCESS"},{"name":"test","status":"IN_PROGRESS"}] """),
        ("web-shop", "asked", 209, "Show delivery dates in the basket", "robin-k", 26, """ "reviewDecision":"REVIEW_REQUIRED","statusCheckRollup":[{"name":"build","conclusion":"SUCCESS"}] """),
        ("web-shop", "other", 215, "Update the packages", "dana-m", 3, """ "statusCheckRollup":[{"name":"build","conclusion":"SUCCESS"}] """),
        ("mobile-app", "other", 45, "Remember the last open tab", "sam-lee", 8, """ "reviewDecision":"APPROVED","statusCheckRollup":[{"name":"build","conclusion":"SUCCESS"}] """),
        ("payments-api", "other", 79, "Move the logs to a structured format", "robin-k", 120, """ "isDraft":true,"statusCheckRollup":[{"name":"build","conclusion":"FAILURE"}] """),
    ];

    static ProcessResult MockGitHub(string path, IReadOnlyList<string> args)
    {
        if (args is not ["pr", "list", ..]) return new(1, "", "no pull requests found");
        var list = args.Contains("--author") ? "mine" : args.Contains("review-requested:@me") ? "asked" : args.Contains("--head") ? "none" : null;
        var project = Path.GetFileName(path);
        return new(0, $"[{string.Join(',', MockPullRequests.Where(p => p.Project == project && (list is null || p.List == list)).Select(p => $$"""{"number":{{p.Number}},"title":"{{p.Title}}","url":"https://github.com/example/{{project}}/pull/{{p.Number}}","state":"OPEN","headRefName":"feature","baseRefName":"main","author":{"login":"{{p.Author}}"},"updatedAt":"{{DateTimeOffset.UtcNow.AddHours(-p.Hours):O}}",{{p.More}}}"""))}]", "");
    }

    [Fact]
    public Task The_pull_requests_of_all_projects_have_a_page() => WindowHost.RunAsync(async w =>
    {
        w.Workspace.GitHub = new GitHubService((path, args, _) => Task.FromResult(MockGitHub(path, args)));
        foreach (var name in new[] { "web-shop", "payments-api", "mobile-app" })
        {
            var path = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(w.Repo)!, name)).FullName;
            Assert.True((await ProcessRunner.RunAsync("git", ["init", "-b", "main"], path)).Ok);
            w.Model.AddProject(path);
        }
        await w.ClickAsync(w.Named<Button>("PullRequestsButton"));
        await w.UntilAsync(() => w.Model.PullRequests is { Loading: false, HasLists: true }, "the lists");
        Assert.False(w.Model.ShowThreads);
        Assert.Null(w.Model.PullRequests.Problem);
        List<string> inOrder = ["Yours", .. Titles("mine"), "Waiting for your review", .. Titles("asked"), "Others", .. Titles("other")];
        Assert.Equal(inOrder, w.All<TextBlock>().Select(t => t.Text!).Where(inOrder.Contains));
        w.Shot("pull-requests");
        w.Model.Theme = AppTheme.Dark;
        try { await w.PumpAsync(); w.Shot("pull-requests-dark"); }
        finally { w.Model.Theme = AppTheme.System; }
        w.Model.ToggleSettingsCommand.Execute(null);
        Assert.False(w.Model.ShowPullRequests);
        await w.ClickAsync(w.Named<Button>("PullRequestsButton"));
        Assert.True(w.Model is { ShowPullRequests: true, ShowSettings: false });
        w.Window.Width = 820;
        await w.PumpAsync();
        w.Shot("pull-requests-narrow");
        w.Model.SelectCommand.Execute(w.Thread); // Also goes back when it was selected already.
        Assert.True(w.Model.ShowThreads);

        static IEnumerable<string> Titles(string list) => MockPullRequests.Where(p => p.List == list).OrderBy(p => p.Hours).Select(p => p.Title);
    });

    [Fact]
    public Task The_worktrees_of_a_project_have_a_page() => WindowHost.RunAsync(async w =>
    {
        async Task AddAsync(string name, string branch) => Assert.True((await ProcessRunner.RunAsync("git", ["worktree", "add", "-b", branch, Path.Combine(Path.GetDirectoryName(w.Repo)!, name)], w.Repo)).Ok);
        await AddAsync("search", "add-search-box");
        await AddAsync("rounding", "fix-rounding");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(w.Repo)!, "rounding", "a.txt"), "changed\n");
        await w.SendAsync("hello");
        await w.UntilAsync(() => !w.Thread.IsBusy && w.Thread.Entries.Count == 2, "an answer");
        var first = w.Thread;
        var page = w.Model.Worktrees;
        WorktreeViewModel Item(string branch) => page.Items.Single(i => i.Name == branch);

        await w.ClickAsync(w.Named<Button>("WorktreesButton"));
        await w.UntilAsync(() => page is { Loading: false, Items.Count: 3 }, "the list");
        Assert.True(w.Model is { ShowWorktrees: true, ShowThreads: false });
        Assert.Equal(["main", "add-search-box", "fix-rounding"], w.All<TextBlock>().Where(t => t.Name == "WorktreeName").Select(t => t.Text));
        Assert.Equal(["No changes", "No changes", "1 changed file"], w.All<TextBlock>().Where(t => t.Name == "WorktreeChanges").Select(t => t.Text));

        page.StartThreadCommand.Execute(Item("add-search-box"));
        Assert.True(w.Model.ShowThreads);
        var started = w.Thread;
        Assert.Equal(Item("add-search-box").Path, started.Controller.WorkingDirectory);
        page.StartThreadCommand.Execute(Item("add-search-box"));
        Assert.Equal(started, w.Thread); // Not a second unused one.
        await w.SendAsync("Try out the search box");
        await w.UntilAsync(() => !started.IsBusy && started.Entries.Count == 2, "an answer in the worktree");

        await w.ClickAsync(w.Named<Button>("WorktreesButton"));
        await w.UntilAsync(() => !page.Loading && Item("add-search-box").Threads.Count == 1, "the thread");
        Assert.True(Item("add-search-box").CanRemove);
        w.Shot("worktrees");
        page.RemoveCommand.Execute(Item("add-search-box"));
        await w.PumpAsync();
        w.Shot("worktrees-remove");
        w.Model.CancelConfirmCommand.Execute(null);
        started.Controller.SetSettled(true);
        await w.ClickAsync(w.Named<Button>("CleanUpWorktrees"));
        Assert.Contains("add-search-box", w.Model.ConfirmText);
        Assert.DoesNotContain("fix-rounding", w.Model.ConfirmText); // It has uncommitted changes.
        w.Shot("worktrees-clean-up");
        w.Model.CancelConfirmCommand.Execute(null);
        w.Model.Theme = AppTheme.Dark;
        try { await w.PumpAsync(); w.Shot("worktrees-dark"); }
        finally { w.Model.Theme = AppTheme.System; }
        w.Window.Width = 820;
        await w.PumpAsync();
        w.Shot("worktrees-narrow");
        await w.ClickAsync(w.Button(first.Title));
        Assert.True(w.Model.ShowThreads);
        Assert.Equal(first, w.Thread);

        w.Model.ShowWorktreesOfCommand.Execute(w.Model.Projects[0]);
        await w.UntilAsync(() => !page.Loading, "the list again");
        // The page follows threads that are deleted while it is open.
        w.Model.DeleteThreadCommand.Execute(started);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        await w.UntilAsync(() => !page.Loading && Item("add-search-box") is { CanRemove: true, Threads.Count: 0 }, "the thread to go");
        Assert.True(w.Model.ShowWorktrees);
        var dirty = Item("fix-rounding");
        page.RemoveCommand.Execute(dirty);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        Assert.True(Directory.Exists(dirty.Path)); // It has uncommitted changes.
        Assert.Contains("was kept", w.Model.Message);
        w.Model.DismissMessageCommand.Execute(null);
        File.WriteAllText(Path.Combine(dirty.Path, "a.txt"), "one\ntwo\n");
        page.RemoveCommand.Execute(dirty);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(dirty.Path));
        Assert.Equal(["main", "add-search-box"], page.Items.Select(i => i.Name).OrderDescending());
        Assert.Null(w.Model.Message);

        w.Model.ToggleSettingsCommand.Execute(null);
        Assert.False(w.Model.ShowWorktrees);
    });

    [Fact]
    public Task Removing_a_worktree_minds_unsaved_files_and_running_programs() => WindowHost.RunAsync(async w =>
    {
        var folder = Path.Combine(Path.GetDirectoryName(w.Repo)!, "search");
        Assert.True((await ProcessRunner.RunAsync("git", ["worktree", "add", "-b", "search", folder], w.Repo)).Ok);
        var page = w.Model.Worktrees;
        WorktreeViewModel Item() => page.Items.Single(i => i.Name == "search");
        async Task ListAsync()
        {
            w.Model.ShowWorktreesOfCommand.Execute(w.Model.Projects[0]);
            await w.UntilAsync(() => page is { Loading: false, Items.Count: 2 }, "the list");
        }
        await ListAsync();
        page.StartThreadCommand.Execute(Item());
        var browser = w.Model.Repository.Browser;
        w.Model.Repository.Tab = RepositoryViewModel.FilesTab;
        await w.UntilAsync(() => browser.Rows.Any(r => r.Name == "a.txt"), "the files");
        browser.OpenCommand.Execute(browser.Rows.Single(r => r.Name == "a.txt"));
        browser.Current!.Document.Insert(0, "mine ");
        if (!OperatingSystem.IsWindows())
        {
            w.Model.ShowTerminal = true;
            var terminal = w.Model.Terminal!;
            terminal.Fit(80, 24);
            await w.UntilAsync(() => { lock (terminal.Screen.Gate) return terminal.Screen.ToString().Trim().Length > 0; }, "the shell");
            terminal.Send("sleep 60\r");
            await w.UntilAsync(() => terminal.IsBusy, "the program");
        }

        await ListAsync();
        await w.UntilAsync(() => Item().ThreadCount == 1, "the thread");
        page.RemoveCommand.Execute(Item());
        if (!OperatingSystem.IsWindows()) Assert.Contains("A program is still running in a terminal there", w.Model.ConfirmText);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        Assert.Contains("Your changes to a.txt are not saved", w.Model.Message);
        Assert.True(Directory.Exists(folder));
        if (!OperatingSystem.IsWindows()) Assert.True(w.Model.Terminal!.IsBusy); // Not ended for nothing.
        w.Model.DismissMessageCommand.Execute(null);

        browser.Current!.Reload();
        page.RemoveCommand.Execute(Item());
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        Assert.Null(w.Model.Message);
        Assert.False(Directory.Exists(folder));
        Assert.Null(w.Model.Terminal);
        w.Model.ShowTerminal = false;
    });

    [Fact]
    public Task Threads_show_the_icon_of_their_project() => WindowHost.RunAsync(async w =>
    {
        ProjectBadge? Badge() => w.All<ProjectBadge>().FirstOrDefault(b => b.Name == "ThreadIcon" && b.DataContext == w.Thread);
        Assert.Null(Badge()); // The project is right above it.
        w.Model.InboxSidebar = true;
        await w.PumpAsync();
        Assert.True(Badge() is { ProjectName: "repo", Picture: null });
        w.Shot("icon-letters");

        var site = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(w.Repo)!, "my-site", "public")).Parent!.FullName;
        File.WriteAllText(Path.Combine(site, "public", "favicon.svg"), """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><circle cx="16" cy="16" r="14" fill="#e63"/></svg>""");
        w.Model.AddProject(site);
        await w.UntilAsync(() => Badge()?.Picture is not null, "the icon");
        await w.SendAsync("slow");
        await w.UntilAsync(() => w.Thread.HasSignal, "a light on it");
        w.Shot("icon-own");
        var picture = Badge()!.Picture;
        w.Model.ToggleSettingsCommand.Execute(null);
        await w.PumpAsync(500);
        Assert.Same(picture, w.Model.Projects[1].Picture); // Not looked for again, since nothing moved.
        w.Model.ToggleSettingsCommand.Execute(null);
        await w.PumpAsync();
        w.Model.NewThreadCommand.Execute(w.Model.Loose);
        await w.PumpAsync();
        w.Shot("icon-inbox");
    });

    [Fact]
    public Task Icons_that_are_broken_or_load_more_are_passed_over() => WindowHost.RunAsync(w =>
    {
        ProjectPicture? Read(string name, string text)
        {
            var path = Path.Combine(w.Repo, name);
            File.WriteAllText(path, text);
            return ProjectPicture.Read(path);
        }
        ProjectPicture? Svg(string inside, string before = "") => Read("favicon.svg", $"""{before}<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 32 32">{inside}</svg>""");
        const string Square = """<rect width="32" height="32" fill="#e63"/>""";
        Assert.True(Svg(Square) is { IsDark: false, IsLight: false });
        Assert.True(Svg("""<rect width="32" height="32"/>""") is { IsDark: true });
        Assert.NotNull(Svg("""<defs><linearGradient id="g"><stop stop-color="red"/></linearGradient></defs><rect width="32" height="32" fill="url(#g)"/>"""));
        Assert.NotNull(Svg(Square, """<!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd">"""));
        Assert.Null(Svg(Square + """<image href="https://example.com/a.png" width="9" height="9"/>"""));
        Assert.Null(Svg(Square + """<image xlink:href="file:///etc/hosts" width="9" height="9"/>"""));
        Assert.Null(Svg(Square + "<style>@import 'https://example.com/a.css';</style>"));
        Assert.Null(Svg(Square + """<rect style="fill:url( 'https://example.com/a.svg#b')"/>"""));
        Assert.Null(Svg(string.Concat(Enumerable.Repeat("<g>", 5000)) + string.Concat(Enumerable.Repeat("</g>", 5000))));
        // Split up, so that no part shows what the whole does.
        Assert.Null(Svg(Square + "<style>@font-face{font-family:q;src:ur<![CDATA[l(http://127.0.0.1:9/f.woff)]]>}</style><text font-family='q'>hi</text>"));
        Assert.Null(Svg(Square + "<style>@font-face{font-family:q;src:ur<!-- -->l(//127.0.0.1:9/f.woff)}</style>"));
        Assert.Null(Svg(Square + """<g xml:base="http://127.0.0.1:9/"><use href="#a"/></g>"""));
        Assert.Null(Svg(Square + """<rect mask="http://127.0.0.1:9/a.svg#b" width="9" height="9"/>"""));
        // Work that multiplies with each level.
        Assert.Null(Svg("""<g id="a"><use href="#b"/></g><g id="b"><use href="#a"/></g>"""));
        string Levels(string kind, string by) => string.Concat(Enumerable.Range(0, 10).Select(i => $"""<{kind} id="p{i}" width="4" height="4">{string.Concat(Enumerable.Repeat($"""<rect width="4" height="4" {by}="url(#p{i + 1})"/>""", 8))}</{kind}>""")) + $"""<rect width="32" height="32" {by}="url(#p0)"/>""";
        Assert.Null(Svg(Levels("pattern", "fill")));
        Assert.Null(Svg(Levels("mask", "mask")));
        Assert.Null(Svg(Levels("clipPath", "clip-path")));
        // What drawing programs write still works.
        Assert.NotNull(Svg("""<style>.a{fill:url(#g)}</style><defs><linearGradient id="g"><stop stop-color="red"/></linearGradient><linearGradient id="h" xlink:href="#g"/><clipPath id="c"><rect width="32" height="32"/></clipPath><path id="p" d="M0 0H32V32H0Z"/></defs><g clip-path="url(#c)"><use xlink:href="#p" class="a"/><use href="#p" fill="url(#h)"/></g>"""));
        string Embedded(int size)
        {
            using var bitmap = new SkiaSharp.SKBitmap(size, size);
            bitmap.Erase(SkiaSharp.SKColors.Red);
            using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return $"""<image href="data:image/png;base64,{Convert.ToBase64String(data.ToArray())}" width="32" height="32"/>""";
        }
        Assert.NotNull(Svg(Embedded(64)));
        Assert.Null(Svg(Embedded(5000)));
        Assert.Null(Svg(""));
        Assert.Null(Read("favicon.png", "not a picture"));
        var icon = Path.Combine(w.Repo, "favicon.ico");
        File.WriteAllBytes(icon, Convert.FromBase64String("AAABAAEAAQEAAAEAIAAwAAAAFgAAACgAAAABAAAAAgAAAAEAIAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAzZu7/AAAAAA=="));
        Assert.NotNull(ProjectPicture.ReadFirst([Path.Combine(w.Repo, "favicon.png"), icon]));
        return Task.CompletedTask;
    });

    [Fact]
    public Task An_image_from_a_tool_shows_when_its_row_opens() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("picture");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "the tool");
        var tool = Assert.IsType<ToolEntry>(w.Thread.Entries[1]);
        Assert.Equal("1 image", tool.Counts);
        bool Shown() => w.All<Image>().Any(i => i.IsEffectivelyVisible && i.DataContext is ImageViewModel && i.Source is not null);
        Assert.False(Shown());
        tool.ToggleCommand.Execute(null);
        await w.UntilAsync(Shown, "the image");
        w.Shot("tool-image");
    });

    [Fact]
    public Task An_agent_that_another_one_calls_has_its_own_thread() => WindowHost.RunAsync(async w =>
    {
        w.Workspace.OfferTools(Path.Combine(AppContext.BaseDirectory, "Switchyard" + (OperatingSystem.IsWindows() ? ".exe" : "")), []);
        await w.SendAsync("""call run_agent {"agent":"claude","task":"run","title":"Check the numbers"}""");
        var parent = w.Thread;
        await w.UntilAsync(() => parent.Entries.OfType<ToolEntry>().Any(t => t.NeedsUser), "the question of the called agent");
        var listed = w.Model.Projects[0].Threads;
        Assert.Equal([parent.Title, "Check the numbers"], listed.Select(t => t.Title));
        w.Shot("call-needs-user");
        await w.ClickAsync(w.Button("Open thread"));
        Assert.Equal("Check the numbers", w.Thread.Title);
        await w.UntilAsync(() => w.All<Button>().Any(b => b.Content as string == "Allow"), "the question");
        w.Shot("call-opened");
        await w.ClickAsync(w.Button("Allow"));
        await w.UntilAsync(() => !parent.IsBusy, "the end");
        await w.ClickAsync(w.Button("Back to the thread that called this one"));
        Assert.Same(parent, w.Thread);
        var call = Assert.Single(parent.Entries.OfType<ToolEntry>());
        Assert.False(call.NeedsUser);
        call.ToggleCommand.Execute(null);
        await w.PumpAsync();
        w.Shot("call-done");
        // What the user asks of it is for the user again.
        var called = listed.Single(t => t.Title == "Check the numbers");
        Assert.False(called.Unread);
        Assert.True(called.AnswersAgent);
        // The window is held up meanwhile, so that it never sees the thread at work, as with a very short turn.
        Task.Run(async () => { called.Controller.Send(new Prompt("hello", [])); while (called.Controller.IsBusy) await Task.Delay(5); }).Wait(TimeSpan.FromSeconds(20));
        await w.UntilAsync(() => called.Unread, "the mark on the thread that the user wrote to");
        // With something in the background it stays in the list, also when it is read and another thread is open.
        called.Controller.Send(new Prompt("background", []));
        await w.UntilAsync(() => called is { HasBackground: true, IsBusy: false }, "tasks in the background");
        w.Model.NewThreadCommand.Execute(w.Model.Projects[0]);
        called.Unread = false;
        called.Controller.SetPinned(false); // Lists again.
        await w.PumpAsync();
        Assert.True(called.IsListed);
        called.Controller.Send(new Prompt("background done", []));
        await w.UntilAsync(() => !called.HasBackground && !called.IsBusy, "the end of the tasks");
        w.Model.Select(parent);
        w.Model.InboxSidebar = true;
        await w.PumpAsync();
        Assert.Contains(called, w.Model.Waiting.Threads);
        w.Model.InboxSidebar = false;
        w.Model.DeleteThreadCommand.Execute(parent);
        Assert.Contains("The thread of the agent that it called is deleted too.", w.Model.ConfirmText);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        await w.PumpAsync();
        Assert.DoesNotContain(w.Model.Projects[0].Threads, t => t.Title == "Check the numbers");
    });

    [Fact]
    public Task The_computer_stays_awake_while_an_agent_works_unless_turned_off() => WindowHost.RunAsync(async w =>
    {
        var awake = false;
        w.Model.BlockSleep = on => awake = on;
        await w.SendAsync("slow");
        await w.UntilAsync(() => awake, "staying awake");
        w.Model.ShowSettings = true;
        w.Model.SettingsSection = 1;
        await w.PumpAsync();
        var toggle = w.All<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == "Keep the computer awake");
        toggle.BringIntoView();
        await w.PumpAsync();
        w.Shot("keep-awake");
        await w.ClickAsync(toggle);
        Assert.False(awake);
        Assert.False(w.Workspace.Settings.KeepAwake);
        await w.ClickAsync(toggle);
        Assert.True(awake);
        await w.Thread.Controller.StopAsync();
        await w.UntilAsync(() => !awake, "sleep being allowed again");
    });

    [Fact]
    public Task A_thread_can_start_without_a_project() => WindowHost.RunAsync(async w =>
    {
        await w.ClickAsync(w.Button("New thread without a project"));
        Assert.Same(w.Thread, Assert.Single(w.Model.Loose.Threads));
        Assert.DoesNotContain(w.All<Button>(), b => Avalonia.Automation.AutomationProperties.GetName(b) is "Where to work" or "Start from an issue");
        w.Shot("loose-new");
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        w.Shot("loose-answered");
        w.Model.RemoveProjectCommand.Execute(w.Model.Projects[0]);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        await w.PumpAsync();
        Assert.DoesNotContain(w.All<Button>(), b => b.Content as string == "Start without a project"); // The thread is still open.
        w.Model.DeleteThreadCommand.Execute(w.Thread);
        await w.Model.ConfirmCommand.ExecuteAsync(null);
        await w.PumpAsync();
        w.Shot("loose-welcome");
        await w.ClickAsync(w.Button("Start without a project"));
        Assert.Single(w.Model.Loose.Threads);
    });

    [Fact]
    public Task Files_in_an_answer_open_in_the_editor() => WindowHost.RunAsync(async w =>
    {
        // An editor that does not exist says so, which shows that the click got through.
        w.Workspace.Settings.Editor = "no-such-editor";
        await w.SendAsync("see **the** `a.txt:2` and `none.txt`");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "an answer");
        var text = w.All<MarkdownView>().Single().GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        Point Middle(string word)
        {
            var box = text.TextLayout.HitTestTextRange(text.Inlines!.Text!.IndexOf(word, StringComparison.Ordinal), word.Length).First();
            return text.TranslatePoint(box.Center, w.Window)!.Value;
        }
        async Task Click(Point at) { w.Window.MouseMove(at); w.Window.MouseDown(at, MouseButton.Left); w.Window.MouseUp(at, MouseButton.Left); await w.PumpAsync(); }
        await Click(Middle("none.txt"));
        Assert.Null(w.Model.Message);
        await Click(Middle("a.txt:2"));
        await w.UntilAsync(() => w.Model.Message?.Contains("no-such-editor") == true, "the editor");
        w.Shot("links");
        text.SelectAll();
        Assert.Contains("a.txt:2", text.SelectedText); // Links are copied with the rest.
    });

    [Fact]
    public Task Images_on_this_computer_are_shown_in_an_answer() => WindowHost.RunAsync(async w =>
    {
        w.Window.CaptureRenderedFrame()!.Save(Path.Combine(w.Thread.Folder!, "shot.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        File.WriteAllText(Path.Combine(w.Thread.Folder!, "broken.png"), "not an image");
        await w.SendAsync("see ![the window](shot.png) ![broken](broken.png) ![gone](gone.png) ![web](https://example.com/a.png)");
        await w.UntilAsync(() => w.All<MarkdownView>().SelectMany(m => m.GetVisualDescendants().OfType<Image>()).Any(i => i.IsEffectivelyVisible && i.Source is not null), "the image");
        await w.PumpAsync();
        w.Shot("images");
        var view = w.All<MarkdownView>().Single();
        var shown = Assert.Single(view.GetVisualDescendants().OfType<Image>(), i => i.IsEffectivelyVisible);
        Assert.InRange(shown.Bounds.Height, 100, 360);
        Assert.Equal(2, view.GetVisualDescendants().OfType<Button>().Count()); // The file that is gone and the one on the web are not even tried.
        Assert.Contains("[image: web]", view.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Inlines!.Text);
    });

    [Fact]
    public void A_Windows_notification_opens_its_thread()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has these.");
        var info = Platform.Toast("it's \"<done>\"", "text", "switchyard:0f3a", "$xml.GetXml()");
        info.RedirectStandardOutput = true;
        using var process = System.Diagnostics.Process.Start(info)!;
        var toast = System.Xml.Linq.XElement.Parse(process.StandardOutput.ReadToEnd());
        Assert.Equal(("protocol", "switchyard:0f3a"), (toast.Attribute("activationType")?.Value, toast.Attribute("launch")?.Value));
        Assert.Equal(["it's \"<done>\"", "text"], toast.Descendants("text").Select(t => t.Value));
    }

    [Fact]
    public Task The_sidebar_can_be_an_inbox() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        w.Model.AddProject(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(w.Repo)!, "second")).FullName);
        await w.SendAsync("slow");
        await w.UntilAsync(() => w.Thread.Status == ThreadStatus.Running, "work");
        w.Model.ToggleSettingsCommand.Execute(null);
        await w.PumpAsync();
        w.All<TabControl>().First(t => t.Items.Count > 2).SelectedIndex = 1;
        await w.PumpAsync();
        await w.ClickAsync(w.All<ToggleSwitch>().Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Inbox sidebar"));
        Assert.True(w.Model.InboxSidebar);
        w.Shot("inbox-setting");
        w.Model.ToggleSettingsCommand.Execute(null);
        await w.PumpAsync();
        var (rests, works) = (w.Model.Waiting.Threads.Single(), w.Model.Working.Threads.Single());
        w.Shot("inbox");

        var settle = w.All<Button>().Single(b => b.Classes.Contains("settle"));
        Assert.Equal(0, settle.Opacity);
        w.Window.MouseMove(settle.TranslatePoint(new Point(-80, 8), w.Window)!.Value);
        await w.PumpAsync();
        Assert.Equal(1, settle.Opacity); // It takes the place of the age.
        Assert.Equal(0, w.All<TextBlock>().First(t => t.Classes.Contains("age") && t.DataContext == rests).Opacity);
        w.Shot("inbox-hover");
        await w.ClickAsync(settle);
        Assert.Same(rests, w.Model.Settled.Threads.Single());
        Assert.Same(works, w.Model.Selected); // The row under the button was not clicked.
        w.Shot("inbox-settled");
        w.Model.Select(rests);
        await w.PumpAsync();
        await w.ClickAsync(w.All<Button>().Single(b => b.Content as string == "Reopen"));
        Assert.Same(rests, w.Model.Waiting.Threads.Single());

        await w.ClickAsync(w.Button("New thread"));
        Assert.Equal(["repo", "second", "No project"], w.Model.Picker!.Items.Select(i => i.Title));
        w.Model.Picker.CancelCommand.Execute(null);
        w.Model.InboxSidebar = false;
        await w.PumpAsync();
        w.Shot("projects");
        await works.Controller.StopAsync();
    });

    [Fact]
    public Task Full_inbox_lists_leave_room_for_what_waits() => WindowHost.RunAsync(async w =>
    {
        w.Model.InboxSidebar = true;
        for (var i = 0; i < 24; i++)
        {
            w.Model.NewThread(null);
            var thread = w.Thread;
            thread.Controller.Send(new Prompt(i < 5 ? "slow" : $"hello {i}", []));
            await w.UntilAsync(() => i < 5 ? thread.Status == ThreadStatus.Running : thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
            if (i is >= 5 and < 12) thread.Controller.SetSettled(true);
        }
        await w.UntilAsync(() => w.Model is { Waiting.Threads.Count: 12, Working.Threads.Count: 5, Settled.Threads.Count: 7 }, "full lists");
        foreach (var height in (int[])[860, 520])
        {
            w.Window.Height = height;
            await w.PumpAsync();
            var (list, foot) = (w.Named<Grid>("InboxList"), w.Named<ItemsControl>("InboxFoot"));
            Assert.Equal(list.Bounds.Height, foot.Bounds.Bottom, 1.0);
            Assert.True(foot.Bounds.Top >= (height == 520 ? 80 : list.Bounds.Height * 0.45), $"The bottom lists start at {foot.Bounds.Top} of {list.Bounds.Height}.");
            w.Shot($"inbox-full-{height}");
        }
        while (w.Model.Scale.ScaleY < 2) w.Model.ZoomInCommand.Execute(null);
        foreach (var height in (int[])[860, 520])
        {
            w.Window.Height = height;
            await w.PumpAsync();
            var (scroll, foot) = (w.Named<ScrollViewer>("InboxScroll"), w.Named<ItemsControl>("InboxFoot"));
            Assert.True(foot.Bounds.Top >= 80, $"The bottom lists start at {foot.Bounds.Top}."); // The heading and a thread.
            w.Shot($"inbox-zoomed-{height}");
            scroll.ScrollToEnd();
            await w.PumpAsync();
            Assert.Equal(scroll.Bounds.Height, foot.TranslatePoint(new Point(0, foot.Bounds.Height), scroll)!.Value.Y, 1.0);
            scroll.ScrollToHome();
        }
        foreach (var thread in w.Model.Working.Threads.ToList()) await thread.Controller.StopAsync();
    });

    [Fact]
    public Task Quitting_asks_about_programs_in_a_terminal() => WindowHost.RunAsync(async w =>
    {
        await w.ClickAsync(w.Button("Terminal"));
        var session = w.Named<TerminalView>("Shell").Session!;
        await w.UntilAsync(() => session.IsRunning, "a shell");
        await w.UntilAsync(() => !session.IsBusy, "an idle shell");
        session.Send(OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1\r" : "sleep 60\r");
        await w.UntilAsync(() => session.IsBusy, "the program");
        Assert.False(w.Model.MayQuit(() => { }));
        Assert.Contains("A program is still running", w.Model.ConfirmText);
        session.Send("\u0003");
        await w.UntilAsync(() => !session.IsBusy, "the end of the program");
        Assert.True(w.Model.MayQuit(() => { }));
    });

    [Fact]
    public Task A_list_opens_narrows_down_and_closes() => WindowHost.RunAsync(async w =>
    {
        w.Shot("empty");
        await w.ClickAsync(w.Button("Continue a conversation"));
        await w.UntilAsync(() => w.Model.Picker is { Status: not "Looking…" }, "an answer from the agent");
        Assert.Equal("PickerFilter", w.Focused);
        var chosen = "";
        w.Model.Picker!.Add([new("Alpha", "Claude", "2d", () => { chosen = "Alpha"; return Task.CompletedTask; }), new("Beta\nmore", "Codex", null, () => { chosen = "Beta"; return Task.CompletedTask; })]);
        await w.PumpAsync();
        w.Shot("picker");
        await w.TypeAsync("cod");
        Assert.Single(w.Model.Picker.Items);
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal("Beta", chosen);
        Assert.Null(w.Model.Picker);
        Assert.Equal("Input", w.Focused);
    });

    [Fact]
    public Task Picking_a_branch_switches_to_it() => WindowHost.RunAsync(async w =>
    {
        await w.UntilAsync(() => w.Model.Repository.BranchName == "main", "the branch");
        await w.ClickAsync(w.All<Button>().First(b => ToolTip.GetTip(b) as string == "Switch or create a branch"));
        await w.UntilAsync(() => w.All<Button>().Any(b => b.DataContext is Branch { Name: "other" }), "the list of branches");
        await w.ClickAsync(w.All<Button>().First(b => b.DataContext is Branch { Name: "other" }));
        await w.UntilAsync(() => w.Model.Repository.BranchName == "other", "the other branch");
        Assert.DoesNotContain(w.All<Button>(), b => b.DataContext is Branch);
    });

    [Fact]
    public Task Search_opens_the_message_that_matches() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("find the needle");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "an answer");
        w.Thread.Controller.Rename("Talk");
        var talk = w.Thread;
        w.Model.NewThreadCommand.Execute(null);
        await w.PressAsync(PhysicalKey.K, command: true);
        Assert.Equal("SearchBox", w.Focused);
        await w.TypeAsync("needle");
        await w.UntilAsync(() => w.Model.SearchHits.Count == 1, "a search result");
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Same(talk, w.Thread);
        Assert.True(talk.IsFinding);
        await w.PressAsync(PhysicalKey.F, command: true);
        Assert.Equal("FindBox", w.Focused);
        await w.PressAsync(PhysicalKey.Escape);
        Assert.False(talk.IsFinding);
    });

    [Fact]
    public Task Search_scrolls_to_a_match_in_long_output() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        var output = string.Join('\n', Enumerable.Range(1, 300).Select(i => i == 200 ? "here is the needle" : $"line {i}"));
        w.Thread.Controller.Record.Entries.Add(new() { Id = "tool", Kind = EntryKind.Tool, Tool = new("tool", ToolKind.Execute, "Run a command") { Detail = "npm test", Output = output, Status = ToolStatus.Completed } });
        var diff = "@@ -1,200 +1,200 @@\n" + string.Join('\n', Enumerable.Range(1, 200).Select(i => i == 150 ? "+a thimble" : $" line {i}"));
        w.Thread.Controller.Record.Entries.Add(new() { Id = "edit", Kind = EntryKind.Tool, Tool = new("edit", ToolKind.Edit, "Edit") { Detail = "a.cs", Diff = diff, Status = ToolStatus.Completed } });
        w.Thread.Sync(true);
        w.Model.SearchText = "needle";
        await w.UntilAsync(() => w.Model.SearchHits.Count == 1, "a search result");
        w.Model.OpenHitCommand.Execute(w.Model.SearchHits[0]);
        await w.PumpAsync();
        var block = w.All<SelectableTextBlock>().Single(b => b.Text == output);
        Assert.Equal("needle", block.SelectedText);
        bool InView(Control c, double y) => c.FindAncestorOfType<ScrollViewer>() is { } inner && y >= inner.Offset.Y && y < inner.Offset.Y + inner.Viewport.Height
            && c.TranslatePoint(new Point(0, y), w.Named<ScrollViewer>("Scroller")) is { } at && at.Y >= 0 && at.Y < w.Named<ScrollViewer>("Scroller").Bounds.Height;
        Assert.True(InView(block, 199 * 17 + 8));
        w.Shot("search-output");
        w.Thread.FindText = "thimble";
        await w.PumpAsync();
        Assert.True(InView(w.All<DiffView>().Single(d => d.Text == diff), 150 * 18 + 9));
        w.Shot("search-diff");
    });

    [Fact]
    public Task A_long_diff_draws_the_lines_in_view_wherever_it_is_scrolled() => WindowHost.RunAsync(async w =>
    {
        const int lines = 3000;
        string Diff(char kind) => $"@@ -1,{lines} +1,{lines} @@\n" + string.Join('\n', Enumerable.Range(1, lines).Select(i => $"{kind}line {i}"));
        // Without numbers and texts, whose pixels would get in the way of the colour behind them.
        var diff = new DiffView { Text = Diff('+'), Foreground = Brushes.Transparent, Added = Brushes.Red, Removed = Brushes.Blue, Muted = Brushes.Lime };
        int Drawn()
        {
            var group = new DrawingGroup();
            using (var context = group.Open()) diff.Render(context);
            return group.Children.Count;
        }
        diff.Measure(Size.Infinity);
        Assert.True(Drawn() > lines); // Nothing has said yet what is in view.

        // One scroller in another, as in the transcript.
        var inner = new ScrollViewer { Content = diff, MaxHeight = 360 };
        var outer = new ScrollViewer { Content = new StackPanel { Children = { new Border { Height = 500 }, inner, new Border { Height = 900 } } } };
        var scaled = new LayoutTransformControl { Child = outer };
        var window = new Window { Content = scaled, Width = 500, Height = 400, Background = Brushes.White };
        window.Show();
        async Task Check(Color expected, string when)
        {
            await w.PumpAsync(40);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var frame = window.CaptureRenderedFrame()!;
            using var pixels = new WriteableBitmap(frame.PixelSize, frame.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var buffer = pixels.Lock();
            frame.CopyPixels(buffer);
            var seen = 0;
            for (var y = 0; y < frame.PixelSize.Height; y++)
            {
                if (window.TranslatePoint(new Point(3, y + 0.5), inner) is not { } at || at.Y < 1 || at.Y > inner.Bounds.Height - 1) continue;
                var line = (int)((at.Y + inner.Offset.Y) / 18);
                if (Math.Abs((at.Y + inner.Offset.Y) / 18 - Math.Round((at.Y + inner.Offset.Y) / 18)) < 0.1 || line == 0) continue; // Edges are blended.
                var colour = Color.FromUInt32((uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address, y * buffer.RowBytes + 3 * 4));
                Assert.True(colour == expected, $"Line {line} is {colour} {when}.");
                seen++;
            }
            Assert.True(seen > 50, $"Only {seen} rows are in view {when}.");
        }
        try
        {
            await w.PumpAsync(40);
            outer.Offset = new Vector(0, 300);
            await Check(Colors.Red, "at first");
            Assert.InRange(Drawn(), 10, 400);
            foreach (var y in (double[])[5, 300, 365, 700, 1100, 30000, 29500, 1e6, 0])
            {
                inner.Offset = new Vector(0, y);
                await Check(Colors.Red, $"at {y}");
            }
            // Only the transcript moves, which brings other lines of the same diff into view.
            foreach (var y in (double[])[200, 300, 600, 780, 1300, 500])
            {
                outer.Offset = new Vector(0, y);
                if (y < 850) await Check(Colors.Red, $"with the transcript at {y}"); else await w.PumpAsync(40);
            }
            inner.MaxHeight = 5000; // More room shows more lines.
            outer.Offset = new Vector(0, 3000);
            await Check(Colors.Red, "in a taller scroller");
            inner.MaxHeight = 360;
            outer.Offset = new Vector(0, 500);
            inner.Offset = new Vector(0, 9000);
            await Check(Colors.Red, "in a lower scroller");
            scaled.LayoutTransform = new ScaleTransform(0.5, 0.5);
            await Check(Colors.Red, "when zoomed out");
            scaled.LayoutTransform = null;
            inner.IsVisible = false;
            await w.PumpAsync(40);
            inner.IsVisible = true;
            inner.Offset = new Vector(0, 20000);
            await Check(Colors.Red, "when shown again");
            diff.Text = Diff('-');
            await Check(Colors.Blue, "with another text");
            diff.Removed = Brushes.Green;
            await Check(Colors.Green, "in another theme");
            inner.Content = null;
            await w.PumpAsync(40);
            inner.Content = diff;
            await Check(Colors.Green, "when put back");
            Assert.InRange(Drawn(), 10, 400);

            // Selecting and copying do not depend on what is drawn.
            diff.BringIntoView(diff.Find("line 1200")!.Value);
            await Check(Colors.Green, "at what was found");
            var at = diff.TranslatePoint(new Point(80, diff.Find("line 1200")!.Value.Y + 9), window);
            window.MouseDown(at!.Value, MouseButton.Left);
            inner.Offset = new Vector(0, inner.Offset.Y + 1800);
            await w.PumpAsync(40);
            window.MouseMove(at.Value);
            window.MouseUp(at.Value, MouseButton.Left);
            Assert.Equal(string.Join('\n', Enumerable.Range(1200, 101).Select(i => $"line {i}")), diff.SelectedText);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task A_file_is_edited_in_the_side_panel() => WindowHost.RunAsync(async w =>
    {
        var file = Path.Combine(w.Repo, "src", "app.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "// Says hello.\nclass App\n{\n    /* one\n       two */\n    string Text = \"hello\";\n}\n");
        var browser = w.Model.Repository.Browser;
        w.Model.Repository.Tab = RepositoryViewModel.FilesTab;
        await w.UntilAsync(() => browser.Rows.Any(r => r.Name == "src"), "the files");
        Assert.Equal(["src", "a.txt", "b.txt"], browser.Rows.Select(r => r.Name));
        await w.ClickAsync(w.Button("src"));
        w.Shot("files");
        await w.ClickAsync(w.Button("app.cs"));
        var editor = w.All<CodeEditor>().Single();
        Assert.StartsWith("// Says hello.", editor.Text);
        w.Shot("file-open");
        editor.TextArea.Focus();
        editor.CaretOffset = 0;
        await w.TypeAsync("// Mine. ");
        Assert.True(browser.Current!.Unsaved);
        w.Shot("file-unsaved");
        Assert.False(w.Model.MayQuit(() => { }));
        Assert.Contains("src/app.cs are not saved", w.Model.ConfirmText);
        w.Model.CancelConfirmCommand.Execute(null);
        await w.PumpAsync();
        editor.TextArea.Focus();
        await w.PressAsync(PhysicalKey.F, command: true);
        Assert.False(w.Thread.IsFinding); // It finds in the file.
        editor.TextArea.Focus();
        await w.PressAsync(PhysicalKey.S, command: true);
        Assert.StartsWith("// Mine. // Says hello.\nclass App", File.ReadAllText(file));
        Assert.False(browser.Current.Unsaved);
        await w.ClickAsync(w.Button("Mention in the message"));
        Assert.Equal("@src/app.cs ", w.Thread.Draft);
        await w.ClickAsync(w.Button("Back to the files"));
        Assert.True(browser.IsBrowsing);
        w.Named<TextBox>("FileFilter").Focus();
        await w.TypeAsync("APP");
        Assert.Equal(["src/app.cs"], browser.Rows.Select(r => r.Name));
    });

    [Fact]
    public Task Keys_and_clicks_go_to_the_side_they_are_meant_for() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("left");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "an answer");
        var left = w.Thread;
        await w.PressAsync(PhysicalKey.D, command: true);
        await w.UntilAsync(() => w.Focused == "Input" && w.Thread != left, "the new side");
        await w.TypeAsync("for the right");
        Assert.Equal("for the right", w.Thread.Draft);
        await w.ClickAsync(w.All<ScrollViewer>().First(s => s.Name == "Scroller"));
        Assert.Same(left, w.Thread);
        await w.TypeAsync("for the left");
        Assert.Equal("for the left", left.Draft);
        w.Shot("split");
        await w.PressAsync(PhysicalKey.W, command: true);
        Assert.Single(w.Model.Panes);
        Assert.Equal("for the right", w.Thread.Draft);
    });

    [Fact]
    public Task Suggestions_are_picked_with_the_keyboard() => WindowHost.RunAsync(async w =>
    {
        w.Named<TextBox>("Input").Focus();
        await w.TypeAsync("see @");
        await w.UntilAsync(() => w.Thread.Suggestions.Count == 2, "files");
        Assert.Equal(0, w.Named<ListBox>("SuggestionList").SelectedIndex);
        await w.PressAsync(PhysicalKey.ArrowDown);
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal("see @b.txt ", w.Thread.Draft);
        Assert.False(w.Thread.IsBusy);
    });

    [Fact]
    public Task One_task_goes_to_two_models() => WindowHost.RunAsync(async w =>
    {
        w.Named<TextBox>("Input").Focus();
        await w.TypeAsync("compare");
        await w.ClickAsync(w.Button("Model"));
        await w.ClickAsync(w.Button("Compare several"));
        await w.ClickAsync(w.All<Button>().First(b => b.DataContext is AgentOption { Chosen: false }));
        w.Shot("compare");
        await w.ClickAsync(w.Button("Send to 2 agents"));
        await w.UntilAsync(() => w.Model.Panes.Count == 2 && w.Model.Panes.All(p => p.Selected is { IsBusy: false, Entries.Count: >= 2 }), "two answers");
        w.Shot("several");
        var kept = w.Thread;
        foreach (var (pane, text) in w.Model.Panes.Zip((string[])["one\nthree\n", "one\ntwo\nmore\n"])) File.WriteAllText(Path.Combine(pane.Selected!.Controller.WorkingDirectory, "a.txt"), text);
        await w.ClickAsync(w.All<Button>().First(b => b.Content as string == "Compare…"));
        await w.UntilAsync(() => w.Model.Comparison is { Busy: false } c && c.Agents.All(a => a.Diff is not null), "both diffs");
        w.Shot("comparison");
        await w.PressAsync(PhysicalKey.Escape);
        Assert.Null(w.Model.Comparison);
        await w.ClickAsync(w.All<Button>().First(b => b.Content as string == "Keep this one…"));
        await w.ClickAsync(w.Button("Keep this one"));
        await w.UntilAsync(() => w.Model.Panes.Count == 1 && w.Model.Projects[0].Threads.Count == 1, "one thread");
        Assert.Same(kept, w.Thread);
    });

    [Fact]
    public Task One_button_chooses_agent_model_and_effort() => WindowHost.RunAsync(async w =>
    {
        w.Model.Theme = AppTheme.Dark;
        try
        {
            await w.PressAsync(PhysicalKey.L, command: true);
            await w.UntilAsync(() => w.Focused == "ModelFilter", "the list of models");
            Assert.True(w.All<Button>().Count(b => b.DataContext is AgentOption) > 2);
            await w.TypeAsync("opus 5.6");
            var option = Assert.Single(w.All<Button>(), b => b.DataContext is AgentOption);
            await w.ClickAsync(option);
            Assert.Equal("opus", w.Thread.Controller.Record.Model);
            await w.ClickAsync(w.Button("High")); // Still open, because effort belongs to the same choice.
            Assert.Equal("high", w.Thread.Controller.Record.Effort);
            Assert.Equal(("Opus 5.6", "High"), (w.Thread.ModelLabel, w.Thread.EffortLabel));
            w.Model.ActivePane.ModelPicker.Filter = "";
            await w.PumpAsync();
            w.Shot("models");

            // By keyboard: the arrows move, Enter chooses and goes back to the message.
            w.Named<TextBox>("ModelFilter").Focus();
            await w.PressAsync(PhysicalKey.ArrowDown);
            await w.PressAsync(PhysicalKey.Enter);
            Assert.Equal("sonnet", w.Thread.Controller.Record.Model);
            Assert.Equal("Input", w.Focused);
            Assert.DoesNotContain(w.All<Button>(), b => b.DataContext is AgentOption);

            await w.ClickAsync(w.Button("Permissions"));
            w.Button("Auto"); // Claude has it.
            w.Shot("permissions");
            await w.ClickAsync(w.Button("Plan"));
            Assert.Equal(PermissionMode.Plan, w.Thread.Controller.Record.Mode);
            await w.ClickAsync(w.Button("Where to work"));
            await w.ClickAsync(w.Button("New worktree"));
            await w.UntilAsync(() => w.Thread.Bases.Count > 1, "the branches");
            w.Shot("place");
            Assert.True(w.Thread.Controller.Record.UseWorktree);
        }
        finally { w.Model.Theme = AppTheme.System; }
    });

    [Fact]
    public Task Another_agent_can_take_over_and_the_thread_says_so() => WindowHost.RunAsync(async w =>
    {
        w.Workspace.Settings.For("codex").ExecutablePath = w.Workspace.Settings.For("claude").ExecutablePath;
        await w.Workspace.ProbeAllAsync();
        await w.SendAsync("which model");
        await w.UntilAsync(() => !w.Thread.IsBusy && w.Thread.Entries.Count == 2, "the first answer");
        string[] Notices() => [.. w.All<SelectableTextBlock>().Where(t => t.DataContext is SwitchEntry).Select(t => t.Text!)];

        await w.ClickAsync(w.Button("Model"));
        await w.ClickAsync(w.All<Button>().First(b => b.DataContext is AgentOption { Model.Id: "sonnet" }));
        Assert.Equal(["Model changed from Default (Opus 5.6) to Sonnet 5.6."], Notices());
        await w.ClickAsync(w.Button("Codex"));
        await w.ClickAsync(w.All<Button>().First(b => b.DataContext is AgentOption { Provider.Id: "codex", Model.Id: "default" }));
        Assert.StartsWith("Switched from Claude (Default (Opus 5.6)) to Codex (Default).", Assert.Single(Notices()));
        await w.PressAsync(PhysicalKey.Escape);

        await w.SendAsync("and you");
        await w.UntilAsync(() => !w.Thread.IsBusy && w.Thread.Entries.Count == 5, "the answer of the other agent");
        Assert.IsType<SwitchEntry>(w.Thread.Entries[2]);
        w.Shot("switch");
        w.Model.Theme = AppTheme.Dark;
        try { await w.PumpAsync(); w.Shot("switch-dark"); }
        finally { w.Model.Theme = AppTheme.System; }
    });

    [Fact]
    public Task Older_models_are_folded_away_but_found() => WindowHost.RunAsync(async w =>
    {
        await w.UntilAsync(() => w.Thread.ModelLabel == "Opus 5.6", "the version behind the default");
        IEnumerable<string> Shown() => w.All<Button>().Select(b => b.DataContext).OfType<AgentOption>().Select(o => o.Model.Id);
        await w.ClickAsync(w.Button("Model"));
        Assert.DoesNotContain("claude-opus-4-6", Shown());
        await w.ClickAsync(w.Button("Older models"));
        Assert.Contains("claude-opus-4-6", Shown());
        w.Shot("older");
        await w.ClickAsync(w.Button("Older models"));
        Assert.DoesNotContain("claude-opus-4-6", Shown());

        w.Named<TextBox>("ModelFilter").Focus();
        await w.TypeAsync("opus 4.6");
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal(("claude-opus-4-6", "Opus 4.6"), (w.Thread.Controller.Record.Model, w.Thread.ModelLabel));

        // What is in use shows without unfolding anything.
        await w.ClickAsync(w.Button("Model"));
        Assert.Contains("claude-opus-4-6", Shown());
    });

    /// <summary>Models without effort levels, with only a switch, and with levels.</summary>
    static readonly ModelOption[] Switches = [new("default", "Auto", []), new("haiku", "Haiku", ["false", "true"]) { DefaultEffort = "true" }, new("opus", "Opus", ["low", "high", "max"]) { DefaultEffort = "high" }];

    [Fact]
    public Task Each_agent_has_a_tab_of_models() => WindowHost.RunAsync(async w =>
    {
        foreach (var id in (string[])["codex", "antigravity", "grok"]) w.Workspace.Settings.For(id).ExecutablePath = w.Workspace.Settings.For("claude").ExecutablePath;
        w.Workspace.Settings.ModelCache["antigravity"] = [.. Switches];
        await w.Workspace.ProbeAllAsync();
        w.Named<TextBox>("Input").Focus();
        await w.TypeAsync("compare");
        await w.ClickAsync(w.Button("Model"));
        string[] Shown() => [.. w.All<Button>().Select(b => b.DataContext).OfType<AgentOption>().Select(o => o.Provider.Id).Distinct()];
        ProviderTab[] Tabs() => [.. w.All<Button>().Select(b => b.DataContext).OfType<ProviderTab>()];
        Assert.Equal(["claude", "codex", "antigravity", "grok"], Tabs().Select(t => t.Provider.Id));
        Assert.Equal(["claude"], Shown()); // The one in use.
        double Top() => w.Named<ItemsControl>("ModelTabs").TranslatePoint(default, w.Window)!.Value.Y;
        var top = Top();

        await w.ClickAsync(w.Button("Grok Build"));
        Assert.Equal(["grok"], Shown());
        Assert.Equal("grok", Tabs().Single(t => t.IsOpen).Provider.Id);
        Assert.Equal("claude", w.Thread.Controller.Record.ProviderId); // Looking chooses nothing.
        Assert.Equal(top, Top());
        w.Shot("tabs");

        // The arrows go from tab to tab, and around.
        w.Named<TextBox>("ModelFilter").Focus();
        await w.PressAsync(PhysicalKey.ArrowRight);
        Assert.Equal(["claude"], Shown());
        await w.PressAsync(PhysicalKey.ArrowLeft);
        Assert.Equal(["grok"], Shown());

        // A search looks through all of them. A tab ends it.
        await w.TypeAsync("opus");
        Assert.Equal(["claude", "antigravity"], Shown());
        Assert.DoesNotContain(Tabs(), t => t.IsOpen);
        w.Shot("tabs-search");
        await w.ClickAsync(w.Button("Antigravity"));
        Assert.Equal(["antigravity"], Shown());
        Assert.Equal("", w.Model.ActivePane.ModelPicker.Filter);

        // What was chosen for a comparison stays so in the other tabs.
        await w.ClickAsync(w.Button("Compare several"));
        await w.ClickAsync(w.All<Button>().First(b => b.DataContext is AgentOption { Model.Id: "haiku" }));
        await w.ClickAsync(w.Button("Grok Build"));
        Assert.Equal([1, 0, 1, 0], Tabs().Select(t => t.Chosen));
        w.Button("Send to 2 agents");
        w.Shot("tabs-compare");
    });

    [Fact]
    public Task Each_instance_of_an_agent_has_a_tab()
    {
        var folder = Directory.CreateTempSubdirectory("switchyard-account-").FullName;
        ProviderInstance Instance(string name) => new() { Id = $"claude:{name}", ProviderId = "claude", Name = $"Claude {name}", Folder = Directory.CreateDirectory(Path.Combine(folder, name)).FullName, Found = true };
        return WindowHost.RunAsync(async w =>
        {
            foreach (var id in (string[])["claude:Bedrock", "claude:Ergo"]) w.Workspace.Settings.For(id).ExecutablePath = w.Workspace.Settings.For("claude").ExecutablePath;
            await w.Workspace.ProbeAllAsync();
            await w.PumpAsync();
            await w.ClickAsync(w.Button("Model"));
            Assert.Equal(["claude", "claude:Bedrock", "claude:Ergo"], w.All<Button>().Select(b => b.DataContext).OfType<ProviderTab>().Select(t => t.Provider.Id).Where(id => id.StartsWith("claude")));
            await w.ClickAsync(w.Button("Claude Ergo"));
            w.Shot("instances");
            await w.ClickAsync(w.All<Button>().First(b => b.DataContext is AgentOption { Provider.Id: "claude:Ergo", Model.Id: "opus" }));
            Assert.Equal(("claude:Ergo", "opus"), (w.Thread.Controller.Record.ProviderId, w.Thread.Controller.Record.Model));

            Assert.Equal("Claude Ergo, Opus 5.6", w.Thread.ModelLabel); // The message box says which one it goes to.

            // Found ones can be renamed and turned off, but only the user's own can be removed.
            await w.PressAsync(PhysicalKey.Escape);
            w.Shot("instances-chosen");
            w.Model.ShowSettings = true;
            await w.PumpAsync();
            w.Shot("instances-settings");
            var ergo = w.Model.Providers.Single(p => p.Info.Id == "claude:Ergo");
            Assert.Equal((true, false), (ergo.CanEdit, ergo.CanRemove));
            w.Model.EditAgentCommand.Execute(ergo);
            w.Model.InstanceName = "Work";
            await w.Model.SaveInstanceCommand.ExecuteAsync(null);
            Assert.Equal("Work", w.Thread.Provider!.Name);
            (w.Model.InstanceName, w.Model.InstancePlace) = ("Mine", w.Repo);
            await w.Model.SaveInstanceCommand.ExecuteAsync(null);
            Assert.True(w.Model.Providers.Single(p => p.Info.Name == "Mine").CanRemove);
            foreach (var scroll in w.All<ScrollViewer>()) scroll.ScrollToEnd();
            await w.PumpAsync();
            w.Shot("instances-add");
        }, [Instance("Bedrock"), Instance("Ergo")]).ContinueWith(t => { Directory.Delete(folder, true); return t; }).Unwrap();
    }

    [Fact]
    public Task Effort_levels_are_those_of_the_model() => WindowHost.RunAsync(async w =>
    {
        foreach (var id in (string[])["codex", "antigravity", "grok"]) w.Workspace.Settings.For(id).ExecutablePath = w.Workspace.Settings.For("claude").ExecutablePath;
        w.Workspace.Settings.ModelCache["antigravity"] = [.. Switches];
        await w.Workspace.ProbeAllAsync();
        await w.ClickAsync(w.Button("Model"));
        string[] Levels() => [.. w.All<Button>().Select(b => b.DataContext).OfType<EffortLevel>().Select(l => l.IsOn ? $"[{l.Name}]" : l.Name)];
        string Title() => w.Model.ActivePane.ModelPicker.EffortTitle;
        Button Row(string provider, string model) => w.All<Button>().First(b => b.DataContext is AgentOption o && o.Key == (provider, model));
        double Top() => w.Named<ItemsControl>("ModelTabs").TranslatePoint(default, w.Window)!.Value.Y;
        var top = Top();
        Assert.Equal(["[Default]", "Low", "Medium", "High", "Extra high", "Max"], Levels()); // Claude does not say what it uses.

        // Looking at another agent shows its levels, and chooses nothing.
        await w.ClickAsync(w.Button("Grok Build"));
        Assert.Equal(["Low", "[High]"], Levels());
        Assert.Equal("claude", w.Thread.Controller.Record.ProviderId);
        await w.ClickAsync(w.Button("Low"));
        Assert.Equal(("grok", "low"), (w.Thread.Controller.Record.ProviderId, w.Thread.Controller.Record.Effort));
        Assert.Equal(["[Low]", "High"], Levels());

        await w.ClickAsync(Row("grok", "grok-4.6"));
        Assert.Equal(("Effort for Grok 4.6", "Low"), (Title(), w.Thread.EffortLabel));
        Assert.Equal(["[Low]", "High", "Extra high"], Levels());
        await w.ClickAsync(w.Button("Extra high"));
        w.Shot("effort-grok");
        await w.ClickAsync(Row("grok", "grok-4.5")); // Has no such level, so its own counts.
        Assert.Equal(["Low", "[High]"], Levels());
        Assert.Equal((null, null), (w.Thread.Controller.Record.Effort, w.Thread.EffortLabel));

        await w.ClickAsync(w.Button("Antigravity"));
        Assert.Equal(("No effort levels for Auto", 0), (Title(), Levels().Length));
        Assert.Equal(top, Top());
        w.Shot("effort-none");
        await w.ClickAsync(Row("antigravity", "haiku"));
        Assert.Equal(["Thinking off", "[Thinking on]"], Levels());
        await w.ClickAsync(w.Button("Thinking off"));
        Assert.Equal(("false", "Thinking off"), (w.Thread.Controller.Record.Effort, w.Thread.EffortLabel));
        w.Shot("effort-switch");
    });

    [Fact]
    public Task Another_agents_model_is_one_click_away() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        var earlier = w.Thread;
        w.Model.NewThreadCommand.Execute(null);
        w.Workspace.Settings.For("antigravity").ExecutablePath = w.Workspace.Settings.For("claude").ExecutablePath;
        w.Workspace.Settings.ModelCache["antigravity"] = [.. Switches];
        await w.ClickAsync(w.Button("Model"));
        await w.Workspace.ProbeAsync("antigravity"); // Found while the list is open.
        await w.UntilAsync(() => w.All<Button>().Any(b => b.DataContext is ProviderTab { Provider.Id: "antigravity" }), "the new agent's tab");
        await w.ClickAsync(w.Button("Antigravity"));
        await w.ClickAsync(w.All<Button>().First(b => b.DataContext is AgentOption { Model.Id: "haiku", Provider.Id: "antigravity" }));
        Assert.Equal(("antigravity", "haiku", null), (w.Thread.Controller.Record.ProviderId, w.Thread.Controller.Record.Model, w.Thread.Controller.Record.Effort));
        Assert.True(w.Model.AgentOptions.Single(o => o.IsCurrent).Model.Id == "haiku");

        // The list belongs to one thread, so it goes away with it.
        w.Model.Select(earlier);
        await w.PumpAsync();
        Assert.DoesNotContain(w.All<Button>(), b => b.DataContext is AgentOption);
        Assert.Equal("claude", earlier.Controller.Record.ProviderId);
    });

    [Fact]
    public Task Changes_are_undone_and_redone() => WindowHost.RunAsync(async w =>
    {
        var made = Path.Combine(w.Repo, "made.txt");
        await w.SendAsync("slow");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "work to begin");
        File.WriteAllText(made, "x");
        await w.ClickAsync(w.Button("Stop"));
        await w.UntilAsync(() => w.Thread.LastChanges is not null, "the changes");
        await w.ClickAsync(w.Button("Undo changes"));
        await w.UntilAsync(() => !File.Exists(made), "the undo");
        await w.ClickAsync(w.Button("Redo changes"));
        await w.UntilAsync(() => File.Exists(made), "the redo");
    });

    [Fact]
    public Task The_changes_of_a_turn_are_shown_in_the_panel() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("slow");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "work to begin");
        File.WriteAllText(Path.Combine(w.Repo, "a.txt"), "one\nchanged\n");
        await w.ClickAsync(w.Button("Stop"));
        await w.UntilAsync(() => w.Thread.LastChanges is not null, "the changes");
        File.WriteAllText(Path.Combine(w.Repo, "b.txt"), "later\n");
        await w.ClickAsync(w.Button("View"));
        await w.UntilAsync(() => w.Model.Repository.Diff?.Contains("+changed") == true, "the diff");
        Assert.Equal("a.txt", Assert.Single(w.Model.Repository.CommittedFiles).Name); // Not what was edited since.
        await w.Model.Repository.RefreshAsync(force: true);
        await w.PumpAsync();
        Assert.Contains("+changed", w.Model.Repository.Diff);
        w.Shot("turn");
    });

    [Fact]
    public Task Dragging_the_divider_resizes_the_sides() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("left");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "an answer");
        await w.PressAsync(PhysicalKey.D, command: true);
        await w.UntilAsync(() => w.Model.Panes.Count == 2, "the new side");
        double Width() => w.All<ThreadView>().First().Bounds.Width;
        var before = Width();
        await w.DragAsync(w.All<Border>().First(b => b.Name == "Divider"), 60);
        Assert.InRange(Width() - before, 50, 70);
        Assert.True(w.Workspace.Settings.PaneWeights[0] > w.Workspace.Settings.PaneWeights[1]);
        await w.DragAsync(w.All<Border>().First(b => b.Name == "Divider"), -2000);
        Assert.InRange(Width(), 305, 320);
        w.Shot("resized");
    });

    [Fact]
    public Task A_note_leads_to_what_finished_while_away() => WindowHost.RunAsync(async w =>
    {
        var clicks = new List<Action>();
        w.Model.Notify = (_, _, _, clicked) => clicks.Add(clicked);
        await w.SendAsync("slow");
        var first = w.Thread;
        w.Model.NewThreadCommand.Execute(null);
        await w.SendAsync("slow");
        var second = w.Thread;
        w.Model.NewThreadCommand.Execute(null);
        await w.SendAsync("here");
        var third = w.Thread;
        await w.UntilAsync(() => third is { IsBusy: false, Entries.Count: 2 }, "an answer");
        w.Model.WindowActive = false;
        third.Controller.Send(new Prompt("again", [])); // On screen, so it gets a notification but no note.
        await w.UntilAsync(() => clicks.Count == 1, "a notification");
        Assert.Null(w.Model.AwayText);
        w.Model.Select(first);
        third.Controller.Send(new Prompt("once more", []));
        await w.UntilAsync(() => w.Model.AwayText is not null, "a note");
        Assert.Contains("here", w.Model.AwayText);
        w.Shot("away");
        await w.ClickAsync(w.Button("Open thread"));
        Assert.Same(third, w.Thread);
        Assert.Null(w.Model.AwayText);
        w.Model.Select(second);
        clicks[0]();
        await w.PumpAsync();
        Assert.Same(third, w.Thread);
    });

    [Fact]
    public Task Labels_are_picked_for_a_new_pull_request() => WindowHost.RunAsync(async w =>
    {
        var panel = w.Model.Repository;
        w.Model.WindowActive = false; // Else the next look at git finds no remote, and takes the form away.
        await panel.RefreshAsync(force: true);
        (panel.Tab, panel.CanCreatePullRequest, panel.GitHubProblem) = (1, true, null);
        await w.PumpAsync();
        await w.ClickAsync(w.Button("Labels"));
        await w.UntilAsync(() => panel.Labels.Problem is not (null or "Asking GitHub…"), "the refusal, because there is no remote");
        panel.Labels.Offer([new("bug", "Something is broken"), new("documentation", null)]);
        panel.Labels.Problem = null;
        await w.PumpAsync();
        var filter = w.All<TextBox>().Single(t => AutomationProperties.GetName(t) == "Label");
        filter.Focus();
        await w.TypeAsync("bu");
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal(["bug"], panel.Labels.Chosen);
        await w.TypeAsync("doc");
        await w.ClickAsync(w.All<CheckBox>().Single(c => AutomationProperties.GetName(c) == "documentation"));
        await w.TypeAsync("");
        w.Shot("pick-labels");
        await w.PressAsync(PhysicalKey.Escape);
        Assert.Contains(w.All<TextBlock>(), t => t.Text == "Labels: bug, documentation");
        w.Shot("picked-labels");
    });

    [Fact]
    public Task Lines_of_a_pull_request_can_be_picked_for_a_comment_on_GitHub() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        var target = (await ProcessRunner.RunAsync("git", ["branch", "--show-current"], w.Repo)).Output.Trim();
        File.WriteAllText(Path.Combine(w.Repo, "code.cs"), "one\ntwo\nthree\n");
        foreach (string[] args in (string[][])[["switch", "-c", "feature"], ["add", "."], ["commit", "-m", "code"]]) Assert.True((await ProcessRunner.RunAsync("git", args, w.Repo)).Ok);
        var head = (await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], w.Repo)).Output.Trim();
        var panel = w.Model.Repository;
        w.Model.WindowActive = false; // Else the next look at git finds no pull request, and takes the one below away.
        await panel.RefreshAsync(force: true);
        panel.Source = panel.Sources.Single(s => s.WholeBranch);
        await w.UntilAsync(() => panel.CommittedFiles.Count == 1, "the files");
        panel.SelectedCommittedFile = panel.CommittedFiles[0];
        await w.UntilAsync(() => panel.Diff?.Contains("three") == true, "the diff");
        var diff = w.Named<DiffView>("Changes");
        var line = panel.Diff!.Split('\n').ToList().IndexOf("+two");
        var top = diff.TranslatePoint(new Point(80, line * 18 + 9), w.Window)!.Value;
        w.Window.MouseDown(top, MouseButton.Left);
        w.Window.MouseMove(top + new Point(0, 18));
        w.Window.MouseUp(top + new Point(0, 18), MouseButton.Left);
        await w.PumpAsync();
        Assert.Equal((2, 3, false), panel.Selection!.Numbers);
        Assert.False(panel.CanCommentOnGitHub);
        var pr = new PullRequest(7, "Add code", "u", "OPEN", false, "feature", target, "sam") { HeadCommit = head, Checks = [new("build", CheckState.Failed, "https://github.com/o/r/actions/runs/1/job/2")] };
        panel.PullRequest = new PullRequestViewModel(pr with { HeadCommit = "older" });
        Assert.False(panel.CanCommentOnGitHub); // Those lines may have moved.
        panel.GitHubProblem = null;
        panel.PullRequest = new PullRequestViewModel(pr) { CanReview = true };
        Assert.True(panel.CanCommentOnGitHub);
        await w.PumpAsync();
        w.Shot("review-line");
        panel.Tab = 1;
        await w.PumpAsync();
        w.Shot("review");
        Assert.DoesNotContain(w.All<Button>(), b => b.Content as string == "Ask agent to resolve");
        ReviewThread open = new("T1", "code.cs:2", false, false, true, 5, [new("sam", "Why two?", null, default)]), done = new("T2", "code.cs:3", true, false, true, 6, [new("sam", "Fine now", null, default)]);
        panel.PullRequest = new PullRequestViewModel(pr with { Threads = [done, open] }) { CanReview = true };
        await w.PumpAsync();
        Assert.Equal(["T1", "T2"], panel.ReviewThreads.Select(t => t.Thread.Id));
        w.All<TextBox>().First(t => t.PlaceholderText == "Reply").Focus();
        await w.TypeAsync("Because");
        w.Shot("review-threads");
        panel.PullRequest = new PullRequestViewModel(pr with { Threads = [done, open with { Comments = [.. open.Comments, new("ann", "Me too", null, default)] }] }) { CanReview = true };
        await w.PumpAsync();
        Assert.Equal(("Because", 2), (panel.ReviewThreads[0].Reply, panel.ReviewThreads[0].Thread.Comments.Count)); // A refresh keeps what is being typed.
        Assert.NotNull(w.Button("Post reply"));
        panel.PullRequest = new PullRequestViewModel(pr with { Mergeable = "CONFLICTING" }) { CanReview = true };
        await w.PumpAsync();
        w.Shot("conflict");
        await w.ClickAsync(w.Button("Ask agent to resolve"));
        Assert.Contains("resolve the conflicts", w.Thread.Draft);
        await w.ClickAsync(w.Button("Request changes…"));
        Assert.Null(w.Model.ConfirmText); // Says what should change first.
        panel.NewComment = "Too long";
        await w.ClickAsync(w.Button("Request changes…"));
        Assert.Contains("Request changes on #7", w.Model.ConfirmText);
    });

    [Fact]
    public Task A_page_can_be_previewed() => WindowHost.RunAsync(async w =>
    {
        w.Model.OpenPreviewCommand.Execute(null);
        await w.PumpAsync();
        w.Named<TextBox>("PreviewAddress").Focus();
        await w.TypeAsync("3999");
        Assert.Null(w.Named<WebPreview>("Web").Child);
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal("http://localhost:3999/", w.Model.Repository.Preview.Page?.ToString());
        Assert.IsType<NativeWebView>(w.Named<WebPreview>("Web").Child);
        w.Shot("preview");
        w.Model.ShowInstructionsCommand.Execute(null);
        await w.PumpAsync();
        Assert.DoesNotContain(w.All<WebPreview>(), p => p.IsEffectivelyVisible); // It would cover the list.
        w.Model.Picker!.CancelCommand.Execute(null);
        await w.PumpAsync();
        Assert.Single(w.All<WebPreview>());
    });

    [Fact]
    public Task Closing_can_leave_the_app_running() => WindowHost.RunAsync(async w =>
    {
        w.Model.ShowSettings = true;
        await w.PumpAsync();
        w.All<TabItem>().Single(t => t.Name == "ScheduleSection").IsSelected = true;
        w.Model.Schedule.AddCommand.Execute(null);
        w.Model.Schedule.Text = "Look for outdated dependencies and open a pull request for each.\nLeave major versions alone.";
        w.Model.Schedule.SaveCommand.Execute(null);
        w.Model.Schedule.AddCommand.Execute(null);
        await w.PumpAsync();
        w.Named<TextBox>("TaskText").BringIntoView();
        await w.PumpAsync();
        w.Shot("schedule");
        w.Model.KeepRunning = true;
        w.Window.Close();
        await w.PumpAsync();
        Assert.False(w.Window.IsVisible);
        w.Model.ShowWindow();
        Assert.True(w.Window.IsVisible);
        w.Model.KeepRunning = false;
    });

    [Fact]
    public Task Lines_can_be_commented_on_and_committed_alone() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        var file = Path.Combine(w.Repo, "code.cs");
        File.WriteAllText(file, string.Concat(Enumerable.Range(1, 20).Select(i => $"var x{i} = {i}; // number\n")));
        Assert.True((await ProcessRunner.RunAsync("git", ["add", "."], w.Repo)).Ok);
        Assert.True((await ProcessRunner.RunAsync("git", ["commit", "-m", "code"], w.Repo)).Ok);
        File.WriteAllText(file, File.ReadAllText(file).Replace("x2 = 2", "x2 = \"two\"").Replace("x18 = 18", "x18 = \"late\""));
        await w.Model.Repository.RefreshAsync(force: true);
        w.Model.Repository.SelectedFile = w.Model.Repository.Files.Single();
        await w.UntilAsync(() => w.Model.Repository.Diff?.Contains("late") == true, "the diff");
        var diff = w.Named<DiffView>("Changes");
        async Task Pick(int first, int last)
        {
            var top = diff.TranslatePoint(new Point(80, 0), w.Window)!.Value;
            w.Window.MouseDown(top + new Point(0, first * 18 + 9), MouseButton.Left);
            w.Window.MouseMove(top + new Point(0, last * 18 + 9));
            w.Window.MouseUp(top + new Point(0, last * 18 + 9), MouseButton.Left);
            await w.PumpAsync();
        }
        await Pick(2, 3); // The hunk's head, x1, then the old and new x2.
        Assert.Equal("line 2", w.Model.Repository.Selection!.Where);
        w.Named<TextBox>("LineComment").Focus();
        await w.TypeAsync("why text?");
        w.Shot("comment");
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal("code.cs, line 2:\n```diff\n-var x2 = 2; // number\n+var x2 = \"two\"; // number\n```\nwhy text?", w.Thread.Draft);
        Assert.Null(w.Model.Repository.Selection);
        Assert.Null(diff.SelectedText);

        await Pick(2, 3);
        await w.ClickAsync(w.Button("Commit only these lines"));
        Assert.Equal("2 lines", w.Model.Repository.Files.Single().PartLabel);
        w.Shot("part");
        w.Model.Repository.CommitMessage = "two";
        await w.ClickAsync(w.Button("Commit"));
        await w.UntilAsync(() => w.Model.Repository.Diff?.Contains("two") == false, "the rest");
        var committed = (await ProcessRunner.RunAsync("git", ["show", "HEAD:code.cs"], w.Repo)).Output;
        Assert.Contains("two", committed);
        Assert.DoesNotContain("late", committed);
        Assert.Contains("late", File.ReadAllText(file));
        Assert.Null(w.Model.Repository.Files.Single().Part);
    });

    [Fact]
    public Task A_commit_message_is_generated_and_pushed() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        var remote = Path.Combine(Path.GetDirectoryName(w.Repo)!, "remote.git");
        foreach (string[] args in (string[][])[["init", "--bare", "-b", "main", remote], ["remote", "add", "origin", remote]]) Assert.True((await ProcessRunner.RunAsync("git", args, w.Repo)).Ok);
        File.WriteAllText(Path.Combine(w.Repo, "a.txt"), "changed\n");
        var panel = w.Model.Repository;
        await panel.RefreshAsync(force: true);
        await w.PumpAsync();
        w.Shot("commit-empty");
        await w.ClickAsync(w.Button("Generate message"));
        await w.UntilAsync(() => !panel.Working && panel.CommitMessage.StartsWith("Change a.txt"), "a message");
        w.Shot("commit-generated");
        Assert.True(panel.HasChanges);
        panel.CommitMessage = "";
        await w.PumpAsync();
        await w.ClickAsync(w.Button("Generate message, commit and push"));
        await w.UntilAsync(() => panel is { Working: false, HasChanges: false }, "the commit");
        Assert.StartsWith("Change a.txt", (await ProcessRunner.RunAsync("git", ["log", "-1", "--format=%s", "main"], remote)).Output);
    });

    [Fact]
    public Task Changes_move_to_a_new_branch() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        File.WriteAllText(Path.Combine(w.Repo, "a.txt"), "changed\n");
        var panel = w.Model.Repository;
        await panel.RefreshAsync(force: true);
        await w.PumpAsync();
        await w.ClickAsync(w.Button("New branch from changes"));
        await w.UntilAsync(() => panel is { Working: false, BranchName: "feature/change-a-txt" }, "the new branch");
        w.Shot("branch-from-changes");
        Assert.True(panel.HasChanges);
    });

    [Fact]
    public Task A_terminal_opens_in_the_threads_folder() => WindowHost.RunAsync(async w =>
    {
        await w.ClickAsync(w.Button("Terminal"));
        var shell = w.Named<TerminalView>("Shell");
        string Text() { lock (shell.Session!.Screen.Gate) return shell.Session.Screen.ToString(); }
        await w.UntilAsync(() => shell.Session is { IsRunning: true } && Text().Length > 0, "a prompt");
        Assert.InRange(shell.Session!.Screen.Columns, 60, 200);
        await w.ClickAsync(shell);
        await w.TypeAsync(OperatingSystem.IsWindows() ? "Get-ChildItem -Name; \"sum $(40+2)\"" : "ls; printf '\\033[32msum %d\\033[0m\\n' $((40+2))");
        await w.PressAsync(PhysicalKey.Enter);
        await w.UntilAsync(() => Text().Contains("sum 42") && Text().Contains("a.txt"), "the answer");
        w.Shot("terminal");

        // Drag over the first lines, and what is selected can be copied. The very first is empty in macOS's bash.
        var top = shell.TranslatePoint(new Point(11, 10), w.Window)!.Value;
        w.Window.MouseDown(top, MouseButton.Left);
        w.Window.MouseMove(top + new Point(400, 60));
        w.Window.MouseUp(top + new Point(400, 60), MouseButton.Left);
        await w.PumpAsync();
        Assert.False(string.IsNullOrWhiteSpace(shell.SelectedText));

        // A program that asks for the mouse gets it, and Shift still selects.
        lock (shell.Session.Screen.Gate) shell.Session.Screen.Write("\u001b[?1000;1006h"u8);
        if (!OperatingSystem.IsWindows()) shell.Session.Send("cat -v\r");
        await w.UntilAsync(() => OperatingSystem.IsWindows() || shell.Session.IsBusy, "the program");
        w.Window.MouseDown(top, MouseButton.Left);
        w.Window.MouseUp(top, MouseButton.Left);
        Assert.Null(shell.SelectedText);
        if (!OperatingSystem.IsWindows()) await w.UntilAsync(() => Text().Contains("^[[<0;1;1M"), "the click");
        w.Window.MouseDown(top, MouseButton.Left, RawInputModifiers.Shift);
        w.Window.MouseMove(top + new Point(400, 0), RawInputModifiers.Shift);
        w.Window.MouseUp(top + new Point(400, 0), MouseButton.Left, RawInputModifiers.Shift);
        Assert.NotNull(shell.SelectedText);

        // An input method shows what it composes at the cursor, and keeps the keys meanwhile.
        var request = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        shell.RaiseEvent(request);
        Assert.True(request.Client!.CursorRectangle.Width > 1);
        request.Client.SetPreeditText("にほん");
        var before = Text();
        await w.PressAsync(PhysicalKey.Enter);
        w.Shot("composing");
        Assert.Equal(before, Text());
        request.Client.SetPreeditText(null);
        await w.TypeAsync("日本");
        await w.UntilAsync(() => OperatingSystem.IsWindows() || Text().Contains("日本"), "the text");

        // Another one beside it. Closing it brings the first one back.
        var first = shell.Session;
        w.Model.NewTerminalCommand.Execute(null);
        await w.UntilAsync(() => shell.Session is { IsRunning: true } && shell.Session != first, "a second shell");
        w.Shot("terminal-tabs");
        w.Model.CloseTabCommand.Execute(w.Model.TerminalTabs![1]);
        if (w.Model.ConfirmText is not null) await w.ClickAsync(w.Button("Close")); // A shell that is still starting counts as busy.
        await w.UntilAsync(() => shell.Session == first && w.Model.TerminalTabs.Count == 1, "the first shell");

        var session = shell.Session!;
        w.Model.ToggleTerminalCommand.Execute(null);
        await w.PumpAsync();
        Assert.False(shell.IsEffectivelyVisible);
        Assert.True(session.IsRunning);
        w.Window.KeyPressQwerty(PhysicalKey.Backquote, RawInputModifiers.Control);
        await w.UntilAsync(() => shell.IsEffectivelyVisible && shell.IsFocused, "the terminal again");
        Assert.Same(session, shell.Session);
    });

    [Fact]
    public Task An_unexpected_error_is_shown_and_the_app_goes_on() => WindowHost.RunAsync(async w =>
    {
        var log = Path.Combine(Log.Start(w.Workspace.Store.Home), "switchyard.log");
        Safety.WatchWindow(w.Model.Report);
        Dispatcher.UIThread.Post(() => throw new InvalidOperationException("a surprise"));
        await w.PumpAsync();
        Assert.Contains("a surprise", w.Model.Message);
        Assert.Contains("a surprise", File.ReadAllText(log));
        await w.SendAsync("still here");
        await w.UntilAsync(() => w.Thread.Entries.Count == 2, "an answer afterwards");
    });

    [Fact]
    public Task A_message_is_saved_as_a_prompt_and_used_again() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        w.Window.MouseMove(w.All<TextBlock>().Last(t => t.Text == "hello").TranslatePoint(new Point(2, 2), w.Window)!.Value);
        await w.PumpAsync();
        await w.ClickAsync(w.Button("Save prompt"));
        await w.UntilAsync(() => w.All<TextBox>().Any(t => t.Name == "PromptName"), "the form");
        w.Named<TextBox>("PromptName").Focus();
        await w.TypeAsync("Greet");
        w.Shot("prompt-form");
        await w.ClickAsync(w.Button("Save"));
        await w.ClickAsync(w.Button("Done"));
        await w.ClickAsync(w.Button("Saved prompts"));
        w.Shot("prompts");
        await w.PressAsync(PhysicalKey.Enter);
        Assert.Equal("hello", w.Thread.Draft);
    });

    [Fact]
    public Task A_scheduled_task_is_added_and_edited() => WindowHost.RunAsync(async w =>
    {
        w.Model.ToggleSettingsCommand.Execute(null);
        await w.PumpAsync(500);
        w.Named<TabItem>("ScheduleSection").IsSelected = true;
        await w.PumpAsync();
        await w.ClickAsync(w.Button("Add a task"));
        w.Named<TextBox>("TaskText").Focus();
        await w.TypeAsync("Look at the dependencies");
        await w.ClickAsync(w.Button("Add"));
        var task = Assert.Single(w.Workspace.Settings.Schedule);
        await w.ClickAsync(w.Button("Edit"));
        w.Shot("schedule-edit");
        Assert.Equal("Look at the dependencies", w.Named<TextBox>("TaskText").Text);
        await w.ClickAsync(w.All<CheckBox>().Single());
        await w.ClickAsync(w.Button("Save"));
        Assert.Same(task, Assert.Single(w.Workspace.Settings.Schedule));
        Assert.False(task.UseWorktree);
        Assert.DoesNotContain(w.All<TextBox>(), t => t.Name == "TaskText");
    });

    [Fact]
    public Task Settings_open_and_close() => WindowHost.RunAsync(async w =>
    {
        await w.SendAsync("hello");
        await w.UntilAsync(() => w.Thread is { IsBusy: false, Entries.Count: 2 }, "an answer");
        w.Model.ToggleSettingsCommand.Execute(null);
        await w.PumpAsync(500);
        Assert.Equal("1 turn", w.Model.Usage.Total?.Turns);
        Assert.Single(w.All<SettingsView>());
        w.Shot("settings");
        foreach (var section in w.All<TabItem>().Where(t => t.FindAncestorOfType<SettingsView>() is not null).ToList())
        {
            section.IsSelected = true;
            await w.PumpAsync();
            w.Shot($"settings-{section.Header}");
        }
        w.Model.Theme = AppTheme.Dark;
        await w.ClickAsync(w.Button("Done"));
        Assert.Empty(w.All<SettingsView>());
    });

    [Fact]
    public Task The_text_generation_model_is_chosen_in_the_settings() => WindowHost.RunAsync(async w =>
    {
        w.Model.ToggleSettingsCommand.Execute(null);
        w.Model.SettingsSection = 1;
        await w.PumpAsync(500);
        ComboBox Box(string name) => w.All<ComboBox>().Single(b => AutomationProperties.GetName(b) == name);
        Assert.DoesNotContain(w.All<ComboBox>(), b => AutomationProperties.GetName(b) == "Text generation model");
        Box("Text generation agent").SelectedItem = w.Model.TextModel.Agents.Single(a => a.Id == "claude");
        await w.PumpAsync();
        Box("Text generation model").SelectedItem = w.Model.TextModel.Models.Single(m => m.Id == "sonnet");
        await w.PumpAsync();
        Box("Text generation effort").SelectedItem = w.Model.TextModel.Efforts.Single(e => e.Id == "medium");
        await w.PumpAsync();
        Assert.Equal(("claude", "sonnet", "medium"), w.Workspace.GetTextModel());
        // The agent reports its models again.
        await w.Workspace.ProbeAsync("claude");
        await w.PumpAsync();
        Assert.Equal("sonnet", (Box("Text generation model").SelectedItem as ModelOption)?.Id);
        Assert.Equal(("claude", "sonnet", "medium"), w.Workspace.GetTextModel());
        Box("Text generation agent").BringIntoView();
        await w.PumpAsync();
        w.Shot("text-model");
    });

    [Fact]
    public Task The_permissions_of_new_threads_are_chosen_in_the_settings() => WindowHost.RunAsync(async w =>
    {
        w.Model.ToggleSettingsCommand.Execute(null);
        w.Model.SettingsSection = 1;
        await w.PumpAsync(500);
        var box = w.All<ComboBox>().Single(b => AutomationProperties.GetName(b) == "Default permissions");
        Assert.Equal("Last used", (box.SelectedItem as DefaultModeChoice)?.Name);
        box.SelectedItem = MainViewModel.DefaultModes.Single(m => m.Mode == PermissionMode.AutoEdit);
        box.BringIntoView();
        await w.PumpAsync();
        w.Shot("default-permissions");
        await w.ClickAsync(w.Button("Done"));
        Assert.Equal(PermissionMode.AutoEdit, w.Workspace.Settings.DefaultMode);
        Assert.Equal(PermissionMode.AutoEdit, w.Thread.Mode.Mode); // The unused thread that was already open.
    });
}
