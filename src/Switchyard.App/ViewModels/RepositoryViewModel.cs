using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed partial class FileViewModel(FileChange change) : ObservableObject
{
    [ObservableProperty] public partial FileChange Change { get; set; } = change;
    [ObservableProperty] public partial bool Included { get; set; } = true;
    public string Name => Path.GetFileName(Change.Path.TrimEnd('/'));
    public string Folder => Path.GetDirectoryName(Change.Path)?.Replace('\\', '/') ?? "";
    public string Letter => Change.Kind switch { ChangeKind.Added or ChangeKind.Untracked => "A", ChangeKind.Deleted => "D", ChangeKind.Renamed => "R", ChangeKind.Conflicted => "!", _ => "M" };
}

public sealed record CheckViewModel(PullRequestCheck Check)
{
    public bool Passed => Check.State == CheckState.Passed;
    public bool Failed => Check.State == CheckState.Failed;
    public bool Pending => Check.State == CheckState.Pending;
}

public sealed partial class PullRequestViewModel(PullRequest pr) : ObservableObject
{
    public PullRequest Pr { get; } = pr;
    public string Number => $"#{Pr.Number}";
    public string State => Pr.State switch { "MERGED" => "Merged", "CLOSED" => "Closed", _ => Pr.IsDraft ? "Draft" : "Open" };
    public bool IsMerged => Pr.State == "MERGED";
    public bool IsClosed => Pr.State == "CLOSED";
    public bool IsReady => Pr.IsOpen && !Pr.IsDraft;
    public string Branches => $"{Pr.HeadBranch} into {Pr.BaseBranch}";
    public IReadOnlyList<CheckViewModel> Checks { get; } = pr.Checks.OrderBy(c => c.State switch { CheckState.Failed => 0, CheckState.Pending => 1, _ => 2 }).Select(c => new CheckViewModel(c)).ToList();
    public string ChecksLabel => Pr.Overall switch
    {
        null => "No checks",
        CheckState.Failed => $"{Pr.Checks.Count(c => c.State == CheckState.Failed)} of {Pr.Checks.Count} checks failed",
        CheckState.Pending => $"{Pr.Checks.Count(c => c.State == CheckState.Pending)} checks running",
        _ => "All checks passed",
    };
    public bool ChecksFailed => Pr.Overall == CheckState.Failed;
    public bool ChecksPassed => Pr.Overall == CheckState.Passed;
    public bool ChecksPending => Pr.Overall == CheckState.Pending;
    public bool HasComments => Pr.Comments.Count > 0;
    public string? Review => Pr.ReviewDecision switch { "APPROVED" => "Approved", "CHANGES_REQUESTED" => "Changes requested", "REVIEW_REQUIRED" => "Review required", _ => null };
    public bool HasConflict => Pr.IsOpen && Pr.Mergeable == "CONFLICTING";
    public bool CanMerge => IsReady && Pr.Mergeable == "MERGEABLE";
}

/// <summary>Git and GitHub for the folder of the selected thread.</summary>
public sealed partial class RepositoryViewModel(Workspace workspace, Action<string> report) : ObservableObject
{
    ThreadViewModel? _thread;
    string? _path;
    string? _pullRequestBranch;
    DateTimeOffset _pullRequestAt;
    bool _refreshing;
    IReadOnlyList<Branch> _allBranches = [];
    (string Title, string Body) _suggested = ("", "");

    public ObservableCollection<FileViewModel> Files { get; } = [];

    [ObservableProperty] public partial bool IsRepository { get; set; }
    [ObservableProperty] public partial bool HasFolder { get; set; }
    [ObservableProperty] public partial RepoStatus? Status { get; set; }
    [ObservableProperty] public partial string BranchName { get; set; } = "";
    [ObservableProperty] public partial string? SyncLabel { get; set; }
    [ObservableProperty] public partial string ChangesLabel { get; set; } = "Changes";
    [ObservableProperty] public partial bool HasChanges { get; set; }
    [ObservableProperty] public partial bool CanPush { get; set; }
    [ObservableProperty] public partial bool CanPull { get; set; }
    [ObservableProperty] public partial FileViewModel? SelectedFile { get; set; }
    [ObservableProperty] public partial string? Diff { get; set; }
    [ObservableProperty] public partial string CommitMessage { get; set; } = "";
    [ObservableProperty] public partial string BranchFilter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<Branch> Branches { get; set; } = [];
    [ObservableProperty] public partial PullRequestViewModel? PullRequest { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PullRequestViewModel> OpenPullRequests { get; set; } = [];
    [ObservableProperty] public partial bool LoadingPullRequest { get; set; }
    [ObservableProperty] public partial string? GitHubProblem { get; set; }
    [ObservableProperty] public partial bool CanCreatePullRequest { get; set; }
    [ObservableProperty] public partial string NewTitle { get; set; } = "";
    [ObservableProperty] public partial string NewBody { get; set; } = "";
    [ObservableProperty] public partial bool NewDraft { get; set; }
    [ObservableProperty] public partial bool ConfirmingMerge { get; set; }
    [ObservableProperty] public partial bool Working { get; set; }
    [ObservableProperty] public partial int Tab { get; set; }

    /// <summary>Asks the main window to open a thread on a pull request.</summary>
    public event Func<PullRequest, Task>? StartOnPullRequest;

    public async Task ShowAsync(ThreadViewModel? thread)
    {
        if (_thread is { } previous)
        {
            previous.CommitDraft = CommitMessage;
            // A suggestion the user did not touch is made again from the latest commits.
            previous.PullRequestDraft = (NewTitle, NewBody) == _suggested ? null : (NewTitle, NewBody, NewDraft);
        }
        _thread = thread;
        _path = thread?.Controller.WorkingDirectory;
        HasFolder = _path is not null;
        _pullRequestBranch = null;
        PullRequest = null;
        OpenPullRequests = [];
        SelectedFile = null;
        ConfirmingMerge = false;
        CommitMessage = thread?.CommitDraft ?? "";
        _suggested = ("", "");
        (NewTitle, NewBody, NewDraft) = thread?.PullRequestDraft ?? ("", "", false);
        Files.Clear();
        await RefreshAsync();
    }

    /// <summary>Re-reads git, and GitHub too when the branch changed or its answer is old.</summary>
    public async Task RefreshAsync(bool forceGitHub = false)
    {
        if (_thread?.Controller.WorkingDirectory is { } current && current != _path) _path = current; // Its worktree now exists.
        if (_path is not { } path || (_refreshing && !forceGitHub)) return;
        _refreshing = true;
        try
        {
            if (!await workspace.Git.IsRepositoryAsync(path)) { if (path == _path) { IsRepository = false; Status = null; BranchName = ""; HasChanges = false; ChangesLabel = "Changes"; } return; }
            var status = await workspace.Git.GetStatusAsync(path);
            if (path != _path) return;
            IsRepository = true;
            Show(status);
            if (SelectedFile is not null) await LoadDiffAsync();
            if (status is { HasRemote: true, Branch: { } branch } && (forceGitHub || branch != _pullRequestBranch || DateTimeOffset.Now - _pullRequestAt > TimeSpan.FromSeconds(60)))
                await RefreshPullRequestAsync(path, branch, status);
            else if (!status.HasRemote || status.Branch is null)
            {
                PullRequest = null;
                CanCreatePullRequest = false;
                GitHubProblem = status.HasRemote ? "Check out a branch to see its pull request." : "This repository has no remote yet.";
            }
        }
        catch (GitException e) { if (path == _path) report(e.Message); }
        finally { _refreshing = false; }
    }

    void Show(RepoStatus status)
    {
        Status = status;
        BranchName = status.Branch ?? (status.Head is { } head ? $"detached at {head[..7]}" : "no commits");
        SyncLabel = (status.Ahead, status.Behind) switch { (0, 0) => null, (var a, 0) => $"↑{a}", (0, var b) => $"↓{b}", var (a, b) => $"↑{a} ↓{b}" };
        CanPush = status.HasRemote && status.Branch is not null && status.Head is not null && (status.Upstream is null || status.Ahead > 0);
        CanPull = status.Behind > 0;
        var byPath = Files.ToDictionary(f => f.Change.Path);
        var updated = status.Files.Select(change =>
        {
            if (byPath.TryGetValue(change.Path, out var existing) && existing.Change.Kind == change.Kind) { existing.Change = change; return existing; }
            return new FileViewModel(change);
        }).ToList();
        if (!updated.SequenceEqual(Files))
        {
            var selected = SelectedFile;
            Files.Clear();
            foreach (var file in updated) Files.Add(file);
            SelectedFile = selected is null ? null : Files.FirstOrDefault(f => f.Change.Path == selected.Change.Path);
        }
        HasChanges = Files.Count > 0;
        ChangesLabel = Files.Count == 0 ? "Changes" : $"Changes {Files.Count}";
    }

    async Task RefreshPullRequestAsync(string path, string branch, RepoStatus status)
    {
        _pullRequestAt = DateTimeOffset.Now;
        try
        {
            if (branch != _pullRequestBranch) { PullRequest = null; LoadingPullRequest = true; }
            _pullRequestBranch = branch;
            var found = await workspace.GitHub.FindForBranchAsync(path, branch);
            if (found is not null) found = await workspace.GitHub.GetAsync(path, found.Number);
            var open = await workspace.GitHub.ListOpenAsync(path);
            if (path != _path || branch != _pullRequestBranch) return;
            PullRequest = found is null ? null : new PullRequestViewModel(found);
            OpenPullRequests = open.Where(p => p.Number != found?.Number).Select(p => new PullRequestViewModel(p)).ToList();
            GitHubProblem = null;
            if (_thread is not null) _thread.PullRequestLabel = found is null ? null : $"#{found.Number}";
            CanCreatePullRequest = found is not { IsOpen: true } && branch != status.DefaultBranch;
            if (CanCreatePullRequest && NewTitle.Length == 0 && NewBody.Length == 0 && status.DefaultBranch is { } target)
            {
                var commits = await workspace.Git.GetBranchCommitsAsync(path, target);
                if (path != _path || NewTitle.Length > 0 || NewBody.Length > 0) return;
                NewTitle = commits.Count == 1 ? commits[0] : commits.Count > 1 ? _thread?.Title ?? "" : "";
                NewBody = commits.Count > 1 ? string.Join('\n', commits.Select(c => $"- {c}")) : "";
                _suggested = (NewTitle, NewBody);
            }
        }
        catch (GitHubException e)
        {
            if (path != _path) return;
            GitHubProblem = e.Message;
            CanCreatePullRequest = false;
        }
        finally { if (path == _path) LoadingPullRequest = false; }
    }

    partial void OnSelectedFileChanged(FileViewModel? value) => _ = LoadDiffAsync();

    async Task LoadDiffAsync()
    {
        if (SelectedFile is not { } file || _path is not { } path) { Diff = null; return; }
        try
        {
            var diff = await workspace.Git.GetDiffAsync(path, file.Change);
            if (file == SelectedFile) Diff = diff.Length == 0 ? "No text changes to show." : diff;
        }
        catch (GitException e) { Diff = e.Message; }
    }

    async Task RunAsync(Func<string, Task> action, bool gitHub = false)
    {
        if (_path is not { } path || Working) return;
        Working = true;
        try { await action(path); }
        catch (Exception e) when (e is GitException or GitHubException) { report(e.Message); }
        finally { Working = false; }
        await RefreshAsync(gitHub);
    }

    async Task CommitCoreAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(CommitMessage)) throw new GitException("Write a commit message first.");
        var thread = _thread;
        await workspace.Git.CommitAsync(path, Files.Where(f => f.Included).Select(f => f.Change).ToList(), CommitMessage.Trim());
        if (thread == _thread) CommitMessage = "";
        else if (thread is not null) thread.CommitDraft = ""; // The user moved on while the commit ran.
    }

    [RelayCommand] Task Commit() => RunAsync(CommitCoreAsync);
    [RelayCommand] Task CommitAndPush() => RunAsync(async path => { await CommitCoreAsync(path); await workspace.Git.PushAsync(path); }, true);
    [RelayCommand] Task Push() => RunAsync(workspace.Git.PushAsync, true);
    [RelayCommand] Task Pull() => RunAsync(workspace.Git.PullAsync);
    [RelayCommand] Task Refresh() => RunAsync(p => Status?.HasRemote == true ? workspace.Git.FetchAsync(p) : Task.CompletedTask, true);
    [RelayCommand] Task Initialize() => RunAsync(workspace.Git.InitializeAsync);

    [RelayCommand]
    async Task LoadBranches()
    {
        if (_path is not { } path) return;
        try
        {
            _allBranches = await workspace.Git.GetBranchesAsync(path);
            BranchFilter = "";
            FilterBranches();
        }
        catch (GitException e) { report(e.Message); }
    }

    partial void OnBranchFilterChanged(string value) => FilterBranches();
    void FilterBranches() => Branches = _allBranches.Where(b => !b.IsCurrent && b.Name.Contains(BranchFilter.Trim(), StringComparison.OrdinalIgnoreCase)).Take(60).ToList();

    [RelayCommand] Task Checkout(Branch branch) => RunAsync(p => workspace.Git.CheckoutAsync(p, branch), true);
    [RelayCommand] Task CreateBranch() => BranchFilter.Trim() is { Length: > 0 } name ? RunAsync(p => workspace.Git.CreateBranchAsync(p, name), true) : Task.CompletedTask;

    [RelayCommand]
    Task CreatePullRequest() => RunAsync(async path =>
    {
        if (string.IsNullOrWhiteSpace(NewTitle)) throw new GitHubException("Give the pull request a title.");
        var (thread, title, body, target, draft) = (_thread, NewTitle.Trim(), NewBody, Status?.DefaultBranch, NewDraft);
        if (CanPush) await workspace.Git.PushAsync(path);
        await workspace.GitHub.CreateAsync(path, title, body, target, draft);
        if (thread == _thread) NewTitle = NewBody = "";
        else if (thread is not null) thread.PullRequestDraft = null;
    }, true);

    [RelayCommand] void OpenPullRequest(PullRequestViewModel? pr) => Platform.OpenLink((pr ?? PullRequest)?.Pr.Url);
    [RelayCommand] void OpenCheck(CheckViewModel check) => Platform.OpenLink(check.Check.Url);
    [RelayCommand] void AskMerge() => ConfirmingMerge = true;
    [RelayCommand] void CancelMerge() => ConfirmingMerge = false;

    [RelayCommand]
    Task Merge(string method)
    {
        ConfirmingMerge = false;
        return PullRequest is { } pr ? RunAsync(p => workspace.GitHub.MergeAsync(p, pr.Pr.Number, method), true) : Task.CompletedTask;
    }

    [RelayCommand] Task MarkReady() => PullRequest is { } pr ? RunAsync(p => workspace.GitHub.MarkReadyAsync(p, pr.Pr.Number), true) : Task.CompletedTask;

    [RelayCommand]
    Task StartThread(PullRequestViewModel pr) => RunAsync(async _ => { if (StartOnPullRequest is { } start) await start(pr.Pr); });

    // These fill in the message for the user to check and send. Comment text stays out of it:
    // the agent reads comments itself, under its own permission rules.
    [RelayCommand]
    void FixChecks()
    {
        if (_thread is null || PullRequest is not { } pr) return;
        var failed = pr.Pr.Checks.Where(c => c.State == CheckState.Failed).Select(c => $"- {c.Name}{(c.Url is null ? "" : $" ({c.Url})")}");
        _thread.AddToDraft($"These checks failed on pull request #{pr.Pr.Number}:\n{string.Join('\n', failed)}\n\nRead the logs with `gh`, find the cause and fix it.");
    }

    [RelayCommand]
    void AddressReview()
    {
        if (_thread is null || PullRequest is not { } pr) return;
        _thread.AddToDraft($"Read the review comments on pull request #{pr.Pr.Number} with `gh`, including the line comments. Make the changes you agree with, and tell me about any you don't.");
    }
}
