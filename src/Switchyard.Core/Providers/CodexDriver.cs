using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

/// <summary>Drives `codex app-server`, the protocol behind OpenAI's own Codex clients.</summary>
public sealed class CodexDriver(AppSettings settings, ProviderInstance? instance = null) : CliDriver(settings, instance)
{
    public override DriverInfo Info { get; } = Describe(new("codex", "Codex", "ChatGPT Plus, Pro or Business", "#10A37F")
    {
        LoginCommand = "codex login",
        InstallHint = "Install it with: npm install -g @openai/codex",
        DocsUrl = "https://developers.openai.com/codex",
        HasAuto = true,
        ToolPatience = TimeSpan.FromMinutes(10),
        FallbackModels = [new("default", "Default", ["low", "medium", "high"])],
    }, instance);

    protected override IReadOnlyList<string> Commands => ["codex"];
    protected override IReadOnlyList<string> ApiKeyVariables => ["OPENAI_API_KEY", "CODEX_API_KEY"];

    static async Task<JsonRpcPeer> ConnectAsync(Tool tool, string cwd, Dictionary<string, string> env, Action<JsonRpcPeer> configure, CancellationToken ct)
    {
        var process = AgentProcess.Create(tool.File, tool.With("app-server"), cwd, env);
        var peer = new JsonRpcPeer(process, versioned: false);
        try
        {
            configure(peer);
            process.Start();
            await peer.RequestAsync("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "switchyard", ["title"] = "Switchyard", ["version"] = Updates.Current.ToString() },
                ["capabilities"] = new JsonObject { ["experimentalApi"] = true }, // Plan mode needs it.
            }, TimeSpan.FromSeconds(30), ct);
            await peer.NotifyAsync("initialized", []);
            return peer;
        }
        catch
        {
            await peer.DisposeAsync();
            throw;
        }
    }

    internal static async Task<IReadOnlyList<ModelOption>> ListModelsAsync(JsonRpcPeer peer, CancellationToken ct)
    {
        var result = await peer.RequestAsync("model/list", [], TimeSpan.FromSeconds(20), ct);
        JsonObject? config = null;
        try { config = (await peer.RequestAsync("config/read", new JsonObject { ["includeLayers"] = false }, TimeSpan.FromSeconds(20), ct)).Obj("config"); }
        catch (AgentException) { } // Older versions cannot tell.
        var preferred = config.Str("model_reasoning_effort");
        var listed = result.Items("data").Where(m => !m.Flag("hidden") && (m.Str("model") ?? m.Str("id")) is { Length: > 0 }).ToList();
        List<ModelOption> models = [.. listed.Select(m =>
        {
            var efforts = ModelOption.InOrder(m.Items("supportedReasoningEfforts").Select(e => e.Str("reasoningEffort")).OfType<string>());
            return new ModelOption((m.Str("model") ?? m.Str("id"))!, m.Str("displayName") ?? m.Str("id") ?? "", efforts, m.Str("description"))
            {
                // The user's own settings for Codex come before the model's.
                DefaultEffort = preferred is not null && efforts.Contains(preferred) ? preferred : m.Str("defaultReasoningEffort"),
            };
        })];
        // "Default" runs the model from those settings, or else the one that Codex recommends.
        var used = config.Str("model") is { Length: > 0 } model ? models.Find(m => m.Id == model) : models.ElementAtOrDefault(listed.FindIndex(m => m.Flag("isDefault")));
        return used is null ? models : [new ModelOption("default", "Default", used.Efforts, used.Name) { DefaultEffort = used.DefaultEffort }, .. models];
    }

    /// <summary>Codex has skills instead of commands of its own. Two of its actions are offered next to them.</summary>
    internal static async Task<IReadOnlyList<CodexSkill>> ListSkillsAsync(JsonRpcPeer peer, string folder, CancellationToken ct)
    {
        var result = await peer.RequestAsync("skills/list", new JsonObject { ["cwds"] = new JsonArray(folder) }, TimeSpan.FromSeconds(20), ct);
        return [.. result.Items("data").SelectMany(d => d.Items("skills")).Where(s => s["enabled"] is null || s.Flag("enabled"))
            .Select(s => new CodexSkill(s.Str("name") ?? "", s.Str("path") ?? "", s.Str("shortDescription") ?? s.Str("description"))).Where(s => s.Name.Length > 0 && s.Path.Length > 0).DistinctBy(s => s.Name)];
    }

    internal static IReadOnlyList<AgentCommand> CommandsFor(IEnumerable<CodexSkill> skills) =>
        [new("compact", "Shorten the conversation to free up context"), new("review", "Review uncommitted changes, or what you describe"), .. skills.Where(s => s.Name is not ("compact" or "review")).Select(s => new AgentCommand(s.Name, s.Description))];

    public override async Task<IReadOnlyList<AgentCommand>?> ListCommandsAsync(string folder, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        await using var peer = await ConnectAsync(await RequireAsync(env), folder, env, _ => { }, ct);
        return CommandsFor(await ListSkillsAsync(peer, folder, ct));
    }

    public override async Task<IReadOnlyList<PastSession>> ListSessionsAsync(string folder, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        await using var peer = await ConnectAsync(await RequireAsync(env), folder, env, _ => { }, ct);
        var result = await peer.RequestAsync("thread/list", new JsonObject { ["cwd"] = folder, ["limit"] = 50, ["sortKey"] = "updated_at" }, TimeSpan.FromSeconds(30), ct);
        return [.. result.Items("data").Where(t => t.Str("id") is not null && !t.Flag("ephemeral")).Select(t => new PastSession(t.Str("id")!,
            t.Str("name") is { Length: > 0 } name ? name : t.Str("preview") is { Length: > 0 } preview ? preview : "Conversation", DateTimeOffset.FromUnixTimeSeconds(t.Long("updatedAt") ?? 0)))];
    }

    public override async Task<IReadOnlyList<McpServer>?> ListServersAsync(string folder, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        await using var peer = await ConnectAsync(await RequireAsync(env), folder, env, _ => { }, ct);
        var result = await peer.RequestAsync("mcpServerStatus/list", new JsonObject { ["detail"] = "toolsAndAuthOnly" }, TimeSpan.FromSeconds(60), ct);
        return [.. result.Items("data").Select(s => new McpServer(s.Str("name") ?? "",
            s.Str("authStatus") == "notLoggedIn" || s.Str("runtimeStatus") == "authenticationRequired" ? ServerState.NeedsSignIn
                : s.Str("runtimeStatus") == "disabled" ? ServerState.Off
                : s.Str("toolsError") is not null || s.Str("runtimeStatus") == "failed" ? ServerState.Failed : ServerState.Connected,
            s.Obj("tools")?.Count ?? 0, s.Str("toolsError")))];
    }

    public override async Task ReplayAsync(string folder, string sessionId, Action<AgentEvent> emit, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        CodexSession session = null!;
        await using var peer = await ConnectAsync(await RequireAsync(env), folder, env, p => session = new CodexSession(p, new SessionOptions(folder, null, null, PermissionMode.Ask, null), emit), ct);
        var result = await peer.RequestAsync("thread/read", new JsonObject { ["threadId"] = sessionId, ["includeTurns"] = true }, TimeSpan.FromSeconds(60), ct);
        foreach (var turn in result.Obj("thread").Items("turns"))
        foreach (var item in turn.Items("items"))
        {
            if (item.Str("type") == "userMessage")
                emit(new UserText(item.Str("id") ?? "", string.Join("\n\n", item.Items("content").Select(c => c.Str("type") == "text" ? c.Str("text") : c.Str("type") is "image" or "localImage" ? "(image)" : null).OfType<string>()),
                    turn.Long("startedAt") is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null));
            else session.OnItem(item, true);
        }
    }

    protected override async Task<ProviderStatus> InspectAsync(ProviderStatus status, Tool tool, Dictionary<string, string> env, CancellationToken ct)
    {
        await using var peer = await ConnectAsync(tool, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, _ => { }, ct);
        var result = await peer.RequestAsync("account/read", new JsonObject { ["refreshToken"] = false }, TimeSpan.FromSeconds(20), ct);
        if (result.Obj("account") is not { } account)
            return status with { Auth = result.Flag("requiresOpenaiAuth") ? AuthState.SignedOut : AuthState.Unknown };
        var plan = account.Str("planType");
        return status with
        {
            Auth = AuthState.SignedIn,
            Account = account.Str("type") == "chatgpt" ? $"ChatGPT {plan}".Trim() : "API key",
            Models = await ListModelsAsync(peer, ct),
        };
    }

    public override async Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        CodexSession session = null!;
        var peer = await ConnectAsync(await RequireAsync(env), options.WorkingDirectory, env, p => session = new CodexSession(p, options, emit), ct);
        try
        {
            await session.StartAsync(ct);
            return session;
        }
        catch
        {
            await peer.DisposeAsync();
            throw;
        }
    }
}

sealed record CodexSkill(string Name, string Path, string? Description);

sealed class CodexSession : IAgentSession
{
    readonly JsonRpcPeer _peer;
    readonly SessionOptions _options;
    readonly Action<AgentEvent> _emit;
    readonly ConcurrentDictionary<string, (JsonNode Id, string Method)> _requests = new();
    readonly ConcurrentDictionary<string, JsonNode?> _forms = new();
    readonly ConcurrentDictionary<string, JsonArray> _rules = new();
    readonly ConcurrentDictionary<string, JsonObject> _permissions = new();
    readonly ConcurrentDictionary<string, (string Paths, string Diff)> _edits = new();
    readonly ConcurrentDictionary<string, string> _subagents = new();
    volatile IReadOnlyList<CodexSkill> _skills = [];
    string _lastText = "";
    string _threadId = "";
    volatile string? _turnId;
    volatile bool _stopRequested;
    PermissionMode _mode;
    /// <summary>The thread may be in Codex's plan mode, which stays on until a turn says otherwise.</summary>
    bool _mayPlan;
    /// <summary>What "Default" stands for. A turn that names its mode has to name these too.</summary>
    (string? Model, string? Effort) _used;
    /// <summary>The plan of this turn, until the user has decided about it.</summary>
    (string Id, string Text)? _plan;
    string? _review;

    public CodexSession(JsonRpcPeer peer, SessionOptions options, Action<AgentEvent> emit)
    {
        _peer = peer;
        _options = options;
        _mode = options.Mode;
        _mayPlan = options.ResumeId is not null;
        _emit = emit;
        peer.OnNotification = OnNotification;
        peer.OnRequest = OnRequest;
        peer.OnExit = reason => emit(new SessionExited(reason));
    }

    string? Model => _options.Model is { Length: > 0 } m and not "default" ? m : null;

    // Read-only plus on-request means Codex asks before every write; workspace-write lets it edit inside the folder.
    (string Approval, string Sandbox) Policy => _mode switch
    {
        PermissionMode.AutoEdit or PermissionMode.Auto => ("on-request", "workspace-write"),
        PermissionMode.Plan => ("never", "read-only"),
        PermissionMode.FullAccess => ("never", "danger-full-access"),
        _ => ("on-request", "read-only"),
    };

    /// <summary>In a read-only folder, Codex otherwise often says that it cannot write, instead of asking.</summary>
    const string AskFirst = "Changes are reviewed before they are made. When the sandbox does not allow a command or an edit that the task needs, request approval for it instead of giving up.";

    bool Planning => _mode == PermissionMode.Plan && !_options.OneQuestion;

    public async Task StartAsync(CancellationToken ct)
    {
        var parameters = new JsonObject { ["cwd"] = _options.WorkingDirectory, ["approvalPolicy"] = Policy.Approval, ["sandbox"] = Policy.Sandbox };
        parameters["approvalsReviewer"] = _mode == PermissionMode.Auto ? "auto_review" : "user"; // Always named, because Codex may pick its own reviewer otherwise.
        if (Model is { } model) parameters["model"] = model;
        if (_options.OneQuestion)
        {
            parameters["ephemeral"] = true;
            parameters["baseInstructions"] = SessionOptions.WriterInstructions;
            parameters["config"] = WithoutExtras();
        }
        else if (Policy.Approval == "on-request") parameters["developerInstructions"] = $"{await OwnInstructionsAsync(ct)}\n\n{AskFirst}".Trim();
        if (_options.Tools is { } tools)
            parameters["config"] = new JsonObject
            {
                // Under its full name, so that the servers of the user stay.
                [$"mcp_servers.{AgentTools.Server}"] = new JsonObject
                {
                    ["command"] = tools.Command, ["args"] = new JsonArray([.. tools.Arguments.Select(a => (JsonNode)a)]),
                    ["env"] = new JsonObject(tools.Environment.Select(e => KeyValuePair.Create<string, JsonNode?>(e.Key, e.Value))), ["tool_timeout_sec"] = AgentTools.Timeout.TotalSeconds,
                    // Where Codex never asks, it would refuse instead. The agent that is called gets the same mode, so it cannot do more.
                    ["default_tools_approval_mode"] = Policy.Approval == "never" ? "approve" : "auto",
                },
            };
        if (_options.ResumeId is { } id)
        {
            parameters["threadId"] = id;
            parameters["excludeTurns"] = true;
        }
        var result = await _peer.RequestAsync(_options.ResumeId is null ? "thread/start" : "thread/resume", parameters, TimeSpan.FromSeconds(90), ct);
        _threadId = result.Obj("thread").Str("id") ?? throw new AgentException("Codex did not return a thread id.");
        _used = (Model ?? result.Str("model"), _options.Effort is { Length: > 0 } effort ? effort : result.Str("reasoningEffort"));
        _emit(new SessionStarted(_threadId));
        try { _emit(new ModelsUpdated(await CodexDriver.ListModelsAsync(_peer, ct))); }
        catch (AgentException) { /* The picker keeps its earlier list. */ }
        _ = LoadSkillsAsync();
    }

    /// <summary>Leaves out what one question has no use for. AGENTS.md is still sent, as it can say how to write commits. Codex ignores settings that it does not know.</summary>
    static JsonObject WithoutExtras() => new()
    {
        ["include_permissions_instructions"] = false, ["include_apps_instructions"] = false, ["include_environment_context"] = false, ["skills.include_instructions"] = false,
        ["agents.enabled"] = false, ["web_search"] = "disabled",
        ["features.shell_tool"] = false, ["features.apps"] = false, ["features.goals"] = false, ["features.image_generation"] = false, ["features.sleep_tool"] = false,
    };

    /// <summary>What the user's settings for Codex tell it, which Switchyard's own words would replace.</summary>
    async Task<string?> OwnInstructionsAsync(CancellationToken ct)
    {
        try { return (await _peer.RequestAsync("config/read", new JsonObject { ["includeLayers"] = false, ["cwd"] = _options.WorkingDirectory }, TimeSpan.FromSeconds(20), ct)).Obj("config").Str("developer_instructions"); }
        catch (RpcException) { return null; } // Older versions cannot tell.
    }

    async Task LoadSkillsAsync()
    {
        try { _emit(new CommandsUpdated(CodexDriver.CommandsFor(_skills = await CodexDriver.ListSkillsAsync(_peer, _options.WorkingDirectory, default)))); }
        catch (AgentException) { } // Older versions have none, or the session has ended.
    }

    public async Task SendAsync(Prompt prompt)
    {
        _stopRequested = false;
        _turnId = null;
        _lastText = "";
        _plan = null;
        var word = prompt.Text.Split((char[]?)null, 2)[0];
        var rest = prompt.Text[word.Length..].Trim();
        if (word == "/compact" && rest.Length == 0) { await _peer.RequestAsync("thread/compact/start", new JsonObject { ["threadId"] = _threadId }, TimeSpan.FromSeconds(90)); return; }
        if (word == "/review")
        {
            var target = rest.Length == 0 ? new JsonObject { ["type"] = "uncommittedChanges" } : new JsonObject { ["type"] = "custom", ["instructions"] = rest };
            await _peer.RequestAsync("review/start", new JsonObject { ["threadId"] = _threadId, ["target"] = target }, TimeSpan.FromSeconds(90));
            return;
        }
        var input = new JsonArray();
        if (word.StartsWith('/') && _skills.FirstOrDefault(s => s.Name == word[1..]) is { } skill)
        {
            prompt = prompt with { Text = $"${skill.Name} {rest}".TrimEnd() };
            input.Add(new JsonObject { ["type"] = "skill", ["name"] = skill.Name, ["path"] = skill.Path });
        }
        AddTo(input, prompt);
        var parameters = new JsonObject { ["threadId"] = _threadId, ["input"] = input };
        if (Model is { } model) parameters["model"] = model;
        if (_options.Effort is { Length: > 0 } effort) parameters["effort"] = effort;
        SetPlanning(parameters);
        await _peer.RequestAsync("turn/start", parameters, TimeSpan.FromSeconds(90));
    }

    void SetPlanning(JsonObject turn)
    {
        if (_used.Model is not { } model || !(Planning || _mayPlan)) return;
        turn["collaborationMode"] = new JsonObject
        {
            ["mode"] = Planning ? "plan" : "default",
            ["settings"] = new JsonObject { ["model"] = model, ["reasoning_effort"] = _used.Effort, ["developer_instructions"] = null },
        };
        _mayPlan = Planning;
    }

    /// <summary>Codex ends the turn with its plan. For the user it goes on until they have decided.</summary>
    void EndTurn(TurnCompleted end)
    {
        if (_plan is not { } plan) { _emit(end); return; }
        _plan = null;
        if (!Planning || _stopRequested || end.Outcome != TurnOutcome.Completed)
        {
            _emit(new TextCompleted(plan.Id, plan.Text));
            _emit(end);
            return;
        }
        _review = $"plan:{plan.Id}";
        _emit(new InputRequested(new InputRequest(_review, "Plan ready for review", plan.Text, null,
            [new("allow", "Approve plan", ChoiceKind.Allow), new("deny", "Keep planning", ChoiceKind.Deny)], []) { IsPlan = true }));
    }

    async Task CarryOutAsync()
    {
        _mode = PermissionMode.Ask;
        _emit(new ModeChanged(_mode));
        var turn = new JsonObject
        {
            ["threadId"] = _threadId, ["input"] = AddTo([], new Prompt($"Implement the plan. {AskFirst}", [])),
            ["approvalPolicy"] = Policy.Approval, ["sandboxPolicy"] = new JsonObject { ["type"] = "readOnly", ["networkAccess"] = false },
        };
        SetPlanning(turn);
        await _peer.RequestAsync("turn/start", turn, TimeSpan.FromSeconds(90));
    }

    static JsonArray AddTo(JsonArray input, Prompt prompt)
    {
        if (prompt.Text.Length > 0) input.Insert(0, new JsonObject { ["type"] = "text", ["text"] = prompt.Text });
        foreach (var image in prompt.ImagePaths) input.Add(new JsonObject { ["type"] = "localImage", ["path"] = image });
        return input;
    }

    public async Task<bool> SteerAsync(Prompt prompt)
    {
        if (_turnId is not { } turn || _stopRequested || prompt.Text.StartsWith('/')) return false;
        // Refused when the turn has just ended, or cannot be steered, as during a review.
        try { await _peer.RequestAsync("turn/steer", new JsonObject { ["threadId"] = _threadId, ["expectedTurnId"] = turn, ["input"] = AddTo([], prompt) }, TimeSpan.FromSeconds(30)); return true; }
        catch (RpcException) { return false; }
    }

    public async Task InterruptAsync()
    {
        _stopRequested = true;
        if (Interlocked.Exchange(ref _review, null) is not null) { _emit(new TurnCompleted(TurnOutcome.Interrupted)); return; } // Only the user was still busy.
        if (_turnId is { } turn) await StopAsync(turn); // Otherwise turn/started stops it.
    }

    Task StopAsync(string turn) =>
        _peer.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = _threadId, ["turnId"] = turn }, TimeSpan.FromSeconds(30));

    void OnNotification(string method, JsonObject p)
    {
        if (_threadId.Length > 0 && p.Str("threadId") is { } thread && thread != _threadId) // A subagent's thread.
        {
            if (method is "turn/started" or "turn/completed" && _agentTitles.TryGetValue(thread, out var title)) SetAgent(thread, title, method == "turn/started");
            if (method != "item/completed" || !_subagents.TryGetValue(thread, out var call) || p.Obj("item") is not { } step) return;
            var line = step.Str("type") switch { "agentMessage" => step.Str("text")?.Trim(), "commandExecution" => $"> {step.Str("command")}", "fileChange" => $"> Edit {string.Join(", ", step.Items("changes").Select(c => c.Str("path")))}", _ => null };
            if (line is { Length: > 0 }) _emit(new ToolOutputDelta(call, line + "\n\n"));
            return;
        }
        var item = p.Str("itemId") ?? "";
        switch (method)
        {
            case "turn/started":
                _turnId = p.Obj("turn").Str("id");
                if (_stopRequested && _turnId is { } turn)
                    _ = StopAsync(turn).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                break;
            case "item/agentMessage/delta": _emit(new TextDelta(item, p.Str("delta") ?? "")); break;
            case "item/reasoning/summaryTextDelta" or "item/reasoning/textDelta": _emit(new ReasoningDelta(item, p.Str("delta") ?? "")); break;
            case "item/reasoning/summaryPartAdded" when (p.Long("summaryIndex") ?? 0) > 0: _emit(new ReasoningDelta(item, "\n\n")); break;
            case "item/commandExecution/outputDelta": _emit(new ToolOutputDelta(item, p.Str("delta") ?? "")); break;
            case "item/started" or "item/completed": OnItem(p.Obj("item") ?? [], method == "item/completed"); break;
            case "turn/plan/updated":
                _emit(new PlanUpdated(p.Items("plan").Select(s => new PlanStep(s.Str("step") ?? "",
                    s.Str("status") switch { "completed" => StepStatus.Completed, "inProgress" => StepStatus.InProgress, _ => StepStatus.Pending })).ToList()));
                break;
            case "item/autoApprovalReview/completed" when p.Obj("review") is { } review && review.Str("status") is "denied" or "timedOut":
                var action = p.Obj("action");
                _emit(new Notice($"Codex's reviewer did not allow {action.Str("command") ?? "a step"}{(p.Obj("review").Str("rationale") is { Length: > 0 } why ? $": {why}" : ".")}"));
                break;
            case "thread/name/updated" when p.Str("threadName") is { Length: > 0 } name: _emit(new TitleSuggested(name)); break;
            case "thread/tokenUsage/updated" when p.Obj("tokenUsage") is { } usage:
                _emit(new UsageUpdated(new TokenUsage(usage.Obj("last").Long("totalTokens") ?? 0, usage.Long("modelContextWindow"))));
                if (usage.Obj("total") is { } total) _emit(new TotalsUpdated(new SessionTotals(total.Long("inputTokens"), total.Long("outputTokens"), null)));
                break;
            case "account/rateLimits/updated" when p.Obj("rateLimits") is { } limits: OnLimits(limits); break;
            case "serverRequest/resolved" when p["requestId"] is { } id:
                if (_requests.TryRemove(id.ToJsonString(), out _)) _emit(new InputWithdrawn(id.ToJsonString()));
                break;
            case "turn/completed":
                _turnId = null;
                var result = p.Obj("turn");
                // A command that outlasts its turn goes on in the background, also when the turn was stopped. Codex tells when it ends.
                foreach (var (command, task) in _commands) _background[command] = task;
                if (_commands.Count > 0) TellBackground();
                _commands.Clear();
                EndTurn(result.Str("status") switch
                {
                    "interrupted" => new TurnCompleted(TurnOutcome.Interrupted),
                    "failed" => new TurnCompleted(TurnOutcome.Failed, result.Obj("error").Str("message")),
                    _ => new TurnCompleted(TurnOutcome.Completed),
                });
                break;
        }
    }

    /// <summary>The commands of this turn that have not ended.</summary>
    readonly Dictionary<string, BackgroundTask> _commands = [];
    /// <summary>Commands from earlier turns that have not ended, and subagents at work.</summary>
    readonly Dictionary<string, BackgroundTask> _background = [];
    /// <summary>What to call the subagents, by their thread. One that has finished can be given more to do.</summary>
    readonly Dictionary<string, string> _agentTitles = [];

    void TellBackground() => _emit(new BackgroundChanged([.. _background.Values]));

    void SetAgent(string thread, string title, bool works)
    {
        _agentTitles[thread] = title;
        if (works ? _background.TryAdd(thread, new(thread, BackgroundKind.Subagent, title, DateTimeOffset.Now)) : _background.Remove(thread)) TellBackground();
    }

    void FollowCommand(string id, JsonObject item, bool runs)
    {
        // The command itself, without the shell that Codex runs it in.
        var title = item.Items("commandActions").ToList() is [var only] ? only.Str("command") : null;
        if (runs) _commands[id] = new(id, BackgroundKind.Shell, title ?? item.Str("command") ?? "Run a command", DateTimeOffset.Now);
        else { _commands.Remove(id); if (_background.Remove(id)) TellBackground(); }
    }

    void OnLimits(JsonObject limits)
    {
        var windows = new List<UsageWindow>();
        foreach (var key in (string[])["primary", "secondary"])
            if (limits.Obj(key) is { } w)
                windows.Add(new UsageWindow(w.Long("windowDurationMins") switch { 300 => "5-hour", 10080 => "Weekly", { } m => $"{m / 60}-hour", _ => key },
                    (w.Num("usedPercent") ?? 0) / 100, w.Long("resetsAt") is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null));
        if (windows.Count > 0) _emit(new LimitsUpdated(windows));
    }

    internal void OnItem(JsonObject item, bool done)
    {
        var id = item.Str("id") ?? "";
        ToolStatus? status = item.Str("status") switch
        {
            "completed" => ToolStatus.Completed,
            "failed" => ToolStatus.Failed,
            "declined" => ToolStatus.Cancelled,
            _ => done ? ToolStatus.Completed : ToolStatus.Running,
        };
        switch (item.Str("type"))
        {
            case "agentMessage" when done: _emit(new TextCompleted(id, _lastText = item.Str("text") ?? "")); break;
            case "plan" when done && item.Str("text")?.Trim() is { Length: > 0 } text:
                if (Planning) _plan = (id, text); else _emit(new TextCompleted(id, text));
                break;
            case "exitedReviewMode" when done && item.Str("review") is { Length: > 0 } review && review != _lastText: _emit(new TextCompleted($"{id}:review", review)); break;
            case "commandExecution":
                _emit(new ToolUpdated(id, ToolKind.Execute, "Run a command", item.Str("command"), item.Str("aggregatedOutput"), Status: status));
                FollowCommand(id, item, status == ToolStatus.Running);
                break;
            case "fileChange":
                var changes = item.Items("changes").ToList();
                var (paths, diff) = (string.Join('\n', changes.Select(c => c.Str("path"))), string.Join('\n', changes.Select(c => c.Str("diff"))));
                if (done) _edits.TryRemove(id, out _); else _edits[id] = (paths, diff); // Its approval only names the item.
                _emit(new ToolUpdated(id, ToolKind.Edit, changes.Count == 1 ? $"Edit {Path.GetFileName(changes[0].Str("path"))}" : $"Edit {changes.Count} files", paths, Diff: diff, Status: status));
                break;
            case "mcpToolCall":
                _emit(new ToolUpdated(id, ToolKind.Other, $"{item.Str("server")}: {item.Str("tool")}", item["arguments"]?.ToJsonString(),
                    done ? OutputOf(item) : null, Status: status) { Images = ToolImage.In(item.Obj("result").Items("content")) });
                break;
            case "imageView" when item.Str("path") is { } seen: _emit(new ToolUpdated(id, ToolKind.Read, "Look at an image", seen, Status: status) { Images = [new(seen)] }); break;
            case "imageGeneration":
                IReadOnlyList<ToolImage> made = !done ? [] : item.Str("savedPath") is { } saved ? [new(saved)] : item.Str("result") is { Length: > 0 } data ? [new(null, data, "image/png")] : [];
                _emit(new ToolUpdated(id, ToolKind.Other, "Make an image", item.Str("revisedPrompt"), Status: status) { Images = made });
                break;
            case "webSearch": _emit(new ToolUpdated(id, ToolKind.Fetch, $"Search the web for {item.Str("query")}", Status: status)); break;
            case "collabToolCall" or "collabAgentToolCall":
                foreach (var agent in item["receiverThreadIds"] as JsonArray ?? []) if (agent?.ToString() is { } started) _subagents.TryAdd(started, id);
                _emit(new ToolUpdated(id, ToolKind.Agent, "Subagent", item.Str("prompt"), Status: status));
                foreach (var (agent, state) in item.Obj("agentsStates") ?? [])
                {
                    // These are the last known states, so only a call that gives an agent work can say that it is running.
                    var works = state.Str("status") is "pendingInit" or "running";
                    var ends = done && item.Str("tool") is "closeAgent" or "interruptAgent";
                    if (works && !ends && item.Str("tool") is not ("spawnAgent" or "resumeAgent" or "sendInput" or "sendMessage" or "followupTask")) continue;
                    SetAgent(agent, _agentTitles.GetValueOrDefault(agent) ?? (item.Str("prompt")?.Trim().Split('\n')[0] is { Length: > 0 } task ? task : "Subagent"), works && !ends);
                }
                break;
            case "subAgentActivity" when item.Str("agentThreadId") is { } agentThread && item.Str("kind") is "started" or "completed" or "interrupted":
                SetAgent(agentThread, item.Str("agentPath")?.Split('/')[^1].Replace('_', ' ') is { Length: > 0 } path ? path : "Subagent", item.Str("kind") == "started");
                break;
            case "contextCompaction" when done: _emit(new Notice("The conversation was compacted to free up context.")); break;
        }
    }

    /// <summary>The text of what a server's tool returned. Its images are shown on their own.</summary>
    static string? OutputOf(JsonObject call)
    {
        if (call["error"] is { } error) return error.ToJsonString();
        var result = call.Obj("result");
        var content = result.Items("content").ToList();
        if (content.Count == 0 || content.Any(c => c.Str("type") is not ("text" or "image"))) return result?.ToJsonString();
        return string.Join('\n', content.Select(c => c.Str("text")).OfType<string>());
    }

    void OnRequest(string method, JsonObject p, JsonNode id)
    {
        var key = id.ToJsonString();
        List<InputChoice> choices =
        [
            new("accept", "Allow", ChoiceKind.Allow),
            new("acceptForSession", "Allow for this session", ChoiceKind.AllowAlways),
            new("decline", "Deny", ChoiceKind.Deny),
        ];
        switch (method)
        {
            case "item/commandExecution/requestApproval":
                _requests[key] = (id, method);
                if (p["proposedExecpolicyAmendment"] is JsonArray { Count: > 0 } rule)
                {
                    _rules[key] = (JsonArray)rule.DeepClone();
                    choices.Insert(2, new("rule", "Always allow", ChoiceKind.AllowAlways) { Detail = $"Codex remembers this for every project. Commands that start with:\n{string.Join(' ', rule.Select(r => r?.ToString()))}" });
                }
                _emit(new InputRequested(new InputRequest(key, p.Str("reason") ?? "Run a command", p.Str("command"), null, choices, [])));
                break;
            case "item/fileChange/requestApproval":
                _requests[key] = (id, method);
                var edit = _edits.GetValueOrDefault(p.Str("itemId") ?? "");
                var title = p.Str("reason") ?? (edit.Paths is { Length: > 0 } files ? $"Change {files.ReplaceLineEndings(", ")}" : "Apply file changes");
                _emit(new InputRequested(new InputRequest(key, p.Str("grantRoot") is { } root ? $"{title}\nThis also allows later changes in {root}." : title, edit.Paths, edit.Diff is { Length: > 0 } ? edit.Diff : null, choices, [])));
                break;
            case "item/permissions/requestApproval":
                _requests[key] = (id, method);
                var wanted = p.Obj("permissions") ?? [];
                _permissions[key] = new JsonObject(wanted.Where(w => w.Value is not null).Select(w => KeyValuePair.Create<string, JsonNode?>(w.Key, w.Value!.DeepClone())));
                choices[0] = new("accept", "Allow for this turn", ChoiceKind.Allow);
                _emit(new InputRequested(new InputRequest(key, p.Str("reason") ?? "Codex asks for more access", DescribeAccess(wanted), null, choices, [])));
                break;
            case "item/tool/requestUserInput" or "tool/requestUserInput":
                _requests[key] = (id, method);
                _emit(new InputRequested(new InputRequest(key, "Codex has a question", null, null, [],
                    p.Items("questions").Select(q => new Question(q.Str("id") ?? "", q.Str("header") ?? "", q.Str("question") ?? "",
                        q.Items("options").Select(o => new QuestionOption(o.Str("label") ?? "", o.Str("description"))).ToList(), false)).ToList())));
                break;
            case "mcpServer/elicitation/request":
                var server = p.Str("serverName") ?? "An MCP server";
                if (McpForm.Request(key, server, p.Str("message"), p["requestedSchema"], p.Str("url")) is not { } asked)
                {
                    _ = _peer.ReplyAsync(id, McpForm.Reply(null, new InputAnswer()));
                    _emit(McpForm.Declined(server, p.Str("message"), p.Str("url")));
                    break;
                }
                if (p.Obj("_meta") is { } about && about.Str("codex_approval_kind") == "mcp_tool_call") asked = ToolApproval(asked, server, about);
                _requests[key] = (id, method);
                _forms[key] = p["requestedSchema"]?.DeepClone();
                _emit(new InputRequested(asked));
                break;
            default:
                _ = _peer.ReplyErrorAsync(id, -32601, $"Switchyard does not support {method}.");
                break;
        }
    }

    /// <summary>Codex asks whether a server's tool may run with an empty form, and tells the rest next to it.</summary>
    static InputRequest ToolApproval(InputRequest asked, string server, JsonObject about)
    {
        var (name, input) = ($"{server}: {about.Str("tool_name")}", about.Obj("tool_params") ?? []);
        var (title, detail) = AgentTools.IsOwn(name) ? AgentTools.Describe(name, input) : (name, input.Count > 0 ? input.ToJsonString() : null);
        List<InputChoice> choices = [.. asked.Choices];
        if ((about["persist"] as JsonArray)?.Any(p => p?.ToString() == "session") == true) choices.Insert(1, new(ForSession, "Allow for this session", ChoiceKind.AllowAlways));
        return asked with { Title = title, Detail = detail, Choices = choices };
    }

    const string ForSession = "acceptForSession";

    /// <summary>A line for each thing that would be allowed.</summary>
    static string DescribeAccess(JsonObject wanted)
    {
        var lines = new List<string>();
        if (wanted.Obj("network").Flag("enabled")) lines.Add("Use the network");
        var files = wanted.Obj("fileSystem");
        foreach (var entry in files.Items("entries"))
        {
            var path = entry.Obj("path");
            var place = path.Str("type") switch
            {
                "path" => path.Str("path"),
                "glob_pattern" => path.Str("pattern"),
                _ when path.Obj("value") is { } special => (special.Str("kind") switch
                {
                    "root" => "every folder", "project_roots" => "the project", "tmpdir" or "slash_tmp" => "the folder for temporary files",
                    "minimal" => "the system files that programs need", _ => special.Str("path"),
                } ?? special.ToJsonString()) + (special.Str("subpath") is { } part ? $": {part}" : ""),
                _ => null,
            } ?? entry.ToJsonString();
            lines.Add($"{entry.Str("access") switch { "read" => "Read", "write" => "Change", "deny" => "Stay out of", var other => other }} {place}");
        }
        if (files.Items("entries").Any()) return string.Join('\n', lines); // The other two say the same.
        foreach (var (kind, verb) in (ReadOnlySpan<(string, string)>)[("read", "Read"), ("write", "Change")])
            lines.AddRange((files?[kind] as JsonArray ?? []).Select(f => $"{verb} {f}"));
        return string.Join('\n', lines);
    }

    public Task AnswerAsync(string requestId, InputAnswer answer)
    {
        if (Interlocked.CompareExchange(ref _review, null, requestId) == requestId)
        {
            if (answer.ChoiceId == "allow") return CarryOutAsync();
            _emit(new TurnCompleted(TurnOutcome.Completed));
            return Task.CompletedTask;
        }
        if (!_requests.TryRemove(requestId, out var request)) return Task.CompletedTask;
        if (_forms.TryRemove(requestId, out var form))
        {
            var reply = McpForm.Reply(form, answer.ChoiceId == ForSession ? answer with { ChoiceId = "accept" } : answer);
            if (answer.ChoiceId == ForSession) reply["_meta"] = new JsonObject { ["persist"] = "session" };
            return _peer.ReplyAsync(request.Id, reply);
        }
        if (request.Method.EndsWith("requestUserInput", StringComparison.Ordinal))
            return _peer.ReplyAsync(request.Id, new JsonObject
            {
                ["answers"] = new JsonObject((answer.Answers ?? new Dictionary<string, string>()).Select(a =>
                    KeyValuePair.Create<string, JsonNode?>(a.Key, new JsonObject { ["answers"] = new JsonArray(a.Value) }))),
            });
        if (_permissions.TryRemove(requestId, out var access)) // Nothing granted is a denial.
            return _peer.ReplyAsync(request.Id, new JsonObject
            {
                ["permissions"] = answer.ChoiceId is "accept" or "acceptForSession" ? access : new JsonObject(),
                ["scope"] = answer.ChoiceId == "acceptForSession" ? "session" : "turn",
            });
        _rules.TryRemove(requestId, out var rule);
        if (answer.ChoiceId == "rule" && rule is not null)
            return _peer.ReplyAsync(request.Id, new JsonObject { ["decision"] = new JsonObject { ["acceptWithExecpolicyAmendment"] = new JsonObject { ["execpolicy_amendment"] = rule } } });
        return _peer.ReplyAsync(request.Id, new JsonObject { ["decision"] = answer.ChoiceId ?? "decline" });
    }

    public ValueTask DisposeAsync() => _peer.DisposeAsync();
}
