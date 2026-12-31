using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.App.Controls;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Terminal;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed partial class ProjectViewModel(Project project, Workspace workspace) : ObservableObject
{
    public string SetupCommand { get => Project.SetupCommand ?? ""; set { workspace.SetSetupCommand(Project, value); OnPropertyChanged(); } }
    public string Name { get => Project.Name; set { workspace.RenameProject(Project, value); OnPropertyChanged(); } }
    public string Path => Project.Path;
    public bool IsLost => !Directory.Exists(Project.Path);

    public void Moved()
    {
        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(IsLost));
        if (_lookedIn is not null && _lookedIn != Path) _ = FindPictureAsync(); // Also called when nothing moved.
    }

    string? _lookedIn;
    ProjectPicture? _picture;
    /// <summary>The project's own icon. Null until it is found, or when there is none. Looked for once something shows it.</summary>
    public ProjectPicture? Picture
    {
        get
        {
            if (_lookedIn is null && !IsLoose) _ = FindPictureAsync();
            return _picture;
        }
        private set => SetProperty(ref _picture, value);
    }

    public bool IsLoose => Project == workspace.Loose;

    async Task FindPictureAsync()
    {
        var path = _lookedIn = Project.Path;
        var found = await ProjectIcon.FindAsync(workspace.Git, path);
        var picture = await Task.Run(() => ProjectPicture.ReadFirst(found));
        if (path == Project.Path) Picture = picture;
    }

    public Project Project { get; } = project;
    public ObservableCollection<ThreadViewModel> Threads { get; } = [];
    [ObservableProperty] public partial bool Expanded { get; set; } = true;
    [RelayCommand] void Toggle() => Expanded = !Expanded;

    /// <summary>Pinned threads first, then the latest used. Those of agents that another one called come right below it.</summary>
    public void Sort()
    {
        var called = Threads.Where(t => Threads.Any(p => p.Controller == t.Parent)).ToLookup(t => t.Parent!);
        var wanted = Threads.Where(t => !called[t.Parent!].Contains(t)).OrderByDescending(t => t.Pinned).ThenByDescending(t => t.ActiveAt)
            .SelectMany(t => called[t.Controller].OrderBy(c => c.Controller.Record.CreatedAt).Prepend(t)).ToList();
        for (var i = 0; i < wanted.Count; i++) if (Threads[i] != wanted[i]) Threads.Move(Threads.IndexOf(wanted[i]), i);
    }
}

/// <summary>One of the lists that the sidebar shows as an inbox.</summary>
public sealed partial class InboxGroup(string name, string empty) : ObservableObject
{
    public string Name { get; } = name;
    public string Empty { get; } = empty;
    public ObservableCollection<ThreadViewModel> Threads { get; } = [];
    [ObservableProperty] public partial bool Expanded { get; set; } = true;
    [RelayCommand] void Toggle() => Expanded = !Expanded;

    /// <summary>Changes only what differs, so that the rest of the list holds still.</summary>
    public void Show(IReadOnlyList<ThreadViewModel> wanted)
    {
        foreach (var gone in Threads.Except(wanted).ToList()) Threads.Remove(gone);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = Threads.IndexOf(wanted[i]);
            if (at < 0) Threads.Insert(i, wanted[i]);
            else if (at != i) Threads.Move(at, i);
        }
    }
}

public enum ThreadFilter { All, NeedsYou, Working, Unread }
public sealed record FilterChoice(ThreadFilter Filter, string Name);

public sealed record SearchHit(ThreadController Thread, string Title, string? Snippet, bool IsArchived, ThreadEntry? Entry = null)
{
    public string? Where => IsArchived ? "Archived" : null;
}

public sealed record EditorChoice(string Name, string? Command);

public sealed partial class ProviderViewModel(Workspace workspace, IAgentDriver driver, Action changed) : ObservableObject
{
    public DriverInfo Info => driver.Info;
    [ObservableProperty] public partial string Summary { get; set; } = "Checking…";
    [ObservableProperty] public partial string? Problem { get; set; }
    [ObservableProperty] public partial bool IsReady { get; set; }
    [ObservableProperty] public partial bool NeedsAttention { get; set; }
    [ObservableProperty] public partial bool CanSignIn { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRemove))] public partial bool IsMissing { get; set; }
    [ObservableProperty] public partial bool ShowAdvanced { get; set; }
    [ObservableProperty] public partial string? Location { get; set; }
    public bool IsCustom { get; } = workspace.Settings.CustomAgents.Any(a => a.Id == driver.Info.Id);
    readonly ProviderInstance? _instance = workspace.FindInstance(driver.Info.Id);
    public bool CanEdit => IsCustom || _instance is not null;

    /// <summary>An instance that was found would be found again, so it can only be turned off while it is there.</summary>
    public bool CanRemove => IsCustom || _instance is { Found: false } || _instance is not null && IsMissing;

    /// <summary>A command of the user's own decides by itself which copy runs.</summary>
    public bool CanChooseCopy => _instance?.Command is null;
    [RelayCommand] void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;
    [ObservableProperty] public partial bool Enabled { get; set; } = workspace.Settings.For(driver.Info.Id).Enabled;
    [ObservableProperty] public partial bool UseKeys { get; set; } = workspace.Settings.For(driver.Info.Id).UseEnvironmentApiKeys;
    [ObservableProperty] public partial string ExecutablePath { get; set; } = workspace.Settings.For(driver.Info.Id).ExecutablePath ?? "";

    public void Sync()
    {
        if (workspace.GetStatus(Info.Id) is not { } s) return;
        IsMissing = !s.Installed;
        IsReady = s is { Installed: true, Auth: not AuthState.SignedOut, Problem: null };
        NeedsAttention = s.Installed && !IsReady;
        CanSignIn = s is { Installed: true, Auth: not AuthState.SignedIn } && Info.LoginCommand is not null;
        Problem = s.Problem ?? s.Warning;
        Location = _instance?.Command is { } own ? $"Starts with your own command: {own}" : s.ExecutablePath is { } file ? $"Found at {file}" : null;
        Summary = !s.Installed ? "Not installed" : string.Join(" · ", new[]
        {
            s.Auth switch { AuthState.SignedIn => "Signed in", AuthState.SignedOut => "Signed out", _ => "Installed. Sign-in is checked when a thread starts" }, s.Account, s.Version,
        }.Where(x => !string.IsNullOrEmpty(x)));
    }

    partial void OnEnabledChanged(bool value) { workspace.Settings.For(Info.Id).Enabled = value; workspace.SaveSettings(); changed(); }
    partial void OnUseKeysChanged(bool value) { workspace.Settings.For(Info.Id).UseEnvironmentApiKeys = value; workspace.SaveSettings(); }

    [RelayCommand]
    async Task Check()
    {
        workspace.Settings.For(Info.Id).ExecutablePath = string.IsNullOrWhiteSpace(ExecutablePath) ? null : ExecutablePath.Trim();
        workspace.SaveSettings();
        Summary = "Checking…";
        await workspace.ProbeAsync(Info.Id);
        Sync();
    }

    [RelayCommand]
    async Task SignIn()
    {
        if (Info.LoginCommand is not { } command || workspace.GetStatus(Info.Id)?.ExecutablePath is not { } file) return;
        var commands = _instance?.Command is null ? null : await ShellEnvironment.GetCommandsAsync();
        var arguments = command.Split(' ').Skip(1).ToList();
        // An alias or function is there only in the user's own shell, and can come from the files that only a login shell reads.
        var shell = _instance?.Command is not null && commands?.Runner == file;
        var opened = shell ? Platform.RunInTerminal(file, ShellCommands.AsUser($"{_instance!.Command} {string.Join(' ', arguments)}"))
            : Platform.RunInTerminal(file, arguments, _instance is { Command: null, Folder: { } folder } own ? (InstanceFinder.Tools.First(t => t.ProviderId == own.ProviderId).HomeVariable, folder) : null);
        if (!opened) Problem = $"No terminal could be opened. Run this in one yourself: {(_instance?.Command is { } mine ? $"{mine} {string.Join(' ', arguments)}" : command)}";
    }

    [RelayCommand] void OpenDocs() => Platform.OpenLink(Info.DocsUrl);
}

/// <summary>An agent with one of its models, as the model picker lists it.</summary>
public sealed partial class AgentOption(ProviderChoice provider, ModelOption model) : ObservableObject
{
    public ProviderChoice Provider { get; } = provider;
    public ModelOption Model { get; } = model;
    public string Name => Model.Id == "default" ? Provider.Name : $"{Provider.Name}, {Model.Name}";
    public string? Detail => Model.Older ? Model.Id : string.IsNullOrWhiteSpace(Model.Description) ? null : Model.Description;
    public (string, string) Key => (Provider.Id, Model.Id);

    /// <summary>Picked for a task that goes to several.</summary>
    [ObservableProperty] public partial bool Chosen { get; set; }

    /// <summary>What the thread uses now.</summary>
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    [ObservableProperty] public partial bool IsHighlighted { get; set; }
}

/// <summary>One of the threads shown side by side.</summary>
public sealed partial class PaneViewModel : ObservableObject
{
    public PaneViewModel(MainViewModel main) => (Main, ModelPicker) = (main, new ModelPickerViewModel(this));

    public MainViewModel Main { get; }
    public ModelPickerViewModel ModelPicker { get; }
    [ObservableProperty] public partial ThreadViewModel? Selected { get; set; }
    [ObservableProperty] public partial bool IsActive { get; set; }
    [ObservableProperty] public partial bool IsSplit { get; set; }

    /// <summary>Whether another pane follows on the right, with a divider between them.</summary>
    [ObservableProperty] public partial bool HasNext { get; set; }
    public double Weight { get; set; } = 1;

    public event Action? FocusRequested;
    public event Action? FindRequested;
    public event Action? ModelPickerRequested;
    public void ChooseModel() => ModelPickerRequested?.Invoke();
    public void Focus() => FocusRequested?.Invoke();

    public void Find()
    {
        if (Selected is null) return;
        Selected.IsFinding = true;
        FindRequested?.Invoke();
    }

    public void Activate() => Main.Activate(this);
    [RelayCommand] void Close() => Main.ClosePane(this);
}

public sealed partial class MainViewModel : ObservableObject
{
    readonly ConcurrentDictionary<ThreadController, bool> _dirty = new();
    readonly ConcurrentDictionary<string, bool> _dirtyProviders = new();
    volatile bool _otherProviders;
    int _ticks;

    public MainViewModel(Workspace workspace)
    {
        Workspace = workspace;
        Loose = new ProjectViewModel(workspace.Loose, workspace);
        Repository = new RepositoryViewModel(workspace, Report, Ask, TerminalOutput);
        Schedule = new ScheduleViewModel(workspace, Projects, Loose, Report, ShowStarted);
        Usage = new UsageViewModel(workspace);
        PullRequests = new PullRequestsViewModel(workspace, Projects, StartOnPullRequestAsync);
        Worktrees = new WorktreesViewModel(this);
        Prompts = new PromptsViewModel(workspace, Report);
        TextModel = new TextModelViewModel(workspace);
        Repository.StartOnPullRequest += pr => CurrentProject is { } project ? StartOnPullRequestAsync(project, pr) : Task.CompletedTask;
        Repository.BranchInUse += OfferWorktreeAsync;
        workspace.SavingChanged += problem => Dispatcher.UIThread.Post(() => Report(problem is null ? "Everything is saved again." : $"Your threads and settings cannot be saved right now. {problem}\nSwitchyard keeps trying. Quitting before it works loses the latest messages."));
        if (workspace.Store.Unreadable is { Count: > 0 } left) Report($"{(left.Count == 1 ? "A file" : $"{left.Count} files")} could not be read and {(left.Count == 1 ? "was" : "were")} left out. Nothing was deleted:\n{string.Join('\n', left.Take(5))}");
        workspace.ChildCreated += child => Dispatcher.UIThread.Post(() => ShowCalled(child));
        workspace.ProviderChanged += id => _dirtyProviders[id] = true;
        workspace.CatalogChanged += () => _otherProviders = true;
        foreach (var project in workspace.Projects) Projects.Add(new ProjectViewModel(project, Workspace));
        foreach (var view in Groups)
        {
            foreach (var thread in workspace.Threads.Where(t => t.Record.ProjectId == view.Project.Id && !t.Record.Archived).OrderByDescending(t => t.Record.UpdatedAt))
                view.Threads.Add(Track(thread));
            view.Sort();
        }
        LoadProviders();
        ApplyTheme();
        Scale.ScaleX = Scale.ScaleY = workspace.Settings.Zoom;
        HasProjects = Projects.Count > 0;
        var last = AllThreads.FirstOrDefault(t => t.Controller.Record.Id == workspace.Settings.LastThreadId) ?? AllThreads.FirstOrDefault();
        var open = workspace.Settings.OpenThreadIds.Distinct().Select(id => AllThreads.FirstOrDefault(t => t.Controller.Record.Id == id)).OfType<ThreadViewModel>().Take(MostPanes).ToList();
        Panes.Add(ActivePane = new PaneViewModel(this));
        if (last is not null && open.Contains(last))
        {
            foreach (var thread in open)
            {
                if (thread != open[0]) Panes.Add(new PaneViewModel(this));
                thread.Sync(true);
                Panes[^1].Selected = thread;
            }
            if (workspace.Settings.PaneWeights is { } weights && weights.Count == Panes.Count)
                foreach (var (pane, weight) in Panes.Zip(weights)) pane.Weight = double.IsFinite(weight) && weight > 0 ? weight : 1;
        }
        if (last is not null) Select(last);
        else if (Projects.Count > 0) NewThread(Projects[0]);
        ShowTerminal = workspace.Settings.ShowTerminal;

        // Agents can produce hundreds of events a second; the screen takes them in batches.
        new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Flush()).Start();
        new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) => Tick()).Start();
        _ = workspace.ProbeAllAsync();
        SettleMerged();
    }

    public Workspace Workspace { get; }
    public RepositoryViewModel Repository { get; }
    public ObservableCollection<ProjectViewModel> Projects { get; } = [];

    /// <summary>The threads without a project, which the sidebar lists below the projects.</summary>
    public ProjectViewModel Loose { get; }
    IEnumerable<ProjectViewModel> Groups => Projects.Append(Loose);
    public ObservableCollection<ProviderViewModel> Providers { get; } = [];
    public ObservableCollection<ProviderViewModel> Found { get; } = [];
    public ObservableCollection<ProviderViewModel> Missing { get; } = [];
    [ObservableProperty] public partial bool Scanning { get; set; }
    DateTimeOffset _scannedAt = DateTimeOffset.Now;

    void SortProviders()
    {
        static void Update(ObservableCollection<ProviderViewModel> target, List<ProviderViewModel> wanted)
        {
            if (target.SequenceEqual(wanted)) return;
            target.Clear();
            foreach (var provider in wanted) target.Add(provider);
        }
        Update(Found, Providers.Where(p => !p.IsMissing).ToList());
        Update(Missing, Providers.Where(p => p.IsMissing).ToList());
    }

    [RelayCommand]
    async Task Scan()
    {
        Scanning = true;
        ShellEnvironment.Refresh();
        await Workspace.ProbeAllAsync();
        Scanning = false;
    }

    /// <summary>Called when the window comes back: the user may just have installed or signed in to something.</summary>
    public void RescanSoon()
    {
        if (ShowPullRequests) _ = PullRequests.RefreshAsync(); // Always, because the user may just have reviewed one.
        if (ShowWorktrees) _ = Worktrees.RefreshAsync();
        if (DateTimeOffset.Now - _scannedAt < TimeSpan.FromSeconds(15)) return;
        _scannedAt = DateTimeOffset.Now;
        _ = Workspace.RescanAsync();
        SettleMerged();
    }

    /// <summary>The thread in the active pane. The side panel and the shortcuts follow it.</summary>
    [ObservableProperty] public partial ThreadViewModel? Selected { get; set; }
    [ObservableProperty] public partial bool HasProjects { get; set; }
    // Each of these pages takes the place of the threads.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowThreads))] public partial bool ShowSettings { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowThreads))] public partial bool ShowPullRequests { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowThreads))] public partial bool ShowWorktrees { get; set; }
    public bool ShowThreads => !ShowSettings && !ShowPullRequests && !ShowWorktrees;
    partial void OnShowSettingsChanged(bool value) { if (value) ShowPullRequests = ShowWorktrees = false; }
    partial void OnShowPullRequestsChanged(bool value) { if (value) { ShowSettings = ShowWorktrees = false; _ = PullRequests.RefreshAsync(); } }
    partial void OnShowWorktreesChanged(bool value) { if (value) ShowSettings = ShowPullRequests = false; }
    [RelayCommand] void TogglePullRequests() => ShowPullRequests = !ShowPullRequests;
    [RelayCommand] void ToggleWorktrees() { if (ShowWorktrees) ShowWorktrees = false; else ShowWorktreesOf(CurrentProject); }

    /// <summary>Threads without a project have no worktrees, so then the page stays with the project it showed last.</summary>
    [RelayCommand]
    void ShowWorktreesOf(ProjectViewModel? project)
    {
        ShowWorktrees = true;
        Worktrees.Open(project == Loose ? null : project);
    }
    [ObservableProperty] public partial bool ShowPanel { get; set; } = true;
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial string? ConfirmText { get; set; }
    [ObservableProperty] public partial string ConfirmAction { get; set; } = "";

    /// <summary>An extra choice in the dialog, shown when it has text.</summary>
    [ObservableProperty] public partial string? ConfirmOption { get; set; }
    [ObservableProperty] public partial bool ConfirmOptionChosen { get; set; }
    [ObservableProperty] public partial string AgentName { get; set; } = "";
    [ObservableProperty] public partial string AgentCommand { get; set; } = "";
    public bool WindowActive { get; set; } = true;
    Func<Task>? _confirmed;

    void LoadProviders()
    {
        Providers.Clear();
        foreach (var driver in Workspace.Catalog.Drivers)
        {
            var view = new ProviderViewModel(Workspace, driver, () => { TextModel.Sync(); foreach (var t in AllThreads) t.LoadChoices(); });
            view.Sync();
            Providers.Add(view);
        }
        SortProviders();
    }

    IEnumerable<ThreadViewModel> AllThreads => Groups.SelectMany(p => p.Threads);

    readonly HashSet<ThreadController> _tracked = [];

    /// <summary>Shows a system notification: the thread it is about, title, text, and what a click does where the system tells us about it.</summary>
    public Action<string, string, string, Action> Notify { get; set; } = Platform.Notify;

    public bool Notifications
    {
        get => Workspace.Settings.Notifications;
        set { Workspace.Settings.Notifications = value; Workspace.SaveSettings(); OnPropertyChanged(); }
    }

    /// <summary>Keeps the computer from going to sleep by itself, or lets it again.</summary>
    public Action<bool> BlockSleep { get; set; } = new SleepBlocker().Set;

    public bool KeepAwake
    {
        get => Workspace.Settings.KeepAwake;
        set { Workspace.Settings.KeepAwake = value; Save(nameof(KeepAwake)); FollowWork(); }
    }

    void FollowWork() => BlockSleep(KeepAwake && Workspace.AgentsWork);

    void NotifyAway(ThreadController controller, string text)
    {
        if (WindowActive || controller.Record.Archived) return;
        NoteAway(controller, text);
        if (Notifications) Notify(controller.Record.Id, controller.Record.Title, text, () => Dispatcher.UIThread.Post(() => ShowThread(controller.Record.Id)));
    }

    ThreadViewModel Track(ThreadController controller)
    {
        if (!_tracked.Add(controller)) return View(); // Restored from the archive.
        controller.InputNeeded += (c, request) => Dispatcher.UIThread.Post(() => NotifyAway(c, request.Questions.Count > 0 ? request.Title : request.IsPlan ? "A plan is ready for review." : $"Needs your approval: {request.Title}"));
        controller.TurnEnded += (c, outcome) => Dispatcher.UIThread.Post(() =>
        {
            if (outcome == TurnOutcome.Interrupted || c.IsBusy) return; // The user stopped it, or a queued message is next.
            if (c.Record is { ParentId: not null, ByAgent: true }) return; // The agent that called it goes on from here.
            NotifyAway(c, outcome == TurnOutcome.Failed ? "The agent ran into a problem." : "The agent has finished.");
        });
        controller.Changed += c => _dirty[c] = true;
        controller.TurnEnded += (c, outcome) => Dispatcher.UIThread.Post(() => { if (Selected?.Controller == c) _ = Repository.RefreshAsync(forceGitHub: true); });
        return View();

        ThreadViewModel View() => new(Workspace, controller) { Project = ProjectOf(controller.Record) };
    }

    // The sidebar's filter.
    public static IReadOnlyList<FilterChoice> Filters { get; } = [new(ThreadFilter.All, "All threads"), new(ThreadFilter.NeedsYou, "Needs you"), new(ThreadFilter.Working, "Working"), new(ThreadFilter.Unread, "Finished, not read")];
    [ObservableProperty] public partial FilterChoice Filter { get; set; } = Filters[0];
    [ObservableProperty] public partial bool NothingListed { get; set; }
    partial void OnFilterChanged(FilterChoice value) => Arrange();

    void Arrange()
    {
        foreach (var project in Groups) project.Sort();
        SortInbox();
        var filter = InboxSidebar ? ThreadFilter.All : Filter.Filter; // The inbox has groups instead.
        foreach (var t in AllThreads)
            t.IsListed = t.IsSelected && filter != ThreadFilter.All ? t.IsListed || Matches(t) : Matches(t); // What was just opened stays until the user moves on.
        foreach (var t in AllThreads)
            t.GroupLabel = t.Controller.Record.GroupId is { } group && AllThreads.Count(o => o.Controller.Record.GroupId == group) is > 1 and var count ? $"One of {count} agents on this task" : null;
        NothingListed = filter != ThreadFilter.All && !AllThreads.Any(t => t.IsListed);

        bool Matches(ThreadViewModel t) => filter switch
        {
            ThreadFilter.NeedsYou => t.Status is ThreadStatus.NeedsInput or ThreadStatus.Failed,
            ThreadFilter.Working => t.IsBusy || t.HasBackground,
            ThreadFilter.Unread => t.Unread,
            // What other agents did for a thread is listed while they work, and otherwise only next to that thread.
            _ => t.Parent is not { } parent || t.Unread || t.IsBusy || t.HasBackground || t.IsShown || AllThreads.Any(o => o.IsShown && (o.Controller == parent || o.Parent == parent)),
        };
    }

    // The sidebar as an inbox: by what threads wait for, across projects.
    public InboxGroup Waiting { get; } = new("Waiting for you", "Nothing waits for you");
    public InboxGroup Working { get; } = new("Working", "No agent is working");
    public InboxGroup Settled { get; } = new("Settled", "Threads you settle, or whose pull request is merged, go here");
    /// <summary>What needs nothing from the user, at the bottom of the sidebar.</summary>
    public IReadOnlyList<InboxGroup> InboxFoot => [Working, Settled];

    public bool InboxSidebar
    {
        get => Workspace.Settings.InboxSidebar;
        set
        {
            if (value == InboxSidebar) return;
            Workspace.Settings.InboxSidebar = value;
            Save(nameof(InboxSidebar));
            Arrange();
            SettleMerged();
        }
    }

    void SettleMerged() { if (InboxSidebar) _ = Workspace.SettleMergedAsync(); }

    void SortInbox()
    {
        if (!InboxSidebar) return;
        static bool Blocked(ThreadViewModel t) => t.Status is ThreadStatus.NeedsInput or ThreadStatus.Failed;
        // The agent that called another is the one to wait for, unless the other needs the user.
        var groups = AllThreads.Where(t => !t.AnswersAgent || t.Status == ThreadStatus.NeedsInput).ToLookup(t => Blocked(t) && !t.IsSettled || t.Status == ThreadStatus.NeedsInput ? Waiting : t.IsBusy || t.HasBackground ? Working : t.IsSettled ? Settled : Waiting);
        Waiting.Show([.. groups[Waiting].OrderByDescending(t => t.Pinned).ThenByDescending(Blocked).ThenByDescending(t => t.ActiveAt)]);
        Working.Show([.. groups[Working].OrderByDescending(t => t.Pinned).ThenByDescending(t => t.ActiveAt)]);
        Settled.Show([.. groups[Settled].OrderByDescending(t => t.Pinned).ThenByDescending(t => t.Controller.Record.SettledAt)]);
    }

    /// <summary>The inbox has no projects to start a thread from, so this asks for one.</summary>
    [RelayCommand]
    void NewThreadSomewhere()
    {
        if (!InboxSidebar || Projects.Count == 0) { NewThread(null); return; }
        var picker = OpenPicker("New thread", null, "");
        picker.Add(Groups.OrderByDescending(p => p == CurrentProject).Select(p => new PickerItem(p.Project.Name, p == Loose ? "In a folder of its own" : p.Project.Path, null, () => { NewThread(p); return Task.CompletedTask; })));
        picker.Done();
    }

    [RelayCommand] void TogglePin(ThreadViewModel thread) => thread.Controller.SetPinned(!thread.Pinned);

    public void Flush()
    {
        var changed = false;
        foreach (var controller in _dirty.Keys)
        {
            _dirty.TryRemove(controller, out _); // Cleared first, so a change made during the sync is seen next time.
            if (AllThreads.FirstOrDefault(t => t.Controller == controller) is { } view) { view.Sync(view.IsShown); changed = true; }
        }
        foreach (var thread in AllThreads) thread.SyncWorked();
        if (ShowWorktrees) Worktrees.FollowThreads();
        if (changed) { Arrange(); FollowTerminal(); } // A worktree can have been made.
        if (_dirtyProviders.IsEmpty && !_otherProviders) return;
        if (_otherProviders) { _otherProviders = false; LoadProviders(); }
        foreach (var id in _dirtyProviders.Keys)
        {
            _dirtyProviders.TryRemove(id, out _);
            Providers.FirstOrDefault(p => p.Info.Id == id)?.Sync();
        }
        SortProviders();
        if (ShowSettings) TextModel.Sync();
        foreach (var thread in AllThreads) thread.LoadChoices();
    }

    void Tick()
    {
        FollowWork();
        if (++_ticks % 15 == 0)
        {
            foreach (var thread in AllThreads) thread.Sync(false);
            if (WindowActive) SettleMerged();
        }
        if (!WindowActive || !ShowPanel) return;
        _ = Repository.RefreshAsync();
        if (Repository.Tab == RepositoryViewModel.FilesTab) _ = Repository.Browser.RefreshAsync();
    }

    public void Report(string message) => Message = message;
    [RelayCommand] void DismissMessage() => Message = null;

    [RelayCommand]
    public void Select(ThreadViewModel thread)
    {
        ShowSettings = ShowPullRequests = ShowWorktrees = false;
        if (Selected == thread) return;
        if (Panes.FirstOrDefault(p => p.Selected == thread) is { } pane) Activate(pane);
        else Put(thread, ActivePane);
        ActivePane.Focus();
    }

    // Threads side by side.
    public const int MostPanes = 4;
    public ObservableCollection<PaneViewModel> Panes { get; } = [];
    public PaneViewModel ActivePane { get; private set; }

    void Put(ThreadViewModel thread, PaneViewModel pane)
    {
        pane.Selected?.EndRenameCommand.Execute(null);
        thread.Unread = false;
        thread.Sync(true);
        pane.Selected = thread;
        Activate(pane);
    }

    public void Activate(PaneViewModel pane)
    {
        if (!Panes.Contains(pane)) return; // Its last events can arrive while it closes.
        if (pane != ActivePane) ActivePane.Selected?.EndRenameCommand.Execute(null);
        ActivePane = pane;
        foreach (var p in Panes) (p.IsActive, p.IsSplit, p.HasNext) = (p == pane, Panes.Count > 1, p != Panes[^1]);
        foreach (var t in AllThreads) (t.IsShown, t.IsSelected) = (Panes.Any(p => p.Selected == t), pane.Selected == t);
        Workspace.Settings.OpenThreadIds = [.. Panes.Select(p => p.Selected?.Controller.Record.Id).OfType<string>()];
        SavePaneWeights();
        ShowAway();
        Workspace.Settings.LastThreadId = pane.Selected?.Controller.Record.Id;
        if (Selected == pane.Selected) return;
        Selected = pane.Selected;
        FollowTerminal();
        Arrange();
        _ = Repository.ShowAsync(Selected);
    }

    public void SavePaneWeights() => Workspace.Settings.PaneWeights = [.. Panes.Select(p => p.Weight)];

    [RelayCommand]
    public void OpenBeside(ThreadViewModel thread)
    {
        if (thread.IsShown || Selected is null) { Select(thread); return; }
        if (Panes.Count >= MostPanes) { Report($"Up to {MostPanes} threads fit side by side. Close one first."); return; }
        ShowSettings = ShowPullRequests = ShowWorktrees = false;
        var pane = new PaneViewModel(this) { Weight = Panes.Average(p => p.Weight) };
        Panes.Insert(Panes.IndexOf(ActivePane) + 1, pane);
        Put(thread, pane);
        Dispatcher.UIThread.Post(() => { if (pane == ActivePane) pane.Focus(); }, DispatcherPriority.Background); // Once it is on screen.
    }

    /// <summary>Opens a new thread of the same project beside the active one.</summary>
    [RelayCommand]
    public void Split()
    {
        if (CurrentProject is not { } project) return;
        if (Panes.Count >= MostPanes) { Report($"Up to {MostPanes} threads fit side by side. Close one first."); return; }
        OpenBeside(project.Threads.FirstOrDefault(t => t is { IsEmpty: true, IsBusy: false, IsShown: false, Controller.Record.WorktreePath: null }) ?? Add(project, CreateThread(project)));
    }

    public void ClosePane(PaneViewModel pane)
    {
        var at = Panes.IndexOf(pane);
        if (at < 0 || Panes.Count == 1) return;
        pane.Selected?.EndRenameCommand.Execute(null);
        Panes.RemoveAt(at);
        Activate(pane == ActivePane ? Panes[Math.Max(0, at - 1)] : ActivePane);
        ActivePane.Focus();
    }

    public void AddProject(string path)
    {
        var project = Workspace.AddProject(path);
        var view = Projects.FirstOrDefault(p => p.Project.Id == project.Id);
        if (view is null) Projects.Add(view = new ProjectViewModel(project, Workspace));
        HasProjects = true;
        NewThread(view);
    }

    [RelayCommand]
    public void NewThread(ProjectViewModel? project)
    {
        project ??= CurrentProject ?? Projects.FirstOrDefault() ?? Loose;
        if (project.Threads.FirstOrDefault(t => t is { IsEmpty: true, IsBusy: false, Controller.Record.WorktreePath: null }) is { } unused) { Select(unused); return; }
        Open(project, CreateThread(project));
    }

    ThreadController CreateThread(ProjectViewModel project) => CreateThread(project, Workspace.Settings.WorktreeByDefault && GitService.LooksLikeRepository(project.Project.Path));

    /// <summary>With the agent, model and effort that were chosen last, and the mode too unless the settings name one.</summary>
    ThreadController CreateThread(ProjectViewModel project, bool worktree, string? directory = null, string? title = null)
    {
        var provider = DefaultProvider();
        var last = Workspace.Settings.For(provider);
        return Workspace.CreateThread(project.Project.Id, provider, last.LastModel, last.LastEffort, Workspace.Settings.NewThreadMode, worktree, directory, title);
    }

    string DefaultProvider()
    {
        var available = Workspace.AvailableProviders();
        return (available.FirstOrDefault(i => i.Id == Workspace.Settings.LastProviderId)
            ?? available.FirstOrDefault(i => Workspace.GetStatus(i.Id) is { Installed: true, Auth: not AuthState.SignedOut })
            ?? available.FirstOrDefault() ?? Workspace.Catalog.Drivers[0].Info).Id;
    }

    void Open(ProjectViewModel project, ThreadController controller) => Select(Add(project, controller));

    ThreadViewModel Add(ProjectViewModel project, ThreadController controller)
    {
        var view = Track(controller);
        project.Expanded = true;
        project.Threads.Insert(0, view);
        project.Sort();
        SortInbox(); // Not the filter, which would hide it before it is selected.
        return view;
    }

    /// <summary>A list to choose from, over the window.</summary>
    [ObservableProperty] public partial PickerViewModel? Picker { get; set; }

    PickerViewModel OpenPicker(string title, string? note, string empty)
    {
        PickerViewModel picker = null!;
        return Picker = picker = new PickerViewModel(title, note, empty, () => { if (Picker == picker) Picker = null; });
    }

    ProjectViewModel? CurrentProject => Selected is null ? null : ProjectOf(Selected);
    ProjectViewModel? ProjectOf(ThreadViewModel thread) => Groups.FirstOrDefault(p => p.Threads.Contains(thread));
    ProjectViewModel? ProjectOf(ThreadRecord thread) => Groups.FirstOrDefault(p => p.Project.Id == thread.ProjectId);

    [RelayCommand]
    async Task ContinueEarlier(ProjectViewModel? project)
    {
        if ((project ?? CurrentProject) is not { } from) return;
        var picker = OpenPicker("Continue a conversation", "These were started in this folder outside of Switchyard. Leave the other window before you go on here, or both will write to the same conversation.", "The agents on this computer remember no conversations in this folder.");
        await AskAgentsAsync(picker, async provider => (await Workspace.ListSessionsAsync(from.Project, provider.Id))
            .Select(s => new PickerItem(s.Title, provider.Name, s.At == DateTimeOffset.MinValue ? null : ThreadViewModel.AgeOf(s.At), () => ContinueAsync(from, provider, s))));
    }

    /// <summary>Asks all agents at once, and shows what each says as it comes in.</summary>
    async Task AskAgentsAsync(PickerViewModel picker, Func<DriverInfo, Task<IEnumerable<PickerItem>>> ask)
    {
        var problems = await Task.WhenAll(Workspace.AvailableProviders().Select(async provider =>
        {
            try { picker.Add(await ask(provider)); return null; }
            catch (Exception e) when (e is AgentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return $"{provider.Name} could not be asked. {e.Message}"; }
        }));
        picker.Done(problems.OfType<string>().ToList() is { Count: > 0 } found ? string.Join('\n', found) : null);
    }

    /// <summary>Without a project, the folder is the thread's.</summary>
    string FolderOf(ProjectViewModel project) => project == Loose && Selected is not null ? Selected.Controller.WorkingDirectory : project.Project.Path;

    [RelayCommand]
    async Task ShowServers(ProjectViewModel? project)
    {
        if ((project ?? CurrentProject) is not { } from) return;
        var picker = OpenPicker("MCP servers", "What the agents are set up with in this folder. Add servers and sign in to them with the agent's own command, such as claude mcp or codex mcp.", "No MCP servers are set up here, or the agents cannot tell.");
        await AskAgentsAsync(picker, async provider => (await Workspace.Catalog.Get(provider.Id).ListServersAsync(FolderOf(from)) ?? [])
            .Select(s => new PickerItem(s.Name, string.Join("  ", new[] { provider.Name, s.Problem?.ReplaceLineEndings(" ") }.OfType<string>()), s.State switch
            {
                ServerState.Connected => s.Tools == 1 ? "1 tool" : $"{s.Tools} tools",
                ServerState.Starting => "Still starting",
                ServerState.NeedsSignIn => "Needs sign-in",
                ServerState.Off => "Turned off",
                _ => "Failed",
            }, null)));
    }

    [RelayCommand]
    void ShowInstructions(ProjectViewModel? project)
    {
        if ((project ?? CurrentProject) is not { } from) return;
        var picker = OpenPicker("Instructions and rules", "Files that tell the agents how to work. They open in your editor, and one that does not exist yet is made first.", "");
        picker.Add(AgentFiles.For(FolderOf(from), Workspace.GetInstances()).Select(f => new PickerItem(f.Name, f.Purpose, File.Exists(f.Path) ? null : "Not made yet", async () =>
        {
            try { AgentFiles.Create(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Report($"{f.Path} could not be made. {e.Message}"); return; }
            await OpenFileAsync(Path.GetDirectoryName(f.Path)!, new FileLink(f.Path, null));
        })));
        picker.Done();
    }

    [RelayCommand]
    async Task StartFromIssue(ProjectViewModel? project)
    {
        if ((project ?? CurrentProject) is not { } from) return;
        var picker = OpenPicker("Start from an issue", "Opens a thread with a message about the issue, for you to check and send.", "This repository has no open issues on GitHub.");
        try
        {
            picker.Add((await Workspace.GitHub.ListIssuesAsync(from.Project.Path)).Select(i => new PickerItem($"#{i.Number} {i.Title}", i.Author, ThreadViewModel.AgeOf(i.UpdatedAt), () =>
            {
                var controller = CreateThread(from, Workspace.Settings.WorktreeByDefault && GitService.LooksLikeRepository(from.Project.Path), title: $"#{i.Number} {i.Title}");
                Open(from, controller);
                // As with review comments, the agent reads the text itself, under its own permission rules.
                Selected?.AddToDraft($"Read issue #{i.Number} with `gh issue view {i.Number} --comments`. Find out what it takes, then make the change.");
                return Task.CompletedTask;
            })));
            picker.Done();
        }
        catch (GitHubException e) { picker.Done(e.Message); }
    }

    async Task ContinueAsync(ProjectViewModel project, DriverInfo provider, PastSession session)
    {
        try { Open(project, await Workspace.ContinueSessionAsync(project.Project, provider.Id, session, Workspace.Settings.NewThreadMode)); }
        catch (Exception e) when (e is AgentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Report($"The conversation could not be opened. {e.Message}"); }
    }

    async Task StartOnPullRequestAsync(ProjectViewModel project, PullRequest pr)
    {
        if (project == Loose) { Report("This needs a project. Add the repository as one first."); return; }
        var title = $"#{pr.Number} {pr.Title}";
        if (await Workspace.FindPullRequestWorktreeAsync(project.Project, pr) is { } worktree)
        {
            var behind = await Workspace.UpdatePullRequestWorktreeAsync(worktree, pr);
            if (Workspace.FindThreadIn(project.Project, worktree.Path) is { } thread) OpenCalled(thread.Record.Id);
            else StartIn(project, worktree, title);
            if (behind is not null) Report($"The worktree at {worktree.Path} does not have the latest commits of #{pr.Number}. {behind}");
            return;
        }
        var directory = await Workspace.CheckoutPullRequestAsync(project.Project, pr);
        Open(project, CreateThread(project, true, directory, title));
    }

    /// <summary>Git checks a branch out in one folder at a time, so this offers to go to the one that has it.</summary>
    async Task OfferWorktreeAsync(Branch branch, string root)
    {
        if (CurrentProject is not { } project) return;
        var from = Selected;
        var (folder, owner) = await Workspace.FindFolderAsync(project.Project, root);
        if (Selected != from) return;
        var isWorktree = owner is null && GitService.FindRepository(folder) is not null;
        var place = owner == project.Project ? "the project folder" : owner is not null ? $"the folder of the project {owner.Name}" : isWorktree ? $"the worktree at {folder}" : folder;
        if (owner is not null && Groups.FirstOrDefault(p => p.Project == owner) is { } owning) project = owning;
        if (Workspace.FindThreadIn(project.Project, folder) is { } thread)
            Ask($"{branch.LocalName} is already checked out in {place}. Open {(thread.Record.Archived ? "the archived thread" : "the thread")} “{thread.Record.Title}”, which works there?", "Open thread", () => { OpenCalled(thread.Record.Id); return Task.CompletedTask; });
        else if (project == Loose) Report($"{branch.LocalName} is already checked out in {place}.");
        else if (owner is null && !isWorktree) Report($"{branch.LocalName} is already checked out in {place}. To work there, add that folder as a project.");
        else Ask($"{branch.LocalName} is already checked out in {place}. Start a thread there?", "Start thread", () =>
        {
            Open(project, isWorktree ? CreateThread(project, true, folder) : CreateThread(project, false));
            return Task.CompletedTask;
        });
    }

    /// <summary>A new thread in a worktree that is already there, or the unused one that waits in it.</summary>
    public void StartIn(ProjectViewModel project, ProjectWorktree worktree, string? title = null)
    {
        // In the folder of a project, the thread is that project's, and what is checked out there is not its own.
        if (worktree.Owner is { } owner && Projects.FirstOrDefault(p => p.Project == owner) is { } owning) project = owning;
        var path = worktree.Owner is null ? worktree.Path : null;
        if (project.Threads.FirstOrDefault(t => t is { IsEmpty: true, IsBusy: false } && t.Controller.Record is var r && r.WorktreePath == path && r.UseWorktree == path is not null) is { } unused) { Select(unused); return; }
        Open(project, CreateThread(project, path is not null, path, title));
    }

    public ThreadViewModel? ViewOf(ThreadController thread) => AllThreads.FirstOrDefault(t => t.Controller == thread);

    public void Ask(string text, string button, Func<Task> action) { ConfirmOption = null; ConfirmOptionChosen = false; ConfirmAction = button; ConfirmText = text; _confirmed = action; }

    bool _quitting;

    /// <summary>True when the app may close now. Otherwise asks first, and calls quit once the user agrees.</summary>
    public bool MayQuit(Action quit)
    {
        var working = Workspace.Threads.Count(t => t.IsBusy);
        var programs = _quitting ? 0 : _terminals.Values.Sum(tabs => tabs.Count(t => t.Session.IsBusy));
        var unsaved = _quitting ? [] : Repository.Browser.Unsaved;
        if (_quitting || working + programs + unsaved.Count == 0) return _quitting = true;
        List<string> why = [];
        if (working > 0) why.Add($"{(working == 1 ? "An agent is" : $"{working} agents are")} still working. Quitting stops the work. Queued messages are kept as drafts.");
        if (programs > 0) why.Add(programs == 1 ? "A program is still running in a terminal. Quitting ends it." : $"Programs are still running in {programs} terminals. Quitting ends them.");
        if (unsaved.Count > 0) why.Add($"Your changes to {(unsaved.Count == 1 ? unsaved[0] : $"{unsaved.Count} files")} are not saved. Quitting loses them.");
        Ask(string.Join(' ', why), "Quit", () =>
        {
            _quitting = true;
            quit();
            return Task.CompletedTask;
        });
        return false;
    }

    [RelayCommand]
    void RenameThread(ThreadViewModel thread)
    {
        Select(thread);
        thread.BeginRenameCommand.Execute(null);
    }

    [RelayCommand] void CancelConfirm() => ConfirmText = null;
    [RelayCommand] async Task Confirm() { ConfirmText = null; if (_confirmed is { } action) await action(); }

    [RelayCommand]
    void DeleteThread(ThreadViewModel thread)
    {
        var record = thread.Controller.Record;
        var called = Workspace.ChildrenOf(record.Id).Count();
        var removable = Workspace.CanRemoveWorktree(record);
        var own = Workspace.FolderOf(record);
        var hasFiles = Workspace.CanDeleteFolder(record) && !Workspace.IsEmptyFolder(own!);
        Ask((record.WorktreePath ?? own) is { } path && (own is null || hasFiles) ? $"Delete “{thread.Title}”? It worked in {path}." : $"Delete “{thread.Title}”? Its files are not affected.", "Delete", async () =>
        {
            var withFiles = ConfirmOptionChosen;
            var worktree = removable && withFiles ? record.WorktreePath : null;
            Remove(thread);
            Archived.Remove(thread);
            await Workspace.DeleteThreadAsync(thread.Controller); // Ends the agent, which may still hold files open.
            if (worktree is not null) await RemoveWorktreeAsync(Workspace.GetProject(record.ProjectId).Path, worktree);
            if (own is null) return;
            // Also when the folder stays, because nothing else would show them.
            if (Workspace.Threads.All(t => t.WorkingDirectory != own)) await CloseTerminalAsync(own);
            // Looked at again, because files can have been added while the question was open.
            if (!Workspace.CanDeleteFolder(record) || !(hasFiles && withFiles || Workspace.IsEmptyFolder(own))) return;
            try { await Workspace.DeleteFolderAsync(record); }
            catch (IOException e) { Report($"Some of {own} could not be deleted. {e.Message}"); }
        });
        if (called > 0) ConfirmText += called == 1 ? "\n\nThe thread of the agent that it called is deleted too." : $"\n\nThe threads of the {called} agents that it called are deleted too.";
        if (hasFiles) ConfirmOption = "Also delete its folder, with all files in it. This cannot be undone.";
        if (removable) ConfirmOption = !Directory.Exists(record.WorktreePath) ? "Also remove its worktree from git's list. The folder is already gone." : "Also remove its worktree folder, including ignored files such as .env. It stays if it has uncommitted changes.";
    }

    public async Task<bool> RemoveWorktreeAsync(string repository, string path)
    {
        if (await TryRemoveWorktreeAsync(repository, path) is { } why) { Report($"The worktree at {path} was kept. {why}"); return false; }
        if (ShowWorktrees) _ = Worktrees.RefreshAsync();
        return true;
    }

    /// <summary>Returns why the worktree was kept, or null once it is gone.</summary>
    /// <param name="check">Looks one last time, right before git removes it, and returns why it has to stay.</param>
    async Task<string?> TryRemoveWorktreeAsync(string repository, string path, Func<string?>? check = null)
    {
        _leaving = path; // A thread that stays may be selected, and would get a new terminal there.
        try
        {
            await CloseTerminalAsync(path);
            if (check?.Invoke() is { } why) return why;
            await Workspace.Git.RemoveWorktreeAsync(repository, path);
            return null;
        }
        catch (GitException e) { return e.Message; }
        finally { _leaving = null; FollowTerminal(); }
    }

    /// <summary>A worktree as its threads spell it, which can differ between them.</summary>
    static IReadOnlyCollection<string> FoldersOf(string path, IEnumerable<ThreadController> threads) => threads.Select(t => t.WorkingDirectory).Append(path).ToHashSet();

    /// <summary>How many terminals of a worktree still run a program.</summary>
    public int CountPrograms(string path, IEnumerable<ThreadController> threads) =>
        FoldersOf(path, threads).Sum(f => _terminals.TryGetValue(f, out var tabs) ? tabs.Count(t => t.Session.IsBusy) : 0);

    /// <summary>Removes a worktree that threads work in. They are stopped first, and deleted only once it is gone.</summary>
    public async Task RemoveWorktreeAsync(string repository, string path, IReadOnlyList<ThreadController> threads, bool deleteThreads)
    {
        if (await TryRemoveWorktreeAsync(repository, path, threads, deleteThreads) is { } why) Report($"The worktree at {path} was kept. {why}");
        else if (ShowWorktrees) _ = Worktrees.RefreshAsync();
    }

    /// <summary>The same, but returns why the worktree was kept, or null once it is gone.</summary>
    /// <param name="keep">Returns why it has to stay. Asked before any thread is stopped, and again right before the removal.</param>
    public async Task<string?> TryRemoveWorktreeAsync(string repository, string path, IReadOnlyList<ThreadController> threads, bool deleteThreads, Func<string?>? keep = null)
    {
        var folders = FoldersOf(path, threads);
        string? Unsaved() => Repository.Browser.UnsavedIn(folders) is { Count: > 0 } files ? $"Your changes to {(files.Count == 1 ? files[0] : $"{files.Count} files")} are not saved." : null;
        // Other threads can start there, and these can go on, for as long as it takes to stop them all.
        string? Check() => Unsaved() ?? keep?.Invoke()
            ?? (Workspace.Threads.FirstOrDefault(t => t.Record.WorktreePath is { } at && folders.Contains(at) && !threads.Contains(t)) is { } started ? $"“{started.Record.Title}” started there in the meantime."
            : threads.FirstOrDefault(t => t.IsBusy) is { } working ? $"“{working.Record.Title}” is still working." : null);

        // The removal would be refused too, but only after the agents and terminals there were ended for nothing.
        if (Unsaved() is { } unsaved) return unsaved;
        try { await Workspace.Git.CheckRemovableAsync(path); }
        catch (GitException e) { return e.Message; }
        if (keep?.Invoke() is { } needed) return needed;
        await Task.WhenAll(threads.Select(t => t.StopAsync()));
        for (var i = 0; i < 100 && threads.Any(t => t.IsBusy); i++) await Task.Delay(100); // One that was still starting stops a little later.
        if (Check() is { } why) return why;
        await Task.WhenAll(threads.Select(t => t.CloseSessionAsync())); // An idle agent may still hold files open.
        foreach (var folder in folders.Where(f => f != path)) await CloseTerminalAsync(folder);
        if (await TryRemoveWorktreeAsync(repository, path, Check) is { } kept) return kept;
        if (!deleteThreads) return null;
        var shown = ShowWorktrees;
        foreach (var thread in threads)
        {
            if (ViewOf(thread) is { } view) Remove(view);
            if (Workspace.FindThread(thread.Record.Id) == thread) await Workspace.DeleteThreadAsync(thread); // It may have gone with the one that called it.
        }
        if (shown) ShowWorktrees = true; // Another thread was selected in place of a deleted one, which leaves the page.
        return null;
    }

    public ObservableCollection<UnusedWorktree> UnusedWorktrees { get; } = [];

    void LoadWorktrees()
    {
        UnusedWorktrees.Clear();
        foreach (var worktree in Workspace.GetUnusedWorktrees()) UnusedWorktrees.Add(worktree);
    }

    [RelayCommand]
    void RemoveUnusedWorktree(UnusedWorktree worktree) => Ask($"Remove {worktree.Path}, including ignored files such as .env? It stays if it has uncommitted changes.", "Remove", async () =>
    {
        if (await RemoveWorktreeAsync(worktree.Repository, worktree.Path)) UnusedWorktrees.Remove(worktree);
    });

    [RelayCommand]
    void ArchiveThread(ThreadViewModel thread)
    {
        Remove(thread);
        foreach (var controller in Workspace.ChildrenOf(thread.Controller.Record.Id).Prepend(thread.Controller).ToList())
        {
            controller.SetArchived(true);
            _ = controller.StopAsync().ContinueWith(_ => controller.CloseSessionAsync(), TaskScheduler.Default);
        }
    }

    /// <summary>Takes a thread off the lists, with those of the agents that it called.</summary>
    void Remove(ThreadViewModel thread)
    {
        foreach (var called in AllThreads.Where(t => t.Controller.Record.ParentId == thread.Controller.Record.Id).ToList()) Remove(called);
        var project = ProjectOf(thread);
        project?.Threads.Remove(thread);
        Arrange();
        if (Panes.FirstOrDefault(p => p.Selected == thread) is not { } pane) return;
        if (Panes.Count > 1) { ClosePane(pane); return; }
        pane.Selected = null;
        if (AllThreads.FirstOrDefault() is { } next) Select(next);
        else Activate(pane);
    }

    [ObservableProperty] public partial int SettingsSection { get; set; }
    public const int ProjectsSection = 2, PromptsSection = 4;

    [RelayCommand] void ShowProjectSettings() => OpenSettings(ProjectsSection);

    void OpenSettings(int section)
    {
        SettingsSection = section;
        if (!ShowSettings) ToggleSettings();
    }

    /// <summary>Opens the form for a saved prompt with a message in it.</summary>
    public void SaveAsPrompt(string text)
    {
        OpenSettings(PromptsSection);
        Prompts.Start("", text);
    }

    [RelayCommand]
    void ShowPrompts(ThreadViewModel thread)
    {
        var picker = OpenPicker("Saved prompts", "Goes into the message box, for you to change or send. You can also type a slash and its name there.", "Nothing is saved yet. Add prompts in the settings, or save a message you sent.");
        picker.Add(Workspace.GetPrompts().Select(p => new PickerItem(p.Name, p.Text.ReplaceLineEndings(" "), null, () => { thread.AddToDraft(p.Text); return Task.CompletedTask; })));
        picker.Done();
    }

    public async Task MoveProjectToAsync(ProjectViewModel project, string path)
    {
        var old = project.Project.Path;
        string? note;
        try { note = await Workspace.MoveProjectToAsync(project.Project, path); }
        catch (ArgumentException e) { Report(e.Message); return; }
        project.Moved();
        if (project.Project.Path != old) await CloseTerminalAsync(old);
        if (note is not null) Report(note);
        LoadWorktrees();
        await Repository.ShowAsync(Selected);
    }

    [RelayCommand]
    void RemoveProject(ProjectViewModel project) => Ask($"Remove {project.Project.Name} and its threads from Switchyard? The folder itself is not touched.{(Workspace.CountWorktrees(project.Project) switch { 0 => "", 1 => " Its worktree stays on disk. You can remove it in the settings, under Projects.", var n => $" Its {n} worktrees stay on disk. You can remove them in the settings, under Projects." })}", "Remove", async () =>
    {
        var folders = project.Threads.Select(t => t.Controller.WorkingDirectory).Append(project.Project.Path).Distinct().ToList();
        foreach (var thread in project.Threads.ToList()) Remove(thread);
        Projects.Remove(project);
        HasProjects = Projects.Count > 0;
        PullRequests.Show();
        foreach (var folder in folders) await CloseTerminalAsync(folder);
        await Workspace.RemoveProjectAsync(project.Project.Id);
        Schedule.Sync();
        if (ShowSettings) LoadWorktrees();
    });

    [RelayCommand]
    void OpenLog()
    {
        var folder = Log.Start(Workspace.Store.Home);
        Directory.CreateDirectory(folder);
        Platform.OpenFolder(folder);
    }

    [RelayCommand] void OpenFolder() { if (Selected is not null) Platform.OpenFolder(Selected.Controller.WorkingDirectory); }

    public ObservableCollection<ThreadViewModel> Archived { get; } = [];

    [RelayCommand]
    void ToggleSettings()
    {
        ShowSettings = !ShowSettings;
        if (ShowSettings) { LoadWorktrees(); Usage.Sync(); Prompts.Sync(); TextModel.Sync(); foreach (var project in Projects) project.Moved(); _ = LoadEditorsAsync(); }
        Archived.Clear();
        foreach (var thread in Workspace.Threads.Where(t => t.Record.Archived && (t.Record.ParentId is null || Workspace.FindThread(t.Record.ParentId) is not { Record.Archived: true })).OrderByDescending(t => t.Record.UpdatedAt)) Archived.Add(new ThreadViewModel(Workspace, thread));
    }

    /// <summary>Undoes or redoes what a turn changed on disk; without a message, the latest one.</summary>
    public async Task ToggleChangesAsync(ThreadViewModel thread, ThreadEntry? message = null)
    {
        message ??= thread.Controller.Snapshot().Entries.LastOrDefault(e => e.Kind == EntryKind.User);
        if (message?.Changes is not { } changes) return;
        if (changes.Shared) Ask($"Another thread worked in this folder during this turn, so some of these changes may be its work:\n{string.Join('\n', changes.Names)}{(changes.Count > changes.Names.Count ? $"\nand {changes.Count - changes.Names.Count} more" : "")}", changes.Undone ? "Redo changes" : "Undo changes", ToggleAsync);
        else await ToggleAsync();

        async Task ToggleAsync()
        {
            try { await thread.Controller.ToggleChangesAsync(message); }
            catch (GitException e) { Report(e.Message); return; }
            if (Selected == thread) await Repository.RefreshAsync(force: true);
        }
    }

    /// <summary>Shows in the side panel what a turn changed; without a message, the latest one.</summary>
    public void ShowChanges(ThreadViewModel thread, ThreadEntry? message = null)
    {
        message ??= thread.Controller.Snapshot().Entries.LastOrDefault(e => e.Kind == EntryKind.User);
        if (message?.Changes is not { } changes) return;
        Select(thread);
        ShowPanel = true;
        Repository.ShowTurn(changes, ThreadController.TitleFrom(message.Text));
    }

    /// <summary>Goes on from an earlier message in a new thread, and leaves this one as it is.</summary>
    public void Fork(ThreadViewModel thread, ThreadEntry message)
    {
        if (ProjectOf(thread) is { } project) Open(project, Workspace.Fork(thread.Controller, message));
    }

    // One task for several agents.
    [ObservableProperty] public partial IReadOnlyList<AgentOption> AgentOptions { get; set; } = [];

    public IEnumerable<AgentOption> OptionsFor(ThreadViewModel thread) => thread.Providers.SelectMany(p => Workspace.GetModels(p.Id, p == thread.Provider ? thread.Model?.Id : null).Select(m => new AgentOption(p, m)));

    [RelayCommand]
    void LoadAgentOptions(ThreadViewModel thread)
    {
        AgentOptions = [.. OptionsFor(thread)];
        if (AgentOptions.FirstOrDefault(o => o.Provider == thread.Provider && o.Model.Id == thread.Model?.Id) is { } current) current.Chosen = true;
    }

    [RelayCommand]
    void SendToSeveral(ThreadViewModel thread)
    {
        var chosen = AgentOptions.Where(o => o.Chosen).ToList();
        if (ProjectOf(thread) is not { } project || !thread.IsEmpty) return;
        if (!thread.SendCommand.CanExecute(null)) { Report("Write the task first."); return; }
        if (chosen.Count is < 2 or > MostPanes) { Report($"Choose two to {MostPanes} agents."); return; }
        if (project == Loose || !GitService.LooksLikeRepository(project.Project.Path)) { Report("This needs a project that uses git, so that each agent can work in its own copy."); return; }

        var (text, images, from) = (thread.Draft, thread.Attachments.Select(a => a.Path).ToList(), thread.Controller.Record);
        var threads = new List<ThreadViewModel> { thread };
        foreach (var _ in chosen.Skip(1))
        {
            var controller = Workspace.CreateThread(from.ProjectId, from.ProviderId, null, null, from.Mode, true);
            controller.Record.WorktreeBase = from.WorktreeBase;
            var view = Add(project, controller);
            view.Draft = text;
            foreach (var image in Workspace.CopyImages(images, controller.Record.Id)) view.Attach(image);
            threads.Add(view);
        }
        if (from.WorktreePath is null) from.UseWorktree = thread.UseWorktree = true;
        var group = Guid.NewGuid().ToString("n");
        foreach (var view in threads) view.Controller.Record.GroupId = group;
        foreach (var (view, option) in threads.Zip(chosen))
        {
            view.RemembersChoices = false;
            view.Provider = view.Providers.FirstOrDefault(p => p.Id == option.Provider.Id);
            view.Model = view.Models.FirstOrDefault(m => m.Id == option.Model.Id);
            view.RemembersChoices = true;
            view.Controller.Rename($"{option.Name}: {ThreadController.TitleFrom(text)}");
            view.SendCommand.Execute(null);
            if (!view.IsShown && Panes.Count < MostPanes) OpenBeside(view); // The others are in the sidebar.
        }
        Select(thread);
    }

    /// <summary>Set while results are compared, over the window.</summary>
    [ObservableProperty] public partial ComparisonViewModel? Comparison { get; set; }

    [RelayCommand]
    async Task CompareThreads(ThreadViewModel thread)
    {
        if (thread.Controller.Record.GroupId is not { } group) return;
        // As they were started, and never more than fit.
        var threads = AllThreads.Where(t => t.Controller.Record.GroupId == group).OrderBy(t => t.Controller.Record.CreatedAt).Take(MostPanes).ToList();
        await (Comparison = new ComparisonViewModel(Workspace, threads, () => Comparison = null, Select, KeepThread)).Refresh();
    }

    /// <summary>Ends a comparison: one thread stays, and the others go to the archive or away for good.</summary>
    [RelayCommand]
    void KeepThread(ThreadViewModel thread)
    {
        if (thread.Controller.Record.GroupId is not { } group) return;
        List<ThreadViewModel> Others() => [.. AllThreads.Where(t => t != thread && t.Controller.Record.GroupId == group)];
        var others = Others();
        var working = others.Count(t => t.IsBusy);
        Ask($"Keep “{thread.Title}” and move the others to the archive?{(working > 0 ? $" {(working == 1 ? "One of them is" : $"{working} of them are")} still working and will be stopped." : "")}\n\n{string.Join('\n', others.Select(t => t.Title))}", "Keep this one", async () =>
        {
            var delete = ConfirmOptionChosen;
            thread.Controller.LeaveGroup();
            foreach (var other in Others())
            {
                other.Controller.LeaveGroup();
                if (!delete) { ArchiveThread(other); continue; }
                var record = other.Controller.Record;
                var worktree = Workspace.CanRemoveWorktree(record) ? record.WorktreePath : null;
                Remove(other);
                await Workspace.DeleteThreadAsync(other.Controller);
                if (worktree is not null) await CloseTerminalAsync(worktree);
                try { if (worktree is not null) await Workspace.Git.DiscardWorktreeAsync(Workspace.GetProject(record.ProjectId).Path, worktree); }
                catch (GitException e) { Report($"The worktree at {worktree} was kept. {e.Message}"); }
            }
            Select(thread);
            Arrange();
        });
        ConfirmOption = "Delete them instead, with their worktrees and branches. Their changes and commits are lost.";
    }

    // What happened while the user was in another app.
    [ObservableProperty] public partial string? AwayText { get; set; }
    readonly List<(ThreadController Thread, string Text)> _away = [];

    void NoteAway(ThreadController controller, string text)
    {
        _away.RemoveAll(a => a.Thread == controller);
        if (AllThreads.FirstOrDefault(t => t.Controller == controller) is { IsShown: false }) _away.Add((controller, text));
        ShowAway();
    }

    void ShowAway()
    {
        _away.RemoveAll(a => AllThreads.FirstOrDefault(t => t.Controller == a.Thread) is not { IsShown: false });
        AwayText = _away.Count == 0 ? null : $"“{_away[^1].Thread.Record.Title}”: {_away[^1].Text}{(_away.Count > 1 ? $" (and {_away.Count - 1} more)" : "")}";
    }

    [RelayCommand] void OpenAway() { if (_away.Count > 0) OpenThread(_away[^1].Thread); }
    [RelayCommand] void DismissAway() { _away.Clear(); ShowAway(); }

    void OpenThread(ThreadController controller) { if (AllThreads.FirstOrDefault(t => t.Controller == controller) is { } view) Select(view); }

    /// <summary>The user clicked a notification.</summary>
    public event Action? ShowWindowRequested;
    public void ShowWindow() => ShowWindowRequested?.Invoke();

    /// <summary>Brings up the window with a thread, or just the window when the thread is gone.</summary>
    public void ShowThread(string id)
    {
        ShowWindow();
        if (AllThreads.FirstOrDefault(t => t.Controller.Record.Id == id) is { } view) Select(view);
    }

    public static string KeepRunningLabel { get; } = $"Keep running when the window is closed, with an icon in the {(OperatingSystem.IsMacOS() ? "menu bar" : "system tray")}";
    public bool KeepRunning
    {
        get => Workspace.Settings.KeepRunning;
        set { Workspace.Settings.KeepRunning = value; Save(nameof(KeepRunning)); }
    }

    public ScheduleViewModel Schedule { get; }
    public UsageViewModel Usage { get; }
    public PullRequestsViewModel PullRequests { get; }
    public WorktreesViewModel Worktrees { get; }
    public PromptsViewModel Prompts { get; }
    public TextModelViewModel TextModel { get; }

    public void WatchSchedule()
    {
        void Look()
        {
            foreach (var thread in Workspace.StartDueTasks(DateTime.Now)) ShowStarted(thread);
            Schedule.Sync();
        }
        Look();
        new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, (_, _) => Look()).Start();
    }

    /// <summary>Lists a thread that began on its own, without taking the user there.</summary>
    void ShowStarted(ThreadController thread)
    {
        if (ProjectOf(thread.Record) is { } project) Add(project, thread);
    }

    /// <summary>Lists the thread of an agent that another agent called.</summary>
    void ShowCalled(ThreadController thread)
    {
        if (thread.Record.Archived || !Workspace.Threads.Contains(thread) || AllThreads.Any(t => t.Controller == thread) || ProjectOf(thread.Record) is not { } project) return;
        project.Threads.Add(Track(thread));
        Arrange();
    }

    /// <summary>Goes to the thread of an agent that was called.</summary>
    public void OpenCalled(string id)
    {
        if (AllThreads.FirstOrDefault(t => t.Controller.Record.Id == id) is { } view) Select(view);
        else if (Workspace.FindThread(id) is { } archived) Restore(archived);
        else Report("That thread was deleted.");
    }

    /// <summary>Goes back to the thread whose agent called this one's.</summary>
    [RelayCommand] void OpenParent(ThreadViewModel thread) { if (thread.Parent is { } parent) OpenCalled(parent.Record.Id); }

    [RelayCommand] void MoveProjectUp(ProjectViewModel project) => MoveProject(project, -1);
    [RelayCommand] void MoveProjectDown(ProjectViewModel project) => MoveProject(project, 1);
    void MoveProject(ProjectViewModel project, int by)
    {
        var from = Projects.IndexOf(project);
        if (from < 0 || from + by < 0 || from + by >= Projects.Count) return;
        Projects.Move(from, from + by);
        Workspace.MoveProject(project.Project, by);
    }

    [RelayCommand]
    void RestoreThread(ThreadViewModel thread)
    {
        Archived.Remove(thread);
        Restore(thread.Controller);
    }

    void Restore(ThreadController controller)
    {
        if (ProjectOf(controller.Record) is not { } project) return;
        controller.SetArchived(false);
        foreach (var called in Workspace.ChildrenOf(controller.Record.Id).Where(c => c.Record.Archived).ToList())
        {
            called.SetArchived(false);
            ShowCalled(called);
        }
        Open(project, controller);
    }

    // Search across threads.
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool IsSearching { get; set; }
    [ObservableProperty] public partial bool NothingFound { get; set; }
    [ObservableProperty] public partial IReadOnlyList<SearchHit> SearchHits { get; set; } = [];

    async partial void OnSearchTextChanged(string value)
    {
        IsSearching = !string.IsNullOrWhiteSpace(value);
        NothingFound = false;
        if (!IsSearching) { SearchHits = []; return; }
        await Task.Delay(150); // Lets typing settle.
        if (value != SearchText) return;
        var hits = await Task.Run(() => Workspace.Search(value.Trim()).Select(f => new SearchHit(f.Thread, f.Thread.Record.Title, f.Snippet, f.Thread.Record.Archived, f.Entry)).ToList());
        if (value != SearchText) return;
        SearchHits = hits;
        NothingFound = hits.Count == 0;
    }

    [RelayCommand] void ClearSearch() => SearchText = "";

    [RelayCommand]
    void OpenHit(SearchHit hit)
    {
        if (AllThreads.FirstOrDefault(t => t.Controller == hit.Thread) is { } open) Select(open);
        else if (Workspace.Threads.Contains(hit.Thread)) Restore(hit.Thread);
        if (hit.Entry is null || Selected?.Controller != hit.Thread) return;
        Selected.FindAt(SearchText.Trim(), hit.Entry);
    }

    // Preferences.
    void Save(string property) { Workspace.SaveSettings(); OnPropertyChanged(property); }

    public static IReadOnlyList<AppTheme> Themes { get; } = Enum.GetValues<AppTheme>();
    public AppTheme Theme
    {
        get => Workspace.Settings.Theme;
        set { Workspace.Settings.Theme = value; ApplyTheme(); Save(nameof(Theme)); }
    }

    void ApplyTheme()
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = Theme switch { AppTheme.Light => ThemeVariant.Light, AppTheme.Dark => ThemeVariant.Dark, _ => ThemeVariant.Default };
    }

    public ScaleTransform Scale { get; } = new();
    public string ZoomLabel => $"{Workspace.Settings.Zoom:P0}";
    void SetZoom(double zoom)
    {
        Workspace.Settings.Zoom = Scale.ScaleX = Scale.ScaleY = Math.Clamp(Math.Round(zoom, 1), 0.7, 2);
        Save(nameof(ZoomLabel));
    }
    [RelayCommand] void ZoomIn() => SetZoom(Workspace.Settings.Zoom + 0.1);
    [RelayCommand] void ZoomOut() => SetZoom(Workspace.Settings.Zoom - 0.1);
    [RelayCommand] void ResetZoom() => SetZoom(1);

    static readonly string Modifier = OperatingSystem.IsMacOS() ? "Command" : "Ctrl";
    public string SendWithModifierLabel => $"Send with {Modifier}+Enter, so that Enter adds a line";
    public string ComposerHint => SendWithModifier ? $"Describe a task. {Modifier}+Enter sends" : "Describe a task. Enter sends, Shift+Enter adds a line";
    public string Shortcuts => string.Join("\n", new[]
    {
        ("N", "New thread"), ("K", "Search all threads"), ("F", "Find in this thread"), ("L", "Choose a model"), ("E", "Open in editor"), ("D", "New thread beside this one"), ("1 to 4", "Go to a thread shown side by side"), ("W", "Close a thread shown side by side"), ("J", "Show or hide the side panel"), ("S", "Save the file in the side panel"),
        (".", "Stop the agent"), (",", "Settings"), ("+  -  0", "Text size"),
    }.Select(s => $"{Modifier} {s.Item1}   {s.Item2}").Append("Ctrl `   Show or hide the terminal"));

    public bool SendWithModifier
    {
        get => Workspace.Settings.SendWithModifier;
        set { Workspace.Settings.SendWithModifier = value; Save(nameof(SendWithModifier)); OnPropertyChanged(nameof(ComposerHint)); }
    }

    public bool WorktreeByDefault
    {
        get => Workspace.Settings.WorktreeByDefault;
        set { Workspace.Settings.WorktreeByDefault = value; Save(nameof(WorktreeByDefault)); }
    }

    public static IReadOnlyList<DefaultModeChoice> DefaultModes { get; } =
    [
        new(null, "Last used", "What you chose last in a thread, except Full access"),
        .. ThreadViewModel.Modes.Select(m => new DefaultModeChoice(m.Mode, m.Name, m.Mode == PermissionMode.Auto ? $"{m.Description}. Agents without one ask first" : m.Description)),
    ];

    public DefaultModeChoice? DefaultMode
    {
        get => DefaultModes.FirstOrDefault(m => m.Mode == Workspace.Settings.DefaultMode) ?? DefaultModes[0];
        set
        {
            if (value is null || value.Mode == Workspace.Settings.DefaultMode) return;
            var before = Workspace.Settings.NewThreadMode;
            Workspace.Settings.DefaultMode = value.Mode;
            Save(nameof(DefaultMode));
            // "New thread" goes back to an unused one, so those follow, unless another mode was chosen there.
            foreach (var thread in AllThreads.Where(t => t is { IsEmpty: true, IsBusy: false }).Select(t => t.Controller))
                if (thread.Record is { ParentId: null } r && r.Mode == Workspace.Fit(r.ProviderId, before))
                    thread.Configure(r.ProviderId, r.Model, r.Effort, Workspace.Settings.NewThreadMode);
        }
    }

    public bool AgentsCallAgents
    {
        get => Workspace.Settings.AgentsCallAgents;
        set { Workspace.Settings.AgentsCallAgents = value; Save(nameof(AgentsCallAgents)); }
    }

    // Editor.
    [ObservableProperty] public partial IReadOnlyList<EditorChoice> EditorChoices { get; set; } = [];
    [ObservableProperty] public partial EditorChoice? ChosenEditor { get; set; }
    [ObservableProperty] public partial bool IsCustomEditor { get; set; }
    [ObservableProperty] public partial string EditorCommand { get; set; } = "";
    static readonly EditorChoice CustomEditor = new("Another command", "");

    async Task LoadEditorsAsync()
    {
        var found = await Editors.FindAsync();
        var saved = Workspace.Settings.Editor;
        List<EditorChoice> choices = [new(found.Count > 0 ? $"Automatic ({found[0].Name})" : "Automatic (none found)", null), .. found.Select(e => new EditorChoice(e.Name, e.Command)), CustomEditor];
        if (saved is not null && choices.All(c => c.Command != saved) && EditorCommand.Length == 0) EditorCommand = saved;
        EditorChoices = choices;
        ChosenEditor = choices.FirstOrDefault(c => c.Command == saved) ?? CustomEditor;
    }

    partial void OnChosenEditorChanged(EditorChoice? value)
    {
        if (value is null) return; // The list is being replaced.
        IsCustomEditor = value == CustomEditor;
        SaveEditor();
    }

    partial void OnEditorCommandChanged(string value) => SaveEditor();

    void SaveEditor()
    {
        if (ChosenEditor is not { } choice) return;
        Workspace.Settings.Editor = choice == CustomEditor ? EditorCommand.Trim() is { Length: > 0 } custom ? custom : null : choice.Command;
        Workspace.SaveSettings();
    }

    [RelayCommand]
    async Task OpenInEditor()
    {
        if (Selected is not null) await OpenInEditorAsync(Selected.Controller.WorkingDirectory);
    }

    public async Task OpenInEditorAsync(string folder)
    {
        try { await Editors.OpenAsync(Workspace.Settings.Editor, folder); }
        catch (FileNotFoundException e) { Report(e.Message); }
    }

    /// <summary>Opens a file that an agent mentioned.</summary>
    public async Task OpenFileAsync(string folder, FileLink file)
    {
        try { await Editors.OpenAsync(Workspace.Settings.Editor, folder, file.Path, file.Line); }
        catch (FileNotFoundException e) { Report(e.Message); }
    }

    /// <summary>A version later than this one, once GitHub has told of it.</summary>
    [ObservableProperty] public partial NewVersion? Update { get; set; }
    [ObservableProperty] public partial string UpdateStatus { get; set; } = "";
    public string VersionLabel => $"Switchyard {Updates.Current}";
    [RelayCommand] void OpenUpdate() => Platform.OpenLink(Update?.Url);

    /// <summary>Downloads the new version and opens it. Installing it stays with the user, because it ends the agents that are working.</summary>
    [RelayCommand]
    async Task DownloadUpdate()
    {
        if (Update?.File is not { } file) return;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            var path = await new Updates().DownloadAsync(file, folder, new Progress<double>(part => { if (DownloadUpdateCommand.IsRunning) UpdateStatus = $"Downloading… {part:P0}"; }));
            UpdateStatus = $"{file.Name} is in your Downloads folder.";
            Platform.OpenInstaller(path);
        }
        catch (HttpRequestException e)
        {
            UpdateStatus = $"The download failed. {e.Message}";
            Log.Write($"Could not download the new version: {e.Message}");
        }
    }

    public bool CheckForUpdates
    {
        get => Workspace.Settings.CheckForUpdates;
        set { Workspace.Settings.CheckForUpdates = value; Workspace.SaveSettings(); OnPropertyChanged(); if (value) _ = FindUpdate(); }
    }

    [RelayCommand]
    async Task FindUpdate()
    {
        UpdateStatus = "Checking…";
        try
        {
            Update = await new Updates().FindAsync(Updates.Current);
            UpdateStatus = Update is null ? "This is the latest version." : $"Version {Update.Name} is available.";
        }
        catch (HttpRequestException e)
        {
            UpdateStatus = "GitHub could not be reached.";
            Log.Write($"Could not check for a new version: {e.Message}");
        }
    }

    /// <summary>Looks now and then once a day, for as long as the setting is on.</summary>
    public void WatchForUpdates()
    {
        void Look() { if (CheckForUpdates) _ = FindUpdate(); }
        Look();
        new DispatcherTimer(TimeSpan.FromDays(1), DispatcherPriority.Background, (_, _) => Look()).Start();
    }

    [RelayCommand] void TogglePanel() => ShowPanel = !ShowPanel;

    readonly Dictionary<string, ObservableCollection<TerminalTab>> _terminals = [];
    [ObservableProperty] public partial bool ShowTerminal { get; set; }

    /// <summary>The terminals of the folder that the selected thread works in. Every folder has its own.</summary>
    [ObservableProperty] public partial ObservableCollection<TerminalTab>? TerminalTabs { get; set; }
    [ObservableProperty] public partial TerminalSession? Terminal { get; set; }
    [RelayCommand] void ToggleTerminal() => ShowTerminal = !ShowTerminal;
    partial void OnShowTerminalChanged(bool value) { Workspace.Settings.ShowTerminal = value; FollowTerminal(); }

    IEnumerable<string> TerminalOutput(string folder)
    {
        if (!_terminals.TryGetValue(folder, out var tabs)) yield break;
        foreach (var tab in tabs)
        {
            string text;
            lock (tab.Session.Screen.Gate) text = tab.Session.Screen.ToString();
            yield return text;
        }
    }

    /// <summary>The worktree that is being removed.</summary>
    string? _leaving;

    void FollowTerminal()
    {
        if (!ShowTerminal || Selected?.Controller.WorkingDirectory is not { } folder || folder == _leaving || Selected.Controller.Record.WorktreePath is not null && !Directory.Exists(folder)) { Terminal = null; TerminalTabs = null; return; }
        if (!_terminals.TryGetValue(folder, out var tabs)) _terminals[folder] = tabs = [];
        if (tabs.Count == 0) tabs.Add(new TerminalTab(new TerminalSession(folder), 1) { IsCurrent = true });
        TerminalTabs = tabs;
        Terminal = tabs.First(t => t.IsCurrent).Session;
    }

    [RelayCommand]
    void NewTerminal()
    {
        if (TerminalTabs is not { } tabs || Terminal is not { } terminal) return;
        var tab = new TerminalTab(new TerminalSession(terminal.Folder), tabs.Max(t => t.Number) + 1);
        tabs.Add(tab);
        ShowTab(tab);
    }

    [RelayCommand]
    void ShowTab(TerminalTab tab)
    {
        if (TerminalTabs is not { } tabs || !tabs.Contains(tab)) return;
        foreach (var other in tabs) other.IsCurrent = other == tab;
        Terminal = tab.Session;
    }

    [RelayCommand]
    void CloseTab(TerminalTab tab)
    {
        if (TerminalTabs is not { } tabs) return;
        if (tab.Session.IsBusy) Ask("A program is still running in this terminal. Closing ends it.", "Close", () => { Close(); return Task.CompletedTask; });
        else Close();

        void Close()
        {
            var at = tabs.IndexOf(tab);
            if (at < 0) return;
            tabs.RemoveAt(at);
            tab.Session.Dispose();
            if (tab.IsCurrent && tabs.Count > 0) tabs[Math.Min(at, tabs.Count - 1)].IsCurrent = true;
            if (tabs.Count == 0 && TerminalTabs == tabs) ShowTerminal = false;
            else FollowTerminal();
        }
    }

    /// <summary>Ends the shell of a folder that is about to go away.</summary>
    async Task CloseTerminalAsync(string folder)
    {
        if (!_terminals.Remove(folder, out var tabs)) return;
        foreach (var tab in tabs) tab.Session.Dispose();
        FollowTerminal();
        if (OperatingSystem.IsWindows()) await Task.Delay(1000); // The folder stays in use until the shell has gone.
    }

    public void CloseTerminals() { foreach (var tab in _terminals.Values.SelectMany(t => t)) tab.Session.Dispose(); _terminals.Clear(); }
    [RelayCommand] void OpenPreview() { ShowPanel = true; Repository.Tab = 2; }
    [RelayCommand] void OpenPullRequestTab() { ShowPanel = true; Repository.Tab = 1; }

    [RelayCommand]
    async Task AddAgent()
    {
        var words = CommandLine.Split(AgentCommand);
        if (words is null) { Report("The command has a quote that is never closed."); return; }
        if (words.Count == 0 || string.IsNullOrWhiteSpace(AgentName)) { Report("Enter a name and a command."); return; }
        if (_editing is { } id) await Workspace.UpdateCustomAgentAsync(id, AgentName.Trim(), words[0], words.Skip(1));
        else Workspace.AddCustomAgent(AgentName.Trim(), words[0], words.Skip(1));
        CancelEditAgent();
        ReloadProviders();
    }

    string? _editing;
    [ObservableProperty] public partial bool IsEditingAgent { get; set; }

    [RelayCommand]
    void EditAgent(ProviderViewModel provider)
    {
        if (Workspace.FindInstance(provider.Info.Id) is { } instance)
        {
            (_editingInstance, IsEditingInstance, CanMoveInstance) = (instance.Id, true, !instance.Found);
            InstanceTool = InstanceTools.First(t => t.ProviderId == instance.ProviderId);
            (InstanceName, InstancePlace) = (instance.Name, instance.Command ?? ProviderInstance.Short(instance.Folder));
            return;
        }
        if (Workspace.Settings.CustomAgents.Find(a => a.Id == provider.Info.Id) is not { } agent) return;
        (_editing, IsEditingAgent) = (agent.Id, true);
        (AgentName, AgentCommand) = (agent.Name, CommandLine.Join([agent.Command, .. agent.Arguments]));
    }

    [RelayCommand]
    void CancelEditAgent()
    {
        (_editing, IsEditingAgent) = (null, false);
        AgentName = AgentCommand = "";
    }

    public static IReadOnlyList<InstanceTool> InstanceTools => InstanceFinder.Tools;
    [ObservableProperty] public partial InstanceTool InstanceTool { get; set; } = InstanceFinder.Tools[0];
    [ObservableProperty] public partial string InstanceName { get; set; } = "";

    /// <summary>The command that starts it, or its settings folder.</summary>
    [ObservableProperty] public partial string InstancePlace { get; set; } = "";
    [ObservableProperty] public partial bool IsEditingInstance { get; set; }

    /// <summary>One that was found stays where it was found, and only its name can change.</summary>
    [ObservableProperty] public partial bool CanMoveInstance { get; set; } = true;
    string? _editingInstance;

    [RelayCommand]
    async Task SaveInstance()
    {
        if (string.IsNullOrWhiteSpace(InstanceName) || string.IsNullOrWhiteSpace(InstancePlace)) { Report("Enter a name, and a command or a settings folder."); return; }
        try
        {
            if (_editingInstance is { } id) await Workspace.UpdateInstanceAsync(id, InstanceName.Trim(), CanMoveInstance ? InstancePlace : null);
            else await Workspace.AddInstanceAsync(InstanceTool, InstanceName.Trim(), InstancePlace);
        }
        catch (ArgumentException e) { Report(e.Message); return; }
        CancelEditInstance();
        ReloadProviders();
    }

    [RelayCommand]
    void CancelEditInstance()
    {
        (_editingInstance, IsEditingInstance, CanMoveInstance) = (null, false, true);
        InstanceName = InstancePlace = "";
    }

    [RelayCommand]
    void RemoveAgent(ProviderViewModel provider) => Ask($"Remove {provider.Info.Name} from Switchyard? Its threads stay, and you can go on with another agent in them. The program itself is not uninstalled.", "Remove", async () =>
    {
        if (_editing == provider.Info.Id) CancelEditAgent();
        if (_editingInstance == provider.Info.Id) CancelEditInstance();
        await Workspace.RemoveAgentAsync(provider.Info.Id);
        ReloadProviders();
    });

    void ReloadProviders()
    {
        LoadProviders();
        TextModel.Sync();
        foreach (var thread in AllThreads) thread.LoadChoices();
        _ = Workspace.ProbeAllAsync();
    }
}
