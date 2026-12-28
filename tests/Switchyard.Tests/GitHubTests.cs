using System.Text.Json.Nodes;
using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;

namespace Switchyard.Tests;

public class GitHubTests
{
    readonly List<(string Args, string? Input)> _calls = [];

    GitHubService Service(string output = "") => new((_, args, input) =>
    {
        _calls.Add((string.Join(' ', args), input));
        return Task.FromResult(new ProcessResult(0, output, ""));
    });

    static PullRequest Pr(params PullRequestCheck[] checks) => new(7, "T", "u", "OPEN", false, "f", "main", "someone") { HeadCommit = "abc", Checks = checks };

    [Fact]
    public async Task Reviews_send_the_text_only_when_there_is_some()
    {
        await Service().ReviewAsync("", 7, ReviewVerdict.Approve, "");
        await Service().ReviewAsync("", 7, ReviewVerdict.RequestChanges, "Too long");
        Assert.Equal([("pr review 7 --approve", null), ("pr review 7 --request-changes --body-file -", "Too long")], _calls);
    }

    [Fact]
    public async Task Line_comments_name_the_side_and_the_range()
    {
        await Service().CommentOnLinesAsync("", Pr(), new DiffLines("a.cs", 4, 6, false), "Why?");
        await Service().CommentOnLinesAsync("", Pr(), new DiffLines("a.cs", 9, 9, true), "Keep");
        Assert.All(_calls, c => Assert.Equal("api --method POST repos/{owner}/{repo}/pulls/7/comments --input -", c.Args));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"body":"Why?","commit_id":"abc","path":"a.cs","line":6,"side":"RIGHT","start_line":4,"start_side":"RIGHT"}"""), JsonNode.Parse(_calls[0].Input!)));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"body":"Keep","commit_id":"abc","path":"a.cs","line":9,"side":"LEFT"}"""), JsonNode.Parse(_calls[1].Input!)));
    }

    [Fact]
    public async Task A_new_pull_request_gets_its_reviewers_assignees_and_labels()
    {
        IReadOnlyList<string> sent = [];
        var service = new GitHubService((_, args, _) => { sent = args; return Task.FromResult(new ProcessResult(0, "https://github.com/o/r/pull/8\n", "")); });
        Assert.Equal("https://github.com/o/r/pull/8", await service.CreateAsync("", "T", "B", "main", false, new(["sam", "org/team"], ["me"], ["good first issue", "a, \"b\""])));
        Assert.Equal(["pr", "create", "--title", "T", "--body-file", "-", "--base", "main", "--reviewer", "sam", "--reviewer", "org/team", "--assignee", "me", "--label", "good first issue", "--label", "\"a, \"\"b\"\"\""], sent);
        await service.CreateAsync("", "T", "B", null, true);
        Assert.Equal(["pr", "create", "--title", "T", "--body-file", "-", "--draft"], sent);
    }

    [Fact]
    public async Task The_people_and_labels_to_choose_from_are_read()
    {
        var service = new GitHubService((_, args, _) => Task.FromResult(new ProcessResult(0, args[0] == "api" ? "me\n" : """{"assignableUsers":[{"login":"me","name":""},{"login":"sam","name":"Sam S"}],"labels":[{"name":"bug","description":"Broken"},{"name":"docs","description":""}]}""", "")));
        var choices = await service.GetChoicesAsync("");
        Assert.Equal([new("me", null), new("sam", "Sam S")], choices.People);
        Assert.Equal([new("bug", "Broken"), new("docs", null)], choices.Labels);
        Assert.Equal("me", choices.Me);
    }

    static string Listed(params int[] numbers) => $"[{string.Join(',', numbers.Select(n => $$"""{"number":{{n}},"title":"T{{n}}","url":"https://github.com/o/r/pull/{{n}}","state":"OPEN","updatedAt":"2026-01-0{{n}}T00:00:00Z"}"""))}]";

    static ProcessResult Answer(IReadOnlyList<string> args) => new(0, args.Contains("--author") ? Listed(1) : args.Contains("review-requested:@me") ? Listed(1, 2) : Listed(1, 2, 3, 4), "");

    [Fact]
    public async Task Open_pull_requests_are_sorted_by_what_they_are_to_the_user()
    {
        var sorted = await new GitHubService((_, args, _) => Task.FromResult(Answer(args))).ListSortedAsync("");
        Assert.Equal([1], sorted!.Mine.Select(p => p.Number));
        Assert.Equal([2], sorted.ToReview.Select(p => p.Number)); // Nobody reviews their own.
        Assert.Equal([3, 4], sorted.Others.Select(p => p.Number));
        Assert.False(sorted.More);
        Assert.Null(await new GitHubService((_, _, _) => Task.FromResult(new ProcessResult(1, "", "no git remotes found"))).ListSortedAsync(""));
    }

    [Fact]
    public async Task A_pull_request_no_longer_waits_once_the_user_has_reviewed_it()
    {
        var reviews = "";
        string Pr(int number) => $$"""{"number":{{number}},"title":"T","url":"https://github.com/o/r/pull/{{number}}","state":"OPEN","latestReviews":[{{reviews}}]}""";
        // The search still says that a review is requested.
        var service = new GitHubService((_, args, _) => Task.FromResult(new ProcessResult(0, args[0] == "api" ? "me\n" : args.Contains("--author") ? "[]" : $"[{Pr(5)}]", "")));
        async Task<(int ToReview, int Others)> Count() => await service.ListSortedAsync("") is { } sorted ? (sorted.ToReview.Count, sorted.Others.Count) : default;
        Assert.Equal((1, 0), await Count());
        reviews = """{"author":{"login":"sam"},"state":"APPROVED"}""";
        Assert.Equal((1, 0), await Count()); // Someone else's.
        reviews = """{"author":{"login":"me"},"state":"PENDING"}""";
        Assert.Equal((1, 0), await Count()); // Begun, but not submitted.
        foreach (var state in new[] { "APPROVED", "CHANGES_REQUESTED", "COMMENTED" })
        {
            reviews = $$"""{"author":{"login":"me"},"state":"{{state}}"}""";
            Assert.Equal((0, 1), await Count());
        }
    }

    [Fact]
    public async Task Pull_requests_of_all_projects_are_listed_together()
    {
        await using var host = new TestHost();
        var projects = new System.Collections.ObjectModel.ObservableCollection<ProjectViewModel>();
        foreach (var name in new[] { "one", "same", "broken", "plain" })
        {
            var path = Directory.CreateDirectory(Path.Combine(host.Root, name)).FullName;
            if (name != "plain") Directory.CreateDirectory(Path.Combine(path, ".git"));
            projects.Add(new ProjectViewModel(host.Workspace.AddProject(path), host.Workspace));
        }
        var broken = true;
        host.Workspace.GitHub = new GitHubService((path, args, _) => Task.FromResult(path.EndsWith("broken") && broken ? new ProcessResult(1, "", "no access") : Answer(args)));
        var page = new PullRequestsViewModel(host.Workspace, projects, (_, _) => throw new GitHubException("cannot check out"));
        await page.RefreshAsync();
        Assert.Equal([1], page.Mine.Items.Select(p => p.Pr.Number)); // Once, though two folders have it.
        Assert.Equal([2], page.ToReview.Items.Select(p => p.Pr.Number));
        Assert.Equal([4, 3], page.Others.Items.Select(p => p.Pr.Number));
        Assert.Equal("broken: no access", page.Problem);
        await page.StartThreadCommand.ExecuteAsync(page.Mine.Items[0]);
        Assert.Contains("cannot check out", page.Problem);
        broken = false;
        await page.RefreshAsync();
        Assert.Null(page.Problem);
        while (projects.Count > 1) projects.RemoveAt(0);
        page.Show();
        Assert.False(page.HasLists);
        Assert.Equal("None of your projects has a repository on GitHub.", page.Status);
    }

    [Fact]
    public void Names_are_picked_from_a_list_or_typed()
    {
        var list = new PickListViewModel("Reviewers", "");
        list.Offer([new("sam", "Sam S"), new("samantha", null), new("ann", null)]);
        Assert.Equal("Reviewers", list.Label);
        list.Filter = "sam";
        Assert.Equal(["sam", "samantha"], list.Shown.Select(p => p.Name));
        Assert.Null(list.AddLabel);
        list.AcceptCommand.Execute(null); // The one with exactly that name.
        Assert.Equal("", list.Filter);
        list.Filter = "org/team";
        Assert.Equal("Add “org/team”", list.AddLabel);
        list.AcceptCommand.Execute(null);
        Assert.Equal("Reviewers: sam, org/team", list.Label);
        list.Offer([new("ann", null)]); // GitHub answers late.
        Assert.Equal(["org/team", "sam"], list.Chosen.Order());
        list.Choose([]);
        Assert.Empty(list.Chosen);
    }

    [Fact]
    public async Task What_was_picked_stays_with_its_thread_and_is_sent_once()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var remote = Path.Combine(host.Root, "remote.git");
        foreach (string[] args in new[] { new[] { "init", "--bare", "-b", "main", remote }, ["remote", "add", "origin", remote], ["push", "-u", "origin", "main"], ["switch", "-c", "feature"] })
            Assert.True((await ProcessRunner.RunAsync("git", args, host.Project.Path)).Ok);
        await File.WriteAllTextAsync(Path.Combine(host.Project.Path, "b.txt"), "new\n");
        await host.CommitAllAsync("second");
        List<string> created = [];
        var refuse = true;
        host.Workspace.GitHub = new GitHubService((_, args, _) =>
        {
            var line = string.Join(' ', args);
            if (line.StartsWith("pr create")) { created.Add(line); return Task.FromResult(refuse ? new ProcessResult(1, "", "could not add label") : new ProcessResult(0, "https://github.com/o/r/pull/8", "")); }
            if (line.StartsWith("pr view")) return Task.FromResult(new ProcessResult(1, "", "no pull requests found"));
            if (line.StartsWith("repo view")) return Task.FromResult(new ProcessResult(0, """{"assignableUsers":[{"login":"me"},{"login":"sam"}],"labels":[{"name":"bug"}]}""", ""));
            return Task.FromResult(new ProcessResult(0, args[0] == "api" ? "me" : "[]", ""));
        });
        List<string> said = [];
        var panel = new RepositoryViewModel(host.Workspace, said.Add, (_, _, _) => { });
        var (a, b) = (new ThreadViewModel(host.Workspace, host.Thread("acp")), new ThreadViewModel(host.Workspace, host.Thread("acp")));
        await panel.ShowAsync(a);
        Assert.True(panel.CanCreatePullRequest);
        await panel.LoadChoicesCommand.ExecuteAsync(null);
        Assert.Equal(["sam"], panel.Reviewers.Shown.Select(p => p.Name)); // Nobody reviews their own.
        Assert.Equal(["me", "sam"], panel.Assignees.Shown.Select(p => p.Name));
        panel.Reviewers.Shown[0].Chosen = panel.Labels.Shown[0].Chosen = true;
        await panel.ShowAsync(b);
        Assert.Empty(panel.Reviewers.Chosen);
        await panel.ShowAsync(a);
        await panel.CreatePullRequestCommand.ExecuteAsync(null);
        Assert.Equal(["could not add label"], said);
        Assert.Equal(["bug"], panel.Labels.Chosen); // To correct and try again.
        refuse = false;
        await panel.CreatePullRequestCommand.ExecuteAsync(null);
        Assert.EndsWith("--reviewer sam --label bug", created[^1]);
        Assert.Empty(panel.Labels.Chosen);
    }

    [Fact]
    public async Task Each_failed_run_is_started_once_more()
    {
        const string run = "https://github.com/o/r/actions/runs/";
        await Service().RerunFailedAsync("", Pr(new("a", CheckState.Failed, run + "11/job/1"), new("b", CheckState.Failed, run + "11/job/2"), new("c", CheckState.Passed, run + "12/job/3"), new("d", CheckState.Failed, "https://ci.example.com/5")));
        Assert.Equal("run rerun 11 --failed", Assert.Single(_calls).Args);
    }

    [Fact]
    public async Task Review_threads_are_read_answered_and_resolved()
    {
        const string answer = """
            {"data":{"node":{"reviewThreads":{"nodes":[
              {"id":"T1","isResolved":false,"isOutdated":false,"path":"a.cs","line":4,"originalLine":3,"viewerCanReply":true,"viewerCanResolve":true,"viewerCanUnresolve":false,
               "comments":{"nodes":[{"databaseId":55,"author":{"login":"sam"},"body":"Why?","createdAt":"2026-01-02T03:04:05Z"},{"databaseId":56,"author":null,"body":"Because","createdAt":"2026-01-02T04:04:05Z"}]}},
              {"id":"T2","isResolved":true,"isOutdated":true,"path":"b.cs","line":null,"originalLine":9,"viewerCanReply":false,"viewerCanResolve":true,"viewerCanUnresolve":false,"comments":{"nodes":[]}}]}}}}
            """;
        var service = new GitHubService((_, args, input) =>
        {
            _calls.Add((string.Join(' ', args), input));
            return Task.FromResult(new ProcessResult(0, args[0] == "pr" ? """{"number":7,"id":"PR1","state":"OPEN","url":"https://git.example.com/o/r/pull/7"}""" : answer, ""));
        });
        var pr = await service.GetAsync("", 7);
        Assert.Equal("api graphql --hostname git.example.com --input -", _calls[^1].Args);
        Assert.Equal("PR1", (string?)JsonNode.Parse(_calls[^1].Input!)!["variables"]!["id"]);
        Assert.Equal(("a.cs:4", false, true, 55L), (pr.Threads[0].Location, pr.Threads[0].IsResolved, pr.Threads[0].CanSettle, pr.Threads[0].ReplyTo));
        Assert.Equal(["Why?", "Because"], pr.Threads[0].Comments.Select(c => c.Body));
        Assert.Equal(("b.cs:9", true, false, null), (pr.Threads[1].Location, pr.Threads[1].IsOutdated, pr.Threads[1].CanSettle, pr.Threads[1].ReplyTo));

        await service.ReplyAsync("", pr with { Url = "https://github.com/o/r/pull/7" }, pr.Threads[0], "Done");
        Assert.Equal("api --method POST repos/{owner}/{repo}/pulls/7/comments/55/replies --input -", _calls[^1].Args);
        Assert.Equal("Done", (string?)JsonNode.Parse(_calls[^1].Input!)!["body"]);
        await service.SettleAsync("", pr, pr.Threads[0], true);
        Assert.Contains("resolveReviewThread(input: { threadId: $id })", (string?)JsonNode.Parse(_calls[^1].Input!)!["query"]);
    }

    [Fact]
    public async Task Merged_ones_from_the_forks_of_others_are_left_out()
    {
        static string One(int number, string author, bool fork) => $$"""{"number":{{number}},"author":{"login":"{{author}}"},"isCrossRepository":{{(fork ? "true" : "false")}},"mergedAt":"2026-01-02T03:04:05Z"}""";
        var service = new GitHubService((_, args, _) => Task.FromResult(new ProcessResult(0, args[0] == "api" ? "me\n" : $"[{One(1, "sam", false)},{One(2, "sam", true)},{One(3, "me", true)}]", "")));
        var merged = await service.ListMergedAsync("");
        Assert.Equal([1, 3], merged.Select(p => p.Number));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), merged[0].MergedAt);
    }

    [Fact]
    public async Task Issues_are_read()
    {
        var issues = await Service("""[{"number":3,"title":"Broken","author":{"login":"sam"},"updatedAt":"2026-01-02T03:04:05Z"}]""").ListIssuesAsync("");
        Assert.Equal(new Issue(3, "Broken", "sam", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)), Assert.Single(issues));
    }
}
