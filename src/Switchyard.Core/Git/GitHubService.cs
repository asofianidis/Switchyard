using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Switchyard.Core.Providers;

namespace Switchyard.Core.Git;

public enum CheckState { Pending, Passed, Failed, Skipped }

public sealed record PullRequestCheck(string Name, CheckState State, string? Url);

public sealed record PullRequestComment(string Author, string Body, string? State, DateTimeOffset At);

public sealed partial record PullRequest(int Number, string Title, string Url, string State, bool IsDraft, string HeadBranch, string BaseBranch, string Author)
{
    public string Body { get; init; } = "";
    public string? ReviewDecision { get; init; }
    public string? Mergeable { get; init; }
    public string? HeadCommit { get; init; }

    /// <summary>Its branch is in a fork, so a branch of that name here can be another one.</summary>
    public bool IsFromFork { get; init; }

    /// <summary>Who owns the repository that its branch is in, which can be an organization. Null when that repository was deleted.</summary>
    public string? HeadOwner { get; init; }

    /// <summary>What GitHub calls it across all repositories.</summary>
    public string? NodeId { get; init; }
    public IReadOnlyList<ReviewThread> Threads { get; init; } = [];
    public bool AutoMerge { get; init; }
    public DateTimeOffset? MergedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Who submitted a review and was not asked for another one since. Only filled where it was asked for.</summary>
    public IReadOnlyList<string> Reviewers { get; init; } = [];
    public int Additions { get; init; }
    public int Deletions { get; init; }
    public IReadOnlyList<PullRequestCheck> Checks { get; init; } = [];
    public IReadOnlyList<PullRequestComment> Comments { get; init; } = [];

    public bool IsOpen => State == "OPEN";

    /// <summary>The GitHub Actions runs that failed checks belong to.</summary>
    public IReadOnlyList<string> FailedRuns => [.. Checks.Where(c => c.State == CheckState.Failed && c.Url is not null).Select(c => ActionsRun().Match(c.Url!)).Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct()];

    [GeneratedRegex(@"/actions/runs/(\d+)")]
    private static partial Regex ActionsRun();

    public CheckState? Overall => Checks.Count == 0 ? null
        : Checks.Any(c => c.State == CheckState.Failed) ? CheckState.Failed
        : Checks.Any(c => c.State == CheckState.Pending) ? CheckState.Pending : CheckState.Passed;
}

/// <summary>A conversation about lines of a pull request.</summary>
/// <param name="ReplyTo">The comment that a reply names. Null when the user may not reply.</param>
public sealed record ReviewThread(string Id, string? Location, bool IsResolved, bool IsOutdated, bool CanSettle, long? ReplyTo, IReadOnlyList<PullRequestComment> Comments);

/// <summary>A person or a label to put on a pull request.</summary>
public sealed record PullRequestChoice(string Name, string? Detail);

/// <summary>Who and what a repository has to choose from. Me is the user, who cannot review their own work.</summary>
public sealed record PullRequestChoices(IReadOnlyList<PullRequestChoice> People, IReadOnlyList<PullRequestChoice> Labels, string? Me);

/// <summary>What to put on a new pull request. Reviewers can be teams, such as org/team.</summary>
public sealed record PullRequestExtras(IReadOnlyList<string> Reviewers, IReadOnlyList<string> Assignees, IReadOnlyList<string> Labels)
{
    public static PullRequestExtras None { get; } = new([], [], []);
}

/// <summary>The open pull requests of a repository, by what they are to the user. Each is in one list only.</summary>
/// <param name="ToReview">The user, or a team of theirs, was asked for a review and has not given it.</param>
/// <param name="More">Whether there are others that were left out.</param>
public sealed record SortedPullRequests(IReadOnlyList<PullRequest> Mine, IReadOnlyList<PullRequest> ToReview, IReadOnlyList<PullRequest> Others, bool More);

public sealed record Issue(int Number, string Title, string Author, DateTimeOffset UpdatedAt);

/// <summary>Lines of a pull request's diff. Removed ones are numbered as in the old file.</summary>
public sealed record DiffLines(string File, int First, int Last, bool Removed);

public enum ReviewVerdict { Approve, RequestChanges }

public sealed class GitHubException(string message) : Exception(message);

/// <summary>GitHub through the user's signed-in `gh`, so Switchyard never holds a token.</summary>
public sealed class GitHubService(Func<string, IReadOnlyList<string>, string?, Task<ProcessResult>>? run = null)
{
    const string Summary = "number,title,url,state,isDraft,headRefName,baseRefName,author,reviewDecision,mergeable,additions,deletions,statusCheckRollup,isCrossRepository,headRepositoryOwner,headRefOid,autoMergeRequest,mergedAt,updatedAt,id";
    static readonly Dictionary<string, string> Quiet = new() { ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["NO_COLOR"] = "1", ["GIT_TERMINAL_PROMPT"] = "0" };

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _me = new(); // By host.

    async Task<ProcessResult> TryAsync(string path, IEnumerable<string> args, string? input = null)
    {
        if (run is not null) return await run(path, [.. args], input);
        try { return await ProcessRunner.RunAsync("gh", args, path, Quiet, timeout: TimeSpan.FromSeconds(90), input: input); }
        catch (FileNotFoundException) { throw new GitHubException("Install the GitHub CLI (https://cli.github.com) to see pull requests."); }
        catch (Exception e) when (e is TimeoutException or System.ComponentModel.Win32Exception or DirectoryNotFoundException) { throw new GitHubException(e.Message); }
    }

    async Task<string> RunAsync(string path, IEnumerable<string> args, string? input = null)
    {
        var result = await TryAsync(path, args, input);
        return result.Ok ? result.Output : throw new GitHubException(result.Message);
    }

    /// <summary>The pull request that belongs to a branch: an open one first, otherwise the latest.</summary>
    public async Task<PullRequest?> FindForBranchAsync(string path, string branch)
    {
        var list = Parse(await RunAsync(path, ["pr", "list", "--head", branch, "--state", "all", "--limit", "20", "--json", Summary])) as JsonArray;
        // Someone else's fork can use the same branch name, so those only match through the lookup below.
        var own = list?.OfType<JsonObject>().Where(p => !p.Flag("isCrossRepository")).Select(Read).ToList() ?? [];
        var match = own.FirstOrDefault(p => p.IsOpen) ?? own.MaxBy(p => p.Number);
        if (match is null)
        {
            // Resolves a checked-out fork through the branch's tracking configuration.
            var view = await TryAsync(path, ["pr", "view", "--json", Summary]);
            if (!view.Ok) return view.Error.Contains("no pull requests found", StringComparison.OrdinalIgnoreCase) ? null : throw new GitHubException(view.Message);
            match = Parse(view.Output) is JsonObject found ? Read(found) : null;
            if (match?.HeadBranch != branch && match is not null && !branch.EndsWith(match.HeadBranch, StringComparison.Ordinal)) return null;
        }
        return match;
    }

    public async Task<PullRequest> GetAsync(string path, int number)
    {
        var pr = Read((JsonObject)Parse(await RunAsync(path, ["pr", "view", $"{number}", "--json", Summary + ",body,comments,reviews"]))!);
        // Comments on lines are only in the GraphQL API. The rest is still worth showing when that fails.
        var lines = await QueryAsync(path, pr, ThreadsQuery, new JsonObject { ["id"] = pr.NodeId });
        return lines.Ok ? pr with { Threads = [.. Parse(lines.Output).Obj("data").Obj("node").Obj("reviewThreads").Items("nodes").Select(ReadThread)] } : pr;
    }

    const string ThreadsQuery = "query($id: ID!) { node(id: $id) { ... on PullRequest { reviewThreads(first: 100) { nodes { id isResolved isOutdated path line originalLine viewerCanReply viewerCanResolve viewerCanUnresolve comments(first: 100) { nodes { databaseId author { login } body createdAt } } } } } } }";

    Task<ProcessResult> QueryAsync(string path, PullRequest pr, string query, JsonObject variables) =>
        TryAsync(path, ["api", "graphql", .. Host(pr), "--input", "-"], new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString());

    /// <summary>For GitHub Enterprise: unlike the other commands, `gh api` does not go by the repository.</summary>
    static string[] Host(PullRequest pr) => Uri.TryCreate(pr.Url, UriKind.Absolute, out var url) && url.Host != "github.com" ? ["--hostname", url.Host] : [];

    public static ReviewThread ReadThread(JsonObject t)
    {
        var comments = t.Obj("comments").Items("nodes").ToList();
        var resolved = t.Flag("isResolved");
        return new ReviewThread(t.Str("id") ?? "", (t.Long("line") ?? t.Long("originalLine")) is { } line ? $"{t.Str("path")}:{line}" : t.Str("path"), resolved, t.Flag("isOutdated"),
            t.Flag(resolved ? "viewerCanUnresolve" : "viewerCanResolve"), t.Flag("viewerCanReply") ? comments.FirstOrDefault().Long("databaseId") : null,
            [.. comments.Select(c => new PullRequestComment(c.Obj("author").Str("login") ?? "", c.Str("body") ?? "", null, Date(c.Str("createdAt"))))]);
    }

    /// <summary>Adds to a conversation about lines.</summary>
    public Task ReplyAsync(string path, PullRequest pr, ReviewThread thread, string body) =>
        RunAsync(path, ["api", .. Host(pr), "--method", "POST", $"repos/{{owner}}/{{repo}}/pulls/{pr.Number}/comments/{thread.ReplyTo}/replies", "--input", "-"], new JsonObject { ["body"] = body }.ToJsonString());

    /// <summary>Resolves a conversation, or opens it again.</summary>
    public async Task SettleAsync(string path, PullRequest pr, ReviewThread thread, bool resolved)
    {
        var name = resolved ? "resolveReviewThread" : "unresolveReviewThread";
        var result = await QueryAsync(path, pr, $"mutation($id: ID!) {{ {name}(input: {{ threadId: $id }}) {{ thread {{ id }} }} }}", new JsonObject { ["id"] = thread.Id });
        if (!result.Ok) throw new GitHubException(result.Message);
    }

    public async Task<IReadOnlyList<PullRequest>> ListOpenAsync(string path) =>
        (Parse(await RunAsync(path, ["pr", "list", "--limit", "50", "--json", Summary])) as JsonArray)?.OfType<JsonObject>().Select(Read).ToList() ?? [];

    const int MostListed = 100;

    /// <summary>Null when the repository has no remote. GitHub decides whose they are, so this also works where the user has another name, as on GitHub Enterprise.</summary>
    public async Task<SortedPullRequests?> ListSortedAsync(string path)
    {
        async Task<List<PullRequest>> List(string fields, params string[] which) =>
            (Parse(await RunAsync(path, ["pr", "list", .. which, "--limit", $"{MostListed}", "--json", fields])) as JsonArray)?.OfType<JsonObject>().Select(Read).Where(p => p.IsOpen).ToList() ?? [];
        try
        {
            var (all, mine, asked) = (List(Summary), List(Summary, "--author", "@me"), List(Summary + ",latestReviews", "--search", "review-requested:@me"));
            await Task.WhenAll(all, mine, asked);
            var own = mine.Result.Select(p => p.Number).ToHashSet();
            var requested = asked.Result.Where(p => !own.Contains(p.Number)).ToList();
            // The search can still give a request for a while after the review, so the reviews themselves decide.
            var me = requested.FirstOrDefault(p => p.Reviewers.Count > 0) is { } any ? await MeAsync(path, Host(any)) : null;
            var reviewed = requested.Where(p => me is not null && p.Reviewers.Contains(me, StringComparer.OrdinalIgnoreCase)).ToList();
            var toReview = requested.Except(reviewed).ToList();
            var known = own.Concat(toReview.Select(p => p.Number)).ToHashSet();
            return new(mine.Result, toReview, [.. reviewed.Concat(all.Result).Where(p => !known.Contains(p.Number)).DistinctBy(p => p.Number)], all.Result.Count == MostListed);
        }
        catch (GitHubException e) when (e.Message.Contains("no git remotes found", StringComparison.OrdinalIgnoreCase)) { return null; }
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _defaults = new();

    /// <summary>The default branch on GitHub. Asked once for each folder.</summary>
    public async Task<string> GetDefaultBranchAsync(string path)
    {
        if (_defaults.TryGetValue(path, out var known)) return known;
        var name = Parse(await RunAsync(path, ["repo", "view", "--json", "defaultBranchRef"])).Obj("defaultBranchRef").Str("name");
        return _defaults[path] = name is { Length: > 0 } ? name : throw new GitHubException("GitHub did not name a default branch.");
    }

    /// <summary>The pull requests merged lately, without those from other people's forks, whose branches can have the same names.</summary>
    public async Task<IReadOnlyList<PullRequest>> ListMergedAsync(string path)
    {
        var list = (Parse(await RunAsync(path, ["pr", "list", "--state", "merged", "--search", "sort:updated-desc", "--limit", "100", "--json", "number,title,url,state,headRefName,baseRefName,author,isCrossRepository,mergedAt"])) as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var me = list.Any(p => p.Flag("isCrossRepository")) ? await MeAsync(path) : null;
        return [.. list.Where(p => !p.Flag("isCrossRepository") || me is not null && p.Obj("author").Str("login") == me).Select(Read)];
    }

    public async Task<string> CreateAsync(string path, string title, string body, string? baseBranch, bool draft, PullRequestExtras? extras = null)
    {
        List<string> args = ["pr", "create", "--title", title, "--body-file", "-"];
        if (baseBranch is { Length: > 0 }) args.AddRange(["--base", baseBranch]);
        if (draft) args.Add("--draft");
        foreach (var name in extras?.Reviewers ?? []) args.AddRange(["--reviewer", One(name)]);
        foreach (var name in extras?.Assignees ?? []) args.AddRange(["--assignee", One(name)]);
        foreach (var name in extras?.Labels ?? []) args.AddRange(["--label", One(name)]);
        return (await RunAsync(path, args, body)).Trim().Split('\n')[^1];
    }

    /// <summary>These options take a list with commas, where a name with a comma or a quote needs quotes.</summary>
    static string One(string name) => name.AsSpan().IndexOfAny(',', '"') < 0 ? name : $"\"{name.Replace("\"", "\"\"")}\"";

    /// <summary>The first hundred of each.</summary>
    public async Task<PullRequestChoices> GetChoicesAsync(string path)
    {
        var found = Parse(await RunAsync(path, ["repo", "view", "--json", "assignableUsers,labels"]));
        static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
        return new([.. found.Items("assignableUsers").Where(u => u.Str("login") is not null).Select(u => new PullRequestChoice(u.Str("login")!, Text(u.Str("name"))))],
            [.. found.Items("labels").Where(l => l.Str("name") is not null).Select(l => new PullRequestChoice(l.Str("name")!, Text(l.Str("description"))))], await MeAsync(path));
    }

    /// <summary>Merges the commit the user was looking at, so one pushed a moment ago is refused. With whenReady, GitHub waits for checks and reviews.</summary>
    public Task MergeAsync(string path, PullRequest pr, string method, bool whenReady) =>
        RunAsync(path, ["pr", "merge", $"{pr.Number}", $"--{method}", .. (string[])(whenReady ? ["--auto"] : []), .. (string[])(pr.HeadCommit is { } head ? ["--match-head-commit", head] : [])]);

    public Task CancelAutoMergeAsync(string path, int number) => RunAsync(path, ["pr", "merge", $"{number}", "--disable-auto"]);
    public Task CommentAsync(string path, int number, string body) => RunAsync(path, ["pr", "comment", $"{number}", "--body-file", "-"], body);

    /// <summary>The user's name on GitHub, or null when it cannot be found out.</summary>
    public Task<string?> MeAsync(string path) => MeAsync(path, []);

    async Task<string?> MeAsync(string path, string[] host)
    {
        var key = string.Concat(host);
        if (_me.TryGetValue(key, out var known)) return known;
        return await TryAsync(path, ["api", .. host, "user", "--jq", ".login"]) is { Ok: true } me ? _me[key] = me.Output.Trim() : null;
    }

    public Task ReviewAsync(string path, int number, ReviewVerdict verdict, string body) =>
        RunAsync(path, ["pr", "review", $"{number}", verdict == ReviewVerdict.Approve ? "--approve" : "--request-changes", .. (string[])(body.Length > 0 ? ["--body-file", "-"] : [])], body.Length > 0 ? body : null);

    /// <summary>Comments on lines as they are in the pull request's newest commit.</summary>
    public Task CommentOnLinesAsync(string path, PullRequest pr, DiffLines lines, string body)
    {
        var side = lines.Removed ? "LEFT" : "RIGHT";
        var comment = new JsonObject { ["body"] = body, ["commit_id"] = pr.HeadCommit, ["path"] = lines.File, ["line"] = lines.Last, ["side"] = side };
        if (lines.First < lines.Last) (comment["start_line"], comment["start_side"]) = (lines.First, side);
        return RunAsync(path, ["api", "--method", "POST", $"repos/{{owner}}/{{repo}}/pulls/{pr.Number}/comments", "--input", "-"], comment.ToJsonString());
    }

    /// <summary>Runs the failed jobs again. Only checks that GitHub Actions ran can be.</summary>
    public async Task RerunFailedAsync(string path, PullRequest pr)
    {
        foreach (var id in pr.FailedRuns) await RunAsync(path, ["run", "rerun", id, "--failed"]);
    }

    public async Task<IReadOnlyList<Issue>> ListIssuesAsync(string path) =>
        (Parse(await RunAsync(path, ["issue", "list", "--limit", "200", "--json", "number,title,author,updatedAt"])) as JsonArray)?.OfType<JsonObject>()
            .Select(i => new Issue((int)(i.Long("number") ?? 0), i.Str("title") ?? "", i.Obj("author").Str("login") ?? "", Date(i.Str("updatedAt")))).ToList() ?? [];

    public Task CloseAsync(string path, int number) => RunAsync(path, ["pr", "close", $"{number}"]);
    public Task ReopenAsync(string path, int number) => RunAsync(path, ["pr", "reopen", $"{number}"]);

    public Task MarkReadyAsync(string path, int number) => RunAsync(path, ["pr", "ready", $"{number}"]);

    public Task CheckoutAsync(string path, int number) => RunAsync(path, ["pr", "checkout", $"{number}"]);

    static JsonNode? Parse(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (JsonException) { throw new GitHubException("GitHub CLI returned an answer that could not be read. Try updating gh."); }
    }

    public static PullRequest Read(JsonObject p) => new((int)(p.Long("number") ?? 0), p.Str("title") ?? "", p.Str("url") ?? "", p.Str("state") ?? "",
        p.Flag("isDraft"), p.Str("headRefName") ?? "", p.Str("baseRefName") ?? "", p.Obj("author").Str("login") ?? "")
    {
        Body = p.Str("body") ?? "",
        ReviewDecision = p.Str("reviewDecision"),
        Mergeable = p.Str("mergeable"),
        HeadCommit = p.Str("headRefOid"),
        IsFromFork = p.Flag("isCrossRepository"),
        HeadOwner = p.Obj("headRepositoryOwner").Str("login") is { Length: > 0 } owner ? owner : null,
        NodeId = p.Str("id"),
        MergedAt = p.Str("mergedAt") is { Length: > 0 } merged ? Date(merged) : null,
        UpdatedAt = Date(p.Str("updatedAt")),
        Reviewers = [.. p.Items("latestReviews").Where(r => r.Str("state") != "PENDING").Select(r => r.Obj("author").Str("login")).OfType<string>()],
        AutoMerge = p.Obj("autoMergeRequest") is not null,
        Additions = (int)(p.Long("additions") ?? 0),
        Deletions = (int)(p.Long("deletions") ?? 0),
        Checks = p.Items("statusCheckRollup").Select(ReadCheck).ToList(),
        Comments = p.Items("comments").Select(c => new PullRequestComment(c.Obj("author").Str("login") ?? "", c.Str("body") ?? "", null, Date(c.Str("createdAt"))))
            .Concat(p.Items("reviews").Where(r => r.Str("body") is { Length: > 0 } || r.Str("state") is "APPROVED" or "CHANGES_REQUESTED")
                .Select(r => new PullRequestComment(r.Obj("author").Str("login") ?? "", r.Str("body") ?? "", r.Str("state"), Date(r.Str("submittedAt")))))
            .OrderBy(c => c.At).ToList(),
    };

    static PullRequestCheck ReadCheck(JsonObject c)
    {
        // Check runs have status and conclusion; older commit statuses have only a state.
        var outcome = c.Str("conclusion") is { Length: > 0 } conclusion ? conclusion : c.Str("state") ?? c.Str("status");
        var state = outcome switch
        {
            "SUCCESS" => CheckState.Passed,
            "NEUTRAL" or "SKIPPED" => CheckState.Skipped,
            "FAILURE" or "ERROR" or "TIMED_OUT" or "CANCELLED" or "ACTION_REQUIRED" or "STARTUP_FAILURE" => CheckState.Failed,
            _ => CheckState.Pending,
        };
        return new PullRequestCheck(c.Str("name") ?? c.Str("context") ?? "check", state, c.Str("detailsUrl") ?? c.Str("targetUrl"));
    }

    static DateTimeOffset Date(string? s) => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : default;
}
