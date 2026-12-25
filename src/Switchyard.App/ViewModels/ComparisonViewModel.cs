using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

/// <summary>What one agent made of the task.</summary>
public sealed partial class ComparedAgent(ThreadViewModel thread) : ObservableObject
{
    public ThreadViewModel Thread { get; } = thread;
    public string Name => $"{Thread.Provider?.Name}{(Thread.Model is { Id: not "default" } model ? $" ({model.Name})" : "")}";
    [ObservableProperty] public partial IReadOnlyList<FileChange> Files { get; set; } = [];
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string Work { get; set; } = "";
    [ObservableProperty] public partial string? Checks { get; set; }
    [ObservableProperty] public partial string? Usage { get; set; }
    [ObservableProperty] public partial string? Diff { get; set; }

    /// <summary>In place of a diff.</summary>
    [ObservableProperty] public partial string? DiffNote { get; set; }
    public string? Tree { get; set; }
}

/// <param name="Touched">Which agents changed it, such as "Claude, Codex".</param>
public sealed record ComparedFile(string Path, string Touched);

/// <summary>The results of agents that were given the same task, next to each other.</summary>
public sealed partial class ComparisonViewModel(Workspace workspace, IReadOnlyList<ThreadViewModel> threads, Action close, Action<ThreadViewModel> open, Action<ThreadViewModel> keep) : ObservableObject
{
    string? _start;
    int _loading;

    public IReadOnlyList<ComparedAgent> Agents { get; } = [.. threads.Select(t => new ComparedAgent(t))];
    public string Title { get; } = $"{threads.Count} agents on the same task";
    [ObservableProperty] public partial IReadOnlyList<ComparedFile> Files { get; set; } = [];
    [ObservableProperty] public partial ComparedFile? SelectedFile { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial string? Problem { get; set; }

    [RelayCommand] void Close() => close();
    [RelayCommand] void Open(ComparedAgent agent) { close(); open(agent.Thread); }
    [RelayCommand] void Keep(ComparedAgent agent) { close(); keep(agent.Thread); }

    [RelayCommand]
    public async Task Refresh()
    {
        if (Busy) return;
        (Busy, Problem) = (true, null);
        try
        {
            var folders = Agents.Select(a => a.Thread.Controller.Record.WorktreePath).ToList();
            foreach (var agent in Agents)
            {
                agent.Status = agent.Thread.Controller.Status switch { ThreadStatus.NeedsInput => "Needs you", ThreadStatus.Failed => "Failed", _ => agent.Thread.Controller.IsBusy ? "Still working" : "Finished" };
                agent.Usage = string.Join("  ", new[] { agent.Thread.UsageLabel, agent.Thread.CostLabel }.OfType<string>()) is { Length: > 0 } usage ? usage : null;
            }
            var made = folders.OfType<string>().Where(Directory.Exists).ToList();
            if (made.Count > 0) _start = await workspace.Git.GetCommonStartAsync(made);
            await Task.WhenAll(Agents.Zip(folders, LoadAsync));
            _ = LoadChecksAsync();
            var before = SelectedFile?.Path;
            Files = [.. Agents.SelectMany(a => a.Files.Select(f => (f.Path, a.Name))).GroupBy(f => f.Path).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new ComparedFile(g.Key, string.Join(", ", g.Select(f => f.Name))))];
            SelectedFile = Files.FirstOrDefault(f => f.Path == before) ?? Files.FirstOrDefault();
            await ShowAsync(SelectedFile); // Also when it is the same file, which may have changed.
        }
        catch (GitException e) { Problem = e.Message; }
        finally { Busy = false; }
    }

    async Task LoadAsync(ComparedAgent agent, string? folder)
    {
        (agent.Files, agent.Tree) = ([], null);
        if (folder is null || !Directory.Exists(folder)) { agent.Work = folder is null ? "Has not started" : "Its folder is gone"; return; }
        if (_start is null || await workspace.Git.SnapshotAsync(folder) is not { } tree) return;
        agent.Tree = tree;
        agent.Files = await workspace.Git.GetChangesAsync(folder, _start, tree);
        agent.Work = agent.Files.Count == 0 ? "No changes" : $"{agent.Files.Count} {(agent.Files.Count == 1 ? "file" : "files")}  +{agent.Files.Sum(f => f.Added)} −{agent.Files.Sum(f => f.Removed)}";
    }

    /// <summary>Only for branches with a pull request. The comparison does not wait for GitHub, and does without it.</summary>
    async Task LoadChecksAsync()
    {
        foreach (var agent in Agents.Where(a => a.Tree is not null))
        {
            try
            {
                var folder = agent.Thread.Controller.WorkingDirectory;
                if (await workspace.Git.GetStatusAsync(folder) is not { HasRemote: true, Branch: { } branch, Upstream: not null }) continue;
                agent.Checks = await workspace.GitHub.FindForBranchAsync(folder, branch) is { } pr ? $"#{pr.Number}: {new PullRequestViewModel(pr).ChecksLabel.ToLowerInvariant()}" : null;
            }
            catch (Exception e) when (e is GitException or GitHubException) { Log.Write($"No checks for the comparison: {e.Message}"); }
        }
    }

    partial void OnSelectedFileChanged(ComparedFile? value) { if (!Busy) _ = ShowAsync(value); }

    async Task ShowAsync(ComparedFile? file)
    {
        var turn = ++_loading;
        await Task.WhenAll(Agents.Select(async agent =>
        {
            string? diff = null, note = null;
            if (file is not null && agent.Tree is { } tree && _start is { } start)
            {
                if (agent.Files.FirstOrDefault(f => f.Path == file.Path) is not { } change) note = "Not changed by this agent";
                else
                {
                    try { diff = await workspace.Git.GetDiffAsync(agent.Thread.Controller.WorkingDirectory, change, start, tree); }
                    catch (GitException e) { note = e.Message; }
                    if (diff is { Length: 0 }) (diff, note) = (null, "There is no text to show");
                }
            }
            if (turn == _loading) (agent.Diff, agent.DiffNote) = (diff, note);
        }));
    }
}
