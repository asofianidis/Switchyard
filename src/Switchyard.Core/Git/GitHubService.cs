using System.Text.Json;
using System.Text.Json.Nodes;
using Switchyard.Core.Providers;

namespace Switchyard.Core.Git;

public enum CheckState { Pending, Passed, Failed, Skipped }

public sealed record PullRequestCheck(string Name, CheckState State, string? Url);

public sealed record PullRequestComment(string Author, string Body, string? State, DateTimeOffset At, string? Location = null);

public sealed record PullRequest(int Number, string Title, string Url, string State, bool IsDraft, string HeadBranch, string BaseBranch, string Author)
{
    public string Body { get; init; } = "";
    public string? ReviewDecision { get; init; }
    public string? Mergeable { get; init; }
    public string? HeadCommit { get; init; }
    public bool AutoMerge { get; init; }
    public int Additions { get; init; }
    public int Deletions { get; init; }
    public IReadOnlyList<PullRequestCheck> Checks { get; init; } = [];
    public IReadOnlyList<PullRequestComment> Comments { get; init; } = [];

    public bool IsOpen => State == "OPEN";
    public CheckState? Overall => Checks.Count == 0 ? null
        : Checks.Any(c => c.State == CheckState.Failed) ? CheckState.Failed
        : Checks.Any(c => c.State == CheckState.Pending) ? CheckState.Pending : CheckState.Passed;
}

public sealed class GitHubException(string message) : Exception(message);

/// <summary>GitHub through the user's signed-in `gh`, so Switchyard never holds a token.</summary>
public sealed class GitHubService
{
    const string Summary = "number,title,url,state,isDraft,headRefName,baseRefName,author,reviewDecision,mergeable,additions,deletions,statusCheckRollup,isCrossRepository,headRefOid,autoMergeRequest";
    static readonly Dictionary<string, string> Quiet = new() { ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["NO_COLOR"] = "1", ["GIT_TERMINAL_PROMPT"] = "0" };

    static async Task<ProcessResult> TryAsync(string path, IEnumerable<string> args, string? input = null)
    {
        try { return await ProcessRunner.RunAsync("gh", args, path, Quiet, timeout: TimeSpan.FromSeconds(90), input: input); }
        catch (FileNotFoundException) { throw new GitHubException("Install the GitHub CLI (https://cli.github.com) to see pull requests."); }
        catch (Exception e) when (e is TimeoutException or System.ComponentModel.Win32Exception or DirectoryNotFoundException) { throw new GitHubException(e.Message); }
    }

    static async Task<string> RunAsync(string path, IEnumerable<string> args, string? input = null)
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
        // Comments on lines are only in the REST API. The rest is still worth showing when that fails.
        var lines = await TryAsync(path, ["api", $"repos/{{owner}}/{{repo}}/pulls/{number}/comments?per_page=100"]);
        return lines.Ok && Parse(lines.Output) is JsonArray comments
            ? pr with { Comments = pr.Comments.Concat(comments.OfType<JsonObject>().Select(ReadLineComment)).OrderBy(c => c.At).ToList() } : pr;
    }

    public static PullRequestComment ReadLineComment(JsonObject c)
    {
        var line = c.Long("line") ?? c.Long("original_line");
        return new PullRequestComment(c.Obj("user").Str("login") ?? "", c.Str("body") ?? "", c.Long("line") is null && line is not null ? "Outdated" : null,
            Date(c.Str("created_at")), line is null ? c.Str("path") : $"{c.Str("path")}:{line}");
    }

    public async Task<IReadOnlyList<PullRequest>> ListOpenAsync(string path) =>
        (Parse(await RunAsync(path, ["pr", "list", "--limit", "50", "--json", Summary])) as JsonArray)?.OfType<JsonObject>().Select(Read).ToList() ?? [];

    public async Task<string> CreateAsync(string path, string title, string body, string? baseBranch, bool draft)
    {
        List<string> args = ["pr", "create", "--title", title, "--body-file", "-"];
        if (baseBranch is { Length: > 0 }) args.AddRange(["--base", baseBranch]);
        if (draft) args.Add("--draft");
        return (await RunAsync(path, args, body)).Trim().Split('\n')[^1];
    }

    /// <summary>Merges the commit the user was looking at, so one pushed a moment ago is refused. With whenReady, GitHub waits for checks and reviews.</summary>
    public Task MergeAsync(string path, PullRequest pr, string method, bool whenReady) =>
        RunAsync(path, ["pr", "merge", $"{pr.Number}", $"--{method}", .. (string[])(whenReady ? ["--auto"] : []), .. (string[])(pr.HeadCommit is { } head ? ["--match-head-commit", head] : [])]);

    public Task CancelAutoMergeAsync(string path, int number) => RunAsync(path, ["pr", "merge", $"{number}", "--disable-auto"]);
    public Task CommentAsync(string path, int number, string body) => RunAsync(path, ["pr", "comment", $"{number}", "--body-file", "-"], body);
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
