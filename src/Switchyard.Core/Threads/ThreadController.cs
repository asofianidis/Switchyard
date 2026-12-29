using System.Diagnostics;
using System.Text;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;

namespace Switchyard.Core.Threads;

/// <summary>
/// Owns one thread: its transcript, its agent session and its queue of messages. Every controller is
/// independent, so any number of threads and providers can run at the same time.
/// </summary>
public sealed class ThreadController : IAsyncDisposable
{
    const string Restarted = "The earlier session could not be resumed, so a new one started with this conversation as context.";

    const string StartsLater = " It starts with your next message; this turn goes on as it was.";

    readonly Workspace _workspace;
    readonly object _gate = new();
    readonly SemaphoreSlim _sessionLock = new(1, 1);
    readonly object _saveGate = new();
    readonly SemaphoreSlim _modeLock = new(1, 1);
    readonly List<InputRequest> _requests = [];
    readonly Dictionary<string, ThreadEntry> _byId;
    IAgentSession? _session;
    /// <summary>What the live session was opened with, kept up to date when its mode changes.</summary>
    (string Provider, SessionOptions Options)? _opened;
    int _openedChanges;
    ThreadEntry? _modeNotice;
    /// <summary>Says that another agent or model gets the next message.</summary>
    ThreadEntry? _switch;
    /// <summary>Who has the current turn, or had the last one. The user may have picked another for the next.</summary>
    (string Provider, string? Model, string? Effort)? _agent;
    /// <summary>The agent was given this turn's message.</summary>
    bool _sent;
    Prompt? _prompt;
    int _epoch;
    int _attempt;
    bool _busy;
    readonly SemaphoreSlim _files = new(1, 1);
    ThreadEntry? _turn;
    Task<string?> _before = Task.FromResult<string?>(null);
    Task<(string? Branch, string? Commit)?> _began = Task.FromResult<(string? Branch, string? Commit)?>(null);
    bool _noSnapshots;
    volatile bool _shared;
    /// <summary>Shared with a thread that has nothing to do with this one.</summary>
    volatile bool _mixed;
    bool _stopping;
    CancellationTokenSource? _setup;
    const int SaveSoon = 700;
    /// <summary>When the next save is due, in ticks of the system's clock. Null when none is planned.</summary>
    long? _saveAt;
    /// <summary>How long streamed output may wait to be saved. Every save writes the whole thread, so a large one waits longer.</summary>
    int _streamWait = SaveSoon;
    volatile bool _disposed;
    readonly CancellationTokenSource _closing = new();
    Task<string?> _titling = Task.FromResult<string?>(null); // Or naming the branch, which comes first.

    public ThreadController(Workspace workspace, ThreadRecord record)
    {
        _workspace = workspace;
        Record = record;
        foreach (var entry in record.Entries) // The app closed while these were running.
        {
            entry.Streaming = false;
            if (entry.Tool is { Status: ToolStatus.Running } tool) entry.Tool = tool with { Status = ToolStatus.Cancelled, NeedsUser = false };
        }
        if (record is { NativeSessionId: not null, Counted: null }) record.CountsFromNext = true; // From before usage was counted.
        _byId = record.Entries.ToDictionary(e => e.Id);
        if (record.UsedProviderId is null && record.Entries.Any(e => e.Kind == EntryKind.User)) // From before this was kept, or a fork.
            (record.UsedProviderId, record.UsedModel) = (record.NativeProviderId ?? record.ProviderId, record.Model);
        _switch = record.Entries.Find(e => e.Switch is { Pending: true });
        if (_switch is not null) NoteSwitch();
        ReturnQueue();
    }

    public ThreadRecord Record { get; }
    public ThreadStatus Status
    {
        get;
        private set
        {
            field = value;
            lock (_clock) RunClock();
            TellCaller(value == ThreadStatus.NeedsInput && !_disposed);
        }
    } = ThreadStatus.Idle;

    /// <summary>How long the agent has worked in this turn, or did in the last one. Stands still while it, or an agent that it called, waits for the user.</summary>
    public TimeSpan Worked { get { lock (_clock) return _worked.Elapsed; } }
    readonly Stopwatch _worked = new();
    /// <summary>The called agents that wait for the user.</summary>
    readonly HashSet<string> _held = [];
    /// <summary>Guards the two above. Called threads take it while they hold their own gate, so nothing else may be locked under it.</summary>
    readonly Lock _clock = new();

    void ResetClock() { lock (_clock) _worked.Reset(); }

    /// <summary>Call under the clock's lock.</summary>
    void RunClock()
    {
        if (Status is ThreadStatus.Starting or ThreadStatus.Running && _held.Count == 0) _worked.Start();
        else _worked.Stop();
    }

    void TellCaller(bool waits)
    {
        if (Record.ParentId is not { } id || _workspace.FindThread(id) is not { } caller) return;
        lock (caller._clock)
        {
            if (waits ? caller._held.Add(Record.Id) : caller._held.Remove(Record.Id)) caller.RunClock();
        }
    }

    /// <summary>What runs next to the conversation: commands in the background, and agents that work for this one, whether its own or in threads that it called.</summary>
    public IReadOnlyList<BackgroundTask> Background
    {
        get
        {
            lock (_gate)
                return [.. _background, .. Record.Entries.Where(e => e.Tool is { ThreadId: not null, Status: ToolStatus.Running }).DistinctBy(e => e.Tool!.ThreadId)
                    .Select(e => new BackgroundTask(e.Id, BackgroundKind.Subagent, e.Tool!.Title, e.At))];
        }
    }
    /// <summary>What the live session told of. It ends with the session.</summary>
    IReadOnlyList<BackgroundTask> _background = [];

    public DateTimeOffset LastActivity { get; private set; } = DateTimeOffset.Now;

    /// <summary>Raised from any thread, possibly many times a second. Listeners should coalesce.</summary>
    public event Action<ThreadController>? Changed;
    public event Action<ThreadController, TurnOutcome>? TurnEnded;

    /// <summary>The agent stopped to ask for something.</summary>
    public event Action<ThreadController, InputRequest>? InputNeeded;

    public string WorkingDirectory => Record.WorktreePath ?? _workspace.FolderOf(Record) ?? _workspace.GetProject(Record.ProjectId).Path;
    public bool IsBusy { get { lock (_gate) return _busy; } }

    /// <summary>How the last turn ended. Null before the first since the app started.</summary>
    public TurnOutcome? LastOutcome { get; private set; }

    /// <summary>How many turns have ended since the app started.</summary>
    public int TurnsEnded { get { lock (_gate) return _turnsEnded; } }
    int _turnsEnded;

    /// <summary>Counts how often it was told to stop, whether or not it was working.</summary>
    internal int Stops => Volatile.Read(ref _stops);
    int _stops;
    internal bool IsStopping { get { lock (_gate) return _stopping; } }

    /// <summary>What its agent may do right now. A mode that the user picked for the next message counts only when it is stricter.</summary>
    internal PermissionMode ModeNow { get { lock (_gate) return _opened is { } opened ? Workspace.Stricter(opened.Options.Mode, Record.Mode) : Record.Mode; } }

    /// <summary>The branch that its worktree was made with.</summary>
    internal string? WorktreeBranch { get; private set; }

    /// <summary>What the agent said last in its latest turn, or what went wrong. Null when it said nothing.</summary>
    internal string? LastAnswer()
    {
        lock (_gate)
        {
            var turn = Record.Entries.Skip(Record.Entries.FindLastIndex(e => e.Kind == EntryKind.User) + 1).ToList();
            var said = turn.LastOrDefault(e => e.Kind == EntryKind.Assistant && e.Text.Trim().Length > 0)?.Text.Trim();
            return turn.LastOrDefault(e => e.Kind == EntryKind.Error) is { } error ? $"{said}\n\nIt failed: {error.Text}".Trim() : said;
        }
    }

    /// <summary>Shows in the transcript that this thread's agent called another one.</summary>
    internal ThreadEntry AddCall(ThreadController other, string name, string task)
    {
        // Not streaming, because the other agent can work on when this turn is over.
        var entry = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Tool, Tool = new ToolCall(other.Record.Id, ToolKind.Agent, name) { Detail = task, ThreadId = other.Record.Id } };
        lock (_gate) Add(entry);
        Touch();
        return entry;
    }

    internal void UpdateCall(ThreadEntry entry, Func<ToolCall, ToolCall> change)
    {
        lock (_gate) if (entry.Tool is { } tool) entry.Tool = change(tool);
        Touch();
    }

    public (IReadOnlyList<ThreadEntry> Entries, IReadOnlyList<InputRequest> Requests, IReadOnlyList<Prompt> Queued) Snapshot()
    {
        lock (_gate) return ([.. Record.Entries], [.. _requests], [.. Record.Queue]);
    }

    public void Configure(string providerId, string? model, string? effort, PermissionMode mode)
    {
        lock (_gate)
        {
            Record.ProviderId = providerId;
            Record.Model = model;
            Record.Effort = effort;
            Record.Mode = _workspace.Fit(providerId, mode);
            NoteSwitch();
        }
        Touch();
        _ = SyncModeAsync();
    }

    /// <summary>
    /// Says in the transcript that another agent or model goes on from here. Picking again changes the same
    /// notice, and going back to the one in use takes it away. Call under the lock.
    /// </summary>
    void NoteSwitch()
    {
        if (Record.UsedProviderId is not { } used) return; // Nothing was sent yet.
        var other = used != Record.ProviderId;
        if (!other && (Record.UsedModel ?? "default") == (Record.Model ?? "default"))
        {
            if (_switch is not null) Remove(_switch);
            _switch = null;
            return;
        }
        if (_switch is null) Add(_switch = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice });
        var (from, to) = (AgentName(used), AgentName(Record.ProviderId));
        var (before, after) = (ModelName(used, Record.UsedModel), ModelName(Record.ProviderId, Record.Model));
        _switch.Switch = new AgentSwitch(from, to, true);
        _switch.Text = (other ? $"Switched from {from} ({before}) to {to} ({after}). {to} gets the messages so far, without the output of tools." : $"Model changed from {before} to {after}.")
            + (_busy ? StartsLater : "");
    }

    string AgentName(string id) => _workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == id)?.Info.Name ?? "a removed agent";

    string ModelName(string providerId, string? model)
    {
        if (_workspace.Catalog.Drivers.All(d => d.Info.Id != providerId)) return model ?? "Default";
        var option = _workspace.GetModels(providerId, model).FirstOrDefault(m => m.Id == (model ?? "default"));
        return option is { Id: "default", Version: { } version } ? $"Default ({version})" : option?.Name ?? model ?? "Default";
    }

    /// <summary>Settles who gets the message that is about to be sent, and puts the notice right above it. Call under the lock.</summary>
    void BeginWithChosenAgent()
    {
        _agent = (Record.ProviderId, Record.Model, Record.Effort);
        NoteSwitch();
        if (_switch is { Switch: { } change } entry)
        {
            Remove(entry); // Output of the last turn may have come after it.
            entry.Switch = change with { Pending = false };
            entry.Text = entry.Text.Replace(StartsLater, "", StringComparison.Ordinal);
            Add(entry);
            _switch = null;
            // How full the other one's context was says nothing about this one, but what it cost was spent on this thread.
            if (Record.UsedProviderId == Record.ProviderId) Record.Usage = Record.Usage is { } usage ? usage with { ContextWindow = null } : null;
            else
            {
                Record.EarlierCostUsd = Record.Usage?.CostUsd;
                Record.Usage = Record.EarlierCostUsd is { } spent ? new TokenUsage(0, null, spent) : null;
            }
        }
        if (_opened is { } open && open.Provider != Record.ProviderId)
        {
            // The other agent can still be at work in the background. That must not end this turn, and nobody waits for its questions.
            Interlocked.Increment(ref _epoch);
            _opened = null;
            _background = [];
            foreach (var request in _requests) KeepPlan(request, false);
            _requests.Clear();
        }
        (Record.UsedProviderId, Record.UsedModel) = (Record.ProviderId, Record.Model);
    }

    /// <summary>
    /// Brings a running turn to the chosen mode. When the agent cannot change it before the next
    /// message, the transcript says so, because the picker alone would claim otherwise.
    /// </summary>
    async Task SyncModeAsync()
    {
        await _modeLock.WaitAsync();
        try
        {
            IAgentSession session;
            PermissionMode mode;
            lock (_gate)
            {
                // While starting, RunAsync compares the mode again before it sends the message.
                if (!_busy || _disposed || Status == ThreadStatus.Starting || _session is not { } live || _opened is not { } opened) return;
                if (Record.Mode == opened.Options.Mode)
                {
                    if (_modeNotice is not null) _modeNotice.Text = $"This turn stays in {NameOf(Record.Mode)}.";
                    _modeNotice = null;
                    return;
                }
                (session, mode) = (live, Record.Mode);
            }
            bool applied;
            try { applied = await session.SetModeAsync(mode); }
            catch (AgentException) { applied = false; }
            lock (_gate)
            {
                if (_session != session || _opened is not { } opened) return;
                if (applied) { SetOpenedMode(mode); _modeNotice = null; }
                else if (_busy && Record.Mode == mode && opened.Options.Mode != mode)
                {
                    if (_modeNotice is null) Add(_modeNotice = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice });
                    _modeNotice.Text = $"{NameOf(mode)} starts with your next message. This turn is still running in {NameOf(opened.Options.Mode)}; stop it if that is not what you want.";
                }
            }
        }
        finally { _modeLock.Release(); }
        Touch();
    }

    void SetOpenedMode(PermissionMode mode) { if (_opened is { } o) _opened = (o.Provider, o.Options with { Mode = mode }); }

    static string NameOf(PermissionMode mode) => mode switch
    {
        PermissionMode.AutoEdit => "Auto-edit",
        PermissionMode.Plan => "Plan",
        PermissionMode.Auto => "Auto",
        PermissionMode.FullAccess => "Full access",
        _ => "Ask first",
    };

    /// <summary>Remembers the unsent message. Not activity, so the thread's age stays as it is.</summary>
    public void SetDraft(string text, IEnumerable<string> images)
    {
        lock (_gate)
        {
            Record.Draft = text;
            Record.DraftImages = [.. images];
            ScheduleSave();
        }
    }

    /// <summary>Hands over messages that were queued when a turn failed, was stopped or the app closed.</summary>
    public IReadOnlyList<Prompt> TakeReturned()
    {
        lock (_gate)
        {
            if (Record.Returned.Count == 0) return [];
            var returned = Record.Returned;
            Record.Returned = [];
            ScheduleSave();
            return returned;
        }
    }

    void ReturnQueue()
    {
        Record.Returned.AddRange(Record.Queue);
        Record.Queue.Clear();
    }

    public void SetPreview(string? address)
    {
        lock (_gate) Record.PreviewUrl = address;
        Touch();
    }

    public void Rename(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        lock (_gate) (Record.Title, Record.AutoTitle) = (title.Trim(), null);
        Touch();
    }

    public void SetPinned(bool pinned)
    {
        lock (_gate) { Record.Pinned = pinned; ScheduleSave(); } // Not activity either.
        Changed?.Invoke(this);
    }

    /// <summary>Marks the thread as done, or takes that back. A new message takes it back too.</summary>
    public void SetSettled(bool settled)
    {
        lock (_gate)
        {
            if (settled == Record.SettledAt is not null || settled && (_busy || _requests.Count > 0)) return;
            if (settled) Record.SettledAt = DateTimeOffset.Now;
            else (Record.SettledAt, Record.ReopenedAt) = (null, DateTimeOffset.Now);
            ScheduleSave();
        }
        Changed?.Invoke(this);
    }

    /// <summary>Settles the thread when its pull request was merged after the user last turned to it.</summary>
    public void SettleIfMerged(PullRequest pr)
    {
        lock (_gate)
        {
            if (pr.MergedAt is not { } at || pr.HeadBranch != Record.Branch || at < Record.CreatedAt || at < Record.ReopenedAt) return;
            if (Record.Entries.LastOrDefault(e => e.Kind == EntryKind.User) is { } last && at < last.At) return;
        }
        SetSettled(true);
    }

    public void SetBranch(string branch)
    {
        lock (_gate)
        {
            if (Record.Branch == branch) return;
            Record.Branch = branch;
            ScheduleSave();
        }
    }

    /// <summary>
    /// Remembers the branch, because the folder may be on another one by the time it is merged. In the project's own folder,
    /// which others use too, it only counts when it is not where the turn began: the turn switched to it or committed on it.
    /// </summary>
    internal async Task FindBranchAsync((string? Branch, string? Commit)? began = null)
    {
        if (!GitService.LooksLikeRepository(WorkingDirectory) || Record.WorktreePath is null && began is null) return;
        try
        {
            var now = await _workspace.Git.GetHeadAsync(WorkingDirectory);
            if (now.Branch is not { } branch || branch == Record.Branch || Record.WorktreePath is null && now == began) return;
            if (await _workspace.IsWorkBranchAsync(_workspace.GetProject(Record.ProjectId), WorkingDirectory, branch)) SetBranch(branch);
        }
        catch (GitException e) { Log.Write($"Could not find the branch of a thread: {e.Message}"); }
    }

    /// <summary>What is checked out as a turn begins.</summary>
    async Task<(string? Branch, string? Commit)?> HeadAsync()
    {
        try { return GitService.LooksLikeRepository(WorkingDirectory) ? await _workspace.Git.GetHeadAsync(WorkingDirectory) : null; }
        catch (GitException) { return null; }
    }

    /// <summary>With another thread at work in the same folder, there is no telling whose branch it is.</summary>
    async Task FindBranchAsync(Task<(string? Branch, string? Commit)?> began, bool shared) => await FindBranchAsync(shared ? null : await began);

    /// <summary>The agent has something new, so the thread is open again, also after a merge.</summary>
    void Unsettle() { if (Record.SettledAt is not null) (Record.SettledAt, Record.ReopenedAt) = (null, DateTimeOffset.Now); }

    /// <summary>The comparison is over for this thread.</summary>
    public void LeaveGroup()
    {
        lock (_gate) { Record.GroupId = null; ScheduleSave(); }
        Changed?.Invoke(this);
    }

    public void SetArchived(bool archived)
    {
        lock (_gate) Record.Archived = archived;
        Touch();
    }

    /// <summary>Starts a turn, or queues the message when one is running.</summary>
    public void Send(Prompt prompt)
    {
        lock (_gate)
        {
            Record.SettledAt = null;
            if (_busy) Record.Queue.Add(prompt);
            else { BeginWithChosenAgent(); Record.ByAgent = prompt.ByAgent; _busy = true; _stopping = false; ResetClock(); Status = ThreadStatus.Starting; _ = RunAsync(prompt); } // Reset here, so that a stop or another choice from now on counts.
        }
        Touch();
    }

    /// <summary>
    /// Gives a queued message to the agent now. One that cannot take messages while it works is stopped, and then gets it.
    /// So is one that another agent or model was picked to follow, because the message is for that one.
    /// </summary>
    public async Task SendNowAsync(Prompt prompt)
    {
        IAgentSession session;
        bool switching;
        var entry = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.User, Text = prompt.Text, Images = prompt.ImagePaths.Count > 0 ? prompt.ImagePaths : null };
        lock (_gate)
        {
            // While it starts there is nobody to tell yet, and the message stays in line.
            if (!_busy || _stopping || Status == ThreadStatus.Starting || _session is not { } live) return;
            var at = Record.Queue.FindIndex(p => ReferenceEquals(p, prompt));
            if (at < 0) return;
            Record.Queue.RemoveAt(at);
            switching = _switch is not null;
            if (switching) Record.Queue.Insert(0, prompt);
            else
            {
                Add(entry); // First, so that the answer comes after it.
                if (!prompt.ByAgent) Record.ByAgent = false;
            }
            session = live;
        }
        Touch();
        if (!switching)
        {
            bool taken;
            try { taken = await session.SteerAsync(prompt.ForAgent()); }
            catch (AgentException) { taken = false; }
            if (taken) return;
            lock (_gate)
            {
                Remove(entry);
                if (_busy) Record.Queue.Insert(0, prompt);
            }
            if (!IsBusy) { Send(prompt); return; } // The turn ended meanwhile.
        }
        Touch();
        try { await session.InterruptAsync(); }
        catch (AgentException) { } // It stays first in line.
    }

    /// <summary>Fills a new thread with a conversation that the agent remembers, and goes on in that session.</summary>
    internal void Load(string sessionId, IReadOnlyList<AgentEvent> events)
    {
        lock (_gate)
        {
            (Record.NativeSessionId, Record.NativeProviderId) = (sessionId, Record.ProviderId);
            (Record.UsedProviderId, Record.UsedModel) = (Record.ProviderId, Record.Model);
            Record.CountsFromNext = true;
            foreach (var e in events) Write(e);
            foreach (var entry in Record.Entries)
            {
                entry.Streaming = false;
                if (entry.Tool is { Status: ToolStatus.Running } tool) entry.Tool = tool with { Status = ToolStatus.Cancelled };
            }
        }
        Touch();
    }

    /// <summary>Sends the last message again, after a turn that failed.</summary>
    public void Retry()
    {
        Prompt prompt;
        lock (_gate)
        {
            if (_busy || Record.Entries.LastOrDefault(e => e.Kind == EntryKind.User) is not { } last) return;
            prompt = new Prompt(last.Text, last.Images ?? []);
        }
        Send(prompt);
    }

    /// <summary>Takes one message out of the queue. False when it has already been sent.</summary>
    public bool Unqueue(Prompt prompt)
    {
        lock (_gate)
        {
            // Two queued messages can read the same, so this looks for the very one.
            var at = Record.Queue.FindIndex(p => ReferenceEquals(p, prompt));
            if (at < 0) return false;
            Record.Queue.RemoveAt(at);
        }
        Touch();
        return true;
    }

    async Task RunAsync(Prompt prompt, bool retry = false)
    {
        var attempt = Interlocked.Increment(ref _attempt);
        bool Superseded() => Volatile.Read(ref _attempt) != attempt;
        await Task.Yield(); // Never run agent work inside the caller's lock.
        try
        {
            string? handoff = null;
            lock (_gate)
            {
                _prompt = prompt;
                _modeNotice = null;
                _sent = false;
                var moved = retry || Record.NativeProviderId != _agent!.Value.Provider;
                if (moved || Record.Untold)
                {
                    if (moved || _session is null) Record.NativeSessionId = null; // Otherwise it goes on in the new session, which is still open.
                    if (Record.Entries.Count > 0) (handoff, Record.Untold) = (Handoff(), true);
                }
                if (!Record.Entries.Any(e => e.Kind == EntryKind.User) && Record.Title == "New thread") NameIt(prompt.Text.Length > 0 ? TitleFrom(prompt.Text) : prompt.ImagePaths is [var first, ..] && !Prompt.IsImage(first) ? Path.GetFileName(first) : "Image", true);
                if (retry) Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice, Text = Restarted });
                else Add(_turn = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.User, Text = prompt.Text, Images = prompt.ImagePaths.Count > 0 ? prompt.ImagePaths : null });
            }
            if (retry) await CloseSessionAsync();
            Touch();

            if (_workspace.FolderOf(Record) is { } own && !Directory.Exists(own))
            {
                await CloseSessionAsync(); // It would go on in the folder that is gone.
                Directory.CreateDirectory(own);
                lock (_gate)
                {
                    if (Record.Entries.Count(e => e.Kind == EntryKind.User) > 1) // Before the first message there was nothing in it.
                    {
                        Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice, Text = $"The folder of this thread was gone, so it goes on in a new, empty one: {own}" });
                        _setupNote = "(Note from Switchyard: the folder you worked in was deleted or moved. This is a new, empty one, so files from earlier in this conversation are not here.)";
                    }
                }
                Touch();
            }
            if (Record is { UseWorktree: true, WorktreePath: null })
            {
                var called = await NameWorktreeAsync(prompt.Text);
                if (_disposed) return; // Nobody would remove a worktree that is made now.
                var path = await _workspace.CreateWorktreeAsync(Record, called);
                WorktreeBranch = (await _workspace.Git.GetHeadAsync(path)).Branch;
                lock (_gate) Record.WorktreePath = path;
                if (_workspace.GetProject(Record.ProjectId).SetupCommand is { } command) await SetUpAsync(command, path);
            }
            if (!retry)
            {
                _shared = _mixed = false;
                foreach (var other in _workspace.Threads.Where(t => t != this && t.IsBusy && t.WorkingDirectory == WorkingDirectory))
                {
                    _shared = other._shared = true;
                    // An agent and those that it calls work on the same thing, so its branch is still its own.
                    if (other.Record.ParentId != Record.Id && Record.ParentId != other.Record.Id) _mixed = other._mixed = true;
                }
                lock (_gate) (_before, _began) = (SnapshotAsync(), HeadAsync()); // Alongside the agent, which is starting.
            }
            var fresh = handoff is not null || Record.NativeSessionId is null;
            IAgentSession session;
            bool stopped;
            while (true)
            {
                (session, var lostHistory) = await EnsureSessionAsync(fresh);
                if (Superseded()) return;
                handoff ??= lostHistory;
                lock (_gate)
                {
                    stopped = _stopping;
                    // The user may have picked another mode while the agent was starting.
                    if (!stopped && _opened is { } opened && opened.Options.Mode != Record.Mode) continue;
                    if (!stopped && Status == ThreadStatus.Starting) Status = ThreadStatus.Running;
                    break;
                }
            }
            if (stopped) { Finish(new TurnCompleted(TurnOutcome.Interrupted)); return; }
            Touch();
            await _before;
            await _began;
            lock (_gate)
            {
                if (Superseded() || !_busy) return;
                stopped = _stopping;
            }
            if (stopped) { Finish(new TurnCompleted(TurnOutcome.Interrupted)); return; } // Stopped before the agent was told anything.
            var message = prompt.ForAgent();
            // A command has to stay as it was typed, so the note waits for the next message.
            if (_setupNote is { } note && !message.Text.StartsWith('/')) { message = message with { Text = $"{message.Text}\n\n{note}".Trim() }; _setupNote = null; }
            lock (_gate) _sent = true;
            await session.SendAsync(handoff is null ? message : message with { Text = handoff + message.Text });
            if (_unnamed) _ = SuggestTitleAsync(session, prompt.Text);
        }
        catch (Exception e)
        {
            // The process can report a lost session and exit before the message is written.
            // Its output may still be on the way, so allow for a retry to take over.
            if (e is AgentException) await Task.Delay(250);
            if (Superseded() || _disposed) return;
            await CloseSessionAsync();
            Finish(new TurnCompleted(TurnOutcome.Failed, e.Message));
        }
    }

    /// <summary>
    /// What to name a new worktree after. A short title does as it is. Otherwise a model reads the message, and when that
    /// fails or takes too long, the title has to do.
    /// </summary>
    async Task<string> NameWorktreeAsync(string text)
    {
        var title = Record.Title;
        if (text.Trim().Length == 0 || GitService.Words(title).Length is > 0 and <= 5 && !title.EndsWith("...", StringComparison.Ordinal) && !title.Any(c => char.IsLetter(c) && !char.IsAscii(c))) return title;
        if (text.Length > 4000) text = text[..4000];
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        try
        {
            Task<string?> naming;
            lock (_gate)
            {
                if (_stopping || _disposed) return title;
                _setup = cancel;
                naming = _titling = Task.Run(() => _workspace.WriteBranchNameAsync(Record, text, cancel.Token));
            }
            return await naming ?? title;
        }
        catch (Exception e) // A name is never worth failing the turn for.
        {
            Log.Write($"No branch name was made: {e.Message}");
            return title;
        }
        finally { lock (_gate) _setup = null; }
    }

    string? _setupNote;

    /// <summary>Prepares a new worktree. The agent starts even if this fails, and is told what went wrong.</summary>
    async Task SetUpAsync(string command, string folder)
    {
        using var cancel = new CancellationTokenSource();
        var entry = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Tool, Streaming = true, Tool = new ToolCall("setup", ToolKind.Execute, "Set up the worktree") { Detail = command } };
        lock (_gate)
        {
            if (_stopping || _disposed) return;
            _setup = cancel;
            Add(entry);
        }
        Touch();
        var (status, output) = (ToolStatus.Failed, "");
        try
        {
            // Through a variable, because cmd has its own idea of quotes in arguments.
            var result = OperatingSystem.IsWindows()
                ? await ProcessRunner.RunAsync("cmd", ["/d", "/c", "%SWITCHYARD_SETUP%"], folder, new Dictionary<string, string> { ["SWITCHYARD_SETUP"] = command }, timeout: TimeSpan.FromMinutes(20), ct: cancel.Token)
                : await ProcessRunner.RunAsync("/bin/sh", ["-c", command], folder, timeout: TimeSpan.FromMinutes(20), ct: cancel.Token);
            (status, output) = (result.Ok ? ToolStatus.Completed : ToolStatus.Failed, $"{result.Output}{result.Error}{(result.Ok ? "" : $"\nIt ended with exit code {result.ExitCode}.")}");
        }
        catch (OperationCanceledException) { status = ToolStatus.Cancelled; }
        catch (Exception e) when (e is TimeoutException or IOException or System.ComponentModel.Win32Exception) { output = e.Message; }
        lock (_gate)
        {
            _setup = null;
            entry.Streaming = false;
            entry.Tool = entry.Tool! with { Status = status, Output = Clip(output) };
            if (status == ToolStatus.Failed)
                _setupNote = $"(Note from Switchyard: this is a new worktree, and its setup command failed, so something may be missing. The command was: {command}\nIts output ended with:\n{(output.Length > 2000 ? output[^2000..] : output).Trim()})";
        }
        Touch();
    }

    /// <summary>Null when there is nothing to go back to, such as outside a repository. That never stops a turn.</summary>
    async Task<string?> SnapshotAsync()
    {
        await _files.WaitAsync();
        try { return _noSnapshots ? null : await _workspace.Git.SnapshotAsync(WorkingDirectory); }
        catch (GitException e)
        {
            _noSnapshots = true; // Too slow or not possible here, so do not hold up every message.
            Log.Write($"Could not record the files: {e.Message}");
            return null;
        }
        finally { _files.Release(); }
    }

    async Task RecordChangesAsync(ThreadEntry turn, Task<string?> earlier, bool shared)
    {
        var after = SnapshotAsync(); // In line before the next turn's.
        if (await earlier is not { } before || await after is not { } now || before == now) return;
        try
        {
            var files = await _workspace.Git.CompareSnapshotsAsync(WorkingDirectory, before, now);
            if (files.Count == 0) return;
            lock (_gate) turn.Changes = new TurnChanges(before, now, files.Count, [.. files.Take(10).Select(f => f.Path)], Shared: shared);
            Touch();
        }
        catch (GitException) { }
    }

    /// <summary>Takes back what changed on disk during a turn, or puts it back again. Commits stay as they are.</summary>
    public async Task ToggleChangesAsync(ThreadEntry turn)
    {
        await _files.WaitAsync();
        try
        {
            if (_workspace.Threads.FirstOrDefault(t => t != this && t.IsBusy && t.WorkingDirectory == WorkingDirectory) is { } other)
                throw new GitException($"“{other.Record.Title}” is working in the same folder. Wait until it has finished, or stop it first.");
            TurnChanges changes;
            lock (_gate)
            {
                if (_busy) throw new GitException("Wait until the agent has finished, or stop it first.");
                if (turn.Changes is not { } found) return;
                changes = found;
            }
            var (from, to) = changes.Undone ? (changes.Before, changes.After) : (changes.After, changes.Before);
            await _workspace.Git.RestoreSnapshotAsync(WorkingDirectory, from, to);
            lock (_gate) turn.Changes = changes with { Undone = !changes.Undone };
        }
        finally { _files.Release(); }
        Touch();
    }

    async Task<(IAgentSession Session, string? LostHistory)> EnsureSessionAsync(bool freshStart)
    {
        await _sessionLock.WaitAsync();
        try
        {
            if (_disposed) throw new AgentException("The thread was closed."); // Nobody would stop an agent that starts now.
            SessionOptions options;
            string providerId;
            lock (_gate)
            {
                (providerId, var model, var effort) = _agent!.Value;
                options = new SessionOptions(WorkingDirectory, model, effort, Record.Mode, freshStart ? null : Record.NativeSessionId) { Tools = _workspace.ToolsFor(Record) };
                if (_session is { } live && _opened == (providerId, options with { ResumeId = null }) && _openedChanges == _workspace.ChangesOf(providerId)) return (live, null);
            }

            // Changed settings apply by reopening the same provider session.
            if (_session is not null)
            {
                Interlocked.Increment(ref _epoch); // What it still says is not about this turn.
                await _session.DisposeAsync();
                _session = null;
                lock (_gate) _background = [];
            }
            if (!Directory.Exists(options.WorkingDirectory)) throw new AgentException($"The folder {options.WorkingDirectory} no longer exists.{(Record.WorktreePath is null ? " If you moved it, choose its new place in the settings, under Projects." : "")}");
            var changes = _workspace.ChangesOf(providerId);
            var driver = _workspace.Catalog.Get(providerId);
            string? lost = null;
            var epoch = Interlocked.Increment(ref _epoch);
            var opening = true;
            var lostWhileOpening = false;
            void Emit(AgentEvent e)
            {
                if (Volatile.Read(ref _epoch) != epoch) return;
                // While opening, these are handled below: a dead process makes OpenAsync throw.
                if (Volatile.Read(ref opening) && (e is SessionLost or SessionExited))
                {
                    Volatile.Write(ref lostWhileOpening, true);
                    return;
                }
                Apply(e, providerId);
            }
            try
            {
                _session = await driver.OpenAsync(options, Emit);
                Volatile.Write(ref opening, false);
                if (Volatile.Read(ref lostWhileOpening))
                {
                    await _session.DisposeAsync();
                    throw new AgentException("The agent process ended while it was starting.");
                }
            }
            catch (AgentException) when (options.ResumeId is not null)
            {
                // The provider may have dropped the session. A fresh one gets the transcript instead.
                epoch = Interlocked.Increment(ref _epoch);
                _session = await driver.OpenAsync(options with { ResumeId = null }, Emit);
                lock (_gate)
                {
                    (lost, Record.Untold) = (Handoff(), true);
                    Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice, Text = Restarted });
                }
            }
            Volatile.Write(ref opening, false);
            lock (_gate)
            {
                (_opened, _openedChanges) = ((providerId, options with { ResumeId = null }), changes);
                Record.NativeProviderId = providerId;
            }
            return (_session, lost);
        }
        finally { _sessionLock.Release(); }
    }

    /// <summary>
    /// The conversation so far, for when another session takes over. Leaves out the message being
    /// sent, which follows it. Call under the lock.
    /// </summary>
    string Handoff()
    {
        const int limit = 60_000;
        var end = Record.Entries.Count;
        if (Record.Entries.FindLastIndex(e => e.Kind == EntryKind.User) is >= 0 and var last && Record.Entries[last].Text == _prompt?.Text
            && !Record.Entries.Skip(last).Any(e => e.Kind == EntryKind.Assistant)) end = last;
        var parts = Record.Entries.Take(end).Where(e => e.Kind is EntryKind.User or EntryKind.Assistant && e.Text.Length > 0)
            .Select(e => $"{(e.Kind == EntryKind.User ? "User" : "Assistant")}:\n{e.Text}\n").ToList();
        var kept = new List<string>();
        var size = 0;
        for (var i = parts.Count - 1; i >= 0 && size + parts[i].Length <= limit; i--) { kept.Insert(0, parts[i]); size += parts[i].Length; }
        if (kept.Count == 0) return "";
        var skipped = parts.Count - kept.Count;
        return new StringBuilder("You are continuing a conversation that began in another coding agent. This is its transcript")
            .Append(skipped > 0 ? $" ({skipped} older messages left out)" : "").Append(". The files on disk already include its changes.\n\n<transcript>\n")
            .AppendJoin('\n', kept).Append("</transcript>\n\nThe user's new message:\n\n").ToString();
    }

    bool _unnamed; // Its title is only the start of a long message.

    void NameIt(string title, bool mayImprove = false)
    {
        Record.Title = Record.AutoTitle = title;
        _unnamed = mayImprove && _prompt is { } prompt && prompt.Text.Trim() is { Length: > 40 } text && !text.StartsWith('/');
    }

    async Task SuggestTitleAsync(IAgentSession session, string text)
    {
        _unnamed = false;
        if (text.Length > 4000) text = text[..4000];
        try
        {
            Task<string?> titling;
            lock (_gate)
            {
                if (_disposed) return;
                titling = _titling = Task.Run(() => _workspace.WriteTitleAsync(text, _closing.Token));
            }
            if (await titling is { Length: > 0 } written)
            {
                lock (_gate)
                {
                    if (Record.AutoTitle is not { } auto || Record.Title != auto) return; // The user was faster.
                    (Record.Title, Record.AutoTitle) = (TitleFrom(written), null); // The thread's own agent does not get to change this one.
                }
                Touch();
                return;
            }
        }
        catch (Exception e) when (e is AgentException or IOException or ObjectDisposedException) { Log.Write($"The chosen model made no title: {e.Message}"); } // The thread's own agent may.
        if (_disposed) return;
        try { if (await session.SuggestTitleAsync(text) is { Length: > 0 } title) Apply(new TitleSuggested(title)); }
        catch (Exception e) when (e is AgentException or IOException or OperationCanceledException or ObjectDisposedException) { Log.Write($"No title was made: {e.Message}"); } // The first words do.
    }

    public static string TitleFrom(string text)
    {
        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length == 0 ? "New thread" : line.Length <= 60 ? line : line[..57].TrimEnd() + "...";
    }

    public async Task StopAsync()
    {
        IAgentSession? session;
        Interlocked.Increment(ref _stops); // First, so that a call which is still being made notices, or its thread is found below.
        lock (_gate)
        {
            if (!_busy) return;
            _stopping = true;
            ReturnQueue();
            session = Status == ThreadStatus.Starting ? null : _session;
            _setup?.Cancel();
        }
        foreach (var called in _workspace.ChildrenOf(Record.Id)) _ = called.StopAsync(); // They work for this one.
        Touch();
        if (session is null) return; // RunAsync sees the flag once the session is open.
        try
        {
            await session.InterruptAsync();
            for (var i = 0; i < 40 && IsBusy; i++) await Task.Delay(250);
        }
        catch (AgentException) { }
        if (!IsBusy) return;
        await CloseSessionAsync(); // The agent ignored the request, so end its process.
        Finish(new TurnCompleted(TurnOutcome.Interrupted));
    }

    public async Task AnswerAsync(string requestId, InputAnswer answer)
    {
        IAgentSession? session;
        Prompt? followUp = null;
        lock (_gate)
        {
            if (_requests.Find(r => r.Id == requestId) is not { } request) return;
            _requests.Remove(request);
            var allowed = answer.ChoiceId is not null && request.Choices.FirstOrDefault(c => c.Id == answer.ChoiceId)?.Kind is ChoiceKind.Allow or ChoiceKind.AllowAlways;
            KeepPlan(request, allowed);
            session = _session;
            if (_requests.Count == 0) Status = _busy ? ThreadStatus.Running : ThreadStatus.Idle; // A server can ask between turns too.
            if (answer.Note is { } note)
            {
                if (!allowed && session?.DenialTakesNote == true) Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.User, Text = note });
                else followUp = new Prompt(note, []);
            }
        }
        Touch();
        if (followUp is not null) Send(followUp); // Before the answer, so that it waits for the end of this turn.
        try { if (session is not null) await session.AnswerAsync(requestId, answer); }
        catch (AgentException e) { Apply(new SessionExited(e.Message)); }
    }

    /// <summary>The card goes away with its request, but the plan is part of the conversation.</summary>
    void KeepPlan(InputRequest request, bool approved)
    {
        if (request is not { IsPlan: true, Detail: { Length: > 0 } plan }) return;
        Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Assistant, Text = $"**{(approved ? "Approved plan" : "Plan, not approved")}**\n\n{plan}" });
    }

    void Add(ThreadEntry entry)
    {
        Record.Entries.Add(entry);
        _byId[entry.Id] = entry;
    }

    void Remove(ThreadEntry entry)
    {
        Record.Entries.Remove(entry);
        _byId.Remove(entry.Id);
    }

    ThreadEntry GetOrAdd(string id, EntryKind kind)
    {
        // Provider item ids are unique only within one of its sessions.
        var key = $"{Record.NativeSessionId}/{id}";
        if (_byId.TryGetValue(key, out var entry)) return entry;
        Add(entry = new ThreadEntry { Id = key, Kind = kind, Streaming = true });
        return entry;
    }

    /// <summary>Adds what an event says to the transcript. False when it is about something else. Call under the lock.</summary>
    bool Write(AgentEvent e)
    {
        switch (e)
        {
            case UserText u:
                var key = $"{Record.NativeSessionId}/{u.ItemId}";
                if (!_byId.TryGetValue(key, out var said)) Add(said = new ThreadEntry { Id = key, Kind = EntryKind.User, At = u.At ?? DateTimeOffset.Now });
                said.Text += u.Text;
                break;
            case TextDelta d: GetOrAdd(d.ItemId, EntryKind.Assistant).Text += d.Text; break;
            case TextCompleted d when d.Text.Length > 0:
                var message = GetOrAdd(d.ItemId, EntryKind.Assistant);
                message.Text = d.Text;
                message.Streaming = false;
                break;
            case ReasoningDelta d: GetOrAdd(d.ItemId, EntryKind.Reasoning).Text += d.Text; break;
            case ToolUpdated t when IsOwnCall(t): break;
            case ToolUpdated t: Merge(t); break;
            case ToolOutputDelta t when _byId.TryGetValue($"{Record.NativeSessionId}/{t.ItemId}", out var running) && running.Tool is { } tool:
                running.Tool = tool with { Output = Clip(tool.Output + t.Text) };
                break;
            case PlanUpdated p:
                var lastUser = Record.Entries.FindLastIndex(x => x.Kind == EntryKind.User);
                var plan = Record.Entries.Skip(lastUser + 1).FirstOrDefault(x => x.Kind == EntryKind.Plan);
                if (plan is null) Add(plan = new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Plan });
                plan.Plan = p.Steps;
                break;
            case Notice n: Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice, Text = n.Text }); break;
            default: return false;
        }
        return true;
    }

    /// <param name="providerId">Whose event it is. The user may have picked another agent since.</param>
    void Apply(AgentEvent e, string? providerId = null)
    {
        if (_disposed) return;
        providerId ??= _agent?.Provider ?? Record.ProviderId;
        TurnCompleted? ended = null;
        SessionTotals? used = null;
        lock (_gate)
        {
            switch (e)
            {
                case SessionStarted s:
                    if (Record.NativeSessionId != s.NativeSessionId) (Record.Counted, Record.CountsFromNext) = (null, false); // Another session counts from zero.
                    Record.NativeSessionId = s.NativeSessionId;
                    break;
                case TotalsUpdated t:
                    if (!Record.CountsFromNext) used = UsageLedger.Since(Record.Counted, t.Totals);
                    (Record.Counted, Record.CountsFromNext) = (t.Totals, false);
                    break;
                case var said when Write(said):
                    // It is at work, so it knows the conversation, even if the turn fails later.
                    if (_sent && said is (TextDelta or ReasoningDelta or ToolUpdated)) Record.Untold = false;
                    break;
                case SessionLost when _busy && _prompt is not null:
                    Interlocked.Increment(ref _epoch); // The old process is about to exit; that is not a failure.
                    _background = [];
                    Status = ThreadStatus.Starting;
                    _ = RunAsync(_prompt, retry: true);
                    break;
                case TurnStarted: if (!_busy) { Unsettle(); ResetClock(); } _busy = true; Status = ThreadStatus.Running; break;
                case InputRequested r: Unsettle(); _requests.Add(r.Request); Status = ThreadStatus.NeedsInput; break;
                case InputWithdrawn w:
                    if (_requests.Find(r => r.Id == w.RequestId) is not { } withdrawn) break;
                    _requests.Remove(withdrawn);
                    KeepPlan(withdrawn, false);
                    if (_requests.Count == 0) Status = _busy ? ThreadStatus.Running : ThreadStatus.Idle; // A server can ask between turns too.
                    break;
                case TitleSuggested t when Record.AutoTitle is { } auto && Record.Title == auto && t.Title.Trim().Length > 0: NameIt(TitleFrom(t.Title)); break;
                case UsageUpdated u: Record.Usage = u.Usage with { ContextWindow = u.Usage.ContextWindow ?? Record.Usage?.ContextWindow, CostUsd = u.Usage.CostUsd is { } cost ? cost + (Record.EarlierCostUsd ?? 0) : Record.Usage?.CostUsd }; break;
                case LimitsUpdated l: _workspace.ReportLimits(providerId, l.Windows); break;
                case CommandsUpdated c: _workspace.ReportCommands(providerId, Record.ProjectId, c.Commands); break;
                case ModelsUpdated m: _workspace.ReportModels(providerId, m.Models); break;
                case ModeChanged m when _opened is { } opened:
                    // A choice the user made in the meantime wins; SyncModeAsync or the next message applies it.
                    if (Record.Mode == opened.Options.Mode) Record.Mode = m.Mode;
                    SetOpenedMode(m.Mode);
                    break;
                case BackgroundChanged b: _background = b.Tasks; break;
                case TurnCompleted done: ended = done; break;
                case SessionExited exit:
                    _session = null;
                    _opened = null;
                    _background = [];
                    if (!_busy && _requests.Count > 0) { _requests.Clear(); Status = ThreadStatus.Idle; } // Nobody is left to answer.
                    if (_busy) ended = new TurnCompleted(_stopping ? TurnOutcome.Interrupted : TurnOutcome.Failed, exit.Error);
                    break;
            }
        }
        if (used is not null) _workspace.AddUsage(Record.ProjectId, providerId, 0, used);
        if (ended is not null) Finish(ended);
        else Touch(streamed: e is TextDelta or TextCompleted or ReasoningDelta or ToolUpdated or ToolOutputDelta or PlanUpdated or UsageUpdated or TotalsUpdated or LimitsUpdated or BackgroundChanged);
        if (e is InputRequested asked) InputNeeded?.Invoke(this, asked.Request);
    }

    readonly Dictionary<string, string> _ownCalls = [];

    /// <summary>
    /// A call of Switchyard's own tools. What it started has a row of its own, which says more, so only a call that failed
    /// is worth another. Call under the lock.
    /// </summary>
    bool IsOwnCall(ToolUpdated t)
    {
        var key = $"{Record.NativeSessionId}/{t.ItemId}";
        if (t.Kind is ToolKind.Execute or ToolKind.Edit or ToolKind.Read or ToolKind.Search or ToolKind.Fetch)
        {
            // It does something itself, whatever it is called, and that always shows.
            if (_ownCalls.Remove(key, out var called)) Merge(t with { Title = t.Title ?? called });
            else return false;
            return true;
        }
        if (t.Title is { } title && AgentTools.IsOwn(title) && _byId.GetValueOrDefault(key) is var unnamed && unnamed?.Tool?.Kind is null or ToolKind.Other && _ownCalls.TryAdd(key, title) && unnamed is not null) Remove(unnamed);
        if (!_ownCalls.ContainsKey(key)) return false;
        if (t.Status != ToolStatus.Failed) return true;
        _ownCalls.Remove(key);
        Merge(t with { Title = "Call another agent", Kind = ToolKind.Agent });
        return true;
    }

    void Merge(ToolUpdated t)
    {
        var entry = GetOrAdd(t.ItemId, EntryKind.Tool);
        var current = entry.Tool ?? new ToolCall(t.ItemId, ToolKind.Other, "Tool");
        entry.Tool = current with
        {
            Kind = t.Kind ?? current.Kind,
            Title = t.Title is { Length: > 0 } ? t.Title : current.Title,
            Detail = Relative(t.Detail) ?? current.Detail,
            Output = t.Output is null ? current.Output : Clip(t.Output),
            Diff = t.Diff is { Length: > 0 } ? t.Diff : current.Diff,
            Images = t.Images.Select(i => i.Path ?? _workspace.Store.SaveToolImage(Record.Id, i.Data ?? "", i.Type)).OfType<string>().ToList() is { Count: > 0 } images ? images : current.Images,
            Status = t.Status ?? current.Status,
        };
        entry.Streaming = entry.Tool.Status == ToolStatus.Running;
    }

    string? Relative(string? path)
    {
        var root = WorkingDirectory + Path.DirectorySeparatorChar;
        return path is not null && path.StartsWith(root, StringComparison.Ordinal) ? path[root.Length..] : path;
    }

    /// <summary>Keeps the end of long output, where results and errors usually are.</summary>
    static string Clip(string text) => text.Length <= 40_000 ? text : "[earlier output removed]\n" + text[^38_000..];

    /// <summary>Settles everything the turn left open, then starts the next queued message.</summary>
    void Finish(TurnCompleted result)
    {
        Prompt? next;
        string providerId;
        lock (_gate)
        {
            if (!_busy) return;
            LastOutcome = result.Outcome;
            _turnsEnded++;
            providerId = _agent?.Provider ?? Record.ProviderId;
            // Stopped before it said anything, it may never have read the message. Telling it twice is better than not at all.
            if (_sent && result.Outcome == TurnOutcome.Completed) Record.Untold = false;
            _ = FindBranchAsync(_began, _mixed);
            _began = Task.FromResult<(string? Branch, string? Commit)?>(null);
            foreach (var entry in Record.Entries.Where(e => e.Streaming))
            {
                entry.Streaming = false;
                if (entry.Tool is { Status: ToolStatus.Running } tool)
                    entry.Tool = tool with { Status = result.Outcome == TurnOutcome.Completed ? ToolStatus.Completed : ToolStatus.Cancelled };
            }
            foreach (var request in _requests) KeepPlan(request, false);
            _requests.Clear();
            _modeNotice = null;
            if (result.Outcome == TurnOutcome.Failed)
                Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Error, Text = result.Error is { Length: > 0 } error ? error : "The turn failed." });
            else if (result.Outcome == TurnOutcome.Interrupted)
                Add(new ThreadEntry { Id = Guid.NewGuid().ToString("n"), Kind = EntryKind.Notice, Text = "Stopped." });
            if (result.Outcome == TurnOutcome.Failed) ReturnQueue(); // Do not repeat a failure for each queued message.
            next = Record.Queue.FirstOrDefault();
            if (next is not null) Record.Queue.RemoveAt(0);
            _busy = next is not null;
            _stopping = false;
            if (next is not null) { BeginWithChosenAgent(); Record.ByAgent = next.ByAgent; ResetClock(); }
            else if (_switch is not null) NoteSwitch(); // This turn is over.
            if (_turn is { } turn) _ = RecordChangesAsync(turn, _before, _shared);
            _turn = null;
            Status = next is not null ? ThreadStatus.Starting : result.Outcome == TurnOutcome.Failed ? ThreadStatus.Failed : ThreadStatus.Idle;
        }
        Touch();
        _workspace.AddUsage(Record.ProjectId, providerId, 1);
        TurnEnded?.Invoke(this, result.Outcome);
        if (next is not null) _ = RunAsync(next);
    }

    /// <param name="streamed">There is much of it and little is lost with the last of it, so saving can wait.</param>
    void Touch(bool streamed = false)
    {
        LastActivity = DateTimeOffset.Now;
        lock (_gate)
        {
            Record.UpdatedAt = LastActivity;
            ScheduleSave(streamed ? _streamWait : SaveSoon);
        }
        Changed?.Invoke(this);
    }

    /// <summary>Call under the lock. A save that is due earlier takes the place of the planned one.</summary>
    void ScheduleSave(int wait = SaveSoon)
    {
        var at = Environment.TickCount64 + wait;
        if (_saveAt <= at || _disposed) return;
        _saveAt = at;
        _ = SaveLaterAsync(at, wait);
    }

    async Task SaveLaterAsync(long at, int wait)
    {
        await Task.Delay(wait);
        lock (_gate) if (_saveAt != at) return; // An earlier save took its place.
        while (!_disposed && !Save()) await Task.Delay(_workspace.SaveRetry);
    }

    /// <summary>False when it has to be tried again. The workspace tells the user.</summary>
    bool Save()
    {
        lock (_saveGate) // One writer at a time keeps the newest version last.
        {
            string json;
            lock (_gate)
            {
                _saveAt = null;
                json = AppStore.SerializeThread(Record);
                _streamWait = Math.Clamp(json.Length / 500, SaveSoon, 5000); // At most about 500 KB a second, up to 2.5 MB.
            }
            return _workspace.TrySave(Record.Id, () => _workspace.Store.SaveThread(Record.Id, json));
        }
    }

    /// <summary>Ends the agent process. The next message resumes the same provider session.</summary>
    public async Task CloseSessionAsync()
    {
        await _sessionLock.WaitAsync();
        try
        {
            Interlocked.Increment(ref _epoch); // Late events from the old session no longer apply.
            if (_session is { } session) await session.DisposeAsync();
            _session = null;
            _opened = null;
            lock (_gate)
            {
                if (_background.Count == 0) return;
                _background = [];
            }
        }
        finally { _sessionLock.Release(); }
        Changed?.Invoke(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        lock (_gate) { _disposed = true; _setup?.Cancel(); }
        _closing.Cancel();
        await CloseSessionAsync();
        lock (_gate) foreach (var request in _requests) KeepPlan(request, false);
        Save();
        await TitlingEndedAsync();
    }

    /// <summary>Another agent may be writing the title or naming the branch. It has been told to stop, and must not outlive the app.</summary>
    async Task TitlingEndedAsync()
    {
        try { await _titling; }
        catch (Exception) { } // Logged where the title was asked for.
    }

    /// <summary>Like dispose, but leaves no file behind.</summary>
    internal async Task DiscardAsync()
    {
        lock (_gate) { _disposed = true; _setup?.Cancel(); TellCaller(false); }
        _closing.Cancel();
        await CloseSessionAsync();
        lock (_saveGate) _workspace.TryDelete(Record.Id);
        await TitlingEndedAsync();
    }
}
