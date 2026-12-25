using System.Text.Json.Nodes;
using Switchyard.App.Controls;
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
