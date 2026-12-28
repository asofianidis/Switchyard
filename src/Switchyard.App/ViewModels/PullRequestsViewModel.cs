using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core.Git;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

/// <summary>A pull request in the list of all projects.</summary>
public sealed record ListedPullRequest(ProjectViewModel Project, PullRequestViewModel View)
{
    public PullRequest Pr => View.Pr;
    public string Age => ThreadViewModel.AgeOf(Pr.UpdatedAt);
    public string Detail => $"{Project.Name} {View.Number} by {Pr.Author}";
    /// <summary>What stands out about it.</summary>
    public string? Note => string.Join(", ", new[] { Pr.IsDraft ? "Draft" : null, View.HasConflict ? "Has conflicts" : null, View.Review }.OfType<string>()) is { Length: > 0 } note ? note : null;
}

public sealed partial class PullRequestSection(string name, string empty) : ObservableObject
{
    public string Name { get; } = name;
    public string Empty { get; } = empty;
    [ObservableProperty] public partial IReadOnlyList<ListedPullRequest> Items { get; set; } = [];
}

/// <summary>The open pull requests of all projects.</summary>
public sealed partial class PullRequestsViewModel(Workspace workspace, ObservableCollection<ProjectViewModel> projects, Func<ProjectViewModel, PullRequest, Task> start) : ObservableObject
{
    const int AtOnce = 4; // Each project takes three requests.

    readonly Dictionary<ProjectViewModel, SortedPullRequests> _found = [];
    readonly Dictionary<ProjectViewModel, string> _problems = [];
    bool _again;

    public PullRequestSection Mine { get; } = new("Yours", "You have no open pull requests.");
    public PullRequestSection ToReview { get; } = new("Waiting for your review", "Nobody is waiting for your review.");
    public PullRequestSection Others { get; } = new("Others", "There are no other open pull requests.");
    public IReadOnlyList<PullRequestSection> Sections => [Mine, ToReview, Others];

    [ObservableProperty] public partial bool Loading { get; set; }
    [ObservableProperty] public partial bool HasLists { get; set; }

    /// <summary>Shown in place of the lists while there are none.</summary>
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty] public partial string? Problem { get; set; }
    [ObservableProperty] public partial string? LeftOut { get; set; }

    /// <summary>Projects appear as GitHub answers. What was there before stays until then.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RefreshAsync()
    {
        _again = true; // A project can have been added since the last round began.
        if (Loading) return;
        Loading = true;
        try
        {
            while (_again)
            {
                _again = false;
                Show();
                using var turns = new SemaphoreSlim(AtOnce);
                await Task.WhenAll(projects.ToList().Select(async project =>
                {
                    await turns.WaitAsync();
                    try { await LoadAsync(project); }
                    finally { turns.Release(); }
                    Show();
                }));
            }
        }
        finally { Loading = false; Show(); }
    }

    async Task LoadAsync(ProjectViewModel project)
    {
        try
        {
            if (project.IsLost) { _problems[project] = "The folder could not be found."; return; }
            var found = GitService.LooksLikeRepository(project.Path) ? await workspace.GitHub.ListSortedAsync(project.Path) : null;
            if (found is null) _found.Remove(project);
            else _found[project] = found;
            _problems.Remove(project);
        }
        catch (GitHubException e) { _problems[project] = e.Message.Trim(); }
    }

    /// <summary>Lists what is known of the projects that are still there.</summary>
    public void Show()
    {
        foreach (var gone in _found.Keys.Concat(_problems.Keys).Where(p => !projects.Contains(p)).ToList()) { _found.Remove(gone); _problems.Remove(gone); }
        var known = projects.Where(_found.ContainsKey).ToList();
        void Fill(PullRequestSection section, Func<SortedPullRequests, IReadOnlyList<PullRequest>> list) =>
            // Two projects can be folders of the same repository.
            section.Items = [.. known.SelectMany(p => list(_found[p]).Select(pr => new ListedPullRequest(p, new PullRequestViewModel(pr)))).DistinctBy(p => p.Pr.Url).OrderByDescending(p => p.Pr.UpdatedAt)];
        Fill(Mine, f => f.Mine);
        Fill(ToReview, f => f.ToReview);
        Fill(Others, f => f.Others);
        HasLists = known.Count > 0;
        Status = HasLists ? null : projects.Count == 0 ? "Add a project to see its pull requests here." : Loading ? "Asking GitHub…" : _problems.Count > 0 ? null : "None of your projects has a repository on GitHub.";
        Problem = _problems.Count == 0 ? null : string.Join('\n', _problems.GroupBy(p => p.Value, p => p.Key.Name).Select(g => $"{string.Join(", ", g)}: {g.Key}"));
        LeftOut = known.Where(p => _found[p].More).Select(p => p.Name).ToList() is { Count: > 0 } more ? $"Only the newest pull requests of others are listed for {string.Join(", ", more)}." : null;
    }

    [RelayCommand] void Open(ListedPullRequest pr) => Platform.OpenLink(pr.Pr.Url);

    [RelayCommand]
    async Task StartThread(ListedPullRequest pr)
    {
        try { await start(pr.Project, pr.Pr); }
        catch (Exception e) when (e is GitHubException or GitException or IOException or UnauthorizedAccessException) { Problem = $"{pr.Detail}: {e.Message.Trim()}"; }
    }
}
