using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed record ProviderChoice(string Id, string Name, string Color);
public sealed record BaseChoice(string Name, string? Reference);
public sealed record ModeChoice(PermissionMode Mode, string Name, string Description);
public sealed record DefaultModeChoice(PermissionMode? Mode, string Name, string Description);

public sealed partial class QuestionViewModel(Question question) : ObservableObject
{
    public Question Question { get; } = question;
    public IReadOnlyList<OptionViewModel> Options { get; } = question.Options.Select(o => new OptionViewModel(o)).ToList();
    [ObservableProperty] public partial string Other { get; set; } = "";
    public string Answer => string.IsNullOrWhiteSpace(Other) ? string.Join(Question.Separator, Options.Where(o => o.Selected).Select(o => o.Option.Label)) : Other.Trim();

    public string Title => Question.Optional ? $"{Question.Text} (optional)" : Question.Text;
    public string Hint => Question.Number != NumberKind.None ? "Enter a number" : Options.Count > 0 ? "Or write your own answer" : "Your answer";

    public string? Problem => Answer.Length == 0
        ? Question.Optional ? null : "Answer every question, or skip them."
        : Question.Number switch
        {
            NumberKind.Whole when !long.TryParse(Answer, NumberStyles.Integer, CultureInfo.CurrentCulture, out _) => $"{Question.Header} needs a whole number.",
            NumberKind.Any when !double.TryParse(Answer, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out _) => $"{Question.Header} needs a number.",
            _ => null,
        };

    [RelayCommand]
    void Pick(OptionViewModel option)
    {
        if (!Question.MultiSelect) foreach (var other in Options.Where(o => o != option)) other.Selected = false;
        option.Selected = !option.Selected;
    }
}

public sealed partial class OptionViewModel(QuestionOption option) : ObservableObject
{
    public QuestionOption Option { get; } = option;
    [ObservableProperty] public partial bool Selected { get; set; }
}

public sealed partial class RequestViewModel(ThreadController controller, InputRequest request) : ObservableObject
{
    public InputRequest Request { get; } = request;
    public string Heading => Request.Questions.Count > 0 ? Request.Title : Request.Url is not null ? "Asks you to open a page" : "Needs your approval";
    public bool IsPlan => Request.IsPlan;
    public bool ShowCode => Request.Diff is null && Request.Detail is not null && !IsPlan;
    public IReadOnlyList<ChoiceViewModel> Choices { get; } = request.Choices.Select(c => new ChoiceViewModel(c)).ToList();
    public IReadOnlyList<QuestionViewModel> Questions { get; } = request.Questions.Select(q => new QuestionViewModel(q)).ToList();
    public bool HasQuestions => Questions.Count > 0;
    [ObservableProperty] public partial string? Problem { get; set; }

    /// <summary>Goes along with an approval or a denial.</summary>
    [ObservableProperty] public partial string Note { get; set; } = "";
    public bool TakesNote => Choices.Count > 0 && Request.Url is null;

    /// <summary>The note, once: it is either sent or kept, never both.</summary>
    public string? TakeNote()
    {
        var note = Note.Trim();
        Note = "";
        return note.Length > 0 ? note : null;
    }

    public Action<string> OpenPage { get; set; } = Platform.OpenLink;

    [RelayCommand]
    Task Choose(ChoiceViewModel choice)
    {
        if (Request.Url is { } url && choice.IsPrimary) OpenPage(url);
        return controller.AnswerAsync(Request.Id, new InputAnswer(choice.Choice.Id, Note: TakeNote()));
    }

    [RelayCommand]
    async Task Submit()
    {
        if (Questions.Select(q => q.Problem).FirstOrDefault(p => p is not null) is { } problem) { Problem = problem; return; }
        await controller.AnswerAsync(Request.Id, new InputAnswer(Answers: Questions.ToDictionary(q => q.Question.Id, q => q.Answer)));
    }

    [RelayCommand] Task Skip() => controller.AnswerAsync(Request.Id, new InputAnswer());
}

public sealed record ChoiceViewModel(InputChoice Choice)
{
    public bool IsPrimary => Choice.Kind == ChoiceKind.Allow;
}

public sealed partial class AttachmentViewModel(string path, Action<AttachmentViewModel> remove) : ImageViewModel(path)
{
    [RelayCommand] void Remove() => remove(this);
}

public sealed partial class QueuedViewModel(Prompt prompt, Func<Prompt, Task> sendNow, Action<QueuedViewModel> edit, Action<QueuedViewModel> remove) : ObservableObject
{
    public Prompt Prompt { get; } = prompt;
    public string Text { get; } = (prompt.ImagePaths.Count == 0 ? prompt.Text : $"{prompt.Text}  ({Prompt.Describe(prompt.ImagePaths)})").Trim();
    [RelayCommand] Task SendNow() => sendNow(Prompt);
    [RelayCommand] void Edit() => edit(this);
    [RelayCommand] void Remove() => remove(this);
}

public sealed partial class ThreadViewModel : ObservableObject
{
    /// <summary>How many rows a thread opens with. Each one takes time to build.</summary>
    const int Page = 40;

    public static IReadOnlyList<ModeChoice> Modes { get; } =
    [
        new(PermissionMode.Ask, "Ask first", "Asks before edits and commands"),
        new(PermissionMode.AutoEdit, "Auto-edit", "Edits files freely, asks before riskier commands"),
        new(PermissionMode.Auto, "Auto", "The agent's own reviewer approves what looks safe"),
        new(PermissionMode.Plan, "Plan", "Reads and plans, changes nothing"),
        new(PermissionMode.FullAccess, "Full access", "Never asks. Use only in folders you can restore"),
    ];

    /// <summary>The modes that an agent has.</summary>
    public static IReadOnlyList<ModeChoice> ModesOf(Workspace workspace, string? provider) => [.. Modes.Where(m => provider is null || workspace.Fit(provider, m.Mode) == m.Mode)];
    public IReadOnlyList<ModeChoice> ModeChoices => ModesOf(_workspace, Provider?.Id);

    readonly Workspace _workspace;
    int _limit = Page;
    bool _loading;

    public ThreadViewModel(Workspace workspace, ThreadController controller)
    {
        _workspace = workspace;
        Controller = controller;
        _turnsSeen = controller.TurnsEnded;
        ProjectName = workspace.GetProject(controller.Record.ProjectId).Name;
        LoadChoices();
        Draft = controller.Record.Draft;
        foreach (var image in controller.Record.DraftImages.Where(File.Exists).ToList()) Attach(image);
        Attachments.CollectionChanged += (_, _) => { SaveDraft(); SendCommand.NotifyCanExecuteChanged(); };
        _ready = true;
        Sync(full: false);
    }

    readonly bool _ready;
    void SaveDraft() { if (_ready) Controller.SetDraft(Draft, Attachments.Select(a => a.Path)); }
    partial void OnDraftChanged(string value) => SaveDraft();

    /// <summary>Adds below whatever the user has already typed, never over it.</summary>
    public void AddToDraft(string text) => Draft = string.IsNullOrWhiteSpace(Draft) ? text : $"{Draft.TrimEnd()}\n\n{text}";

    void AddToDraft(Prompt prompt)
    {
        if (prompt.Text.Length > 0) AddToDraft(prompt.Text);
        foreach (var image in prompt.ImagePaths) Attach(image);
    }

    /// <summary>Unsent text of the side panel, kept while another thread is shown.</summary>
    public string CommitDraft { get; set; } = "";
    public string CommentDraft { get; set; } = "";
    public (string Title, string Body, bool Draft)? PullRequestDraft { get; set; }
    public PullRequestExtras PullRequestExtras { get; set; } = PullRequestExtras.None;

    public ThreadController Controller { get; }
    public ObservableCollection<EntryViewModel> Entries { get; } = [];
    public ObservableCollection<RequestViewModel> Requests { get; } = [];
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];
    public ObservableCollection<QueuedViewModel> Queue { get; } = [];

    [ObservableProperty] public partial string Title { get; set; } = "";

    /// <summary>Where the files that the agent mentions are.</summary>
    [ObservableProperty] public partial string? Folder { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSignal))] public partial ThreadStatus Status { get; set; }
    [ObservableProperty] public partial string StatusLabel { get; set; } = "";
    /// <summary>How long the agent has worked in this turn.</summary>
    [ObservableProperty] public partial string WorkedLabel { get; set; } = "";
    [ObservableProperty] public partial string Age { get; set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StopCommand))] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; } = true;
    [ObservableProperty] public partial bool IsSelected { get; set; }

    /// <summary>Visible in a pane, whether or not that pane is the active one.</summary>
    [ObservableProperty] public partial bool IsShown { get; set; }
    partial void OnIsShownChanged(bool value) { if (!value) _limit = Page; } // It opens with one page again.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSignal))] public partial bool Unread { get; set; }
    /// <summary>Whether its icon has a light, which only something that happens has.</summary>
    public bool HasSignal => Unread || Status != ThreadStatus.Idle || HasBackground;

    /// <summary>Commands in the background and subagents that are running, whether or not the agent has ended its turn.</summary>
    public ObservableCollection<BackgroundViewModel> Background { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSignal))] public partial bool HasBackground { get; set; }
    /// <summary>Such as "2 shells". Empty without any.</summary>
    [ObservableProperty] public partial string ShellsLabel { get; set; } = "";
    /// <summary>Such as "1 subagent". Empty without any.</summary>
    [ObservableProperty] public partial string SubagentsLabel { get; set; } = "";
    [ObservableProperty] public partial string BackgroundLabel { get; set; } = "";
    /// <summary>What each of them does.</summary>
    [ObservableProperty] public partial string? BackgroundTip { get; set; }

    void SyncBackground()
    {
        var tasks = Controller.Background;
        if (!tasks.SequenceEqual(Background.Select(b => b.Task)))
        {
            Background.Clear();
            foreach (var task in tasks) Background.Add(new BackgroundViewModel(task));
        }
        static string Count(int n, string noun) => n == 0 ? "" : n == 1 ? $"1 {noun}" : $"{n} {noun}s";
        var others = tasks.Where(t => t.Kind != BackgroundKind.Subagent).ToList();
        ShellsLabel = Count(others.Count, others.All(t => t.Kind == BackgroundKind.Shell) ? "shell" : "task");
        SubagentsLabel = Count(tasks.Count - others.Count, "subagent");
        BackgroundLabel = $"{string.Join(" and ", new[] { ShellsLabel, SubagentsLabel }.Where(l => l.Length > 0))} {(Controller.IsBusy ? "running" : "still running")}";
        BackgroundTip = tasks.Count == 0 ? null : string.Join('\n', tasks.Select(t => t.Title));
        HasBackground = tasks.Count > 0;
    }

    int _turnsSeen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PinLabel))] public partial bool Pinned { get; set; }
    public string PinLabel => Pinned ? "Unpin" : "Pin to the top";

    // The inbox.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SettleLabel), nameof(SettleTip))] public partial bool IsSettled { get; set; }
    [ObservableProperty] public partial bool CanSettle { get; set; }
    public string SettleLabel => IsSettled ? "Reopen" : "Settle";
    public string SettleTip => IsSettled ? "Move back to “Waiting for you”" : "Done with this thread: move it to “Settled”";
    [RelayCommand] void ToggleSettled() => Controller.SetSettled(!IsSettled);
    public string ProjectName { get; }

    /// <summary>What it is listed under. Null for a thread in the archive.</summary>
    public ProjectViewModel? Project { get; init; }

    /// <summary>The thread whose agent called this one's. Null for a thread that the user started, or when that one is gone.</summary>
    public ThreadController? Parent => Controller.Record.ParentId is { } id ? _workspace.FindThread(id) : null;
    public bool IsCalled => Parent is not null;

    /// <summary>What it does now, or did last, is for the agent that called it. The user can write to it too, and then it is for them.</summary>
    public bool AnswersAgent => IsCalled && Controller.Record.ByAgent;
    [ObservableProperty] public partial string? ParentTitle { get; set; }

    /// <summary>False for a thread in a folder of its own.</summary>
    public bool InProject => Controller.Record.Folder is null;

    /// <summary>False while the sidebar's filter leaves it out.</summary>
    [ObservableProperty] public partial bool IsListed { get; set; } = true;

    /// <summary>When the user last sent something. The sidebar goes by this, so it holds still while agents work.</summary>
    public DateTimeOffset ActiveAt { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; set; }
    [ObservableProperty] public partial string? QueueLabel { get; set; }
    [ObservableProperty] public partial string? UsageLabel { get; set; }
    [ObservableProperty] public partial string? CostLabel { get; set; }
    [ObservableProperty] public partial string? LimitsLabel { get; set; }
    [ObservableProperty] public partial string? PullRequestLabel { get; set; }

    /// <summary>Set while other threads work on the same task.</summary>
    [ObservableProperty] public partial string? GroupLabel { get; set; }
    [ObservableProperty] public partial bool IsRenaming { get; set; }
    [ObservableProperty] public partial string RenameText { get; set; } = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<ProviderChoice> Providers { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<ModelOption> Models { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> Efforts { get; set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelLabel), nameof(ModelTip), nameof(ModeChoices))] public partial ProviderChoice? Provider { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelLabel), nameof(ModelTip))] public partial ModelOption? Model { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EffortLabel), nameof(ModelTip))] public partial string? Effort { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFullAccess))] public partial ModeChoice Mode { get; set; } = Modes[0];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlaceLabel))] public partial bool UseWorktree { get; set; }
    [ObservableProperty] public partial bool CanChooseWorktree { get; set; }
    [ObservableProperty] public partial bool CanChooseBase { get; set; }
    [ObservableProperty] public partial IReadOnlyList<BaseChoice> Bases { get; set; } = [CurrentCommit];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlaceLabel))] public partial BaseChoice? Base { get; set; } = CurrentCommit;
    static readonly BaseChoice CurrentCommit = new("From current commit", null);

    // What the buttons under the message box say.
    /// <summary>Names the agent too when it is one of several instances, because the models of those are called the same.</summary>
    public string ModelLabel
    {
        get
        {
            var model = Model is null or { Id: "default" } ? Model?.Version ?? Provider?.Name ?? "Choose a model" : Model.Name;
            return Provider is { } p && p.Name != model && _workspace.FindInstance(p.Id) is not null ? $"{p.Name}, {model}" : model;
        }
    }

    /// <summary>Null while the agent decides how hard to think.</summary>
    public string? EffortLabel => _defaultEffort || Effort is null || Effort == Model?.DefaultEffort ? null : EffortName(Effort);
    public string ModelTip => string.Join(", ", new[] { Provider?.Name, Model is { Id: "default", Version: { } version } ? $"Default ({version})" : Model?.Name, EffortLabel is null ? null : EffortPhrase(Effort!).ToLowerInvariant() }.OfType<string>());
    public bool IsFullAccess => Mode?.Mode == PermissionMode.FullAccess;
    public string PlaceLabel => !UseWorktree ? "Project folder" : Base?.Reference is null ? "New worktree" : $"New worktree {char.ToLowerInvariant(Base.Name[0])}{Base.Name[1..]}";

    public static string EffortName(string effort) => effort switch
    {
        AgentDecides => "Default",
        "true" => "Thinking on",
        "false" => "Thinking off",
        "xhigh" => "Extra high",
        { Length: > 0 } => char.ToUpperInvariant(effort[0]) + effort[1..],
        _ => effort,
    };

    /// <summary>Where the name alone would not say what it is about.</summary>
    public static string EffortPhrase(string effort) => effort is "true" or "false" ? EffortName(effort) : $"{EffortName(effort)} effort";

    /// <summary>Stands for the model's own level when the agent does not say which one that is.</summary>
    public const string AgentDecides = "Default effort";

    /// <summary>What there is to choose from for a model, and the level it uses when nothing is chosen.</summary>
    public static (IReadOnlyList<string> Levels, string? Default) EffortsOf(ModelOption? model) =>
        model is not { Efforts.Count: > 0 } ? ([], null)
        : model.DefaultEffort is { } level && model.Efforts.Contains(level) ? (model.Efforts, level)
        : ([AgentDecides, .. model.Efforts], AgentDecides);

    /// <summary>Nothing was chosen, so nothing is sent, and the level shown is only what the model uses anyway.</summary>
    bool _defaultEffort = true;

    /// <summary>Changes the agent and its model in one go.</summary>
    public void Choose(string providerId, string modelId)
    {
        if (Provider?.Id != providerId && Providers.FirstOrDefault(p => p.Id == providerId) is { } provider) Provider = provider;
        if (Provider?.Id == providerId && Model?.Id != modelId && Models.FirstOrDefault(m => m.Id == modelId) is { } model) Model = model;
    }

    [RelayCommand] void PickEffort(string effort) => Effort = effort;
    [RelayCommand] void PickMode(ModeChoice mode) => Mode = mode;
    [RelayCommand] void PickBase(BaseChoice choice) => Base = choice;
    [RelayCommand] void WorkInFolder() => UseWorktree = false;
    [RelayCommand] void WorkInWorktree() => UseWorktree = true;

    /// <summary>Raised when the working folder may have changed on disk.</summary>
    public event Action? Sent;

    public void LoadChoices()
    {
        _loading = true;
        var record = Controller.Record;
        var available = _workspace.AvailableProviders();
        if (Controller.Record.Entries.Count == 0 && !Controller.IsBusy && available.Count > 0 && available.All(i => i.Id != record.ProviderId))
        {
            record.ProviderId = available[0].Id; // Nothing was sent yet, so move to a provider that works.
            record.Model = record.Effort = null;
        }
        Providers = _workspace.Catalog.Drivers.Select(d => d.Info).Where(i => available.Contains(i) || i.Id == record.ProviderId)
            .Select(i => new ProviderChoice(i.Id, i.Name, i.Color)).ToList();
        Provider = Providers.FirstOrDefault(p => p.Id == record.ProviderId);
        Mode = Modes.First(m => m.Mode == record.Mode);
        UseWorktree = record.UseWorktree;
        LoadModels();
        _loading = false;
    }

    void LoadModels()
    {
        var record = Controller.Record;
        Models = Provider is null ? [] : _workspace.GetModels(Provider.Id, record.Model);
        Model = Models.FirstOrDefault(m => m.Id == record.Model) ?? Models.FirstOrDefault(m => m.Id == "default") ?? Models.FirstOrDefault();
        LoadEfforts();
        SyncLimits();
    }

    void SyncLimits()
    {
        static string Resets(DateTimeOffset at) => at - DateTimeOffset.Now < TimeSpan.FromHours(20) ? $", resets {at.LocalDateTime:t}" : $", resets {at.LocalDateTime:ddd} {at.LocalDateTime:t}";
        // Once a limit has reset, the last known figure says nothing about the new period.
        var windows = Provider is null ? [] : _workspace.GetLimits(Provider.Id).Where(w => w.ResetsAt is not { } at || at > DateTimeOffset.Now);
        LimitsLabel = string.Join("   ", windows.Select(w => $"{w.Name} limit {w.UsedFraction:P0} used{(w.ResetsAt is { } at ? Resets(at) : "")}")) is { Length: > 0 } l ? l : null;
    }

    void LoadEfforts()
    {
        (Efforts, var standard) = EffortsOf(Model);
        var chosen = Efforts.FirstOrDefault(e => e == Controller.Record.Effort);
        _defaultEffort = chosen is null;
        Effort = chosen ?? standard;
        OnPropertyChanged(nameof(EffortLabel));
        OnPropertyChanged(nameof(ModelTip));
    }

    partial void OnProviderChanged(ProviderChoice? value)
    {
        if (_loading || value is null) return;
        _loading = true;
        var last = _workspace.Settings.For(value.Id);
        (Controller.Record.Model, Controller.Record.Effort) = (last.LastModel, last.LastEffort);
        LoadModels();
        _loading = false;
        Apply();
        _ = SuggestAgainAsync(); // Each agent has its own commands.
    }

    /// <summary>Off while the app itself picks a model, as when a task goes to several.</summary>
    public bool RemembersChoices { get; set; } = true;

    partial void OnModelChanged(ModelOption? value)
    {
        if (_loading || value is null) return;
        _loading = true;
        LoadEfforts();
        _loading = false;
        Apply();
    }

    partial void OnEffortChanged(string? value)
    {
        if (_loading || value is null) return;
        _defaultEffort = value == AgentDecides;
        Apply();
    }

    partial void OnModeChanged(ModeChoice value) { if (!_loading && value is not null) Apply(); }
    partial void OnUseWorktreeChanged(bool value)
    {
        CanChooseBase = CanChooseWorktree && value;
        if (value && Controller.Record.WorktreePath is null) _ = LoadBasesAsync(); // Also when loading, to show a saved choice.
        if (!_loading) Controller.Record.UseWorktree = value;
    }

    partial void OnCanChooseWorktreeChanged(bool value) => CanChooseBase = value && UseWorktree;
    partial void OnBaseChanged(BaseChoice? value) { if (value is not null) Controller.Record.WorktreeBase = value.Reference; }

    public async Task LoadBasesAsync()
    {
        try
        {
            var branches = await _workspace.Git.GetBranchesAsync(_workspace.GetProject(Controller.Record.ProjectId).Path);
            var chosen = Controller.Record.WorktreeBase;
            Bases = [CurrentCommit, .. branches.Select(b => new BaseChoice($"From {b.Name}", b.Reference))];
            Base = Bases.FirstOrDefault(b => b.Reference == chosen) ?? CurrentCommit;
        }
        catch (GitException) { } // Not a repository; creating the worktree explains that.
    }

    void Apply()
    {
        if (Provider is null) return;
        Controller.Configure(Provider.Id, Model?.Id, _defaultEffort ? null : Effort, Mode.Mode);
        if (!RemembersChoices) return;
        _workspace.Settings.LastProviderId = Provider.Id;
        var last = _workspace.Settings.For(Provider.Id);
        (last.LastModel, last.LastEffort) = (Controller.Record.Model, Controller.Record.Effort);
        // Full access is a choice for one thread; it becomes the default for new ones only in the settings.
        if (Mode.Mode != PermissionMode.FullAccess) _workspace.Settings.LastMode = Mode.Mode;
    }

    /// <summary>Copies the controller's state here. Runs on the UI thread, at most once per frame batch.</summary>
    public void Sync(bool full)
    {
        foreach (var returned in Controller.TakeReturned()) AddToDraft(returned);
        var (entries, requests, queued) = Controller.Snapshot();
        Title = Controller.Record.Title;
        ParentTitle = Parent?.Record.Title;
        Folder = Controller.WorkingDirectory;
        Pinned = Controller.Record.Pinned;
        var sent = entries.LastOrDefault(e => e.Kind == EntryKind.User)?.At;
        ActiveAt = sent > Controller.Record.CreatedAt ? sent.Value : Controller.Record.CreatedAt; // A fork brings older messages along.
        if (Mode.Mode != Controller.Record.Mode) // The agent changed it, for example after a plan was approved.
        {
            _loading = true;
            Mode = Modes.First(m => m.Mode == Controller.Record.Mode);
            _loading = false;
        }
        var status = Controller.Status;
        // What an agent answers to the one that called it is not for the user to read.
        // Goes by the count, because a short turn can begin and end before this looks again.
        if (!Controller.IsBusy && Controller.TurnsEnded is var ended && ended != _turnsSeen)
        {
            _turnsSeen = ended;
            if (!IsShown && !AnswersAgent) Unread = true;
        }
        Status = status;
        SyncBackground();
        StatusLabel = status switch { ThreadStatus.Starting => "Starting", ThreadStatus.Running => "Working", ThreadStatus.NeedsInput => "Needs you", ThreadStatus.Failed => "Failed", _ => HasBackground ? "Waiting" : "" };
        SyncWorked();
        Age = AgeOf(Controller.Record.UpdatedAt);
        IsBusy = Controller.IsBusy;
        IsEmpty = entries.Count == 0;
        IsSettled = Controller.Record.SettledAt is not null;
        CanSettle = IsSettled || !IsBusy && !IsEmpty && requests.Count == 0;
        LastChanges = IsBusy ? null : entries.LastOrDefault(e => e.Kind == EntryKind.User)?.Changes;
        CanRetry = !IsBusy && entries.LastOrDefault(e => e.Switch is null) is { Kind: EntryKind.Error } && // Another agent may be what helps.
            entries.Any(e => e.Kind == EntryKind.User);
        CanChooseWorktree = IsEmpty && InProject && Controller.Record.WorktreePath is null;
        QueueLabel = queued.Count == 0 ? null : queued.Count == 1 ? "Sends when this turn ends" : $"{queued.Count} messages send in order when this turn ends";
        if (!queued.SequenceEqual(Queue.Select(q => q.Prompt), ReferenceEqualityComparer.Instance))
        {
            Queue.Clear();
            foreach (var prompt in queued) Queue.Add(new QueuedViewModel(prompt, Controller.SendNowAsync, q => { if (Controller.Unqueue(q.Prompt)) AddToDraft(q.Prompt); }, q => Controller.Unqueue(q.Prompt)));
        }
        if (Controller.Record.Usage is { ContextTokens: > 0 } usage)
            UsageLabel = usage.ContextWindow is > 0 and var window ? $"{(double)usage.ContextTokens / window:P0} of context" : $"{usage.ContextTokens / 1000.0:0.#}k tokens";
        else UsageLabel = null;
        CostLabel = Controller.Record.Usage?.CostUsd is > 0 and var cost ? $"about ${cost.ToString(cost < 1 ? "0.000" : "0.00", CultureInfo.InvariantCulture)} at API prices" : null;
        SyncLimits();
        if (!full) return;

        var from = Math.Max(0, entries.Count - _limit);
        if (IsShown && from > 0) // Rows that are on screen stay, or new ones would push away what the user is reading.
        {
            var rows = Entries.Select(e => e.Entry).ToHashSet();
            from = Math.Min(from, entries.TakeWhile(e => !rows.Contains(e)).Count());
        }
        var shown = entries.Skip(from).ToList();
        HasEarlier = shown.Count < entries.Count;
        while (Entries.Count > 0 && (shown.Count == 0 || Entries[0].Entry != shown[0]) && shown.IndexOf(Entries[0].Entry) < 0) Entries.RemoveAt(0);
        var offset = Entries.Count == 0 ? 0 : shown.IndexOf(Entries[0].Entry);
        for (var i = 0; i < offset; i++) Entries.Insert(i, EntryViewModel.Create(shown[i]));
        for (var i = 0; i < shown.Count; i++)
        {
            while (i < Entries.Count && Entries[i].Entry != shown[i] && shown.IndexOf(Entries[i].Entry, i) < 0) Entries.RemoveAt(i); // Taken back.
            if (i < Entries.Count && Entries[i].Entry == shown[i]) { Entries[i].Sync(); continue; }
            var moved = Entries.Skip(i).FirstOrDefault(e => e.Entry == shown[i]);
            if (moved is not null) Entries.Remove(moved);
            Entries.Insert(i, moved ?? EntryViewModel.Create(shown[i]));
            Entries[i].Sync();
        }
        while (Entries.Count > shown.Count) Entries.RemoveAt(Entries.Count - 1);

        foreach (var gone in Requests.Where(r => requests.All(q => q.Id != r.Request.Id)).ToList())
        {
            if (gone.TakeNote() is { } note) AddToDraft(note); // Withdrawn while the user was typing.
            Requests.Remove(gone);
        }
        foreach (var added in requests.Where(q => Requests.All(r => r.Request.Id != q.Id))) Requests.Add(new RequestViewModel(Controller, added));
    }

    [ObservableProperty] public partial bool IsFinding { get; set; }
    [ObservableProperty] public partial string FindText { get; set; } = "";
    [ObservableProperty] public partial string FindLabel { get; set; } = "";
    ThreadEntry? _found;

    /// <summary>Asks the view to scroll to a message and mark it; null removes the mark.</summary>
    public event Action<EntryViewModel?>? Reveal;

    partial void OnFindTextChanged(string value) { _found = null; Find(0); }
    partial void OnIsFindingChanged(bool value) { if (!value) { _found = null; Uncover(null); Reveal?.Invoke(null); } }

    /// <summary>Finds a text, beginning at an entry that has it.</summary>
    public void FindAt(string text, ThreadEntry entry)
    {
        IsFinding = true;
        FindText = text;
        _found = entry;
        Find(0);
    }

    ToolEntry? _uncovered;

    /// <summary>Opens the row of a tool, where the match may be out of sight, and closes the one it opened before.</summary>
    void Uncover(EntryViewModel? entry)
    {
        if (entry == _uncovered && entry is not null) return;
        if (_uncovered is not null) _uncovered.Expanded = false;
        _uncovered = null;
        if (entry is ToolEntry { Expanded: false } tool) (_uncovered = tool).Expanded = true;
    }

    [RelayCommand] void OpenFind() => IsFinding = true;
    [RelayCommand] void CloseFind() => IsFinding = false;
    [RelayCommand] void FindOlder() => Find(-1);
    [RelayCommand] void FindNewer() => Find(1);

    /// <summary>Starts at the latest match, and goes around at either end.</summary>
    void Find(int step)
    {
        var entries = Controller.Snapshot().Entries;
        var text = FindText.Trim();
        var matches = text.Length == 0 ? [] : entries.Where(e => EntrySearch.Matches(e, text)).ToList();
        FindLabel = text.Length == 0 ? "" : "No matches";
        if (matches.Count == 0) { _found = null; Uncover(null); Reveal?.Invoke(null); return; }
        var at = _found is null ? -1 : matches.IndexOf(_found);
        at = at < 0 ? matches.Count - 1 : (at + step + matches.Count) % matches.Count;
        _found = matches[at];
        FindLabel = $"{at + 1} of {matches.Count}";
        _limit = Math.Max(_limit, entries.Count - entries.ToList().IndexOf(_found) + 10); // It may be further back than what is shown.
        Sync(true);
        var shown = Entries.FirstOrDefault(e => e.Entry == _found);
        Uncover(shown);
        Reveal?.Invoke(shown);
    }

    /// <summary>Time passes without the agent saying anything, so this is also called on its own.</summary>
    public void SyncWorked()
    {
        WorkedLabel = Status is ThreadStatus.Starting or ThreadStatus.Running ? DurationOf(Controller.Worked) : "";
        foreach (var task in Background) task.Sync();
    }

    public static string DurationOf(TimeSpan time) =>
        time.TotalHours >= 1 ? $"{(int)time.TotalHours}h {time.Minutes:00}m {time.Seconds:00}s" : time.TotalMinutes >= 1 ? $"{time.Minutes}m {time.Seconds:00}s" : $"{time.Seconds}s";

    internal static string AgeOf(DateTimeOffset at) => (DateTimeOffset.Now - at) switch
    {
        { TotalMinutes: < 1 } => "now",
        { TotalHours: < 1 } t => $"{t.TotalMinutes:0}m",
        { TotalDays: < 1 } t => $"{t.TotalHours:0}h",
        var t => $"{t.TotalDays:0}d",
    };

    public void Attach(string path) { if (Attachments.All(a => a.Path != path)) Attachments.Add(new AttachmentViewModel(path, a => Attachments.Remove(a))); }

    bool CanSend => !string.IsNullOrWhiteSpace(Draft) || Attachments.Count > 0;

    /// <summary>Attaches an image that is not a file yet, such as one from the clipboard.</summary>
    public void AttachNew(Action<string> save)
    {
        var path = _workspace.Store.NewImagePath(Controller.Record.Id);
        save(path);
        Attach(path);
    }

    // Slash commands and files, offered while typing.
    [ObservableProperty] public partial IReadOnlyList<Suggestion> Suggestions { get; set; } = [];
    [ObservableProperty] public partial int SuggestionIndex { get; set; }
    CompletionToken? _token;
    (string Folder, DateTimeOffset At, IReadOnlyList<string> Files) _files = ("", default, []);

    public async Task SuggestAsync(string text, int caret, bool loadCommands = true)
    {
        async Task LoadCommandsAsync()
        {
            if (await _workspace.LoadCommandsAsync(Controller.Record.ProviderId, Controller.Record.ProjectId, Controller.WorkingDirectory)) await SuggestAgainAsync(loadCommands: false);
        }

        var token = _token = Completion.At(text, caret);
        IReadOnlyList<Suggestion> found = [];
        var (provider, project) = (Controller.Record.ProviderId, Controller.Record.ProjectId);
        if (token is { IsCommand: true })
        {
            found = Completion.Commands(_workspace.GetCommands(provider, project), token.Query, _workspace.GetPrompts());
            if (loadCommands) _ = LoadCommandsAsync(); // Before the first message, the agent has not said yet what it knows.
        }
        else if (token is not null)
        {
            try
            {
                var folder = Controller.WorkingDirectory;
                if (_files.Folder != folder || DateTimeOffset.Now - _files.At > TimeSpan.FromSeconds(10)) _files = (folder, DateTimeOffset.Now, await _workspace.Git.GetFilesAsync(folder));
                found = Completion.Files(_files.Files, token.Query);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FileNotFoundException or TimeoutException) { } // Only a convenience.
            if (token != _token) return; // Typed on while the files were being listed.
        }
        // Nothing is left to complete.
        if (found is [{ Insert: null } only] && token is not null && only.Text[1..] == token.Query) found = [];
        SuggestionIndex = -1; // The list drops its selection with the old items, so 0 has to be a change.
        Suggestions = found;
        SuggestionIndex = found.Count > 0 ? 0 : -1;
    }

    /// <summary>Renews the commands on offer, if one is being typed, because there may be others now.</summary>
    Task SuggestAgainAsync(bool loadCommands = true) =>
        _token is { IsCommand: true } now && Draft.StartsWith('/') ? SuggestAsync(Draft, now.Start + 1 + now.Query.Length, loadCommands) : Task.CompletedTask;

    public void ClearSuggestions() { _token = null; Suggestions = []; }

    /// <summary>Puts a suggestion in place of what was typed. Returns where the caret goes.</summary>
    public int Accept(Suggestion suggestion)
    {
        if (_token is not { } token || token.Start + 1 + token.Query.Length > Draft.Length) return Draft.Length;
        var rest = Draft[(token.Start + 1 + token.Query.Length)..];
        var insert = suggestion.Insert ?? suggestion.Text;
        var text = insert + (rest.StartsWith(' ') ? "" : " ");
        ClearSuggestions();
        Draft = Draft[..token.Start] + text + rest;
        return token.Start + insert.Length + 1;
    }

    /// <summary>What the latest turn changed on disk.</summary>
    [ObservableProperty] public partial TurnChanges? LastChanges { get; set; }
    public string? LastChangesLabel => LastChanges is null ? null : $"{UserEntry.Files(LastChanges.Count)} changed{(LastChanges.Undone ? ", then undone" : "")}";
    public string? LastChangesAction => UserEntry.ActionFor(LastChanges);
    public string? LastChangesTip => UserEntry.TipFor(LastChanges);
    partial void OnLastChangesChanged(TurnChanges? value) { OnPropertyChanged(nameof(LastChangesLabel)); OnPropertyChanged(nameof(LastChangesAction)); OnPropertyChanged(nameof(LastChangesTip)); }

    public string ToMarkdown() => Transcript.ToMarkdown(Title, Provider?.Name ?? "Agent", Controller.Snapshot().Entries);

    [ObservableProperty] public partial bool CanRetry { get; set; }
    [RelayCommand] void Retry() => Controller.Retry();

    /// <summary>Copies an earlier message into the message box, below what is already there.</summary>
    public void UseAgain(ThreadEntry message) => AddToDraft(new Prompt(message.Text, _workspace.CopyImages(message.Images ?? [], Controller.Record.Id)));

    [RelayCommand(CanExecute = nameof(CanSend))]
    void Send()
    {
        Controller.Send(new Prompt(Draft.Trim(), Attachments.Select(a => a.Path).ToList()));
        ClearSuggestions(); // The message box does not do it while something else has the focus.
        Draft = "";
        Attachments.Clear();
        Sent?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(IsBusy))] Task Stop() => Controller.StopAsync();
    [RelayCommand] void ShowEarlier() { _limit = Entries.Count + Page; Sync(true); } // More rows than the limit can be there.
    [RelayCommand] void BeginRename() { RenameText = Title; IsRenaming = true; }
    [RelayCommand] void CancelRename() => IsRenaming = false;
    [RelayCommand]
    void EndRename()
    {
        if (!IsRenaming) return;
        IsRenaming = false;
        if (RenameText.Trim() is { Length: > 0 } title && title != Title) { Controller.Rename(title); Title = title; }
    }
}

/// <summary>Something that runs next to the conversation.</summary>
public sealed partial class BackgroundViewModel : ObservableObject
{
    public BackgroundViewModel(BackgroundTask task) { Task = task; Sync(); }

    public BackgroundTask Task { get; }
    public string Title => Task.Title.ReplaceLineEndings(" ");
    public bool IsSubagent => Task.Kind == BackgroundKind.Subagent;
    [ObservableProperty] public partial string Elapsed { get; set; } = "";
    public void Sync() => Elapsed = ThreadViewModel.DurationOf(DateTimeOffset.Now - Task.Since is { Ticks: > 0 } time ? time : TimeSpan.Zero);
}
