using System.Collections.Concurrent;
using Switchyard.Core.Git;
using Switchyard.Core.Orchestration;
using Switchyard.Core.Providers;

namespace Switchyard.Core.Threads;

/// <summary>A folder that no thread works in any more, and the repository it belongs to.</summary>
public sealed record UnusedWorktree(string ProjectName, string Repository, string Path)
{
    public string Name => $"{ProjectName}: {System.IO.Path.GetFileName(Path)}";
}

/// <summary>A worktree of a project's repository, and the threads that work in it, the latest used first.</summary>
/// <param name="Path">Spelled as the threads do, where there are any.</param>
/// <param name="Owner">The project whose own folder it is, if any.</param>
/// <param name="Kept">Why it cannot be removed. Null when it can, also while threads work in it.</param>
public sealed record ProjectWorktree(Worktree Git, string Path, bool IsProjectFolder, Project? Owner, IReadOnlyList<ThreadController> Threads, string? Kept)
{
    /// <summary>The repository's own folder belongs to no thread, so a thread there needs it to be a project.</summary>
    public bool CanStart => !Git.IsMissing && !Git.IsBroken && (!Git.IsMain || Owner is not null);
}

/// <summary>The application without its interface: projects, threads, providers, git and GitHub.</summary>
public sealed class Workspace : IAsyncDisposable
{
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);
    readonly List<Project> _projects;
    readonly ConcurrentDictionary<string, ThreadController> _threads = new();
    readonly ConcurrentDictionary<string, ProviderStatus> _statuses = new();
    readonly ConcurrentDictionary<string, IReadOnlyList<UsageWindow>> _limits = new();
    readonly Timer _reaper;

    public Workspace(AppStore? store = null, ProviderCatalog? catalog = null)
    {
        Store = store ?? new AppStore();
        Settings = Store.LoadSettings();
        Catalog = catalog ?? new ProviderCatalog(Settings);
        LookForInstances = catalog is null ? LookOnThisComputerAsync : () => Task.FromResult<IReadOnlyList<ProviderInstance>>([]);
        _projects = Store.LoadProjects();
        _usage = Store.LoadUsage();
        MoveToGrok();
        Loose = new Project { Id = "no-project", Name = "No project", Path = Path.Combine(Store.Home, "scratch") };
        ShellEnvironment.HideRepositoriesAbove(Loose.Path); // The data folder can be inside one, such as for dotfiles.
        foreach (var record in Store.LoadThreads().Where(t => FindProject(t.ProjectId) is not null))
        {
            if (record.WorktreePath is { } worktree) record.WorktreePath = Path.GetFullPath(worktree); // Spelled like the data folder.
            if (record.ProviderId == Cursor) (record.ProviderId, record.Model, record.Effort) = (Grok, null, null);
            if (record.UsedProviderId == Cursor) (record.UsedProviderId, record.UsedModel) = (Grok, null); // The session stays Cursor's, so the next message brings the conversation along.
            _threads[record.Id] = new ThreadController(this, record);
        }
        RemoveEmptyFolders();
        _reaper = new Timer(_ => CloseIdleSessions(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    const string Cursor = "cursor", Grok = "grok";

    /// <summary>Cursor's agent goes on as Grok Build. What was set up for the one moves to the other, without its models.</summary>
    void MoveToGrok()
    {
        if (Settings.LastProviderId == Cursor) Settings.LastProviderId = Grok;
        if (Settings.TextProviderId == Cursor) (Settings.TextProviderId, Settings.TextModel, Settings.TextEffort) = (Grok, null, null);
        foreach (var task in Settings.Schedule.Where(t => t.ProviderId == Cursor)) (task.ProviderId, task.Model, task.Effort) = (Grok, null, null);
        foreach (var day in _usage.Where(d => d.ProviderId == Cursor)) day.ProviderId = Grok;
    }

    public AppStore Store { get; }
    public AppSettings Settings { get; }
    public ProviderCatalog Catalog { get; private set; }
    public GitService Git { get; } = new();
    public GitHubService GitHub { get; internal set; } = new();
    public IReadOnlyList<Project> Projects => _projects;
    public IEnumerable<ThreadController> Threads => _threads.Values;

    /// <summary>A provider's status, models or limits changed. Raised from any thread.</summary>
    public event Action<string>? ProviderChanged;

    /// <summary>Stands in for the project of threads that have none. It is not among the projects, and each of its threads has a folder of its own.</summary>
    public Project Loose { get; }

    public Project? FindProject(string id) => id == Loose.Id ? Loose : _projects.ToList().Find(p => p.Id == id);
    public Project GetProject(string id) => FindProject(id) ?? throw new InvalidOperationException("The project is gone.");

    public Project AddProject(string path)
    {
        path = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (_projects.FirstOrDefault(p => p.Path == path) is { } existing) return existing;
        var project = new Project { Name = Path.GetFileName(path) is { Length: > 0 } n ? n : path, Path = path };
        _projects.Add(project);
        SaveProjects();
        return project;
    }

    public void SetSetupCommand(Project project, string? command)
    {
        project.SetupCommand = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
        SaveProjects();
    }

    public void RenameProject(Project project, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        project.Name = name.Trim();
        SaveProjects();
    }

    /// <summary>
    /// Points a project at the folder it was moved to. Its threads stay, and worktrees that lost their repository because
    /// it moved find it again. Returns what the user should know, if anything.
    /// </summary>
    /// <exception cref="ArgumentException">The folder cannot be used. The message says why.</exception>
    public async Task<string?> MoveProjectToAsync(Project project, string path)
    {
        path = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (path == project.Path) return null;
        if (!Directory.Exists(path)) throw new ArgumentException($"The folder {path} does not exist.");
        if (_projects.Find(p => p != project && p.Path == path) is { } other) throw new ArgumentException($"That folder already belongs to the project {other.Name}.");
        var threads = Threads.Where(t => t.Record.ProjectId == project.Id).ToList();
        if (threads.Any(t => t.IsBusy)) throw new ArgumentException("An agent is still working in this project. Wait until it has finished, or stop it first.");
        project.Path = path;
        SaveProjects();
        await Task.WhenAll(threads.Select(t => t.CloseSessionAsync())); // They run in the old folder. The next message opens a new one.
        var lost = threads.Select(t => t.Record.WorktreePath).OfType<string>().Distinct().Where(w => File.Exists(Path.Combine(w, ".git")) && GitService.FindRepository(w) is null).ToList();
        if (lost.Count == 0) return null;
        try { await Git.RepairWorktreesAsync(path, lost); }
        catch (GitException e) { return $"The project was moved, but its worktrees could not be connected to the new folder. {e.Message}"; }
        return lost.Any(w => GitService.FindRepository(w) is null) ? "The project was moved, but some of its worktrees belong to another repository and could not be connected to the new folder." : null;
    }

    /// <summary>Forgets a project and its threads. Files, branches and worktrees stay on disk.</summary>
    public async Task RemoveProjectAsync(string id)
    {
        foreach (var thread in Threads.Where(t => t.Record.ProjectId == id).ToList()) await DeleteThreadAsync(thread);
        _projects.RemoveAll(p => p.Id == id);
        bool unscheduled;
        lock (Settings.Gate) unscheduled = Settings.Schedule.RemoveAll(t => t.ProjectId == id) > 0;
        if (unscheduled) SaveSettings();
        SaveProjects();
    }

    /// <summary>The mode, or "Ask first" when the agent does not have it.</summary>
    public PermissionMode Fit(string providerId, PermissionMode mode) =>
        mode == PermissionMode.Auto && Catalog.Drivers.FirstOrDefault(d => d.Info.Id == providerId) is { Info.HasAuto: false } ? PermissionMode.Ask : mode;

    public ThreadController CreateThread(string projectId, string providerId, string? model, string? effort, PermissionMode mode, bool useWorktree, string? worktreePath = null, string? title = null)
    {
        var record = new ThreadRecord { ProjectId = projectId, ProviderId = providerId, Model = model, Effort = effort, Mode = Fit(providerId, mode), UseWorktree = useWorktree, WorktreePath = worktreePath };
        if (projectId == Loose.Id)
        {
            (record.UseWorktree, record.Folder) = (false, record.Id[..12]);
            // Now, because a terminal or an editor can be opened there before the first message.
            try { Directory.CreateDirectory(FolderOf(record)!); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not make a folder for a thread", e); } // The first message tries again, and says so.
        }
        if (title is not null) record.Title = title;
        return _threads[record.Id] = new ThreadController(this, record);
    }

    // Agents that call agents.
    internal Orchestrator? Orchestrator { get; private set; }

    /// <summary>Offers agents the tools to call each other.</summary>
    /// <param name="command">Runs <see cref="ToolBridge"/> with the arguments that follow these.</param>
    public void OfferTools(string command, IReadOnlyList<string> arguments) => Orchestrator ??= new Orchestrator(this, command, arguments);

    /// <summary>An agent that was called gets none, so that calls cannot go round in circles.</summary>
    internal AgentTools? ToolsFor(ThreadRecord thread) => thread.ParentId is null && Settings.AgentsCallAgents ? Orchestrator?.For(thread) : null;

    /// <summary>An agent started a thread. Raised from any thread, before its first message.</summary>
    public event Action<ThreadController>? ChildCreated;

    /// <summary>Those that the threads' agents called, and that these called in turn.</summary>
    public IReadOnlyList<ThreadController> CalledBy(IEnumerable<ThreadController> threads)
    {
        var found = new List<ThreadController>();
        void Add(ThreadController thread) { foreach (var child in ChildrenOf(thread.Record.Id)) if (!found.Contains(child)) { found.Add(child); Add(child); } }
        foreach (var thread in threads) Add(thread);
        return found;
    }

    public ThreadController? FindThread(string id) => _threads.GetValueOrDefault(id);
    public IEnumerable<ThreadController> ChildrenOf(string threadId) => Threads.Where(t => t.Record.ParentId == threadId).OrderBy(t => t.Record.CreatedAt);

    /// <summary>Whether an agent gets on by itself. One that waits for the user does not, and neither does one that waits for an agent it called that does.</summary>
    public bool AgentsWork
    {
        get
        {
            var waiting = Threads.Where(t => t.Status == ThreadStatus.NeedsInput).Select(t => t.Record.ParentId).ToHashSet();
            return Threads.Any(t => t.Status is ThreadStatus.Starting or ThreadStatus.Running && !waiting.Contains(t.Record.Id));
        }
    }

    /// <summary>The stricter of two modes, as far as the agent has it.</summary>
    internal PermissionMode Narrow(string providerId, PermissionMode mode, PermissionMode limit) => Fit(providerId, Stricter(mode, limit));

    internal static PermissionMode Stricter(PermissionMode one, PermissionMode other)
    {
        static int Freedom(PermissionMode mode) => Array.IndexOf([PermissionMode.Plan, PermissionMode.Ask, PermissionMode.AutoEdit, PermissionMode.Auto, PermissionMode.FullAccess], mode);
        return Freedom(one) < Freedom(other) ? one : other;
    }

    /// <summary>A thread for an agent that another thread's agent calls. It works in the same folder and with the same permissions.</summary>
    /// <param name="start">The commit that a worktree of its own starts from. Null for none.</param>
    internal ThreadController CreateChild(ThreadController parent, string providerId, string? model, string? effort, string? start, string title)
    {
        var from = parent.Record;
        var record = new ThreadRecord
        {
            ProjectId = from.ProjectId, ParentId = from.Id, ProviderId = providerId, Model = model, Effort = effort, Mode = Fit(providerId, parent.ModeNow), Title = title, Folder = from.Folder,
            UseWorktree = start is not null || from.WorktreePath is not null, WorktreePath = start is null ? from.WorktreePath : null, WorktreeBase = start,
        };
        var child = _threads[record.Id] = new ThreadController(this, record);
        ChildCreated?.Invoke(child);
        return child;
    }

    /// <summary>Whether an agent has told its models yet, or at least some are known.</summary>
    internal bool KnowsModels(string providerId)
    {
        lock (Settings.Gate) if (Settings.ModelCache.TryGetValue(providerId, out var cached) && cached.Count > 0) return true;
        return Catalog.Get(providerId).Info.FallbackModels.Count > 0;
    }

    /// <summary>Opens a conversation for a moment, without a message, because some agents tell their models only then.</summary>
    internal async Task LearnModelsAsync(string providerId, string folder, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            await using var _ = await Catalog.Get(providerId).OpenAsync(new SessionOptions(folder, null, null, PermissionMode.Ask, null) { OneQuestion = true }, e => { if (e is ModelsUpdated m) ReportModels(providerId, m.Models); }, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new AgentException($"{Catalog.Get(providerId).Info.Name} did not tell its models in time."); }
    }

    public IReadOnlyList<SavedPrompt> GetPrompts() { lock (Settings.Gate) return [.. Settings.Prompts.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)]; }

    /// <summary>Puts a prompt in place of another. Without an old one it is added, and without a new one the old one goes.</summary>
    public void SavePrompt(SavedPrompt? old, SavedPrompt? prompt)
    {
        lock (Settings.Gate)
        {
            if (old is not null) Settings.Prompts.Remove(old);
            if (prompt is not null) Settings.Prompts.Add(prompt);
        }
        SaveSettings();
    }

    /// <summary>Swaps a project with the one above or below it.</summary>
    public void MoveProject(Project project, int by)
    {
        var from = _projects.IndexOf(project);
        var to = from + by;
        if (from < 0 || to < 0 || to >= _projects.Count) return;
        (_projects[from], _projects[to]) = (_projects[to], _projects[from]);
        SaveProjects();
    }

    /// <summary>
    /// Starts what is due. A task whose last thread is still at work or waits for the user is left for later, so that
    /// they do not pile up.
    /// </summary>
    public IReadOnlyList<ThreadController> StartDueTasks(DateTime now)
    {
        var started = new List<ThreadController>();
        foreach (var task in Settings.Schedule.Where(t => t.IsDue(now)).ToList())
        {
            if (FindProject(task.ProjectId) is null || Catalog.Drivers.All(d => d.Info.Id != task.ProviderId)) continue;
            if (task.LastThreadId is { } last && _threads.TryGetValue(last, out var busy) && busy.IsBusy) continue;
            started.Add(Start(task, now));
        }
        return started;
    }

    public ThreadController Start(ScheduledTask task, DateTime now)
    {
        var thread = CreateThread(task.ProjectId, task.ProviderId, task.Model, task.Effort, task.Mode, task.UseWorktree && GitService.LooksLikeRepository(GetProject(task.ProjectId).Path),
            title: $"{ThreadController.TitleFrom(task.Text)}, {now:MMM d}");
        (task.Since, task.LastThreadId) = (now, thread.Record.Id);
        SaveSettings();
        thread.Send(new Prompt(task.Text, []));
        return thread;
    }

    /// <summary>What an agent remembers of a project, without the conversations that are already threads here.</summary>
    public async Task<IReadOnlyList<PastSession>> ListSessionsAsync(Project project, string providerId)
    {
        var known = Threads.Select(t => t.Record).Where(r => r.NativeProviderId == providerId).Select(r => r.NativeSessionId).ToHashSet();
        return [.. (await Catalog.Get(providerId).ListSessionsAsync(project.Path)).Where(s => !known.Contains(s.Id))];
    }

    /// <summary>A new thread that goes on with a conversation from outside of Switchyard.</summary>
    public async Task<ThreadController> ContinueSessionAsync(Project project, string providerId, PastSession session, PermissionMode mode)
    {
        var events = new ConcurrentQueue<AgentEvent>();
        await Catalog.Get(providerId).ReplayAsync(project.Path, session.Id, events.Enqueue);
        // It goes on with its own model, under the name in the list if it has one there.
        string? model = null;
        if (events.OfType<ModelUsed>().LastOrDefault() is { } used)
        {
            var version = Catalog.Get(providerId).Info.Unlisted?.Invoke(used.Model).Version;
            var models = GetModels(providerId);
            model = (models.FirstOrDefault(m => m.Id == used.Model) ?? models.FirstOrDefault(m => version is not null && m.Id != "default" && m.Version == version))?.Id ?? used.Model;
        }
        var thread = CreateThread(project.Id, providerId, model, null, mode, false, title: ThreadController.TitleFrom(session.Title));
        thread.Load(session.Id, [.. events.Where(e => e is not ModelUsed)]);
        return thread;
    }

    /// <summary>
    /// A new thread with the conversation as it was before one of the user's messages, and that message as its draft.
    /// It works in the same folder, so changes on disk are not taken back.
    /// </summary>
    public ThreadController Fork(ThreadController source, ThreadEntry message)
    {
        var from = source.Record;
        var record = new ThreadRecord
        {
            ProjectId = from.ProjectId, ProviderId = from.ProviderId, Model = from.Model, Effort = from.Effort, Mode = from.Mode,
            UseWorktree = from.UseWorktree, WorktreePath = from.WorktreePath, WorktreeBase = from.WorktreeBase, Folder = from.Folder, Title = $"{from.Title} (fork)",
        };
        record.Entries = [.. source.Snapshot().Entries.TakeWhile(e => e != message).Where(e => e.Switch is not { Pending: true }).Select(e => new ThreadEntry
        {
            Id = Guid.NewGuid().ToString("n"), Kind = e.Kind, Text = e.Text, Tool = e.Tool is { Images: { } shown } tool ? tool with { Images = CopyImages(shown, record.Id) } : e.Tool, Plan = e.Plan, Switch = e.Switch, At = e.At, Images = e.Images is null ? null : CopyImages(e.Images, record.Id),
        })];
        (record.Draft, record.DraftImages) = (message.Text, [.. CopyImages(message.Images ?? [], record.Id)]);
        return _threads[record.Id] = new ThreadController(this, record);
    }

    /// <summary>Pasted images are deleted with their thread, so another thread needs copies.</summary>
    public IReadOnlyList<string> CopyImages(IEnumerable<string> paths, string threadId) => [.. paths.Select(path =>
    {
        path = Path.GetFullPath(path);
        if (!path.StartsWith(Store.Home + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path)) return path;
        var copy = Store.NewImagePath(threadId, Path.GetExtension(path));
        File.Copy(path, copy);
        return copy;
    })];

    public IReadOnlyList<AgentCommand> GetCommands(string providerId, string projectId)
    {
        lock (Settings.Gate)
            return Settings.CommandCache.GetValueOrDefault($"{providerId}/{projectId}") ?? Settings.CommandCache.FirstOrDefault(c => c.Key.StartsWith(providerId + "/", StringComparison.Ordinal)).Value ?? [];
    }

    readonly ConcurrentDictionary<string, Task> _listing = new();

    /// <summary>Asks the agent for its commands in this project, once, unless an earlier conversation already told. True when that brought news.</summary>
    public async Task<bool> LoadCommandsAsync(string providerId, string projectId, string folder)
    {
        var key = $"{providerId}/{projectId}";
        bool Known() { lock (Settings.Gate) return Settings.CommandCache.ContainsKey(key); }
        if (Known() || GetStatus(providerId) is { Installed: false }) return false;
        await _listing.GetOrAdd(key, _ => LoadAsync());
        return Known();

        async Task LoadAsync()
        {
            try { if (await Catalog.Get(providerId).ListCommandsAsync(folder) is { } commands) ReportCommands(providerId, projectId, commands); }
            catch (Exception e) when (e is AgentException or IOException or System.ComponentModel.Win32Exception) { Log.Write($"Could not list the commands of {providerId}: {e.Message}"); }
        }
    }

    internal void ReportCommands(string providerId, string projectId, IReadOnlyList<AgentCommand> commands)
    {
        lock (Settings.Gate) Settings.CommandCache[$"{providerId}/{projectId}"] = [.. commands];
    }

    /// <summary>
    /// Threads that contain the text, the latest first: those with it in the title, then in a message, then in what tools did.
    /// Each is listed once, with its best and latest match.
    /// </summary>
    public IReadOnlyList<SearchResult> Search(string text, int limit = 60)
    {
        List<SearchResult> titles = [], messages = [], tools = [];
        foreach (var thread in Threads.OrderByDescending(t => t.Record.UpdatedAt))
        {
            if (thread.Record.Title.Contains(text, StringComparison.OrdinalIgnoreCase)) { titles.Add(new(thread, null, null)); continue; }
            var entries = thread.Snapshot().Entries;
            var found = entries.LastOrDefault(e => EntrySearch.IsMessage(e) && EntrySearch.Matches(e, text));
            var list = found is null ? tools : messages;
            found ??= entries.LastOrDefault(e => EntrySearch.Matches(e, text));
            if (found is not null && EntrySearch.Find(found, text) is { } part) list.Add(new(thread, found, EntrySearch.Snippet(part, text)));
        }
        return [.. titles.Concat(messages).Concat(tools).Take(limit)];
    }

    /// <summary>Whether a branch can be a thread's own, which the default one never is. No while that cannot be found out.</summary>
    public async Task<bool> IsWorkBranchAsync(Project project, string path, string branch)
    {
        var (name, certain) = await Git.GetDefaultBranchAsync(path, branch);
        if (branch == name) return false;
        if (certain) return true;
        try { return branch != await GitHub.GetDefaultBranchAsync(project == Loose ? path : project.Path); }
        catch (GitHubException) { return false; }
    }

    int _settling;

    /// <summary>Asks GitHub which pull requests were merged, and settles the threads that they came from.</summary>
    public async Task SettleMergedAsync()
    {
        if (Interlocked.Exchange(ref _settling, 1) == 1) return;
        try
        {
            foreach (var project in _projects.ToList())
            {
                var open = Threads.Where(t => t.Record is { Archived: false, SettledAt: null } r && r.ProjectId == project.Id && !t.IsBusy).ToList();
                // A worktree belongs to its thread, so whatever is checked out there now counts.
                foreach (var thread in open.Where(t => t.Record.WorktreePath is { } path && Directory.Exists(path))) await thread.FindBranchAsync();
                if (open.All(t => t.Record.Branch is null) || !Directory.Exists(project.Path)) continue;
                try
                {
                    var main = await GitHub.GetDefaultBranchAsync(project.Path); // A branch may have been saved before there was a remote.
                    foreach (var pr in (await GitHub.ListMergedAsync(project.Path)).Where(p => p.HeadBranch != main))
                        foreach (var thread in open) thread.SettleIfMerged(pr);
                }
                catch (GitHubException) { } // No GitHub, or no connection. The side panel tells the user.
            }
        }
        finally { Volatile.Write(ref _settling, 0); }
    }

    /// <summary>Along with the threads that its agent started.</summary>
    public async Task DeleteThreadAsync(ThreadController thread)
    {
        _threads.TryRemove(thread.Record.Id, out _);
        Orchestrator?.Forget(thread.Record.Id);
        foreach (var child in ChildrenOf(thread.Record.Id).ToList()) await DeleteThreadAsync(child);
        await thread.DiscardAsync();
    }

    /// <summary>Where a thread without a project works. Null for the others.</summary>
    public string? FolderOf(ThreadRecord record) => record.Folder is { } name ? Path.GetFullPath(Path.Combine(Loose.Path, name)) : null;

    /// <summary>Only folders that Switchyard made for a thread without a project, and that no other thread or project uses.</summary>
    public bool CanDeleteFolder(ThreadRecord record) => FolderOf(record) is { } path && Path.GetDirectoryName(path) == Loose.Path && Directory.Exists(path)
        && Threads.All(t => t.Record == record || t.Record.ParentId == record.Id || t.WorkingDirectory != path) && !HasProject(path);

    /// <summary>The user made it, or a folder in it, a project. Ignores case, because many disks do.</summary>
    bool HasProject(string folder) => _projects.ToList().Exists(p => (p.Path + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    public static bool IsEmptyFolder(string path) => !Directory.EnumerateFileSystemEntries(path).Any();

    /// <summary>Deletes the folder of a thread without a project, with everything in it.</summary>
    /// <exception cref="IOException">Some of it is in use, or may not be deleted.</exception>
    public Task DeleteFolderAsync(ThreadRecord record) => CanDeleteFolder(record) ? Task.Run(() => DeleteAsync(FolderOf(record)!)) : Task.CompletedTask;

    /// <summary>Tries for a moment, because Windows keeps a folder for a while after a program that worked in it has ended.</summary>
    internal static async Task DeleteAsync(string folder)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                // Windows does not delete read-only files, which git makes. Links are left alone, because they can lead anywhere.
                if (OperatingSystem.IsWindows())
                    foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        file.IsReadOnly = false;
                Directory.Delete(folder, true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!Directory.Exists(folder)) return;
                if (tries == 30) throw e as IOException ?? new IOException(e.Message, e);
            }
            await Task.Delay(100);
        }
    }

    /// <summary>Left by new threads that were not saved, because the app did not get to quit.</summary>
    void RemoveEmptyFolders()
    {
        if (!Directory.Exists(Loose.Path)) return;
        var used = Threads.Select(t => FolderOf(t.Record)).ToHashSet();
        try { foreach (var path in Directory.GetDirectories(Loose.Path).Where(p => !used.Contains(p) && !HasProject(p) && IsEmptyFolder(p))) Directory.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not clean up empty folders", e); }
    }

    string WorktreeDirectory(Project project, string name) => Path.Combine(WorktreeHome, $"{GitService.Slug(project.Name)}-{project.Id[..6]}", name);

    /// <param name="called">What the branch and the folder are named after. The id keeps them apart from those of other threads.</param>
    internal Task<string> CreateWorktreeAsync(ThreadRecord record, string called)
    {
        var project = GetProject(record.ProjectId);
        var name = $"{GitService.BranchSlug(called)}-{record.Id[..5]}";
        return Git.CreateWorktreeAsync(project.Path, WorktreeDirectory(project, name), $"switchyard/{name}", record.WorktreeBase);
    }

    /// <summary>Only folders that Switchyard made, that are still there or that git still lists, and that no other thread works in.</summary>
    public bool CanRemoveWorktree(ThreadRecord record) => record.WorktreePath is { } path && IsOurs(path)
        && Threads.All(t => t.Record == record || t.Record.ParentId == record.Id || t.Record.WorktreePath != path)
        && (Directory.Exists(path) || FindProject(record.ProjectId) is { } project && GitService.HasWorktreeEntry(project.Path, path));

    string WorktreeHome => Path.Combine(Store.Home, "worktrees");
    bool IsOurs(string path) => path.StartsWith(WorktreeHome + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>Worktrees left behind by deleted threads and removed projects.</summary>
    public IReadOnlyList<UnusedWorktree> GetUnusedWorktrees()
    {
        if (!Directory.Exists(WorktreeHome)) return [];
        var used = Threads.Select(t => t.Record.WorktreePath).ToHashSet();
        var found = new List<UnusedWorktree>();
        foreach (var home in Directory.GetDirectories(WorktreeHome))
        {
            // Goes by our own folder names, because git may spell the same path differently.
            var project = _projects.ToList().Find(p => home.EndsWith($"-{p.Id[..6]}", StringComparison.Ordinal));
            // When a file could not be read, its project or threads may only seem to be gone.
            if (project is null && Store.Unreadable.Count > 0) continue;
            foreach (var path in Directory.GetDirectories(home).Where(p => !used.Contains(p) && File.Exists(Path.Combine(p, ".git"))))
                if ((project?.Path ?? GitService.FindRepository(path)) is { } repository)
                    found.Add(new UnusedWorktree(project?.Name ?? Path.GetFileName(repository), repository, path));
        }
        return found;
    }

    /// <summary>
    /// The same folder, spelled like the project, thread or unused worktree that has it, because git may spell it differently.
    /// With the project whose own folder it is, the given one before others. Null for a worktree.
    /// </summary>
    public async Task<(string Folder, Project? Owner)> FindFolderAsync(Project project, string root)
    {
        foreach (var owner in Projects.Where(p => p != project).OrderByDescending(p => Path.GetFileName(p.Path) == Path.GetFileName(root)).Prepend(project))
            if (await IsRootAsync(owner.Path)) return (owner.Path, owner);
        var known = Threads.Select(t => t.WorkingDirectory).Concat(GetUnusedWorktrees().Select(w => w.Path)).Distinct().ToList();
        foreach (var folder in known.Where(f => string.Equals(Path.GetFileName(f), Path.GetFileName(root), StringComparison.OrdinalIgnoreCase)))
            if (await IsRootAsync(folder)) return (folder, null);
        return (Path.GetFullPath(root), null);

        async Task<bool> IsRootAsync(string folder) => await Git.IsRepositoryAsync(folder) && await Git.GetRootAsync(folder) == root;
    }

    /// <summary>
    /// The thread to go back to for a folder: an open one before an archived one, then the one used last. Archived ones
    /// only count for worktrees, because a project's own folder belongs to no thread in particular.
    /// </summary>
    public ThreadController? FindThreadIn(Project project, string folder) => Threads
        .Where(t => t.WorkingDirectory == folder && (t.Record.WorktreePath is not null || t.Record is { UseWorktree: false, Archived: false }))
        .OrderBy(t => t.Record.Archived).ThenBy(t => t.Record.ParentId is not null).ThenBy(t => t.Record.ProjectId != project.Id).ThenByDescending(t => t.Record.UpdatedAt).FirstOrDefault();

    /// <summary>Every worktree of the project's repository, also those that were made outside of Switchyard. The project's folder comes first, then the latest used.</summary>
    /// <exception cref="GitException">Git could not list them.</exception>
    public async Task<IReadOnlyList<ProjectWorktree>> ListWorktreesAsync(Project project)
    {
        var listed = await Git.ListWorktreesAsync(project.Path);
        var projects = _projects.ToList();
        // Without those that get a worktree of their own with their first message.
        var threads = Threads.Where(t => FindProject(t.Record.ProjectId) is not null && t.Record is not { UseWorktree: true, WorktreePath: null }).OrderByDescending(t => t.Record.UpdatedAt).ToList();
        return await Task.Run<IReadOnlyList<ProjectWorktree>>(() =>
        {
            var own = GitService.GetCheckoutKey(project.Path);
            var working = threads.ToLookup(t => GitService.GetCheckoutKey(t.WorkingDirectory));
            // A thread that starts in one has to spell its path like the others there, or they would not count as sharing it.
            var spelled = new Dictionary<string, string>();
            var homes = Directory.Exists(WorktreeHome) ? Directory.GetDirectories(WorktreeHome, $"*-{project.Id[..6]}").SelectMany(Directory.GetDirectories) : [];
            foreach (var path in threads.Select(t => t.Record.WorktreePath).OfType<string>().Concat(homes)) spelled.TryAdd(GitService.GetCheckoutKey(path), path);
            var places = projects.OrderByDescending(p => p == project).Select(p => (Project: p, Key: GitService.GetCheckoutKey(p.Path))).ToList();
            string KeyOf(Worktree w) => w.IsBroken ? w.Path : GitService.GetCheckoutKey(w.Path);
            var found = new List<ProjectWorktree>();
            foreach (var worktree in listed)
            {
                var key = KeyOf(worktree);
                // The main one has no file to go by. When the project is not in a linked one, it is in this one.
                if (worktree.IsMain && listed.All(w => w.IsMain || KeyOf(w) != own)) key = own;
                var here = working[key].ToList();
                var inside = places.Where(p => p.Key == key).Select(p => p.Project).ToList();
                var owner = key == own ? project : inside.Find(p => Path.Exists(Path.Combine(p.Path, ".git"))); // Not one that is a folder further down.
                var kept = key == own ? "This is the project's folder"
                    : worktree.IsMain ? "This is the repository's own folder"
                    : inside.FirstOrDefault() is { } other ? $"This is the folder of the project {other.Name}"
                    : worktree.IsLocked ? "It is locked. Unlock it with git worktree unlock first"
                    : worktree.IsBroken ? "Its .git file is gone. Delete what is left of the folder first"
                    : null;
                found.Add(new ProjectWorktree(worktree, owner?.Path ?? spelled.GetValueOrDefault(key, worktree.Path), key == own, owner, here, kept));
            }
            return [.. found.OrderByDescending(w => w.IsProjectFolder).ThenByDescending(w => w.Git.IsMain).ThenByDescending(w => w.Threads.FirstOrDefault()?.Record.UpdatedAt).ThenBy(w => w.Git.Branch, StringComparer.OrdinalIgnoreCase)];
        });
    }

    /// <summary>
    /// Whether a thread is working or waits for the user, as the inbox tells it: until it is settled or archived. One that
    /// was called by an agent waits for that agent, so it is open for as long as the caller is.
    /// </summary>
    public bool IsOpen(ThreadController thread)
    {
        if (thread.IsBusy || thread.Status == ThreadStatus.NeedsInput || thread.Background.Count > 0) return true;
        if (thread.Record.Archived) return false;
        return thread.Record is { ByAgent: true, ParentId: { } id } && FindThread(id) is { } caller ? IsOpen(caller) : thread.Record.SettledAt is null;
    }

    /// <summary>How many worktrees stay behind when a project is removed.</summary>
    public int CountWorktrees(Project project) => !Directory.Exists(WorktreeHome) ? 0
        : Directory.GetDirectories(WorktreeHome, $"*-{project.Id[..6]}").Sum(home => Directory.GetDirectories(home).Count(path => File.Exists(Path.Combine(path, ".git"))));

    /// <summary>The worktree that already has the branch of a pull request, also one made outside of Switchyard. Folders of projects do not count.</summary>
    public async Task<ProjectWorktree?> FindPullRequestWorktreeAsync(Project project, PullRequest pr)
    {
        foreach (var worktree in await ListWorktreesAsync(project))
        {
            if (worktree is not { CanStart: true, Owner: null, Git: { IsMain: false, Branch: { } branch } }) continue;
            // gh puts the owner in front when the fork's branch is called like the default one here.
            if (branch != pr.HeadBranch && !(pr.IsFromFork && branch == $"{pr.HeadOwner ?? pr.Author}/{pr.HeadBranch}")) continue;
            // Forks often use the same names, such as patch-1, so the name alone does not tell.
            if (pr.HeadCommit is { } commit && await Git.HasCommitAsync(worktree.Path, commit)) return worktree;
            var madeFor = IsOurs(worktree.Path) && Path.GetFileName(worktree.Path).Split('-') is ["pr", var number, _] ? number : null;
            if (madeFor is not null ? madeFor == $"{pr.Number}" : !pr.IsFromFork && !await Git.IsFromForkAsync(worktree.Path, branch)) return worktree;
        }
        return null;
    }

    /// <summary>
    /// Gets the latest commits of a pull request into a worktree that has its branch, unless that could get in the way of
    /// work there. Returns why it stayed behind, or null when it has them.
    /// </summary>
    public async Task<string?> UpdatePullRequestWorktreeAsync(ProjectWorktree worktree, PullRequest pr)
    {
        if (pr.HeadCommit is not { } commit || await Git.HasCommitAsync(worktree.Path, commit)) return null;
        if (worktree.Threads.Any(t => t.IsBusy || t.Background.Count > 0)) return "An agent is working there.";
        try
        {
            if ((await Git.GetStatusAsync(worktree.Path)).Files.Count > 0) return "It has uncommitted changes.";
            await GitHub.CheckoutAsync(worktree.Path, pr.Number); // Only moves the branch forward, and fails when it has commits of its own.
        }
        catch (Exception e) when (e is GitException or GitHubException) { return e.Message.Trim(); }
        return await Git.HasCommitAsync(worktree.Path, commit) ? null : "The latest commit could not be found.";
    }

    /// <summary>Checks a pull request out into its own worktree, leaving the open folder alone.</summary>
    public async Task<string> CheckoutPullRequestAsync(Project project, PullRequest pr)
    {
        var directory = WorktreeDirectory(project, $"pr-{pr.Number}-{Guid.NewGuid().ToString("n")[..5]}");
        await Git.CreateDetachedWorktreeAsync(project.Path, directory);
        try { await GitHub.CheckoutAsync(directory, pr.Number); }
        catch
        {
            try { await Git.RemoveWorktreeAsync(project.Path, directory); } catch (GitException) { }
            throw;
        }
        return directory;
    }

    /// <summary>The agent and model that the user chose for writing titles, branch names, commit messages and pull requests. Null while the choice cannot be used, or when there is none.</summary>
    public (string Provider, string? Model, string? Effort)? GetTextModel()
    {
        string? provider, model, effort;
        lock (Settings.Gate) (provider, model, effort) = (Settings.TextProviderId, Settings.TextModel, Settings.TextEffort);
        return provider is not null && AvailableProviders().Any(p => p.Id == provider) ? (provider, model, effort) : null;
    }

    /// <summary>Without a provider, each thread's own agent writes.</summary>
    public void SetTextModel(string? provider, string? model, string? effort = null)
    {
        lock (Settings.Gate) (Settings.TextProviderId, Settings.TextModel, Settings.TextEffort) = provider is null ? (null, null, null) : (provider, model, effort);
        SaveSettings();
    }

    /// <summary>A message for a commit of these changes. A part stands for a file that is not committed whole.</summary>
    public async Task<string> WriteCommitMessageAsync(ThreadRecord thread, string path, IReadOnlyList<(FileChange File, DiffPart? Part)> changes, bool amend = false)
    {
        if (changes.Count == 0) throw new GitException("Select at least one file to commit.");
        return await WriteAsync(GetTextModel() ?? (thread.ProviderId, thread.Model, null), "a commit message", await AgentWriter.DescribeCommitAsync(Git, path, changes, amend));
    }

    /// <summary>A name for a new branch with these uncommitted changes, such as fix/sidebar-flicker, that no other branch has.</summary>
    public async Task<string> WriteChangesBranchNameAsync(ThreadRecord thread, string path, IReadOnlyList<(FileChange File, DiffPart? Part)> changes)
    {
        if (changes.Count == 0) throw new GitException("There are no changes to name a branch after.");
        var answer = await WriteAsync(GetTextModel() ?? (thread.ProviderId, thread.Model, null), "a branch name", await AgentWriter.DescribeChangesBranchAsync(Git, path, changes));
        return await Git.GetFreeBranchNameAsync(path, AgentWriter.KindAndBranchFrom(answer) ?? throw new AgentException("The agent did not answer with a usable branch name, so no branch was created. Try again."));
    }

    /// <summary>A title and a description for a pull request with the commits that the base branch does not have.</summary>
    public async Task<(string Title, string Body)> WritePullRequestAsync(ThreadRecord thread, string path, string baseBranch, string? remote)
    {
        var commits = await Git.GetBranchCommitsAsync(path, baseBranch, remote);
        if (commits.Count == 0 || await Git.GetBranchStartAsync(path, baseBranch, remote) is not { } start) throw new GitException($"This branch has no commits that {baseBranch} does not have, so there is nothing to describe.");
        return AgentWriter.Split(await WriteAsync(GetTextModel() ?? (thread.ProviderId, thread.Model, null), "a pull request", await AgentWriter.DescribePullRequestAsync(Git, path, start, commits)));
    }

    /// <summary>A title for a thread that starts with this message, by the model chosen for that. Null without one.</summary>
    internal async Task<string?> WriteTitleAsync(string message, CancellationToken ct) =>
        GetTextModel() is { } writer ? AgentWriter.Split(await WriteAsync(writer, "a title", AgentWriter.DescribeTitle(message), ct)).Title : null;

    /// <summary>A name for the branch of a thread that starts with this message. Null when the answer is not one.</summary>
    internal async Task<string?> WriteBranchNameAsync(ThreadRecord thread, string message, CancellationToken ct) =>
        AgentWriter.BranchFrom(await WriteAsync(GetTextModel() ?? (thread.ProviderId, thread.Model, null), "a branch name", AgentWriter.DescribeBranch(message), ct, BranchNamePatience));

    /// <summary>The thread's agent only starts once its worktree has a name, so this is short.</summary>
    internal TimeSpan BranchNamePatience { get; set; } = TimeSpan.FromSeconds(15);

    async Task<string> WriteAsync((string Provider, string? Model, string? Effort) writer, string what, string question, CancellationToken ct = default, TimeSpan? patience = null)
    {
        // This needs little thought unless the user wants more. Effort stays unset where the model does not have the level.
        var levels = GetModels(writer.Provider, writer.Model).FirstOrDefault(m => m.Id == (writer.Model ?? "default"))?.Efforts ?? [];
        var effort = writer.Effort is { } chosen && levels.Contains(chosen) ? chosen : levels.Contains("low") ? "low" : null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience ?? TimeSpan.FromMinutes(2));
        try { return await AgentWriter.AskAsync(Catalog.Get(writer.Provider), writer.Model, effort, what, question, limit.Token); }
        catch (OperationCanceledException) { throw new AgentException(ct.IsCancellationRequested ? "It was stopped." : $"The agent took too long to write {what}."); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { throw new AgentException(e.Message); }
    }

    public ProviderStatus? GetStatus(string providerId) => _statuses.GetValueOrDefault(providerId);
    public IReadOnlyList<UsageWindow> GetLimits(string providerId) => _limits.GetValueOrDefault(providerId) ?? [];

    public IReadOnlyList<ModelOption> GetModels(string providerId)
    {
        lock (Settings.Gate)
            if (Settings.ModelCache.TryGetValue(providerId, out var cached) && cached.Count > 0) return [.. cached];
        var fallback = Catalog.Get(providerId).Info.FallbackModels;
        return fallback.Count > 0 ? fallback : [new ModelOption("default", "Default", [])];
    }

    /// <summary>The models to offer where one is already chosen, which stays on offer even if the agent does not list it.</summary>
    public IReadOnlyList<ModelOption> GetModels(string providerId, string? chosen)
    {
        var models = GetModels(providerId);
        return chosen is { Length: > 0 } && models.All(m => m.Id != chosen) && Catalog.Get(providerId).Info.Unlisted is { } describe ? [.. models, describe(chosen)] : models;
    }

    /// <summary>
    /// The providers to offer: enabled, and installed as far as we know. When nothing is installed
    /// they are all offered, so that choosing one explains how to get it.
    /// </summary>
    public IReadOnlyList<DriverInfo> AvailableProviders()
    {
        var enabled = Catalog.Drivers.Select(d => d.Info).Where(i => Settings.For(i.Id).Enabled).ToList();
        var installed = enabled.Where(i => GetStatus(i.Id) is not { Installed: false }).ToList();
        return installed.Count > 0 ? installed : enabled;
    }

    /// <summary>Looks again for providers that were missing or signed out, leaving working ones alone.</summary>
    public async Task RescanAsync() { await FindInstancesAsync(); await Task.WhenAll(Catalog.Drivers.Select(d => d.Info.Id)
        .Where(id => GetStatus(id) is not { Installed: true, Auth: not AuthState.SignedOut, Problem: null }).Select(ProbeAsync)); }

    public async Task ProbeAllAsync() { await FindInstancesAsync(); await Task.WhenAll(Catalog.Drivers.Select(d => ProbeAsync(d.Info.Id))); }

    /// <summary>There are other providers than before. Raised from any thread.</summary>
    public event Action? CatalogChanged;

    /// <summary>Where further instances of the tools come from. Tests have their own.</summary>
    public Func<Task<IReadOnlyList<ProviderInstance>>> LookForInstances { get; set; }

    static async Task<IReadOnlyList<ProviderInstance>> LookOnThisComputerAsync()
    {
        var (env, shell) = (await ShellEnvironment.GetAsync(), await ShellEnvironment.GetCommandsAsync());
        return await Task.Run(() => InstanceFinder.Find(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, shell.Definitions, ExecutableFinder.ScriptFolders(env)));
    }

    readonly SemaphoreSlim _looking = new(1, 1);

    /// <summary>Adds the instances that are new. Those that are gone stay, for their threads, and show as not installed.</summary>
    async Task FindInstancesAsync()
    {
        await _looking.WaitAsync();
        try
        {
            var changed = false;
            var all = await LookForInstances().WaitAsync(LookLimit);
            foreach (var found in all)
                lock (Settings.Gate)
                {
                    var known = Settings.Instances.Where(i => i.ProviderId == found.ProviderId).ToList();
                    // A folder that got a command since then is still the same instance.
                    var same = known.Find(i => found.Command is null ? i.Folder == found.Folder : i.Command == found.Command) ?? known.Find(i => i.Command is null && i.Folder is not null && i.Folder == found.Folder);
                    if (same is null) { AddInstance(found); changed = true; }
                    // Its command is gone, and the folder is still there. Commands that name a folder are found instead of it.
                    else if (found.Command is null && same is { Found: true, Command: not null }) { same.Command = null; changed = true; }
                    else if (found.Command is not null && (same.Command, same.Folder) != (found.Command, found.Folder)) { (same.Command, same.Folder) = (found.Command, found.Folder); changed = true; }
                }
            if (changed) RenewCatalog();
            await NoteChangesAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) { Log.Write("Could not look for instances of agents", e); }
        finally { _looking.Release(); }
    }

    /// <summary>The other agents must not wait for ever for a disk that does not answer.</summary>
    internal TimeSpan LookLimit { get; set; } = TimeSpan.FromSeconds(20);

    readonly Dictionary<string, string> _setups = [];
    readonly ConcurrentDictionary<string, int> _changes = new();

    /// <summary>Another number than before means that sessions of this agent run with an old setup.</summary>
    internal int ChangesOf(string providerId) => _changes.GetValueOrDefault(providerId);

    /// <summary>Notices when an instance starts differently than at the last look, such as after its alias was edited.</summary>
    async Task NoteChangesAsync()
    {
        var (env, shell) = (await ShellEnvironment.GetAsync(), await ShellEnvironment.GetCommandsAsync());
        foreach (var instance in GetInstances())
        {
            var text = instance.Command is not { } command ? "" : shell.TextOf(command) ?? (ExecutableFinder.Find(command, env) is { } file ? InstanceFinder.ReadScript(file) : null);
            if (text is null) continue; // Gone, perhaps only for now.
            var setup = $"{instance.Command}\n{instance.Folder}\n{text}";
            if (_setups.TryGetValue(instance.Id, out var before) && before != setup) _changes.AddOrUpdate(instance.Id, 1, (_, n) => n + 1);
            _setups[instance.Id] = setup;
        }
    }

    /// <summary>Call under the settings' lock.</summary>
    void AddInstance(ProviderInstance instance)
    {
        var id = instance.Id;
        for (var n = 2; Settings.Instances.Any(i => i.Id == instance.Id); n++) instance.Id = $"{id}-{n}";
        Settings.For(instance.Id).UseEnvironmentApiKeys = Settings.For(instance.ProviderId).UseEnvironmentApiKeys;
        Settings.Instances.Add(instance);
    }

    void RenewCatalog()
    {
        Catalog = new ProviderCatalog(Settings);
        SaveSettings();
        CatalogChanged?.Invoke();
    }

    public IReadOnlyList<ProviderInstance> GetInstances() { lock (Settings.Gate) return [.. Settings.Instances]; }
    public ProviderInstance? FindInstance(string id) { lock (Settings.Gate) return Settings.Instances.Find(i => i.Id == id); }

    /// <summary>Another instance of a tool, by the command that starts it or by its settings folder.</summary>
    /// <exception cref="ArgumentException">The folder or command cannot be used. The message says why.</exception>
    public async Task AddInstanceAsync(InstanceTool tool, string name, string place)
    {
        var (command, folder) = await ReadPlaceAsync(tool, place);
        lock (Settings.Gate)
        {
            if (Settings.Instances.Find(i => i.ProviderId == tool.ProviderId && (command is null ? i.Folder == folder : i.Command == command)) is { } same) throw new ArgumentException($"{same.Name} already uses this.");
            AddInstance(new ProviderInstance { Id = $"{tool.ProviderId}:{Guid.NewGuid().ToString("n")[..8]}", ProviderId = tool.ProviderId, Name = name, Command = command, Folder = folder });
        }
        RenewCatalog();
    }

    /// <summary>Without a place, only the name changes.</summary>
    /// <exception cref="ArgumentException">The folder or command cannot be used. The message says why.</exception>
    public async Task UpdateInstanceAsync(string id, string name, string? place)
    {
        if (FindInstance(id) is not { } instance) return;
        var (command, folder) = place is null ? (instance.Command, instance.Folder) : await ReadPlaceAsync(InstanceFinder.Tools.First(t => t.ProviderId == instance.ProviderId), place);
        lock (Settings.Gate) (instance.Name, instance.Command, instance.Folder) = (name, command, folder);
        await ApplyCustomAgentsAsync(id);
    }

    static async Task<(string? Command, string? Folder)> ReadPlaceAsync(InstanceTool tool, string place)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        place = place.Trim();
        var path = place is "~" ? home : place is ['~', '/' or '\\', ..] ? Path.Combine(home, place[2..]) : place; // Windows writes it with a backslash.
        if (Path.IsPathFullyQualified(path) && Directory.Exists(path)) return (null, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        var (env, shell) = (await ShellEnvironment.GetAsync(), await ShellEnvironment.GetCommandsAsync());
        var text = shell.TextOf(place);
        if (text is null)
        {
            if (ExecutableFinder.Find(place, env) is not { } file) throw new ArgumentException($"There is no folder or command {place}. For an alias or a function that is new, choose Scan again first.");
            text = InstanceFinder.ReadScript(file);
        }
        return (place, text is null ? null : InstanceFinder.FolderIn(tool, text, home));
    }

    public async Task ProbeAsync(string providerId)
    {
        ProviderStatus status;
        try { status = await Catalog.Get(providerId).ProbeAsync(); }
        catch (Exception e) { status = new ProviderStatus(false, Problem: e.Message); }
        _statuses[providerId] = status;
        if (status.Models is { Count: > 0 } models) ReportModels(providerId, models);
        ProviderChanged?.Invoke(providerId);
    }

    internal void ReportModels(string providerId, IReadOnlyList<ModelOption> models)
    {
        // "Default" always stays available. Each driver knows how to ask its provider for it.
        List<ModelOption> list = models.Any(m => m.Id == "default") ? [.. models] : [new ModelOption("default", "Default", models[0].Efforts) { DefaultEffort = models[0].DefaultEffort }, .. models];
        lock (Settings.Gate) Settings.ModelCache[providerId] = list;
        ProviderChanged?.Invoke(providerId);
    }

    public void ReportLimits(string providerId, IReadOnlyList<UsageWindow> windows)
    {
        _limits[providerId] = windows;
        ProviderChanged?.Invoke(providerId);
    }

    readonly List<UsageDay> _usage;

    /// <summary>What the agents used, by day, agent and project.</summary>
    public IReadOnlyList<UsageDay> GetUsage() { lock (_usage) return [.. _usage]; }

    internal void AddUsage(string projectId, string providerId, int turns, SessionTotals? used = null)
    {
        if (FindProject(projectId) is not { } project) return; // Removed just now.
        var today = DateOnly.FromDateTime(DateTime.Now);
        lock (_usage)
        {
            var day = _usage.Find(d => d.Date == today && d.ProviderId == providerId && d.ProjectId == project.Id);
            if (day is null) _usage.Add(day = new UsageDay { Date = today, ProviderId = providerId, ProjectId = project.Id });
            day.ProjectName = project.Name;
            day.Turns += turns;
            day.Input += used?.Input ?? 0;
            day.Output += used?.Output ?? 0;
            day.CostUsd += used?.CostUsd ?? 0;
        }
        if (turns > 0) SaveUsage(); // Once a turn is enough. Totals can come many times in one.
    }

    void SaveUsage() => SaveOrRetry("usage", () => { lock (_usage) Store.SaveUsage(_usage); });
    public void SaveSettings() => SaveOrRetry("settings", () => Store.SaveSettings(Settings));
    void SaveProjects() => SaveOrRetry("projects", () => Store.SaveProjects([.. _projects]));

    readonly HashSet<string> _unsaved = [];
    internal bool IsUnsaved(string what) { lock (_unsaved) return _unsaved.Contains(what); }
    internal TimeSpan SaveRetry { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Something could not be saved (the reason), or everything is saved again (null). Raised from any thread.</summary>
    public event Action<string?>? SavingChanged;

    internal bool TrySave(string what, Action save)
    {
        try { save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            bool first;
            lock (_unsaved) first = _unsaved.Add(what) && _unsaved.Count == 1;
            if (first) { Log.Write("Could not save", e); SavingChanged?.Invoke(e.Message); }
            return false;
        }
        bool last;
        lock (_unsaved) last = _unsaved.Remove(what) && _unsaved.Count == 0;
        if (last) SavingChanged?.Invoke(null);
        return true;
    }

    void SaveOrRetry(string what, Action save)
    {
        bool waiting;
        lock (_unsaved) waiting = _unsaved.Contains(what);
        if (!TrySave(what, save) && !waiting) _ = RetryAsync();
        async Task RetryAsync() { do await Task.Delay(SaveRetry); while (!_disposed && !TrySave(what, save)); }
    }

    internal void TryDelete(string threadId)
    {
        lock (_unsaved) _unsaved.Remove(threadId);
        try { Store.DeleteThread(threadId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not delete a thread", e); }
    }

    volatile bool _disposed;

    public void AddCustomAgent(string name, string command, IEnumerable<string> arguments)
    {
        Settings.CustomAgents.Add(new CustomAgent { Id = $"acp-{Guid.NewGuid().ToString("n")[..8]}", Name = name, Command = command, Arguments = [.. arguments] });
        Catalog = new ProviderCatalog(Settings);
        SaveSettings();
    }

    public async Task UpdateCustomAgentAsync(string id, string name, string command, IEnumerable<string> arguments)
    {
        if (Settings.CustomAgents.Find(a => a.Id == id) is not { } agent) return;
        (agent.Name, agent.Command, agent.Arguments) = (name, command, [.. arguments]);
        await ApplyCustomAgentsAsync(id);
    }

    async Task ApplyCustomAgentsAsync(string changed)
    {
        Catalog = new ProviderCatalog(Settings);
        SaveSettings();
        // An open session would go on with the old command. A turn that is running may finish with it.
        await Task.WhenAll(Threads.Where(t => t.Record.ProviderId == changed && !t.IsBusy).Select(t => t.CloseSessionAsync()));
    }

    /// <summary>Its threads stay, and can go on with another agent.</summary>
    public Task RemoveAgentAsync(string id)
    {
        lock (Settings.Gate) { Settings.CustomAgents.RemoveAll(a => a.Id == id); Settings.Instances.RemoveAll(i => i.Id == id); Settings.Providers.Remove(id); Settings.ModelCache.Remove(id); }
        if (Settings.LastProviderId == id) Settings.LastProviderId = null;
        if (Settings.TextProviderId == id) SetTextModel(null, null);
        return ApplyCustomAgentsAsync(id);
    }

    void CloseIdleSessions()
    {
        // What runs in the background would end with the session.
        foreach (var thread in Threads.Where(t => !t.IsBusy && t.Background.Count == 0 && DateTimeOffset.Now - t.LastActivity > IdleLimit))
            _ = thread.CloseSessionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (Orchestrator is not null) await Orchestrator.DisposeAsync();
        await _reaper.DisposeAsync();
        await Task.WhenAll(Threads.Select(t => t.DisposeAsync().AsTask()));
        if (_usage.Count > 0) SaveUsage();
        SaveSettings();
    }
}
