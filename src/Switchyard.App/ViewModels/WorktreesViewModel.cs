using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core.Git;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

/// <summary>A thread that works in a listed worktree. Archived ones have no view.</summary>
public sealed record WorktreeThread(ThreadController Controller, ThreadViewModel? View)
{
    public string Title => Controller.Record.Title;
    public bool IsArchived => Controller.Record.Archived;
}

public sealed partial class WorktreeViewModel(ProjectWorktree worktree, IReadOnlyList<WorktreeThread> threads, int more) : ObservableObject
{
    public ProjectWorktree Worktree { get; } = worktree;
    public string Path => Worktree.Path;
    public string Name => Worktree.Git.Branch ?? (Worktree.Git.Head is { Length: >= 7 } head ? $"No branch, at {head[..7]}" : "No branch");
    public string? Note => string.Join(", ", new[] { Worktree.IsProjectFolder ? "Project folder" : Worktree.Git.IsMain ? "Repository folder" : null, Worktree.Git.IsLocked ? "Locked" : null }.OfType<string>()) is { Length: > 0 } note ? note : null;
    public IReadOnlyList<WorktreeThread> Threads { get; } = threads;
    /// <summary>Without those of called agents, like the list.</summary>
    public int ThreadCount { get; } = threads.Count + Math.Max(more, 0);
    public string? More { get; } = more > 0 ? $"and {more} more" : null;
    public bool IsMissing { get; } = worktree.Git.IsMissing;
    public bool IsThere { get; } = !worktree.Git.IsMissing && !worktree.Git.IsBroken;
    public bool CanStart { get; } = worktree.CanStart;
    public bool CanRemove => Worktree.Kept is null;
    public bool OffersRemoval => !Worktree.IsProjectFolder && !Worktree.Git.IsMain;
    public string RemoveTip => Worktree.Kept ?? (!IsMissing ? "Remove this worktree. It stays if it has uncommitted changes" : "Make git forget this worktree");

    [ObservableProperty] public partial string Changes { get; set; } = "";
    [ObservableProperty] public partial bool HasChanges { get; set; }

    public void Show(RepoStatus status)
    {
        HasChanges = status.Files.Count > 0;
        Changes = string.Join(", ", new[]
        {
            status.Files.Count switch { 0 => "No changes", 1 => "1 changed file", var n => $"{n} changed files" },
            status.Ahead > 0 ? $"{status.Ahead} to push" : null, status.Behind > 0 ? $"{status.Behind} to pull" : null,
        }.OfType<string>());
    }
}

/// <summary>The worktrees of one project.</summary>
public sealed partial class WorktreesViewModel(MainViewModel main) : ObservableObject
{
    const int AtOnce = 4, MostThreads = 5, MostNamed = 8;
    int _round;

    public ObservableCollection<ProjectViewModel> Projects => main.Projects;
    [ObservableProperty] public partial ProjectViewModel? Project { get; set; }
    [ObservableProperty] public partial IReadOnlyList<WorktreeViewModel> Items { get; set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCleanUp))] public partial bool Loading { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCleanUp))] public partial bool CleaningUp { get; set; }
    /// <summary>Not before it is known which ones have changes.</summary>
    public bool CanCleanUp => !Loading && !CleaningUp;

    /// <summary>Shown in place of the list while there is none.</summary>
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty] public partial string? Problem { get; set; }

    partial void OnProjectChanged(ProjectViewModel? value)
    {
        (Items, Problem) = ([], null);
        if (main.ShowWorktrees) _ = RefreshAsync();
    }

    /// <summary>Without a project, it stays with the one it showed last.</summary>
    public void Open(ProjectViewModel? project)
    {
        project ??= Project is { } last && Projects.Contains(last) ? last : Projects.FirstOrDefault();
        if (Project == project) _ = RefreshAsync();
        else Project = project;
    }

    /// <summary>The list comes first, and what changed in each follows. A later round takes over from this one.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RefreshAsync()
    {
        var round = ++_round;
        _threads = ThreadsNow();
        if (Project is not { } project) { (Items, Status, Problem, Loading) = ([], "Choose a project to see its worktrees.", null, false); return; }
        Loading = true;
        try
        {
            if (project.IsLost) { (Items, Status, Problem) = ([], null, "The folder of this project could not be found."); return; }
            if (!GitService.LooksLikeRepository(project.Path)) { (Items, Status, Problem) = ([], "This project does not use git, so it has no worktrees.", null); return; }
            if (Items.Count == 0) Status = "Looking for worktrees…";
            var found = await main.Workspace.ListWorktreesAsync(project.Project);
            if (round != _round) return;
            var before = Items.DistinctBy(i => i.Path).ToDictionary(i => i.Path);
            Items = [.. found.Select(w =>
            {
                var item = View(w);
                if (item.IsThere && before.TryGetValue(item.Path, out var old)) (item.Changes, item.HasChanges) = (old.Changes, old.HasChanges);
                return item;
            })];
            (Status, Problem) = (null, null);
            using var turns = new SemaphoreSlim(AtOnce);
            await Task.WhenAll(Items.Select(async item =>
            {
                await turns.WaitAsync();
                try
                {
                    if (round != _round) return;
                    if (!item.IsThere) item.Changes = item.IsMissing ? "The folder is gone" : "Its .git file is gone";
                    else item.Show(await main.Workspace.Git.GetStatusAsync(item.Path));
                }
                catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException) { item.Changes = "Its changes could not be read"; }
                finally { turns.Release(); }
            }));
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException)
        {
            if (round == _round) (Items, Status, Problem) = ([], null, e.Message.Trim());
        }
        finally { if (round == _round) Loading = false; }
    }

    int _threads;

    /// <summary>Changes when threads come, go, move or get another name.</summary>
    int ThreadsNow() => main.Workspace.Threads.Aggregate(0, (sum, t) => sum ^ HashCode.Combine(t.Record.Id, t.Record.Title, t.Record.Archived, t.Record.WorktreePath, t.Record.UseWorktree));

    /// <summary>Lists again when the threads are not those of the last time.</summary>
    public void FollowThreads() { if (ThreadsNow() != _threads) _ = RefreshAsync(); }

    WorktreeViewModel View(ProjectWorktree worktree)
    {
        // Those of called agents are found below the thread that called them. Archived ones matter only where they are in the way of a removal.
        var threads = worktree.Threads.Where(t => worktree.Threads.All(p => p.Record.Id != t.Record.ParentId))
            .Where(t => !t.Record.Archived || !worktree.IsProjectFolder && !worktree.Git.IsMain).OrderBy(t => t.Record.Archived).ToList();
        return new(worktree, [.. threads.Take(MostThreads).Select(t => new WorktreeThread(t, main.ViewOf(t)))], threads.Count - MostThreads);
    }

    [RelayCommand] void OpenThread(WorktreeThread thread) => main.OpenCalled(thread.Controller.Record.Id);
    [RelayCommand] void StartThread(WorktreeViewModel item) { if (Project is { } project) main.StartIn(project, item.Worktree); }
    [RelayCommand] void OpenFolder(WorktreeViewModel item) => Platform.OpenFolder(item.Path);
    [RelayCommand] Task OpenInEditor(WorktreeViewModel item) => main.OpenInEditorAsync(item.Path);

    [RelayCommand]
    void Remove(WorktreeViewModel item)
    {
        if (Project is not { } project || !item.CanRemove) return;
        var threads = item.Worktree.Threads;
        main.Ask((!item.IsMissing ? $"Remove {item.Path}, including ignored files such as .env? It stays if it has uncommitted changes." : $"{item.Path} is gone. Remove the worktree from git's list too? If you moved the folder, or its drive is not connected, it stops working as a worktree.") + About(item), "Remove", async () =>
        {
            var delete = main.ConfirmOptionChosen;
            try
            {
                // Looked at again, because a thread can have started there while the question was open.
                if ((await main.Workspace.ListWorktreesAsync(project.Project)).FirstOrDefault(w => w.Path == item.Path) is { } now)
                {
                    if (now.Kept is { } why) main.Report($"The worktree at {item.Path} was kept. {why}.");
                    else if (now.Threads.Except(threads).FirstOrDefault() is { } started) main.Report($"The worktree at {item.Path} was kept. “{started.Record.Title}” started there in the meantime.");
                    else await main.RemoveWorktreeAsync(project.Path, item.Path, now.Threads, delete);
                }
            }
            catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException) { main.Report($"The worktree at {item.Path} was kept. {e.Message}"); }
            await RefreshAsync();
        });
        if (item.ThreadCount > 0) main.ConfirmOption = $"Also delete {(item.ThreadCount == 1 ? "the thread" : $"the {item.ThreadCount} threads")}, with those of the agents that {(item.ThreadCount == 1 ? "it" : "they")} called. This cannot be undone.{(main.Workspace.CalledBy(threads).Except(threads).Count(t => t.IsBusy) switch { 0 => "", 1 => " One of those agents is still working in another folder, and is stopped.", var n => $" {n} of those agents are still working in other folders, and are stopped." })}";
    }

    /// <summary>Removes every worktree without a thread that is working or waits for the user. Those with uncommitted changes stay.</summary>
    [RelayCommand]
    void CleanUp()
    {
        if (Project is not { } project || !CanCleanUp) return;
        var unused = Items.Where(i => i.CanRemove && !i.Worktree.Threads.Any(main.Workspace.IsOpen)).ToList();
        var items = unused.Where(i => !i.HasChanges).ToList();
        var changed = (unused.Count - items.Count) switch { 0 => "", 1 => "One more has uncommitted changes and stays.", var n => $"{n} more have uncommitted changes and stay." };
        if (items.Count == 0)
        {
            main.Report(changed.Length == 0 ? "There is nothing to clean up. Worktrees stay while a thread there is working or waiting for you. Settle or archive the thread first."
                : $"There is nothing to clean up. {(unused.Count == 1 ? "The only worktree that is not in use has" : $"All {unused.Count} worktrees that are not in use have")} uncommitted changes.");
            return;
        }
        var one = items.Count == 1;
        var programs = items.Sum(i => main.CountPrograms(i.Path, i.Worktree.Threads));
        string?[] about =
        [
            $"Remove {(one ? "the worktree" : $"the {items.Count} worktrees")} of {project.Name} where no thread is working or waiting for you? Ignored files such as .env go too.",
            string.Join('\n', items.Take(MostNamed).Select(i => $"• {i.Name}{(i.IsMissing ? " (its folder is already gone)" : "")}")) + (items.Count > MostNamed ? $"\nand {items.Count - MostNamed} more" : ""),
            changed,
            items.Any(i => i.ThreadCount > 0) ? "You can still read the threads that worked there, but not continue them." : null,
            programs switch { 0 => null, 1 => "A program is still running in a terminal there, and is ended.", var n => $"Programs are still running in {n} terminals there, and are ended." },
        ];
        main.Ask(string.Join("\n\n", about.Where(a => !string.IsNullOrEmpty(a))), "Remove", () => CleanUpAsync(project, [.. items.Select(i => i.Path)]));
    }

    async Task CleanUpAsync(ProjectViewModel project, HashSet<string> paths)
    {
        if (CleaningUp) return;
        CleaningUp = true;
        var kept = new List<string>();
        try
        {
            // Looked at again, because threads can have started or gone on while the question was open.
            foreach (var worktree in (await main.Workspace.ListWorktreesAsync(project.Project)).Where(w => paths.Contains(w.Path)))
            {
                string? InUse() => worktree.Threads.FirstOrDefault(main.Workspace.IsOpen) is { } open ? $"“{open.Record.Title}” is in use again." : null;
                string? why;
                try { why = worktree.Kept is { } reason ? $"{reason}." : await main.TryRemoveWorktreeAsync(project.Path, worktree.Path, worktree.Threads, false, InUse); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = e.Message; } // The others can still go.
                if (why is not null) kept.Add($"The worktree at {worktree.Path} was kept. {why.Trim()}");
            }
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException) { kept.Add($"The worktrees could not be cleaned up. {e.Message.Trim()}"); }
        finally { CleaningUp = false; }
        if (kept.Count > 0) main.Report(string.Join("\n\n", kept));
        await RefreshAsync();
    }

    string About(WorktreeViewModel item)
    {
        var programs = main.CountPrograms(item.Path, item.Worktree.Threads) switch { 0 => "", 1 => "A program is still running in a terminal there, and is ended.", var n => $"Programs are still running in {n} terminals there, and are ended." };
        if (item.ThreadCount == 0) return programs.Length > 0 ? $"\n\n{programs}" : "";
        var one = item.ThreadCount == 1;
        var working = (item.Worktree.Threads.Any(t => t.IsBusy) ? " Agents that are still working there are stopped, with those that they called." : "") + (programs.Length > 0 ? $" {programs}" : "");
        return $"\n\n{(one ? "A thread works" : $"{item.ThreadCount} threads work")} there.{working} You can still read {(one ? "it" : "them")} afterwards, but not continue {(one ? "it" : "them")}.";
    }
}
