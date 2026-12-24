using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

/// <summary>Drives `codex app-server`, the protocol behind OpenAI's own Codex clients.</summary>
public sealed class CodexDriver(AppSettings settings) : CliDriver(settings)
{
    public override DriverInfo Info { get; } = new("codex", "Codex", "ChatGPT Plus, Pro or Business", "#10A37F")
    {
        LoginCommand = "codex login",
        InstallHint = "Install it with: npm install -g @openai/codex",
        DocsUrl = "https://developers.openai.com/codex",
        FallbackModels = [new("default", "Default", ["low", "medium", "high"])],
    };

    protected override IReadOnlyList<string> Commands => ["codex"];
    protected override IReadOnlyList<string> ApiKeyVariables => ["OPENAI_API_KEY", "CODEX_API_KEY"];

    static async Task<JsonRpcPeer> ConnectAsync(string file, string cwd, Dictionary<string, string> env, Action<JsonRpcPeer> configure, CancellationToken ct)
    {
        var process = AgentProcess.Create(file, ["app-server"], cwd, env);
        var peer = new JsonRpcPeer(process, versioned: false);
        try
        {
            configure(peer);
            process.Start();
            await peer.RequestAsync("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = "switchyard", ["title"] = "Switchyard", ["version"] = "0.1.0" },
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
        return result.Items("data").Where(m => !m.Flag("hidden")).Select(m => new ModelOption(
            m.Str("model") ?? m.Str("id") ?? "", m.Str("displayName") ?? m.Str("id") ?? "",
            m.Items("supportedReasoningEfforts").Select(e => e.Str("reasoningEffort")).OfType<string>().ToList(),
            m.Str("description"))).Where(m => m.Id.Length > 0).ToList();
    }

    protected override async Task<ProviderStatus> InspectAsync(ProviderStatus status, Dictionary<string, string> env, CancellationToken ct)
    {
        await using var peer = await ConnectAsync(status.ExecutablePath!, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, _ => { }, ct);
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
        var peer = await ConnectAsync(Require(env), options.WorkingDirectory, env, p => session = new CodexSession(p, options, emit), ct);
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

sealed class CodexSession : IAgentSession
{
    readonly JsonRpcPeer _peer;
    readonly SessionOptions _options;
    readonly Action<AgentEvent> _emit;
    readonly ConcurrentDictionary<string, (JsonNode Id, string Method)> _requests = new();
    readonly ConcurrentDictionary<string, JsonNode> _forms = new();
    string _threadId = "";
    volatile string? _turnId;
    volatile bool _stopRequested;

    public CodexSession(JsonRpcPeer peer, SessionOptions options, Action<AgentEvent> emit)
    {
        _peer = peer;
        _options = options;
        _emit = emit;
        peer.OnNotification = OnNotification;
        peer.OnRequest = OnRequest;
        peer.OnExit = reason => emit(new SessionExited(reason));
    }

    string? Model => _options.Model is { Length: > 0 } m and not "default" ? m : null;

    // Read-only plus on-request means Codex asks before every write; workspace-write lets it edit inside the folder.
    (string Approval, string Sandbox) Policy => _options.Mode switch
    {
        PermissionMode.AutoEdit => ("on-request", "workspace-write"),
        PermissionMode.Plan => ("never", "read-only"),
        PermissionMode.FullAccess => ("never", "danger-full-access"),
        _ => ("on-request", "read-only"),
    };

    public async Task StartAsync(CancellationToken ct)
    {
        var parameters = new JsonObject { ["cwd"] = _options.WorkingDirectory, ["approvalPolicy"] = Policy.Approval, ["sandbox"] = Policy.Sandbox };
        if (Model is { } model) parameters["model"] = model;
        if (_options.ResumeId is { } id)
        {
            parameters["threadId"] = id;
            parameters["excludeTurns"] = true;
        }
        var result = await _peer.RequestAsync(_options.ResumeId is null ? "thread/start" : "thread/resume", parameters, TimeSpan.FromSeconds(90), ct);
        _threadId = result.Obj("thread").Str("id") ?? throw new AgentException("Codex did not return a thread id.");
        _emit(new SessionStarted(_threadId));
        try { _emit(new ModelsUpdated(await CodexDriver.ListModelsAsync(_peer, ct))); }
        catch (AgentException) { /* The picker keeps its earlier list. */ }
    }

    public async Task SendAsync(Prompt prompt)
    {
        var input = new JsonArray();
        if (prompt.Text.Length > 0) input.Add(new JsonObject { ["type"] = "text", ["text"] = prompt.Text });
        foreach (var image in prompt.ImagePaths) input.Add(new JsonObject { ["type"] = "localImage", ["path"] = image });
        var parameters = new JsonObject { ["threadId"] = _threadId, ["input"] = input };
        if (Model is { } model) parameters["model"] = model;
        if (_options.Effort is { Length: > 0 } effort) parameters["effort"] = effort;
        _stopRequested = false;
        _turnId = null;
        await _peer.RequestAsync("turn/start", parameters, TimeSpan.FromSeconds(90));
    }

    public async Task InterruptAsync()
    {
        _stopRequested = true;
        if (_turnId is { } turn) await StopAsync(turn); // Otherwise turn/started stops it.
    }

    Task StopAsync(string turn) =>
        _peer.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = _threadId, ["turnId"] = turn }, TimeSpan.FromSeconds(30));

    void OnNotification(string method, JsonObject p)
    {
        if (_threadId.Length > 0 && p.Str("threadId") is { } thread && thread != _threadId) return; // A subagent's thread.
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
            case "thread/tokenUsage/updated" when p.Obj("tokenUsage") is { } usage:
                _emit(new UsageUpdated(new TokenUsage(usage.Obj("last").Long("totalTokens") ?? 0, usage.Long("modelContextWindow"))));
                break;
            case "account/rateLimits/updated" when p.Obj("rateLimits") is { } limits: OnLimits(limits); break;
            case "serverRequest/resolved" when p["requestId"] is { } id:
                if (_requests.TryRemove(id.ToJsonString(), out _)) _emit(new InputWithdrawn(id.ToJsonString()));
                break;
            case "turn/completed":
                _turnId = null;
                var result = p.Obj("turn");
                _emit(result.Str("status") switch
                {
                    "interrupted" => new TurnCompleted(TurnOutcome.Interrupted),
                    "failed" => new TurnCompleted(TurnOutcome.Failed, result.Obj("error").Str("message")),
                    _ => new TurnCompleted(TurnOutcome.Completed),
                });
                break;
        }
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

    void OnItem(JsonObject item, bool done)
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
            case "agentMessage" when done: _emit(new TextCompleted(id, item.Str("text") ?? "")); break;
            case "commandExecution":
                _emit(new ToolUpdated(id, ToolKind.Execute, "Run a command", item.Str("command"), item.Str("aggregatedOutput"), Status: status));
                break;
            case "fileChange":
                var changes = item.Items("changes").ToList();
                _emit(new ToolUpdated(id, ToolKind.Edit, changes.Count == 1 ? $"Edit {Path.GetFileName(changes[0].Str("path"))}" : $"Edit {changes.Count} files",
                    string.Join('\n', changes.Select(c => c.Str("path"))), Diff: string.Join('\n', changes.Select(c => c.Str("diff"))), Status: status));
                break;
            case "mcpToolCall":
                _emit(new ToolUpdated(id, ToolKind.Other, $"{item.Str("server")}: {item.Str("tool")}", item["arguments"]?.ToJsonString(),
                    done ? (item["error"] ?? item["result"])?.ToJsonString() : null, Status: status));
                break;
            case "webSearch": _emit(new ToolUpdated(id, ToolKind.Fetch, $"Search the web for {item.Str("query")}", Status: status)); break;
            case "collabToolCall" or "collabAgentToolCall": _emit(new ToolUpdated(id, ToolKind.Agent, "Subagent", item.Str("prompt"), Status: status)); break;
            case "contextCompaction" when done: _emit(new Notice("The conversation was compacted to free up context.")); break;
        }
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
                _emit(new InputRequested(new InputRequest(key, p.Str("reason") ?? "Run a command", p.Str("command"), null, choices, [])));
                break;
            case "item/fileChange/requestApproval":
                _requests[key] = (id, method);
                _emit(new InputRequested(new InputRequest(key, p.Str("reason") ?? "Apply file changes", p.Str("grantRoot"), null, choices, [])));
                break;
            case "item/tool/requestUserInput" or "tool/requestUserInput":
                _requests[key] = (id, method);
                _emit(new InputRequested(new InputRequest(key, "Codex has a question", null, null, [],
                    p.Items("questions").Select(q => new Question(q.Str("id") ?? "", q.Str("header") ?? "", q.Str("question") ?? "",
                        q.Items("options").Select(o => new QuestionOption(o.Str("label") ?? "", o.Str("description"))).ToList(), false)).ToList())));
                break;
            case "mcpServer/elicitation/request":
                var server = p.Str("serverName") ?? "An MCP server";
                if (McpForm.Questions(p["requestedSchema"]) is not { } questions)
                {
                    _ = _peer.ReplyAsync(id, new JsonObject { ["action"] = "decline", ["content"] = null });
                    _emit(new Notice($"{server} asked for something Switchyard cannot show, so it was declined. {p.Str("message")} {p.Str("url")}".TrimEnd()));
                    break;
                }
                _requests[key] = (id, method);
                _forms[key] = p["requestedSchema"]!.DeepClone();
                _emit(new InputRequested(new InputRequest(key, $"{server}: {p.Str("message") ?? "needs some details"}", null, null, [], questions)));
                break;
            default:
                _ = _peer.ReplyErrorAsync(id, -32601, $"Switchyard does not support {method}.");
                break;
        }
    }

    public Task AnswerAsync(string requestId, InputAnswer answer)
    {
        if (!_requests.TryRemove(requestId, out var request)) return Task.CompletedTask;
        if (_forms.TryRemove(requestId, out var form))
            return _peer.ReplyAsync(request.Id, answer.Answers is { } filled
                ? new JsonObject { ["action"] = "accept", ["content"] = McpForm.Content(form, filled) }
                : new JsonObject { ["action"] = "decline", ["content"] = null });
        if (request.Method.EndsWith("requestUserInput", StringComparison.Ordinal))
            return _peer.ReplyAsync(request.Id, new JsonObject
            {
                ["answers"] = new JsonObject((answer.Answers ?? new Dictionary<string, string>()).Select(a =>
                    KeyValuePair.Create<string, JsonNode?>(a.Key, new JsonObject { ["answers"] = new JsonArray(a.Value) }))),
            });
        return _peer.ReplyAsync(request.Id, new JsonObject { ["decision"] = answer.ChoiceId ?? "decline" });
    }

    public ValueTask DisposeAsync() => _peer.DisposeAsync();
}
