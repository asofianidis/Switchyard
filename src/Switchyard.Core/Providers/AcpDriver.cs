using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Providers;

public sealed record AcpLaunch(IReadOnlyList<string> Commands, IReadOnlyList<string> Arguments, string? AuthMethod, IReadOnlyList<string> ApiKeyVariables);

/// <summary>
/// Drives any agent that speaks the Agent Client Protocol. It follows the specification and holds
/// no per-vendor branches: vendors differ only in their launch line and sign-in method.
/// </summary>
public sealed class AcpDriver(DriverInfo info, AcpLaunch launch, AppSettings settings) : CliDriver(settings)
{
    public override DriverInfo Info => info;
    protected override IReadOnlyList<string> Commands => launch.Commands;
    protected override IReadOnlyList<string> ApiKeyVariables => launch.ApiKeyVariables;

    public override async Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        var process = AgentProcess.Create(Require(env), launch.Arguments, options.WorkingDirectory, env);
        var session = new AcpSession(process, options, info, launch.AuthMethod, emit);
        try
        {
            await session.StartAsync(ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    async Task<T> AskAsync<T>(string folder, Action<AgentEvent> emit, Func<AcpSession, Task<T>> question)
    {
        var env = await EnvironmentAsync();
        await using var session = new AcpSession(AgentProcess.Create(Require(env), launch.Arguments, folder, env), new SessionOptions(folder, null, null, PermissionMode.Ask, null), info, launch.AuthMethod, emit);
        return await question(session);
    }

    public override Task<IReadOnlyList<PastSession>> ListSessionsAsync(string folder, CancellationToken ct = default) => AskAsync(folder, _ => { }, s => s.ListAsync(ct));
    public override Task ReplayAsync(string folder, string sessionId, Action<AgentEvent> emit, CancellationToken ct = default) => AskAsync(folder, emit, s => s.ReplayAsync(sessionId, ct));

    internal static string ImageType(string path) => MimeType(path);
}

sealed partial class AcpSession : IAgentSession
{
    const int AuthRequired = -32000;

    readonly AgentProcess _process;
    readonly JsonRpcPeer _peer;
    readonly SessionOptions _options;
    readonly DriverInfo _info;
    readonly string? _authMethod;
    readonly Action<AgentEvent> _emit;
    readonly ConcurrentDictionary<string, JsonNode> _permissions = new();
    volatile PermissionMode _mode;
    JsonObject? _modeOption;
    List<string> _modes = [];
    volatile string? _currentMode;
    string? _modeBeforePlan;
    volatile bool _ready;
    string _sessionId = "";
    bool _images;
    volatile bool _replaying;
    bool _readingBack;
    /// <summary>Segments restart at zero with each process, and a resumed session keeps its id, so messages need a prefix of their own.</summary>
    readonly string _run = Guid.NewGuid().ToString("n")[..8];
    int _segment;
    char _lastChunk;

    public AcpSession(AgentProcess process, SessionOptions options, DriverInfo info, string? authMethod, Action<AgentEvent> emit)
    {
        _process = process;
        _peer = new JsonRpcPeer(process, versioned: true);
        _options = options;
        _mode = options.Mode;
        _info = info;
        _authMethod = authMethod;
        _emit = emit;
        _peer.OnNotification = (method, p) => { if (method == "session/update") OnUpdate(p.Obj("update") ?? []); };
        _peer.OnRequest = OnRequest;
        _peer.OnExit = reason => emit(new SessionExited(reason));
        process.OnPlainText = line => { if (Url().Match(line) is { Success: true } url) emit(new Notice($"{info.Name} printed a link: {url.Value}")); };
    }

    [GeneratedRegex(@"https://\S+")]
    private static partial Regex Url();

    async Task<JsonObject?> ConnectAsync(CancellationToken ct)
    {
        _process.Start();
        var hello = await _peer.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false },
            ["clientInfo"] = new JsonObject { ["name"] = "switchyard", ["title"] = "Switchyard", ["version"] = Updates.Current.ToString() },
        }, TimeSpan.FromSeconds(45), ct);
        var capabilities = hello.Obj("agentCapabilities");
        _images = capabilities.Obj("promptCapabilities").Flag("image");

        // Our vendors' methods reuse the login already stored by their CLI.
        if (_authMethod is not null && hello.Items("authMethods").Any(m => m.Str("id") == _authMethod))
        {
            try { await _peer.RequestAsync("authenticate", new JsonObject { ["methodId"] = _authMethod }, TimeSpan.FromMinutes(3), ct); }
            catch (RpcException e) { throw SignInNeeded(e.Message); }
        }
        return capabilities;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var capabilities = await ConnectAsync(ct);
        JsonNode? session;
        try { session = await OpenSessionAsync(capabilities, ct); }
        catch (RpcException e) when (e.Code == AuthRequired) { throw SignInNeeded(e.Message); }
        _emit(new SessionStarted(_sessionId));
        await ConfigureAsync(session, ct);
        _ready = true;
    }

    /// <summary>Empty unless the agent can both list its sessions and tell what was said in them.</summary>
    public async Task<IReadOnlyList<PastSession>> ListAsync(CancellationToken ct)
    {
        var capabilities = await ConnectAsync(ct);
        if (capabilities.Obj("sessionCapabilities")?.ContainsKey("list") != true || !capabilities.Flag("loadSession")) return [];
        var found = new List<PastSession>();
        string? cursor = null;
        do
        {
            var parameters = new JsonObject { ["cwd"] = _options.WorkingDirectory };
            if (cursor is not null) parameters["cursor"] = cursor;
            var page = await _peer.RequestAsync("session/list", parameters, TimeSpan.FromSeconds(30), ct);
            found.AddRange(page.Items("sessions").Where(s => s.Str("sessionId") is not null).Select(s => new PastSession(s.Str("sessionId")!, s.Str("title") is { Length: > 0 } title ? title : "Conversation",
                DateTimeOffset.TryParse(s.Str("updatedAt"), out var at) ? at : DateTimeOffset.MinValue)));
            cursor = page.Str("nextCursor") is { } next && next != cursor ? next : null;
        } while (cursor is not null && found.Count < 50);
        return [.. found.OrderByDescending(s => s.At).Take(50)];
    }

    public async Task<bool> ReplayAsync(string id, CancellationToken ct)
    {
        await ConnectAsync(ct);
        _sessionId = id;
        _readingBack = true;
        await _peer.RequestAsync("session/load", new JsonObject { ["cwd"] = _options.WorkingDirectory, ["mcpServers"] = new JsonArray(), ["sessionId"] = id }, TimeSpan.FromMinutes(2), ct);
        return true;
    }

    AgentException SignInNeeded(string reason) =>
        new($"{_info.Name} needs you to sign in{(_info.LoginCommand is null ? "" : $". Run `{_info.LoginCommand}` in a terminal")}. ({reason})");

    async Task<JsonNode?> OpenSessionAsync(JsonObject? capabilities, CancellationToken ct)
    {
        var parameters = new JsonObject { ["cwd"] = _options.WorkingDirectory, ["mcpServers"] = new JsonArray() };
        if (_options.ResumeId is { } id)
        {
            var method = capabilities.Obj("sessionCapabilities")?.ContainsKey("resume") == true ? "session/resume"
                : capabilities.Flag("loadSession") ? "session/load"
                : throw new AgentException($"{_info.Name} cannot resume sessions.");
            parameters["sessionId"] = _sessionId = id;
            _replaying = true; // session/load sends the whole history again.
            try { return await _peer.RequestAsync(method, parameters, TimeSpan.FromMinutes(2), ct); }
            finally { _replaying = false; }
        }
        var result = await _peer.RequestAsync("session/new", parameters, TimeSpan.FromMinutes(2), ct);
        _sessionId = result.Str("sessionId") ?? throw new AgentException($"{_info.Name} did not return a session id.");
        return result;
    }

    /// <summary>Applies the model, effort and mode, using only what this agent says it offers.</summary>
    async Task ConfigureAsync(JsonNode? session, CancellationToken ct)
    {
        var options = session.Items("configOptions").ToList();
        JsonObject? Category(string category) => options.FirstOrDefault(o => o.Str("category") == category);
        static IEnumerable<JsonObject> Values(JsonObject? option) => option.Items("options").SelectMany(o => o.ContainsKey("options") ? o.Items("options") : [o]);

        var effort = Category("thought_level");
        var efforts = Values(effort).Select(v => v.Str("value")).OfType<string>().ToList();
        var model = Category("model");
        var models = Values(model).Select(v => new ModelOption(v.Str("value") ?? "", v.Str("name") ?? "", efforts, v.Str("description"))).ToList();
        if (models.Count == 0)
            models = session.Obj("models").Items("availableModels").Select(m => new ModelOption(m.Str("modelId") ?? "", m.Str("name") ?? "", efforts, m.Str("description"))).ToList();
        if (models.Count > 0) _emit(new ModelsUpdated(models));

        if (_options.Model is { Length: > 0 } wanted and not "default" && models.Any(m => m.Id == wanted))
        {
            if (model is not null) await SetOptionAsync(model, wanted, ct);
            else await _peer.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = _sessionId, ["modelId"] = wanted }, TimeSpan.FromSeconds(30), ct);
        }
        if (_options.Effort is { Length: > 0 } level && efforts.Contains(level)) await SetOptionAsync(effort!, level, ct);

        _modeOption = Category("mode");
        _modes = Values(_modeOption).Select(v => v.Str("value")).OfType<string>().ToList();
        if (_modes.Count == 0)
        {
            _modeOption = null;
            _modes = session.Obj("modes").Items("availableModes").Select(m => m.Str("id")).OfType<string>().ToList();
        }
        _currentMode = _modeOption.Str("currentValue") ?? session.Obj("modes").Str("currentModeId") ?? _currentMode;
        await ApplyPlanAsync(_mode == PermissionMode.Plan, ct);
    }

    static bool IsPlan(string? id) => IsMode(id, "plan");
    static bool IsMode(string? id, string name) => id is not null && (id.Equals(name, StringComparison.OrdinalIgnoreCase) || id.EndsWith("#" + name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Plan is the only mode the agent itself has to know about. A resumed session can still be in it.</summary>
    async Task ApplyPlanAsync(bool plan, CancellationToken ct = default)
    {
        if (IsPlan(_currentMode) == plan) return;
        string target;
        if (plan)
        {
            target = _modes.FirstOrDefault(IsPlan) ?? throw new AgentException($"{_info.Name} does not offer a plan mode. Choose another permission mode.");
            _modeBeforePlan = _currentMode;
        }
        else
        {
            // Only well-known working modes: guessing could land in one that skips approvals.
            target = _modeBeforePlan ?? ((string[])["default", "agent", "code", "build"]).Select(name => _modes.FirstOrDefault(m => IsMode(m, name))).FirstOrDefault(m => m is not null)
                ?? throw new AgentException($"{_info.Name} could not leave its plan mode.");
        }
        if (_modeOption is not null) await SetOptionAsync(_modeOption, target, ct);
        else await _peer.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = _sessionId, ["modeId"] = target }, TimeSpan.FromSeconds(30), ct);
        _currentMode = target;
    }

    public async Task<bool> SetModeAsync(PermissionMode mode)
    {
        var before = _mode;
        _mode = mode; // The other modes are answered here, in OnRequest, so they apply at once.
        try { await ApplyPlanAsync(mode == PermissionMode.Plan); }
        catch { _mode = before; throw; }
        return true;
    }

    void OnAgentMode(string? id)
    {
        if (id is null) return;
        _currentMode = id;
        if (!_ready || IsPlan(id) == (_mode == PermissionMode.Plan)) return;
        _mode = IsPlan(id) ? PermissionMode.Plan : PermissionMode.Ask;
        _emit(new ModeChanged(_mode));
    }

    Task SetOptionAsync(JsonObject option, string value, CancellationToken ct) => _peer.RequestAsync("session/set_config_option",
        new JsonObject { ["sessionId"] = _sessionId, ["configId"] = option.Str("id"), ["value"] = value }, TimeSpan.FromSeconds(30), ct);

    public Task SendAsync(Prompt prompt)
    {
        var content = new JsonArray();
        if (prompt.Text.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = prompt.Text });
        foreach (var image in prompt.ImagePaths)
            content.Add(_images
                ? new JsonObject { ["type"] = "image", ["mimeType"] = AcpDriver.ImageType(image), ["data"] = Convert.ToBase64String(File.ReadAllBytes(image)) }
                : new JsonObject { ["type"] = "text", ["text"] = $"Attached image: {image}" });
        _segment++;
        _ = RunTurnAsync(content);
        return Task.CompletedTask;
    }

    async Task RunTurnAsync(JsonArray content)
    {
        try
        {
            // The response to session/prompt is the end of the turn.
            var result = await _peer.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = _sessionId, ["prompt"] = content });
            _emit(result.Str("stopReason") switch
            {
                "cancelled" => new TurnCompleted(TurnOutcome.Interrupted),
                "refusal" => new TurnCompleted(TurnOutcome.Failed, "The agent refused to continue."),
                "max_tokens" => new TurnCompleted(TurnOutcome.Failed, "The agent reached its output limit."),
                "max_turn_requests" => new TurnCompleted(TurnOutcome.Failed, "The agent reached its step limit for one turn."),
                _ => new TurnCompleted(TurnOutcome.Completed),
            });
        }
        catch (RpcException e) { _emit(new TurnCompleted(TurnOutcome.Failed, e.Message)); }
        catch (AgentException) { /* The process ended, and SessionExited reports it. */ }
    }

    public async Task InterruptAsync()
    {
        await _peer.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = _sessionId });
        foreach (var id in _permissions.Keys)
        {
            await AnswerAsync(id, new InputAnswer()); // The specification requires "cancelled" for these.
            _emit(new InputWithdrawn(id));
        }
    }

    public Task AnswerAsync(string requestId, InputAnswer answer)
    {
        if (!_permissions.TryRemove(requestId, out var id)) return Task.CompletedTask;
        return _peer.ReplyAsync(id, new JsonObject
        {
            ["outcome"] = answer.ChoiceId is { } choice
                ? new JsonObject { ["outcome"] = "selected", ["optionId"] = choice }
                : new JsonObject { ["outcome"] = "cancelled" },
        });
    }

    void OnRequest(string method, JsonObject p, JsonNode id)
    {
        if (method != "session/request_permission")
        {
            _ = _peer.ReplyErrorAsync(id, -32601, "Method not found");
            return;
        }
        var call = p.Obj("toolCall") ?? [];
        var options = p.Items("options").Select(o => new InputChoice(o.Str("optionId") ?? "", o.Str("name") ?? "", o.Str("kind") switch
        {
            "allow_once" => ChoiceKind.Allow,
            "allow_always" => ChoiceKind.AllowAlways,
            _ => ChoiceKind.Deny,
        })).ToList();

        // ACP has no permission levels, so the client answers for the user in the modes that allow it.
        var automatic = _mode == PermissionMode.FullAccess || (_mode == PermissionMode.AutoEdit && call.Str("kind") == "edit" && InsideWorkspace(call));
        if (automatic && options.FirstOrDefault(o => o.Kind == ChoiceKind.Allow) is { } allow)
        {
            _ = _peer.ReplyAsync(id, new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = allow.Id } });
            return;
        }
        var key = id.ToJsonString();
        _permissions[key] = id;
        var tool = Tool(call);
        _emit(new InputRequested(new InputRequest(key, tool.Title ?? "The agent asks for permission", tool.Detail, tool.Diff, options, [])));
    }

    bool InsideWorkspace(JsonObject call)
    {
        var paths = call.Items("locations").Concat(call.Items("content").Where(c => c.Str("type") == "diff")).Select(l => l.Str("path")).OfType<string>().ToList();
        var root = Path.GetFullPath(_options.WorkingDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return paths.Count > 0 && paths.All(p => Path.GetFullPath(p, root).StartsWith(root, StringComparison.Ordinal));
    }

    void OnUpdate(JsonObject update)
    {
        var kind = update.Str("sessionUpdate");
        if (kind == "session_info_update" && update.Str("title") is { Length: > 0 } title) { _emit(new TitleSuggested(title)); return; }
        if (kind == "current_mode_update") OnAgentMode(update.Str("currentModeId"));
        else if (kind == "config_option_update") OnAgentMode(update.Items("configOptions").FirstOrDefault(o => o.Str("category") == "mode").Str("currentValue"));
        else if (kind == "available_commands_update")
            _emit(new CommandsUpdated(update.Items("availableCommands").Where(c => c.Str("name") is not null).Select(c => new AgentCommand(c.Str("name")!.TrimStart('/'), c.Str("description"))).ToList()));
        if (_replaying) return;
        switch (kind)
        {
            case "user_message_chunk" when _readingBack:
                if (_lastChunk != 'u') { _segment++; _lastChunk = 'u'; }
                _emit(new UserText($"{_run}:{_segment}:u", update.Obj("content").Str("text") ?? ""));
                break;
            case "agent_message_chunk" or "agent_thought_chunk":
                // Chunks carry no required id, so a run of the same kind is one message.
                if (_lastChunk != kind[6]) { _segment++; _lastChunk = kind[6]; }
                var text = update.Obj("content").Str("text") ?? "";
                _emit(kind == "agent_message_chunk" ? new TextDelta($"{_run}:{_segment}:m", text) : new ReasoningDelta($"{_run}:{_segment}:t", text));
                break;
            case "tool_call" or "tool_call_update":
                if (kind == "tool_call") _lastChunk = default;
                _emit(Tool(update));
                break;
            case "plan":
                _emit(new PlanUpdated(update.Items("entries").Select(e => new PlanStep(e.Str("content") ?? "",
                    e.Str("status") switch { "completed" => StepStatus.Completed, "in_progress" => StepStatus.InProgress, _ => StepStatus.Pending })).ToList()));
                break;
            case "usage_update":
                _emit(new UsageUpdated(new TokenUsage(update.Long("used") ?? 0, update.Long("size"))));
                break;
        }
    }

    static ToolUpdated Tool(JsonObject call)
    {
        var content = call.Items("content").ToList();
        var diffs = content.Where(c => c.Str("type") == "diff").Select(c => TextDiff.FromReplacement(c.Str("oldText") ?? "", c.Str("newText") ?? "")).ToList();
        var output = content.Where(c => c.Str("type") == "content").Select(c => c.Obj("content").Str("text")).OfType<string>().ToList();
        var input = call.Obj("rawInput");
        return new ToolUpdated(call.Str("toolCallId") ?? "",
            call.Str("kind") switch
            {
                "read" => ToolKind.Read,
                "edit" or "delete" or "move" => ToolKind.Edit,
                "execute" => ToolKind.Execute,
                "search" => ToolKind.Search,
                "fetch" => ToolKind.Fetch,
                null => null,
                _ => ToolKind.Other,
            },
            call.Str("title"),
            input.Str("command") ?? call.Items("locations").Select(l => l.Str("path")).FirstOrDefault(),
            output.Count > 0 ? string.Join('\n', output) : null,
            diffs.Count > 0 ? string.Join('\n', diffs) : null,
            call.Str("status") switch
            {
                "completed" => ToolStatus.Completed,
                "failed" => ToolStatus.Failed,
                "pending" or "in_progress" => ToolStatus.Running,
                _ => null,
            });
    }

    public ValueTask DisposeAsync() => _peer.DisposeAsync();
}
