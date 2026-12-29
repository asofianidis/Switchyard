using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Providers;

public sealed record AcpLaunch(IReadOnlyList<string> Commands, IReadOnlyList<string> Arguments, string? AuthMethod, IReadOnlyList<string> ApiKeyVariables)
{
    /// <summary>The agent can tell its models before a conversation starts, when it says hello.</summary>
    public bool ListsModels { get; init; }

    /// <summary>What the vendor takes as "_meta" of a new session, to leave out what one question has no use for.</summary>
    public Func<JsonObject>? ForOneQuestion { get; init; }
}

/// <summary>
/// Drives any agent that speaks the Agent Client Protocol. It follows the specification and holds
/// no per-vendor branches: how vendors differ is all in <see cref="AcpLaunch"/>.
/// </summary>
public sealed class AcpDriver(DriverInfo info, AcpLaunch launch, AppSettings settings) : CliDriver(settings)
{
    public override DriverInfo Info => info;
    protected override IReadOnlyList<string> Commands => launch.Commands;
    protected override IReadOnlyList<string> ApiKeyVariables => launch.ApiKeyVariables;

    public override async Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        var process = AgentProcess.Create((await RequireAsync(env)).File, launch.Arguments, options.WorkingDirectory, env);
        var session = new AcpSession(process, options, info, launch, emit);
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
        await using var session = new AcpSession(AgentProcess.Create((await RequireAsync(env)).File, launch.Arguments, folder, env), new SessionOptions(folder, null, null, PermissionMode.Ask, null), info, launch, emit);
        return await question(session);
    }

    protected override async Task<ProviderStatus> InspectAsync(ProviderStatus status, Tool tool, Dictionary<string, string> env, CancellationToken ct)
    {
        if (!launch.ListsModels) return status;
        var folder = Path.GetTempPath();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await using var session = new AcpSession(AgentProcess.Create(tool.File, launch.Arguments, folder, env), new SessionOptions(folder, null, null, PermissionMode.Ask, null), info, launch, _ => { });
            return status with { Models = await session.ListModelsAsync(limit.Token) };
        }
        catch (RpcException e) when (e.Code == AcpSession.AuthRequired) { return status with { Auth = AuthState.SignedOut }; }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.Write($"{info.Name} did not list its models: {e.Message}"); // A conversation can still tell them.
            return status;
        }
    }

    public override Task<IReadOnlyList<PastSession>> ListSessionsAsync(string folder, CancellationToken ct = default) => AskAsync(folder, _ => { }, s => s.ListAsync(ct));
    public override Task ReplayAsync(string folder, string sessionId, Action<AgentEvent> emit, CancellationToken ct = default) => AskAsync(folder, emit, s => s.ReplayAsync(sessionId, ct));

    internal static string ImageType(string path) => MimeType(path);
}

sealed partial class AcpSession : IAgentSession
{
    internal const int AuthRequired = -32000;

    readonly AgentProcess _process;
    readonly JsonRpcPeer _peer;
    readonly SessionOptions _options;
    readonly DriverInfo _info;
    readonly AcpLaunch _launch;
    readonly Action<AgentEvent> _emit;
    readonly ConcurrentDictionary<string, JsonNode> _permissions = new();
    /// <summary>Questions of the agent, each with the form it wants filled in. Null stands for a page to open.</summary>
    readonly ConcurrentDictionary<string, (JsonNode Id, JsonNode? Form)> _questions = new();
    /// <summary>Someone is there to answer. Not so when the agent is only asked for its models or its earlier conversations.</summary>
    bool _attended;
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

    public AcpSession(AgentProcess process, SessionOptions options, DriverInfo info, AcpLaunch launch, Action<AgentEvent> emit)
    {
        _process = process;
        _peer = new JsonRpcPeer(process, versioned: true);
        _options = options;
        _mode = options.Mode;
        _info = info;
        _launch = launch;
        _emit = emit;
        _peer.OnNotification = (method, p) => 
        {
            if (method == "session/update") OnUpdate(p.Obj("update") ?? []);
            else if (method == "$/cancel_request" && p["requestId"] is { } id) Withdraw(id.ToJsonString());
        };
        _peer.OnRequest = OnRequest;
        _peer.OnExit = reason => emit(new SessionExited(reason));
        process.OnPlainText = line => { if (Url().Match(line) is { Success: true } url) emit(new Notice($"{info.Name} printed a link: {url.Value}")); };
    }

    [GeneratedRegex(@"https://\S+")]
    private static partial Regex Url();

    async Task<JsonNode?> GreetAsync(CancellationToken ct)
    {
        _process.Start();
        var client = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false };
        if (_attended) client["elicitation"] = new JsonObject { ["form"] = new JsonObject(), ["url"] = new JsonObject() };
        return await _peer.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = client,
            ["clientInfo"] = new JsonObject { ["name"] = "switchyard", ["title"] = "Switchyard", ["version"] = Updates.Current.ToString() },
        }, TimeSpan.FromSeconds(45), ct);
    }

    async Task<JsonObject?> ConnectAsync(CancellationToken ct)
    {
        var hello = await GreetAsync(ct);
        var capabilities = hello.Obj("agentCapabilities");
        _images = capabilities.Obj("promptCapabilities").Flag("image");

        // Our vendors' methods reuse the login already stored by their CLI.
        if (_launch.AuthMethod is { } authMethod && hello.Items("authMethods").Any(m => m.Str("id") == authMethod))
        {
            try { await _peer.RequestAsync("authenticate", new JsonObject { ["methodId"] = authMethod }, TimeSpan.FromMinutes(3), ct); }
            catch (RpcException e) { throw SignInNeeded(e.Message); }
        }
        return capabilities;
    }

    /// <summary>The models, without a conversation or a sign-in: that could open a browser. Null when the agent does not tell.</summary>
    public async Task<IReadOnlyList<ModelOption>?> ListModelsAsync(CancellationToken ct)
    {
        var state = (await GreetAsync(ct)).Obj("_meta").Obj("modelState");
        var models = ReadModels(state, []);
        return models.Count > 0 ? WithDefault(models, state.Str("currentModelId")) : null;
    }

    /// <summary>Some agents give each model its own effort levels. For the others, those of the session count.</summary>
    static List<ModelOption> ReadModels(JsonObject? state, List<string> efforts, string? effort = null) =>
        [.. state.Items("availableModels").Where(m => m.Str("modelId") is { Length: > 0 }).Select(m => new ModelOption(m.Str("modelId")!, m.Str("name") ?? m.Str("modelId")!,
            m.Obj("_meta")?["reasoningEfforts"] is JsonArray ? ModelOption.InOrder(m.Obj("_meta").Items("reasoningEfforts").Select(LevelOf).OfType<string>()) : efforts, m.Str("description"))
        {
            // The first is what the user set up, the second what the vendor recommends.
            DefaultEffort = m.Obj("_meta").Str("reasoningEffort") ?? LevelOf(m.Obj("_meta").Items("reasoningEfforts").FirstOrDefault(e => e.Flag("default"))) ?? effort,
        })];

    static string? LevelOf(JsonObject? effort) => effort.Str("value") ?? effort.Str("id");

    /// <summary>"Default" is whatever the agent would use, so it takes the effort levels of that model.</summary>
    static List<ModelOption> WithDefault(List<ModelOption> models, string? current) =>
        models.All(m => m.Id != "default") && models.Find(m => m.Id == current) is { } used ? [new ModelOption("default", "Default", used.Efforts, used.Name) { DefaultEffort = used.DefaultEffort }, .. models] : models;

    static IEnumerable<JsonObject> Values(JsonObject? option) => option.Items("options").SelectMany(o => o.ContainsKey("options") ? o.Items("options") : [o]);
    static List<string> Levels(JsonObject? option) => ModelOption.InOrder(Values(option).Select(v => v.Str("value")).OfType<string>());

    /// <summary>Next to the levels there can be a switch that turns thinking on or off. It counts for models that have only that.</summary>
    static JsonObject? EffortOption(JsonNode? holder)
    {
        var options = holder.Items("configOptions").Where(o => o.Str("category") == "thought_level" && Levels(o).Count > 0).ToList();
        return options.Find(o => Levels(o).Any(v => v is not ("true" or "false"))) ?? options.FirstOrDefault();
    }

    public async Task StartAsync(CancellationToken ct)
    {
        _attended = !_options.OneQuestion;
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
        var servers = new JsonArray();
        if (_options.Tools is { } tools)
            servers.Add(new JsonObject
            {
                ["name"] = AgentTools.Server, ["command"] = tools.Command, ["args"] = new JsonArray([.. tools.Arguments.Select(a => (JsonNode)a)]),
                ["env"] = new JsonArray([.. tools.Environment.Select(e => new JsonObject { ["name"] = e.Key, ["value"] = e.Value })]),
            });
        var parameters = new JsonObject { ["cwd"] = _options.WorkingDirectory, ["mcpServers"] = servers };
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
        if (_options.OneQuestion && _launch.ForOneQuestion is { } brief) parameters["_meta"] = brief();
        var result = await _peer.RequestAsync("session/new", parameters, TimeSpan.FromMinutes(2), ct);
        _sessionId = result.Str("sessionId") ?? throw new AgentException($"{_info.Name} did not return a session id.");
        return result;
    }

    /// <summary>Applies the model, effort and mode, using only what this agent says it offers.</summary>
    async Task ConfigureAsync(JsonNode? session, CancellationToken ct)
    {
        var options = session.Items("configOptions").ToList();
        JsonObject? Category(string category) => options.FirstOrDefault(o => o.Str("category") == category);
        var effort = EffortOption(session);
        var model = Category("model");
        var state = session.Obj("models");
        var current = model.Str("currentValue") ?? state.Str("currentModelId");
        List<ModelOption> models = [.. Values(model).Where(v => v.Str("value") is { Length: > 0 }).Select(v => new ModelOption(v.Str("value")!, v.Str("name") ?? v.Str("value")!, Levels(effort), v.Str("description")) { DefaultEffort = effort.Str("currentValue") })];
        // Both forms can be there, and only this one can tell the effort levels of each model.
        var detailed = ReadModels(state, Levels(effort), effort.Str("currentValue"));
        if (models.Count == 0) models = detailed;
        else models = [.. models.Select(m => detailed.Find(d => d.Id == m.Id) is { } d ? m with { Efforts = d.Efforts, DefaultEffort = d.DefaultEffort } : m)];
        if (models.Count > 0) _emit(new ModelsUpdated(WithDefault(models, current)));

        // An agent that lists a "default" itself has to be told: it may have kept the model of an earlier conversation.
        var wanted = _options.Model is { Length: > 0 } chosen ? chosen : "default";
        if (wanted != current && models.Any(m => m.Id == wanted))
        {
            if (model is not null)
            {
                var changed = await SetOptionAsync(model, wanted, ct);
                if (changed.Items("configOptions").Any()) effort = EffortOption(changed); // Each model has its own levels.
            }
            else await SetModelAsync(wanted, null, ct);
            current = wanted;
        }
        if (_options.Effort is { Length: > 0 } level)
        {
            if (Levels(effort).Contains(level)) await SetOptionAsync(effort!, level, ct);
            else if (state is not null && current is not null && detailed.Find(m => m.Id == current)?.Efforts.Contains(level) == true) await SetModelAsync(current, level, ct);
        }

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

    Task SetModelAsync(string id, string? effort, CancellationToken ct)
    {
        var parameters = new JsonObject { ["sessionId"] = _sessionId, ["modelId"] = id };
        if (effort is not null) parameters["_meta"] = new JsonObject { ["reasoningEffort"] = effort };
        return _peer.RequestAsync("session/set_model", parameters, TimeSpan.FromSeconds(30), ct);
    }

    Task<JsonNode?> SetOptionAsync(JsonObject option, string value, CancellationToken ct) => _peer.RequestAsync("session/set_config_option",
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
        foreach (var id in _questions.Keys)
            if (_questions.TryRemove(id, out var question))
            {
                await _peer.ReplyAsync(question.Id, new JsonObject { ["action"] = "cancel" });
                _emit(new InputWithdrawn(id));
            }
    }

    /// <summary>The agent no longer needs an answer.</summary>
    void Withdraw(string request)
    {
        JsonNode? id = _questions.TryRemove(request, out var question) ? question.Id : _permissions.TryRemove(request, out var permission) ? permission : null;
        if (id is null) return;
        _ = _peer.ReplyErrorAsync(id, -32800, "Request cancelled");
        _emit(new InputWithdrawn(request));
    }

    public Task AnswerAsync(string requestId, InputAnswer answer)
    {
        if (_questions.TryRemove(requestId, out var question)) return _peer.ReplyAsync(question.Id, McpForm.Reply(question.Form, answer));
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
        if (method == "elicitation/create" && _attended)
        {
            var (request, message, form) = (id.ToJsonString(), p.Str("message"), p["requestedSchema"]);
            if (McpForm.Request(request, _info.Name, message, form, p.Str("url")) is { } asked)
            {
                _questions[request] = (id, form?.DeepClone());
                _emit(new InputRequested(asked));
            }
            else
            {
                _ = _peer.ReplyAsync(id, McpForm.Reply(null, new InputAnswer()));
                _emit(McpForm.Declined(_info.Name, message, p.Str("url")));
            }
            return;
        }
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
            }) { Images = ToolImage.In(content.Where(c => c.Str("type") == "content").Select(c => c.Obj("content")).OfType<JsonObject>()) };
    }

    public ValueTask DisposeAsync() => _peer.DisposeAsync();
}
