using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.App.Controls;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed partial class FileViewModel(FileChange change) : ObservableObject
{
    [ObservableProperty] public partial FileChange Change { get; set; } = change;
    [ObservableProperty] public partial bool Included { get; set; } = true;

    /// <summary>The lines to commit, when it is not the whole file.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PartLabel))] public partial DiffPart? Part { get; set; }
    public string? PartLabel => Part is { } part ? part.Lines.Count == 1 ? "1 line" : $"{part.Lines.Count} lines" : null;
    [RelayCommand] void WholeFile() => Part = null;
    public string Name => Path.GetFileName(Change.Path.TrimEnd('/'));
    public string Folder => Path.GetDirectoryName(Change.Path)?.Replace('\\', '/') ?? "";
    public string Letter => Change.Kind switch { ChangeKind.Added or ChangeKind.Untracked => "A", ChangeKind.Deleted => "D", ChangeKind.Renamed => "R", ChangeKind.Conflicted => "!", _ => "M" };
}

/// <summary>What the changes list shows: uncommitted work when From is null, otherwise the difference between two commits.</summary>
public sealed record ChangeSource(string Name, string? Detail = null, string? From = null, string? To = null, bool WholeBranch = false)
{
    public static ChangeSource Uncommitted { get; } = new("Uncommitted changes");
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
        CheckState.Pending => Pr.Checks.Count(c => c.State == CheckState.Pending) is var n && n == 1 ? "1 check running" : $"{n} checks running",
        _ => "All checks passed",
    };
    public bool ChecksFailed => Pr.Overall == CheckState.Failed;
    public bool ChecksPassed => Pr.Overall == CheckState.Passed;
    public bool ChecksPending => Pr.Overall == CheckState.Pending;
    public bool HasComments => Pr.Comments.Count > 0;
    public bool HasReview => Pr.IsOpen && (HasComments || Pr.Threads.Any(t => !t.IsResolved));
    public string? Review => Pr.ReviewDecision switch { "APPROVED" => "Approved", "CHANGES_REQUESTED" => "Changes requested", "REVIEW_REQUIRED" => "Review required", _ => null };
    /// <summary>GitHub lets nobody approve their own.</summary>
    public bool CanReview { get; init; }
    public bool CanRerun => Pr.IsOpen && Pr.FailedRuns.Count > 0;
    public bool HasConflict => Pr.IsOpen && Pr.Mergeable == "CONFLICTING";
    public bool CanMerge => IsReady && Pr.Mergeable == "MERGEABLE";
}

/// <summary>A conversation about lines. It stays the same object while the panel refreshes, so that a reply being typed does too.</summary>
public sealed partial class ReviewThreadViewModel(ReviewThread thread) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(State), nameof(SettleLabel), nameof(CanReply), nameof(IsOpen))] public partial ReviewThread Thread { get; set; } = thread;
    [ObservableProperty] public partial string Reply { get; set; } = "";

    /// <summary>Resolved ones are folded until the user wants to see them.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOpen))] public partial bool Shown { get; set; }
    public bool IsOpen => Shown || !Thread.IsResolved;
    public bool CanReply => Thread.ReplyTo is not null;
    public string? State => Thread.IsResolved ? "Resolved" : Thread.IsOutdated ? "Outdated" : null;
    public string SettleLabel => Thread.IsResolved ? "Open again" : "Resolve";
    [RelayCommand] void Toggle() => Shown = !Shown;
}

/// <summary>Git and GitHub for the folder of the selected thread.</summary>
public sealed partial class RepositoryViewModel(Workspace workspace, Action<string> report, Action<string, string, Func<Task>> confirm, Func<string, IEnumerable<string>>? terminalOutput = null) : ObservableObject
{
    public PreviewViewModel Preview { get; } = new(Path.Combine(workspace.Store.Home, "preview"), terminalOutput ?? (_ => []));

    /// <summary>All files of the folder, unlike Files, which are the changed ones.</summary>
    public FilesViewModel Browser { get; } = new(workspace, report, confirm);
    public const int FilesTab = 3;

    ThreadViewModel? _thread;
    string? _path;
    string? _pullRequestBranch;
    DateTimeOffset _pullRequestAt;
    string? _refreshing; // The folder being read, so that switching threads never waits for the last one.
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

    /// <summary>The lines picked in the diff, for a comment or for a commit of just those.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanPickLines), nameof(CanCommentOnGitHub), nameof(PickLabel), nameof(CommentHint))] public partial DiffSelection? Selection { get; set; }
    [ObservableProperty] public partial string LineComment { get; set; } = "";
    FileViewModel? ShownFile => ShowsUncommitted ? SelectedFile : SelectedCommittedFile;
    public string? DiffPath => ShownFile?.Change.Path;
    public bool CanPickLines => ShowsUncommitted && Selection is { HasChanges: true } && SelectedFile is { Change.Kind: not (ChangeKind.Deleted or ChangeKind.Conflicted) };
    public string PickLabel => SelectedFile?.Part is null ? "Commit only these lines" : "Commit these lines too";
    public string CommentHint => $"Comment on {Selection?.Where}";

    /// <summary>Only while the diff shown is the one on GitHub, or the comment would land on other lines.</summary>
    public bool CanCommentOnGitHub => Selection is not null && PullRequest?.Pr is { IsOpen: true, HeadCommit: { } head } pr && Source is { WholeBranch: true } source && source.To == head && source.Detail == $"since {pr.BaseBranch}";

    /// <summary>Puts the picked lines and the comment into the message, where more can be added before it is sent.</summary>
    [RelayCommand]
    void AddComment()
    {
        if (_thread is null || Selection is not { } selection || DiffPath is not { } file || LineComment.Trim() is not { Length: > 0 } comment) return;
        var fence = "```";
        while (selection.Text.Contains(fence, StringComparison.Ordinal)) fence += "`";
        _thread.AddToDraft($"{file}, {selection.Where}:\n{fence}diff\n{selection.Text}\n{fence}\n{comment}");
        LineComment = "";
        Selection = null;
    }

    [RelayCommand]
    Task CommentOnGitHub()
    {
        if (!CanCommentOnGitHub || Selection is not { } selection || DiffPath is not { } file || PullRequest is not { } pr || LineComment.Trim() is not { Length: > 0 } text) return Task.CompletedTask;
        return RunAsync(async path =>
        {
            await workspace.GitHub.CommentOnLinesAsync(path, pr.Pr, new DiffLines(file, selection.Numbers.First, selection.Numbers.Last, selection.Numbers.Removed), text);
            if (LineComment.Trim() == text) LineComment = "";
            if (Selection == selection) Selection = null;
        }, true);
    }

    [RelayCommand]
    void PickLines()
    {
        if (!CanPickLines || Selection is not { } selection || SelectedFile is not { } file || Diff is not { } diff) return;
        var lines = DiffPart.Split(diff);
        var picked = Enumerable.Range(selection.First, selection.Last - selection.First + 1).Where(i => lines[i].StartsWith('+') || lines[i].StartsWith('-'));
        file.Part = new DiffPart(diff, (file.Part?.Lines ?? new HashSet<int>()).Concat(picked).ToHashSet());
        file.Included = true;
        Selection = null;
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PushLabel))] public partial string CommitMessage { get; set; } = "";
    [ObservableProperty] public partial string BranchFilter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<Branch> Branches { get; set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCommentOnGitHub))] public partial PullRequestViewModel? PullRequest { get; set; }

    /// <summary>What reviewers said about lines, the open ones first.</summary>
    public ObservableCollection<ReviewThreadViewModel> ReviewThreads { get; } = [];
    readonly Dictionary<string, ReviewThreadViewModel> _knownThreads = [];

    partial void OnPullRequestChanged(PullRequestViewModel? value)
    {
        List<ReviewThreadViewModel> wanted = [];
        foreach (var thread in value?.Pr.Threads.OrderBy(t => t.IsResolved) ?? Enumerable.Empty<ReviewThread>())
        {
            if (!_knownThreads.TryGetValue(thread.Id, out var view)) _knownThreads[thread.Id] = view = new ReviewThreadViewModel(thread);
            // Records compare their lists by reference, and a new list would draw the comments again each time.
            if (view.Thread with { Comments = thread.Comments } != thread || !view.Thread.Comments.SequenceEqual(thread.Comments)) view.Thread = thread;
            wanted.Add(view);
        }
        foreach (var gone in ReviewThreads.Except(wanted).ToList()) ReviewThreads.Remove(gone);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = ReviewThreads.IndexOf(wanted[i]);
            if (at < 0) ReviewThreads.Insert(i, wanted[i]);
            else if (at != i) ReviewThreads.Move(at, i);
        }
    }

    [RelayCommand]
    Task Reply(ReviewThreadViewModel thread)
    {
        if (PullRequest is not { } pr || thread.Reply.Trim() is not { Length: > 0 } text) return Task.CompletedTask;
        return RunAsync(async path =>
        {
            await workspace.GitHub.ReplyAsync(path, pr.Pr, thread.Thread, text);
            if (thread.Reply.Trim() == text) thread.Reply = "";
        }, true);
    }

    [RelayCommand]
    Task Settle(ReviewThreadViewModel thread) => PullRequest is { } pr ? RunAsync(path => workspace.GitHub.SettleAsync(path, pr.Pr, thread.Thread, !thread.Thread.IsResolved), true) : Task.CompletedTask;
    [ObservableProperty] public partial IReadOnlyList<PullRequestViewModel> OpenPullRequests { get; set; } = [];
    [ObservableProperty] public partial bool LoadingPullRequest { get; set; }
    [ObservableProperty] public partial string? GitHubProblem { get; set; }
    [ObservableProperty] public partial bool CanCreatePullRequest { get; set; }
    [ObservableProperty] public partial string NewTitle { get; set; } = "";
    [ObservableProperty] public partial string NewBody { get; set; } = "";
    [ObservableProperty] public partial bool NewDraft { get; set; }
    [ObservableProperty] public partial bool ConfirmingMerge { get; set; }
    [ObservableProperty] public partial bool MergeWhenReady { get; set; }
    [ObservableProperty] public partial string NewComment { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<string> Bases { get; set; } = [];
    [ObservableProperty] public partial string? NewBase { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PushLabel))] public partial bool Amend { get; set; }
    [ObservableProperty] public partial bool Diverged { get; set; }
    [ObservableProperty] public partial IReadOnlyList<Stash> Stashes { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<ChangeSource> Sources { get; set; } = [ChangeSource.Uncommitted];
    [ObservableProperty] public partial ChangeSource? Source { get; set; } = ChangeSource.Uncommitted;
    [ObservableProperty] public partial bool ShowsUncommitted { get; set; } = true;
    [ObservableProperty] public partial IReadOnlyList<FileViewModel> CommittedFiles { get; set; } = [];
    [ObservableProperty] public partial FileViewModel? SelectedCommittedFile { get; set; }
    (string?, string?, string?) _sourcesFor;
    ChangeSource? _turn;
    [ObservableProperty] public partial bool Working { get; set; }
    [ObservableProperty] public partial int Tab { get; set; }
    partial void OnTabChanged(int value) { if (value == 2) Preview.Look(); if (value == FilesTab) _ = Browser.RefreshAsync(); }

    /// <summary>Asks the main window to open a thread on a pull request.</summary>
    public event Func<PullRequest, Task>? StartOnPullRequest;

    /// <summary>Asks the main window to offer the folder that already has a branch checked out.</summary>
    public event Func<Branch, string, Task>? BranchInUse;

    public async Task ShowAsync(ThreadViewModel? thread)
    {
        if (_thread is { } previous)
        {
            previous.CommitDraft = CommitMessage;
            previous.CommentDraft = NewComment;
            // A suggestion the user did not touch is made again from the latest commits.
            previous.PullRequestExtras = Extras;
            previous.PullRequestDraft = (NewTitle, NewBody) == _suggested ? null : (NewTitle, NewBody, NewDraft);
        }
        _thread = thread;
        Preview.Show(thread);
        Browser.Show(thread);
        if (Tab == FilesTab) _ = Browser.RefreshAsync();
        if (_path != thread?.Controller.WorkingDirectory) (BranchName, SyncLabel) = ("", null);
        _path = thread?.Controller.WorkingDirectory;
        HasFolder = _path is not null;
        _pullRequestBranch = null;
        PullRequest = null;
        OpenPullRequests = [];
        SelectedFile = null;
        ConfirmingMerge = false;
        Amend = false;
        NewComment = thread?.CommentDraft ?? "";
        NewBase = null;
        Stashes = [];
        _sourcesFor = default;
        _turn = null;
        Sources = [Source = ChangeSource.Uncommitted];
        CommitMessage = thread?.CommitDraft ?? "";
        _suggested = ("", "");
        (NewTitle, NewBody, NewDraft) = thread?.PullRequestDraft ?? ("", "", false);
        Extras = thread?.PullRequestExtras ?? PullRequestExtras.None;
        Files.Clear();
        await RefreshAsync();
    }

    /// <summary>Re-reads git, and GitHub too when the branch changed or its answer is old.</summary>
    public async Task RefreshAsync(bool forceGitHub = false, bool force = false)
    {
        if (_thread?.Controller.WorkingDirectory is { } current && current != _path) _path = current; // Its worktree now exists.
        IsWorktree = _thread?.Controller.Record.WorktreePath is not null;
        if (_path is not { } path || (_refreshing == path && !forceGitHub && !force)) return;
        _refreshing = path;
        try
        {
            if (!await workspace.Git.IsRepositoryAsync(path)) { if (path == _path) { IsRepository = false; Status = null; BranchName = ""; HasChanges = false; ChangesLabel = "Changes"; } return; }
            var status = await workspace.Git.GetStatusAsync(path);
            if (path != _path) return;
            IsRepository = true;
            Show(status);
            if (ShowsUncommitted && SelectedFile is not null) await LoadDiffAsync();
            await LoadSourcesAsync(path, status);
            var compared = Target(status);
            if (status is { HasRemote: true, Branch: { } branch } && (forceGitHub || branch != _pullRequestBranch || DateTimeOffset.Now - _pullRequestAt > TimeSpan.FromSeconds(60)))
            {
                await RefreshPullRequestAsync(path, branch, status);
                if (path == _path && Target(status) != compared) await LoadSourcesAsync(path, status);
            }
            else if (!status.HasRemote || status.Branch is null)
            {
                PullRequest = null;
                CanCreatePullRequest = false;
                GitHubProblem = status.HasRemote ? "Check out a branch to see its pull request." : "This repository has no remote yet.";
            }
        }
        catch (GitException e) { if (path == _path) report(e.Message); }
        finally { if (_refreshing == path) _refreshing = null; }
    }

    void Show(RepoStatus status)
    {
        Status = status;
        BranchName = status.Branch ?? (status.Head is { } head ? $"detached at {head[..7]}" : "no commits");
        SyncLabel = (status.Ahead, status.Behind) switch { (0, 0) => null, (var a, 0) => $"↑{a}", (0, var b) => $"↓{b}", var (a, b) => $"↑{a} ↓{b}" };
        CanPush = status.HasRemote && status.Branch is not null && status.Head is not null && (status.Upstream is null || status.Ahead > 0);
        CanPull = status.Behind > 0 && !status.Diverged;
        Diverged = status.Diverged;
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

    /// <summary>The branch this one is compared with: the one its pull request goes into, or the default one.</summary>
    string? Target(RepoStatus status) => PullRequest?.Pr is { IsOpen: true } pr && pr.HeadBranch.Length > 0 && _pullRequestBranch == status.Branch ? pr.BaseBranch : status.DefaultBranch;

    async Task LoadSourcesAsync(string path, RepoStatus status)
    {
        var stashes = await workspace.Git.GetStashesAsync(path);
        if (path != _path) return;
        if (!stashes.SequenceEqual(Stashes)) Stashes = stashes;
        var key = (path, status.Head, Target(status));
        if (key == _sourcesFor) return;
        var sources = new List<ChangeSource> { ChangeSource.Uncommitted };
        var turn = _turn;
        if (turn is not null) sources.Add(turn);
        if (status.Head is { } head && Target(status) is { } target && await workspace.Git.GetBranchStartAsync(path, target, status.Remote) is { } start && start != head)
            sources.Add(new ChangeSource("All commits on this branch", $"since {target}", start, head, true));
        sources.AddRange((await workspace.Git.GetHistoryAsync(path)).Select(c => new ChangeSource(c.Subject, $"{c.Id[..7]}  {c.Author}, {c.At.LocalDateTime:g}", $"{c.Id}^", c.Id)));
        if (path != _path || turn != _turn) return;
        _sourcesFor = key;
        var chosen = Source;
        Sources = sources;
        Source = sources.FirstOrDefault(s => s == chosen) ?? ChangeSource.Uncommitted;
    }

    /// <summary>Lists what one turn changed, next to the commits.</summary>
    public void ShowTurn(TurnChanges changes, string message)
    {
        Tab = 0;
        var before = _turn;
        _turn = new ChangeSource("Changes of one turn", message, changes.Before, changes.After);
        Sources = [ChangeSource.Uncommitted, _turn, .. Sources.Where(s => s.From is not null && s != before && s != _turn)];
        Source = _turn;
    }

    partial void OnSourceChanged(ChangeSource? value)
    {
        OnPropertyChanged(nameof(CanCommentOnGitHub));
        if (value is null) return; // The list is being replaced.
        ShowsUncommitted = value.From is null;
        CommittedFiles = [];
        SelectedCommittedFile = null;
        _ = ShowsUncommitted ? LoadDiffAsync() : LoadCommittedAsync(value);
    }

    async Task LoadCommittedAsync(ChangeSource source)
    {
        Diff = null;
        if (_path is not { } path) return;
        try
        {
            var from = source.From!.EndsWith('^') ? await workspace.Git.GetParentAsync(path, source.To!) : source.From;
            var files = await workspace.Git.GetChangesAsync(path, from, source.To!);
            if (source != Source || path != _path) return;
            CommittedFiles = files.Select(f => new FileViewModel(f)).ToList();
            if (source == _turn) SelectedCommittedFile = CommittedFiles.FirstOrDefault();
        }
        catch (GitException e) { report(source == _turn ? "Git no longer has the earlier versions of these files." : e.Message); }
    }

    partial void OnSelectedCommittedFileChanged(FileViewModel? value) { if (!ShowsUncommitted) _ = LoadCommittedDiffAsync(value); }

    async Task LoadCommittedDiffAsync(FileViewModel? file)
    {
        if (file is null || _path is not { } path || Source is not { From: { } start, To: { } to }) { Diff = null; return; }
        try
        {
            var from = start.EndsWith('^') ? await workspace.Git.GetParentAsync(path, to) : start;
            var diff = await workspace.Git.GetDiffAsync(path, file.Change, from, to);
            if (file == SelectedCommittedFile) Diff = diff.Length == 0 ? "No text changes to show." : diff;
        }
        catch (GitException e) { Diff = e.Message; }
    }

    Task<bool> IsWorkBranchAsync(ThreadViewModel thread, string path, string branch) => workspace.IsWorkBranchAsync(workspace.GetProject(thread.Controller.Record.ProjectId), path, branch);

    /// <summary>The user committed or proposed the thread's work on this branch, so it is the thread's own.</summary>
    async Task ClaimBranchAsync(ThreadViewModel? thread, string path, string? branch)
    {
        if (thread is not null && branch is not null && await IsWorkBranchAsync(thread, path, branch)) thread.Controller.SetBranch(branch);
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
            var me = found is { IsOpen: true } ? await workspace.GitHub.MeAsync(path) : null;
            var owner = found is not null && workspace.Settings.InboxSidebar && _thread is { } current && await IsWorkBranchAsync(current, path, branch) ? current : null;
            if (path != _path || branch != _pullRequestBranch) return;
            if (found is not null && owner is { } thread && thread == _thread)
            {
                if (thread.Controller.Record.WorktreePath == path) thread.Controller.SetBranch(branch);
                thread.Controller.SettleIfMerged(found);
            }
            PullRequest = found is null ? null : new PullRequestViewModel(found) { CanReview = found.IsOpen && found.Author != me };
            OpenPullRequests = open.Where(p => p.Number != found?.Number).Select(p => new PullRequestViewModel(p)).ToList();
            GitHubProblem = null;
            if (_thread is not null) _thread.PullRequestLabel = found is null ? null : $"#{found.Number}";
            CanCreatePullRequest = found is not { IsOpen: true } && branch != status.DefaultBranch;
            if (CanCreatePullRequest && status.Remote is { } remote)
            {
                var bases = (await workspace.Git.GetBranchesAsync(path)).Where(b => b.IsRemote && b.Name.StartsWith(remote + "/", StringComparison.Ordinal)).Select(b => b.Name[(remote.Length + 1)..]).Where(b => b != branch).ToList();
                if (path != _path) return;
                var wanted = NewBase ?? status.DefaultBranch;
                if (!bases.SequenceEqual(Bases)) Bases = bases;
                NewBase = bases.Contains(wanted ?? "") ? wanted : bases.FirstOrDefault();
            }
            if (CanCreatePullRequest && NewTitle.Length == 0 && NewBody.Length == 0 && status.DefaultBranch is { } target)
            {
                var commits = await workspace.Git.GetBranchCommitsAsync(path, target, status.Remote);
                if (path != _path || NewTitle.Length > 0 || NewBody.Length > 0) return;
                NewTitle = commits.Count == 1 ? commits[0] : commits.Count > 1 ? _thread?.Title ?? "" : "";
                NewBody = commits.Count > 1 ? string.Join('\n', commits.Select(c => $"- {c}")) : "";
                _suggested = (NewTitle, NewBody);
            }
        }
        catch (Exception e) when (e is GitHubException or GitException)
        {
            if (path != _path) return;
            GitHubProblem = e.Message;
            CanCreatePullRequest = false;
        }
        finally { if (path == _path) LoadingPullRequest = false; }
    }

    partial void OnDiffChanged(string? value) => OnPropertyChanged(nameof(DiffPath));
    partial void OnSelectedFileChanged(FileViewModel? value) { Selection = null; _ = LoadDiffAsync(); }

    async Task LoadDiffAsync()
    {
        if (!ShowsUncommitted) return;
        if (SelectedFile is not { } file || _path is not { } path) { Diff = null; return; }
        try
        {
            var diff = await workspace.Git.GetDiffAsync(path, file.Change);
            if (file.Part is { } part && part.Diff != diff)
            {
                file.Part = null;
                report($"{file.Change.Path} has changed, so the lines you chose to commit are no longer chosen.");
            }
            if (file == SelectedFile && ShowsUncommitted) Diff = diff.Length == 0 ? "No text changes to show." : diff;
        }
        catch (GitException e) { Diff = e.Message; }
    }

    async Task RunAsync(Func<string, Task> action, bool gitHub = false)
    {
        if (_path is not { } path || Working) return;
        Working = true;
        try { await action(path); }
        catch (Exception e) when (e is GitException or GitHubException or AgentException) { report(e.Message); }
        finally { Working = false; }
        await RefreshAsync(gitHub);
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(GenerateLabel))] public partial bool Generating { get; set; }
    public string GenerateLabel => Generating ? "Writing message…" : "Generate message";

    /// <summary>An amended commit without a message keeps the one it has.</summary>
    bool NeedsMessage => string.IsNullOrWhiteSpace(CommitMessage) && !Amend;
    public string PushLabel => NeedsMessage ? "Generate message, commit and push" : "Commit and push";

    /// <summary>Puts the message in the box of the thread it was asked for. False when the user has typed there in the meantime, which stays.</summary>
    async Task<bool> GenerateCoreAsync(string path, IReadOnlyList<FileViewModel> chosen)
    {
        if (_thread is not { } thread) return false;
        var before = CommitMessage;
        string message;
        Generating = true;
        try { message = await workspace.WriteCommitMessageAsync(thread.Controller.Record, path, [.. chosen.Select(f => (f.Change, f.Part))], Amend); }
        finally { Generating = false; }
        if ((thread == _thread ? CommitMessage : thread.CommitDraft) != before) return false;
        if (thread == _thread) CommitMessage = message;
        else thread.CommitDraft = message;
        return true;
    }

    [RelayCommand]
    Task GenerateMessage() => RunAsync(async path =>
    {
        if (!await GenerateCoreAsync(path, [.. Files.Where(f => f.Included)])) report("You changed the commit message in the meantime, so yours was kept.");
    });

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NewBranchLabel))] public partial bool NamingBranch { get; set; }
    public string NewBranchLabel => NamingBranch ? "Naming branch…" : "New branch";

    /// <summary>Switches to a new branch that an agent names after the selected changes, or after all when none are selected. Nothing is committed, and every change comes along.</summary>
    [RelayCommand]
    Task BranchFromChanges() => RunAsync(async path =>
    {
        if (_thread is not { } thread) return;
        var chosen = Files.Where(f => f.Included).ToList();
        if (chosen.Count == 0) chosen = [.. Files];
        var shown = (Status?.Branch, Status?.Head);
        var before = await workspace.Git.GetHeadAsync(path);
        if (before != shown) throw new GitException("The branch or its last commit has changed, so no new branch was created. Look at it again first.");
        string name;
        NamingBranch = true;
        try { name = await workspace.WriteChangesBranchNameAsync(thread.Controller.Record, path, [.. chosen.Select(f => (f.Change, f.Part))]); }
        finally { NamingBranch = false; }
        if (thread != _thread) throw new GitException("You went to another thread while the branch was named, so it was not created.");
        if (await workspace.Git.GetHeadAsync(path) != before) throw new GitException("The branch or its last commit changed while the new one was named, so it was not created.");
        await workspace.Git.CreateBranchAsync(path, name);
        await ClaimBranchAsync(thread, path, name);
    }, true);

    async Task CommitCoreAsync(string path)
    {
        if (NeedsMessage) throw new GitException("Write a commit message first.");
        var (thread, branch) = (_thread, Status?.Branch);
        var chosen = Files.Where(f => f.Included).ToList();
        var whole = chosen.Where(f => f.Part is null).Select(f => f.Change).ToList();
        if (whole.Count == chosen.Count) await workspace.Git.CommitAsync(path, whole, CommitMessage.Trim(), Amend);
        else await workspace.Git.CommitPartsAsync(path, whole, [.. chosen.Where(f => f.Part is not null).Select(f => (f.Change, f.Part!))], CommitMessage.Trim(), Amend);
        foreach (var file in chosen) file.Part = null;
        if (thread == _thread) (CommitMessage, Amend) = ("", false);
        else if (thread is not null) thread.CommitDraft = ""; // The user moved on while the commit ran.
        await ClaimBranchAsync(thread, path, branch);
    }

    [RelayCommand] Task Commit() => RunAsync(CommitCoreAsync);

    /// <summary>Writes the message too when there is none.</summary>
    [RelayCommand]
    Task CommitAndPush() => RunAsync(async path =>
    {
        if (NeedsMessage)
        {
            List<(FileViewModel File, DiffPart? Part)> Chosen() => [.. Files.Where(f => f.Included).Select(f => (f, f.Part))];
            var (thread, chosen, shown) = (_thread, Chosen(), Status?.Branch);
            var changes = chosen.Select(c => c.File.Change).ToList();
            var before = await workspace.Git.GetStampAsync(path, changes);
            if (before.Branch != shown) throw new GitException("The branch has changed, so nothing was committed. Look at it again first.");
            var written = await GenerateCoreAsync(path, [.. chosen.Select(c => c.File)]);
            var after = await workspace.Git.GetStampAsync(path, changes);
            // The message stays in the box, to be looked at and committed by hand.
            if (thread != _thread) throw new GitException("You went to another thread while the commit message was written, so nothing was committed.");
            if (!written || Amend) throw new GitException("You changed the commit message in the meantime, so nothing was committed.");
            if (after.Branch != before.Branch) throw new GitException($"The branch changed to {after.Branch ?? "none"} while the message was written, so nothing was committed.");
            if (after != before || !chosen.SequenceEqual(Chosen())) throw new GitException("The files to commit changed while the message was written, so nothing was committed. Check the message first.");
        }
        await CommitCoreAsync(path);
        await workspace.Git.PushAsync(path);
    }, true);
    [RelayCommand] Task Push() => RunAsync(workspace.Git.PushAsync, true);
    [RelayCommand] Task Pull() => RunAsync(workspace.Git.PullAsync);
    [RelayCommand] Task PullMerge() => RunAsync(p => workspace.Git.PullDivergedAsync(p, rebase: false), true);
    [RelayCommand] Task PullRebase() => RunAsync(p => workspace.Git.PullDivergedAsync(p, rebase: true), true);
    [RelayCommand] Task StashAll() => RunAsync(p => workspace.Git.StashAsync(p, CommitMessage.Trim()));
    [RelayCommand] Task RestoreStash(Stash stash) => RunAsync(p => workspace.Git.RestoreStashAsync(p, stash));


    [RelayCommand]
    void DropStash(Stash stash)
    {
        var path = _path;
        confirm($"Delete the stash \"{stash.Text}\"? The changes in it are lost.", "Delete", () => path is null || path != _path ? Task.CompletedTask : RunAsync(p => workspace.Git.DropStashAsync(p, stash)));
    }

    [RelayCommand]
    async Task DeleteBranch(Branch branch)
    {
        if (_path is not { } path) return;
        try
        {
            var held = await workspace.Git.IsHeldElsewhereAsync(path, branch);
            confirm($"Delete the branch {branch.Name} on this computer? {(held ? "Its commits are also on another branch, so nothing is lost." : "It has commits that are on no other branch, and they are lost. If they were squashed into another one, that is fine.")}",
                "Delete", () => path != _path ? Task.CompletedTask : RunAsync(p => workspace.Git.DeleteBranchAsync(p, branch)));
        }
        catch (GitException e) { report(e.Message); }
    }

    [RelayCommand]
    async Task OpenFile(FileViewModel file)
    {
        if (_path is not { } path) return;
        try
        {
            var root = await workspace.Git.GetRootAsync(path);
            var full = Path.Combine(root, file.Change.Path);
            if (!File.Exists(full)) throw new FileNotFoundException($"{file.Change.Path} is not in the folder any more.");
            await Editors.OpenAsync(workspace.Settings.Editor, root, full);
        }
        catch (Exception e) when (e is GitException or FileNotFoundException) { report(e.Message); }
    }

    [RelayCommand]
    void Discard(FileViewModel file)
    {
        var path = _path;
        var text = file.Change.Kind == ChangeKind.Untracked ? $"Delete {file.Change.Path}? It was never committed, so this cannot be undone." : $"Discard the changes to {file.Change.Path}? This cannot be undone.";
        confirm(text, file.Change.Kind == ChangeKind.Untracked ? "Delete" : "Discard", () => path is null || path != _path ? Task.CompletedTask : RunAsync(p => workspace.Git.DiscardAsync(p, file.Change)));
    }
    [ObservableProperty] public partial bool IsWorktree { get; set; }

    [RelayCommand]
    void CopyToProject()
    {
        if (_thread is not { } thread || _path is not { } from || thread.Controller.Record.WorktreePath is null) return;
        var target = workspace.GetProject(thread.Controller.Record.ProjectId).Path;
        confirm($"Copy everything this thread changed, committed or not, to {target}? It is not committed there, and nothing is copied if any of it does not fit.", "Copy", () => RunAsync(async _ =>
        {
            var count = await workspace.Git.CopyChangesAsync(from, target);
            report($"{UserEntry.Files(count)} copied to {target}.");
        }));
    }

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

    [RelayCommand]
    Task Checkout(Branch branch) => RunAsync(async p =>
    {
        var thread = _thread;
        if (BranchInUse is { } offer && await workspace.Git.FindWorktreeAsync(p, branch) is { } folder)
        {
            if (thread == _thread) await offer(branch, folder); // Otherwise the user has gone on to another thread.
        }
        else await workspace.Git.CheckoutAsync(p, branch);
    }, true);
    [RelayCommand] Task CreateBranch() => BranchFilter.Trim() is { Length: > 0 } name ? RunAsync(p => workspace.Git.CreateBranchAsync(p, name), true) : Task.CompletedTask;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DescribeLabel))] public partial bool Describing { get; set; }
    public string DescribeLabel => Describing ? "Writing title and description…" : "Generate title and description";

    /// <summary>Writes both from what is committed on the branch. Nothing is pushed or created.</summary>
    [RelayCommand]
    Task DescribePullRequest() => RunAsync(async path =>
    {
        if (_thread is not { } thread || (NewBase ?? Status?.DefaultBranch) is not { } target) return;
        var (before, untouched) = ((NewTitle, NewBody), (NewTitle, NewBody) == _suggested);
        (string Title, string Body) written;
        Describing = true;
        try { written = await workspace.WritePullRequestAsync(thread.Controller.Record, path, target, Status?.Remote); }
        finally { Describing = false; }
        // A thread that is not shown keeps no draft of a suggestion that was left as it is.
        var draft = thread.PullRequestDraft;
        // After a look at another thread the boxes are empty until GitHub has answered, and then hold a new suggestion.
        var shown = (NewTitle, NewBody);
        var same = thread == _thread ? shown == before || untouched && (shown == ("", "") || shown == _suggested) : draft is { } kept ? (kept.Title, kept.Body) == before : untouched;
        if (!same) { report("You changed the title or the description in the meantime, so yours were kept."); return; }
        if (written.Body.Length == 0)
        {
            written.Body = before.NewBody;
            report("Only a title was written, so the description stays as it was.");
        }
        if (thread == _thread) (NewTitle, NewBody) = written;
        else thread.PullRequestDraft = (written.Title, written.Body, draft?.Draft ?? false);
    });

    public PickListViewModel Reviewers { get; } = new("Reviewers", "Name, or org/team");
    public PickListViewModel Assignees { get; } = new("Assignees", "Name");
    public PickListViewModel Labels { get; } = new("Labels", "Label");
    public IReadOnlyList<PickListViewModel> PickLists => [Reviewers, Assignees, Labels];
    (string? Path, DateTimeOffset At) _choicesFor;

    PullRequestExtras Extras
    {
        get => new(Reviewers.Chosen, Assignees.Chosen, Labels.Chosen);
        set { Reviewers.Choose(value.Reviewers); Assignees.Choose(value.Assignees); Labels.Choose(value.Labels); }
    }

    /// <summary>Asks GitHub who and what there is to choose from, once one of the lists opens.</summary>
    [RelayCommand]
    async Task LoadChoices()
    {
        if (_path is not { } path || _choicesFor.Path == path && DateTimeOffset.Now - _choicesFor.At < TimeSpan.FromMinutes(5)) return;
        if (_choicesFor.Path != path) foreach (var list in PickLists) list.Offer([]); // Those of another repository.
        _choicesFor = (path, DateTimeOffset.Now);
        foreach (var list in PickLists) list.Problem = "Asking GitHub…";
        string? problem = null;
        try
        {
            var choices = await workspace.GitHub.GetChoicesAsync(path);
            if (path != _choicesFor.Path) return;
            Reviewers.Offer(choices.People.Where(p => p.Name != choices.Me));
            Assignees.Offer(choices.People.OrderByDescending(p => p.Name == choices.Me));
            Labels.Offer(choices.Labels);
        }
        catch (GitHubException e)
        {
            if (path != _choicesFor.Path) return;
            _choicesFor = default;
            problem = e.Message;
        }
        foreach (var list in PickLists) list.Problem = problem;
    }

    [RelayCommand]
    Task CreatePullRequest() => RunAsync(async path =>
    {
        if (string.IsNullOrWhiteSpace(NewTitle)) throw new GitHubException("Give the pull request a title.");
        var (thread, title, body, target, draft, extras) = (_thread, NewTitle.Trim(), NewBody, NewBase ?? Status?.DefaultBranch, NewDraft, Extras);
        if (CanPush) await workspace.Git.PushAsync(path);
        var branch = Status?.Branch;
        await workspace.GitHub.CreateAsync(path, title, body, target, draft, extras);
        await ClaimBranchAsync(thread, path, branch);
        if (thread == _thread) (NewTitle, NewBody, Extras) = ("", "", PullRequestExtras.None);
        else if (thread is not null) (thread.PullRequestDraft, thread.PullRequestExtras) = (null, PullRequestExtras.None);
    }, true);

    [RelayCommand] void OpenPullRequest(PullRequestViewModel? pr) => Platform.OpenLink((pr ?? PullRequest)?.Pr.Url);
    [RelayCommand] void OpenCheck(CheckViewModel check) => Platform.OpenLink(check.Check.Url);
    [RelayCommand]
    void AskMerge()
    {
        MergeWhenReady = PullRequest?.ChecksPending == true;
        ConfirmingMerge = true;
    }

    [RelayCommand] Task CancelAutoMerge() => OnPullRequest(workspace.GitHub.CancelAutoMergeAsync);
    [RelayCommand] Task Close() => OnPullRequest(workspace.GitHub.CloseAsync);
    [RelayCommand] Task Reopen() => OnPullRequest(workspace.GitHub.ReopenAsync);

    [RelayCommand] Task Comment() => NewComment.Trim() is { Length: > 0 } text ? SendAsync(text, (path, number) => workspace.GitHub.CommentAsync(path, number, text)) : Task.CompletedTask;
    [RelayCommand] Task RerunChecks() => PullRequest is { } pr ? RunAsync(p => workspace.GitHub.RerunFailedAsync(p, pr.Pr), true) : Task.CompletedTask;

    [RelayCommand]
    void Approve() => AskReview(ReviewVerdict.Approve);

    [RelayCommand]
    void RequestChanges()
    {
        if (NewComment.Trim().Length == 0) report("Write what should change first.");
        else AskReview(ReviewVerdict.RequestChanges);
    }

    void AskReview(ReviewVerdict verdict)
    {
        if (PullRequest is not { } pr) return;
        var (path, text) = (_path, NewComment.Trim());
        var what = verdict == ReviewVerdict.Approve ? "Approve" : "Request changes on";
        confirm($"{what} {pr.Number} on GitHub{(text.Length > 0 ? ", with your comment" : "")}?", verdict == ReviewVerdict.Approve ? "Approve" : "Request changes",
            () => path != _path ? Task.CompletedTask : SendAsync(text, (p, number) => workspace.GitHub.ReviewAsync(p, number, verdict, text)));
    }

    /// <summary>Empties the comment box once what it held has been sent.</summary>
    Task SendAsync(string text, Func<string, int, Task> send)
    {
        var thread = _thread;
        return OnPullRequest(async (path, number) =>
        {
            await send(path, number);
            if (thread != _thread) { if (thread?.CommentDraft.Trim() == text) thread.CommentDraft = ""; } // The user moved on while it was sent.
            else if (NewComment.Trim() == text) NewComment = "";
        });
    }

    Task OnPullRequest(Func<string, int, Task> action) => PullRequest is { } pr ? RunAsync(p => action(p, pr.Pr.Number), true) : Task.CompletedTask;
    [RelayCommand] void CancelMerge() => ConfirmingMerge = false;

    [RelayCommand]
    Task Merge(string method)
    {
        ConfirmingMerge = false;
        return PullRequest is { } pr ? RunAsync(p => workspace.GitHub.MergeAsync(p, pr.Pr, method, MergeWhenReady), true) : Task.CompletedTask;
    }

    [RelayCommand] Task MarkReady() => OnPullRequest(workspace.GitHub.MarkReadyAsync);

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
    void ResolveConflict()
    {
        if (_thread is null || PullRequest is not { } pr) return;
        _thread.AddToDraft($"Pull request #{pr.Pr.Number} conflicts with its base branch. Fetch {pr.Pr.BaseBranch}, merge it into {pr.Pr.HeadBranch} and resolve the conflicts so that both sides keep working. Run the tests, then tell me what you decided for each conflict before you push.");
    }

    [RelayCommand]
    void AddressReview()
    {
        if (_thread is null || PullRequest is not { } pr) return;
        _thread.AddToDraft($"Read the review comments on pull request #{pr.Pr.Number} with `gh`, including the line comments. Make the changes you agree with, and tell me about any you don't.");
    }
}
