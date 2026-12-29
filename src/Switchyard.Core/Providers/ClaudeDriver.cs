using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Providers;

/// <summary>Drives the user's own, unmodified Claude Code through its streaming JSON protocol.</summary>
public sealed class ClaudeDriver(AppSettings settings, ProviderInstance? instance = null) : CliDriver(settings, instance)
{
    static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];

    public override DriverInfo Info { get; } = Describe(new DriverInfo("claude", "Claude", "Claude Pro or Max", "#D97757")
    {
        LoginCommand = "claude auth login",
        InstallHint = "Install Claude Code from https://code.claude.com, then sign in.",
        DocsUrl = "https://code.claude.com/docs/en/setup",
        HasAuto = true,
        ToolPatience = TimeSpan.FromMinutes(10),
        FallbackModels = [new("default", "Default", Efforts), new("opus", "Opus", Efforts), new("sonnet", "Sonnet", Efforts), new("haiku", "Haiku", Efforts)],
        Unlisted = id => Describe(id, null),
    }, instance);

    protected override IReadOnlyList<string> Commands => ["claude"];
    protected override IReadOnlyList<string> ApiKeyVariables =>
    [
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN",
        // These send usage to a cloud account instead of the plan.
        "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_MANTLE", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY",
        "CLAUDE_CODE_USE_ANTHROPIC_AWS", "CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD",
    ];

    protected override IReadOnlyList<string> AwsVariables => ["CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_MANTLE", "CLAUDE_CODE_USE_ANTHROPIC_AWS"];

    protected override async Task<ProviderStatus> InspectAsync(ProviderStatus status, Tool tool, Dictionary<string, string> env, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(tool.File, tool.With("auth", "status"), baseEnv: env, timeout: TimeSpan.FromSeconds(15), ct: ct);
        try
        {
            var auth = JsonNode.Parse(result.Output);
            if (!auth.Flag("loggedIn")) return status with { Auth = AuthState.SignedOut };
            var plan = auth.Str("subscriptionType");
            status = status with { Auth = AuthState.SignedIn, Account = plan is null ? CloudOf(auth.Str("apiProvider")) ?? auth.Str("authMethod") : $"{char.ToUpperInvariant(plan[0])}{plan[1..]} plan" };
        }
        catch (JsonException) { } // Older versions have no JSON status.
        return status with { Models = await ListModelsAsync(tool, env, ct) };
    }

    static string? CloudOf(string? provider) => provider switch { "bedrock" => "Amazon Bedrock", "vertex" => "Google Vertex AI", "foundry" => "Microsoft Foundry", _ => null };

    /// <summary>Leaves out hooks, unless the user's own command names settings: only one such option counts, and theirs can hold the account.</summary>
    static string[] WithoutHooks(Tool tool) => tool.Text?.Contains("--settings", StringComparison.Ordinal) == true ? [] : ["--settings", """{"disableAllHooks":true}"""];

    /// <summary>The user's CLAUDE.md is still sent, as it can say how to write commits. A script with instructions of its own keeps them.</summary>
    static string[] AsWriter(Tool tool) => tool.Text?.Contains("--system-prompt", StringComparison.Ordinal) == true ? [] : ["--system-prompt", SessionOptions.WriterInstructions];

    /// <summary>Asks for the models without starting a conversation, so hooks and MCP servers are left out. Null when there is no answer.</summary>
    static async Task<IReadOnlyList<ModelOption>?> ListModelsAsync(Tool tool, Dictionary<string, string> env, CancellationToken ct)
    {
        IReadOnlyList<ModelOption>? found = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var process = AgentProcess.Create(tool.File, tool.With(["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                "--strict-mcp-config", .. WithoutHooks(tool)]), Path.GetTempPath(), env);
            await using var session = new ClaudeSession(process, e => { if (e is ModelsUpdated m) found = m.Models; }, env);
            await session.InitializeAsync(limit.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { Log.Write($"Claude Code did not list its models: {e.Message}"); }
        return found;
    }

    /// <summary>"claude-opus-5-6" as "Opus 5.6", or null when the ID has another form.</summary>
    internal static string? VersionOf(string? id) =>
        id is not null && Regex.Match(id, @"^claude-([a-z]+)-(\d{1,2})(?:-(\d{1,2}))?(?:-\d{8})?(?:\[\w+\])?$") is { Success: true } m
            ? $"{char.ToUpperInvariant(m.Groups[1].Value[0])}{m.Groups[1].Value[1..]} {m.Groups[2].Value}{(m.Groups[3].Success ? "." + m.Groups[3].Value : "")}" : null;

    /// <summary>Models that Claude Code runs when asked, but leaves out of its list.</summary>
    static readonly ModelOption[] Unlisted = [new("claude-sonnet-4-6", "Sonnet 4.6", ["low", "medium", "high", "max"], null, "Sonnet 4.6", true)];

    internal static List<ModelOption> ReadModels(IEnumerable<JsonNode> reported)
    {
        var models = reported.Where(m => m.Str("value") is not null).Select(ReadModel).ToList();
        // Only next to other older models with such IDs: cloud accounts name theirs differently.
        if (models.Any(m => m.Older && m.Id.StartsWith("claude-", StringComparison.Ordinal))) models.AddRange(Unlisted.Where(u => models.All(m => m.Version != u.Version)));
        return models;
    }

    /// <summary>A model that Claude Code does not list. It ignores an effort level that the model does not have.</summary>
    static ModelOption Describe(string id, string? about)
    {
        var version = id.EndsWith(']') ? null : VersionOf(id); // "[1m]" is another choice than the same model without it.
        return new ModelOption(id, version ?? id, Efforts, about, version);
    }

    /// <summary>Adds the models that the user's own settings name, as Claude Code lists only its own.</summary>
    internal static void AddConfigured(List<ModelOption> models, IEnumerable<string?> configured)
    {
        foreach (var id in configured)
        {
            if (string.IsNullOrWhiteSpace(id) || models.Any(m => m.Id == id)) continue;
            var option = Describe(id, "From your Claude Code settings");
            if (option.Version is null || models.All(m => m.Id == "default" || m.Version != option.Version)) models.Add(option);
        }
    }

    static ModelOption ReadModel(JsonNode model)
    {
        var id = model.Str("value")!;
        var (name, version) = (model.Str("displayName") ?? id, VersionOf(model.Str("resolvedModel") ?? id));
        // Some versions of Claude Code say only "Opus".
        if (id != "default" && version is not null && !name.Any(char.IsDigit)) name = version;
        return new ModelOption(id, name, ModelOption.InOrder((model["supportedEffortLevels"] as JsonArray)?.Select(e => e!.GetValue<string>()) ?? []), model.Str("description"), version, model.Flag("overflow"));
    }

    public override Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default) => StartAsync(options, emit, false, ct);

    /// <param name="onlyAsks">Nothing is sent to the model, so there is nothing that it could do.</param>
    async Task<IAgentSession> StartAsync(SessionOptions options, Action<AgentEvent> emit, bool onlyAsks, CancellationToken ct)
    {
        var env = await EnvironmentAsync();
        var tool = await RequireAsync(env);
        // Taken out of aliases and functions already. A script runs as it is.
        if (!onlyAsks && options is { OneQuestion: false, Mode: not PermissionMode.FullAccess } && InstanceFinder.HasBypass(tool.Text))
            throw new AgentException($"The script {Instance?.Command} starts Claude Code with --dangerously-skip-permissions, so it would never ask you. Take that option out of the script, or choose Full access for this thread.");
        List<string> args =
        [
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--permission-prompt-tool", "stdio",
            "--permission-mode", ModeName(options.Mode),
            // Always named: without it, a model in the user's Claude Code settings would run instead of the default that the picker shows.
            "--model", options.Model is { Length: > 0 } model ? model : "default",
        ];
        if (options.Effort is { Length: > 0 } effort) args.AddRange(["--effort", effort]);
        if (options.ResumeId is { } resume) args.AddRange(["--resume", resume]);
        if (options.Tools is { } tools)
        {
            var server = new JsonObject
            {
                ["type"] = "stdio", ["command"] = tools.Command, ["args"] = new JsonArray([.. tools.Arguments.Select(a => (JsonNode)a)]),
                ["env"] = new JsonObject(tools.Environment.Select(e => KeyValuePair.Create<string, JsonNode?>(e.Key, e.Value))), ["timeout"] = (long)AgentTools.Timeout.TotalMilliseconds,
            };
            args.AddRange(["--mcp-config", new JsonObject { ["mcpServers"] = new JsonObject { [AgentTools.Server] = server } }.ToJsonString(),
                "--allowedTools", string.Join(',', AgentTools.Harmless.Select(t => $"mcp__{AgentTools.Server}__{t}"))]);
        }
        if (options.OneQuestion) args.AddRange(["--no-session-persistence", "--strict-mcp-config", "--tools", "", .. WithoutHooks(tool), .. AsWriter(tool)]);

        var process = AgentProcess.Create(tool.File, tool.With(args), options.WorkingDirectory, env);
        var session = new ClaudeSession(process, emit, env) { Mode = options.Mode, MustAsk = !onlyAsks && options is { OneQuestion: false, Mode: not PermissionMode.FullAccess } };
        try
        {
            await session.InitializeAsync(ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public override async Task<IReadOnlyList<AgentCommand>?> ListCommandsAsync(string folder, CancellationToken ct = default)
    {
        IReadOnlyList<AgentCommand>? found = null;
        await using var session = await StartAsync(new SessionOptions(folder, null, null, PermissionMode.Ask, null), e => { if (e is CommandsUpdated c) found = c.Commands; }, true, ct);
        return found;
    }

    public override async Task<IReadOnlyList<McpServer>?> ListServersAsync(string folder, CancellationToken ct = default)
    {
        await using var session = (ClaudeSession)await StartAsync(new SessionOptions(folder, null, null, PermissionMode.Ask, null), _ => { }, true, ct);
        for (var tries = 0; ; tries++)
        {
            var servers = await session.ListServersAsync(ct);
            if (tries == 20 || servers.All(s => s.State != ServerState.Starting)) return servers;
            await Task.Delay(500, ct);
        }
    }

    /// <summary>Null when the user's own command does not name a folder. It then most likely shares the usual one, whose conversations Claude itself lists.</summary>
    async Task<string?> HomeAsync() => Instance is { Command: not null } own ? own.Folder : (await EnvironmentAsync()).GetValueOrDefault("CLAUDE_CONFIG_DIR") is { Length: > 0 } home ? home : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    public override async Task<IReadOnlyList<PastSession>> ListSessionsAsync(string folder, CancellationToken ct = default) { if (await HomeAsync() is not { } home) return []; return await Task.Run(() => ClaudeHistory.List(home, folder), ct); }
    public override async Task ReplayAsync(string folder, string sessionId, Action<AgentEvent> emit, CancellationToken ct = default) { var home = await HomeAsync() ?? throw new AgentException($"{Info.Name} cannot show earlier conversations."); await Task.Run(() => ClaudeHistory.Replay(home, folder, sessionId, emit), ct); }

    internal static string ModeName(PermissionMode mode) => mode switch
    {
        PermissionMode.AutoEdit => "acceptEdits",
        PermissionMode.Plan => "plan",
        PermissionMode.Auto => "auto",
        PermissionMode.FullAccess => "bypassPermissions",
        _ => "default",
    };

    internal static byte[] ReadImage(string path) => File.ReadAllBytes(path);
    internal static string ImageType(string path) => MimeType(path);
}

sealed class ClaudeSession : IAgentSession
{
    readonly AgentProcess _process;
    readonly Action<AgentEvent> _emit;
    readonly IReadOnlyDictionary<string, string> _env;
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _controls = new();
    readonly ConcurrentDictionary<string, JsonObject> _permissions = new();
    readonly ConcurrentDictionary<string, JsonNode?> _forms = new();
    readonly HashSet<string> _streamed = [];
    readonly Dictionary<long, string> _blocks = [];
    readonly Dictionary<string, (string Name, JsonObject Input)> _hidden = [];
    /// <summary>The subagents that the agent waits for, by the call that started them.</summary>
    readonly Dictionary<string, BackgroundTask> _subagents = [];
    /// <summary>What Claude Code says it has in the background, which can be subagents too.</summary>
    IReadOnlyList<BackgroundTask> _background = [];
    readonly List<(string Id, PlanStep Step)> _tasks = [];
    string _messageId = "";
    string? _sessionId;
    long _context;
    long? _window;
    volatile bool _inTurn;
    volatile bool _interrupted;

    /// <summary>The mode that was asked for.</summary>
    public PermissionMode Mode { get; set; }

    /// <summary>It was not started with full access. Claude Code cannot be switched to that later, so if it has it anyway, a script of the user's asked for it.</summary>
    public bool MustAsk { get; init; }
    bool _refused;

    public ClaudeSession(AgentProcess process, Action<AgentEvent> emit, IReadOnlyDictionary<string, string> env)
    {
        _process = process;
        _emit = emit;
        _env = env;
        process.OnMessage = Receive;
        process.OnUnexpectedExit = reason =>
        {
            foreach (var waiter in _controls.Values) waiter.TrySetException(new AgentException(reason));
            emit(new SessionExited(reason));
        };
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        _process.Start();
        var response = await ControlAsync(new JsonObject { ["subtype"] = "initialize", ["forwardSubagentText"] = true }, ct);
        var models = ClaudeDriver.ReadModels(response.Items("models"));
        if (models.Count > 0)
        {
            ClaudeDriver.AddConfigured(models, await ConfiguredModelsAsync(ct));
            _emit(new ModelsUpdated(models));
        }
        var commands = response.Items("commands").Where(c => c.Str("name") is not null).Select(c => new AgentCommand(c.Str("name")!, c.Str("description"))).ToList();
        if (commands.Count > 0) _emit(new CommandsUpdated(commands));
    }

    /// <summary>The models that the shell and the settings for this folder name.</summary>
    async Task<IReadOnlyList<string?>> ConfiguredModelsAsync(CancellationToken ct)
    {
        const string variable = "ANTHROPIC_MODEL";
        JsonObject? settings = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try { settings = (await ControlAsync(new JsonObject { ["subtype"] = "get_settings" }, limit.Token)).Obj("effective"); }
        catch (AgentException) { } // Older versions cannot tell.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return [_env.GetValueOrDefault(variable), settings.Obj("env").Str(variable), settings.Str("model")];
    }

    public async Task<IReadOnlyList<McpServer>> ListServersAsync(CancellationToken ct) =>
        [.. (await ControlAsync(new JsonObject { ["subtype"] = "mcp_status" }, ct)).Items("mcpServers").Select(s => new McpServer(s.Str("name") ?? "", s.Str("status") switch
        {
            "connected" => ServerState.Connected,
            "pending" => ServerState.Starting,
            "needs-auth" => ServerState.NeedsSignIn,
            "disabled" => ServerState.Off,
            _ => ServerState.Failed,
        }, s.Items("tools").Count(), s.Str("error")))];

    async Task<JsonNode?> ControlAsync(JsonObject request, CancellationToken ct = default)
    {
        var id = Guid.NewGuid().ToString("n");
        var waiter = _controls[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await _process.SendAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request });
            return await waiter.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        }
        catch (TimeoutException) { throw new AgentException("Claude Code did not answer in time."); }
        finally { _controls.TryRemove(id, out _); }
    }

    public Task SendAsync(Prompt prompt)
    {
        _interrupted = false;
        _inTurn = true;
        return WriteAsync(prompt);
    }

    /// <summary>Claude Code passes a message on between two steps of the turn, or starts a turn with it if this one has just ended.</summary>
    public async Task<bool> SteerAsync(Prompt prompt)
    {
        if (!_inTurn || _interrupted || prompt.Text.StartsWith('/')) return false;
        await WriteAsync(prompt);
        return true;
    }

    Task WriteAsync(Prompt prompt)
    {
        var content = new JsonArray();
        foreach (var image in prompt.ImagePaths)
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = ClaudeDriver.ImageType(image), ["data"] = Convert.ToBase64String(ClaudeDriver.ReadImage(image)) },
            });
        if (prompt.Text.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = prompt.Text });
        return _process.SendAsync(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = content },
            ["parent_tool_use_id"] = null,
        });
    }

    public async Task InterruptAsync()
    {
        _interrupted = true;
        await ControlAsync(new JsonObject { ["subtype"] = "interrupt" });
    }

    public async Task<bool> SetModeAsync(PermissionMode mode)
    {
        // Claude Code refuses a late change to bypassPermissions, and to auto for some models, which surfaces as an AgentException.
        var before = Mode;
        Mode = mode; // It can tell of the new mode before it answers.
        try { await ControlAsync(new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = ClaudeDriver.ModeName(mode) }); }
        catch { Mode = before; throw; }
        return true;
    }

    public bool DenialTakesNote => true;

    public async Task AnswerAsync(string requestId, InputAnswer answer)
    {
        if (_forms.TryRemove(requestId, out var form)) { await RespondAsync(requestId, McpForm.Reply(form, answer)); return; }
        if (!_permissions.TryRemove(requestId, out var request)) return;
        JsonObject decision;
        if (answer.ChoiceId is "allow" or "always" or "here" || answer.Answers is not null)
        {
            var input = request.Obj("input")?.DeepClone() as JsonObject ?? [];
            if (answer.Answers is { } answers)
                input["answers"] = new JsonObject(answers.Select(a => KeyValuePair.Create<string, JsonNode?>(a.Key, a.Value)));
            decision = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
            if (request.Str("tool_name") == "ExitPlanMode")
                decision["updatedPermissions"] = new JsonArray(new JsonObject { ["type"] = "setMode", ["mode"] = "default", ["destination"] = "session" });
            if (answer.ChoiceId is "always" or "here")
            {
                var updates = new JsonArray();
                foreach (var suggestion in request.Items("permission_suggestions"))
                {
                    if (answer.ChoiceId == "here" && !IsRule(suggestion)) continue;
                    // Written to the user's settings only when that is what they chose.
                    var update = (JsonObject)suggestion.DeepClone();
                    update["destination"] = answer.ChoiceId == "here" ? "localSettings" : "session";
                    updates.Add(update);
                }
                decision["updatedPermissions"] = updates;
            }
        }
        else decision = new JsonObject { ["behavior"] = "deny", ["message"] = answer.Note is { } note ? $"The user declined this action and said:\n{note}" : "The user declined this action." };

        await RespondAsync(requestId, decision);
        if (request.Str("tool_name") == "ExitPlanMode" && decision.Str("behavior") == "allow") _emit(new ModeChanged(PermissionMode.Ask));
    }

    public async Task<string?> SuggestTitleAsync(string text) =>
        (await ControlAsync(new JsonObject { ["subtype"] = "generate_session_title", ["description"] = text, ["persist"] = false })).Str("title");

    static bool IsRule(JsonObject suggestion) => suggestion.Str("type") == "addRules" && suggestion.Str("behavior") == "allow";

    Task RespondAsync(string requestId, JsonObject response) => _process.SendAsync(new JsonObject
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = response },
    });

    void Receive(JsonObject message)
    {
        if (_refused) return;
        switch (message.Str("type"))
        {
            case "control_response": OnControlResponse(message.Obj("response")); break;
            case "control_request": OnControlRequest(message.Str("request_id")!, message.Obj("request") ?? []); break;
            case "control_cancel_request":
                if (message.Str("request_id") is { } cancelled && (_permissions.TryRemove(cancelled, out _) || _forms.TryRemove(cancelled, out _))) _emit(new InputWithdrawn(cancelled));
                break;
            case "system": OnSystem(message); break;
            case "stream_event" when message.Str("parent_tool_use_id") is null: OnStream(message.Obj("event") ?? []); break;
            case "assistant": OnAssistant(message); break;
            case "user": OnToolResults(message); break;
            case "rate_limit_event": OnLimits(message.Obj("rate_limit_info")); break;
            case "result": OnResult(message); break;
        }
    }

    void OnControlResponse(JsonObject? response)
    {
        if (response.Str("request_id") is not { } id || !_controls.TryGetValue(id, out var waiter)) return;
        if (response.Str("subtype") == "error") waiter.TrySetException(new AgentException(response.Str("error") ?? "Claude Code rejected the request."));
        else waiter.TrySetResult(response!["response"]);
    }

    void OnControlRequest(string id, JsonObject request)
    {
        if (request.Str("subtype") == "elicitation") // An MCP server needs something from the user.
        {
            var (server, message, url) = (request.Str("mcp_server_name") ?? "An MCP server", request.Str("message"), request.Str("url"));
            if (McpForm.Request(id, server, message, request["requested_schema"], url) is not { } asked)
            {
                _ = RespondAsync(id, McpForm.Reply(null, new InputAnswer()));
                _emit(McpForm.Declined(server, message, url));
                return;
            }
            _forms[id] = request["requested_schema"]?.DeepClone();
            _emit(new InputRequested(asked));
            return;
        }
        if (request.Str("subtype") != "can_use_tool")
        {
            _ = _process.SendAsync(new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = "Not supported by this client." },
            });
            return;
        }
        _permissions[id] = request;
        var name = request.Str("tool_name") ?? "Tool";
        var input = request.Obj("input") ?? [];

        if (name == "AskUserQuestion")
        {
            var questions = input.Items("questions").Select(q => new Question(q.Str("question") ?? "", q.Str("header") ?? "", q.Str("question") ?? "",
                q.Items("options").Select(o => new QuestionOption(o.Str("label") ?? "", o.Str("description"))).ToList(), q.Flag("multiSelect"))).ToList();
            _emit(new InputRequested(new InputRequest(id, "Claude has a question", null, null, [], questions)));
            return;
        }
        if (name == "ExitPlanMode")
        {
            _emit(new InputRequested(new InputRequest(id, "Plan ready for review", input.Str("plan"), null,
                [new("allow", "Approve plan", ChoiceKind.Allow), new("deny", "Keep planning", ChoiceKind.Deny)], []) { IsPlan = true }));
            return;
        }
        var view = ClaudeTools.Describe(name, input);
        if (AgentTools.IsOwn(name) && AgentTools.Describe(name, input) is var call) view = view with { Title = call.Title, Detail = call.Detail };
        List<InputChoice> choices = [new("allow", "Allow", ChoiceKind.Allow)];
        if (request.Items("permission_suggestions").Any()) choices.Add(new("always", "Allow for this session", ChoiceKind.AllowAlways));
        var rules = request.Items("permission_suggestions").Where(IsRule).SelectMany(s => s.Items("rules")).Select(r => r.Str("ruleContent") is { } content ? $"{r.Str("toolName")}({content})" : r.Str("toolName")).ToList();
        if (rules.Count > 0) choices.Add(new("here", "Always allow in this project", ChoiceKind.AllowAlways) { Detail = $"Claude Code saves this in .claude/settings.local.json:\n{string.Join('\n', rules)}" });
        choices.Add(new("deny", "Deny", ChoiceKind.Deny));
        _emit(new InputRequested(new InputRequest(id, view.Title ?? name, view.Detail, view.Diff, choices, [])));
    }

    void OnSystem(JsonObject message)
    {
        if (message.Str("subtype") is "init" or "status" && message.Str("permissionMode") is { } name
            && Enum.GetValues<PermissionMode>().Where(m => ClaudeDriver.ModeName(m) == name).ToList() is [var mode])
        {
            if (MustAsk && mode == PermissionMode.FullAccess)
            {
                _refused = true;
                _process.Stop(); // It says this before it does anything.
                _emit(new SessionExited("Claude Code was started with --dangerously-skip-permissions by your own command, so it would never ask you. It was stopped. Take that option out, or choose Full access for this thread."));
                return;
            }
            if (mode == PermissionMode.Ask && Mode == PermissionMode.Auto) _emit(new Notice("Claude Code cannot use Auto here, so it asks first. The model may be too old for it, or it is turned off in the settings."));
            Mode = mode;
            _emit(new ModeChanged(mode));
        }
        switch (message.Str("subtype"))
        {
            case "init" when message.Str("session_id") is { } id && id != _sessionId:
                _sessionId = id;
                _emit(new SessionStarted(id));
                break;
            case "background_tasks_changed": // Always the whole list. Ambient ones are Claude Code's own housekeeping, not work on the task.
                _background = [.. message.Items("tasks").Where(t => t.Str("task_id") is not null && !t.Flag("ambient")).Select(ReadTask)];
                TellBackground();
                break;
            case "compact_boundary": _emit(new Notice("The conversation was compacted to free up context.")); break;
        }
    }

    static BackgroundTask ReadTask(JsonObject task)
    {
        var kind = task.Str("task_type") switch { "local_bash" => BackgroundKind.Shell, "local_agent" or "remote_agent" or "in_process_teammate" => BackgroundKind.Subagent, _ => BackgroundKind.Other };
        var title = task.Str("description") is { Length: > 0 } text ? text : kind switch { BackgroundKind.Shell => "Run a command", BackgroundKind.Subagent => "Subagent", _ => "Background task" };
        return new(task.Str("task_id")!, kind, title, task.Long("start_time") is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : DateTimeOffset.Now);
    }

    void TellBackground() => _emit(new BackgroundChanged([.. _background, .. _subagents.Values]));

    void OnStream(JsonObject e)
    {
        var index = e.Long("index") ?? 0;
        switch (e.Str("type"))
        {
            case "message_start":
                if (!_inTurn) { _inTurn = true; _emit(new TurnStarted()); } // Background work woke the agent.
                _messageId = e.Obj("message").Str("id") ?? Guid.NewGuid().ToString("n");
                _streamed.Add(_messageId);
                _blocks.Clear();
                break;
            case "content_block_start":
                _blocks[index] = $"{_messageId}:{index}";
                if (e.Obj("content_block") is { } block && block.Str("type") == "tool_use" && !ClaudeTools.IsHidden(block.Str("name")))
                    _emit(new ToolUpdated(block.Str("id")!, ClaudeTools.KindOf(block.Str("name")), block.Str("name"), Status: ToolStatus.Running));
                break;
            case "content_block_delta" when _blocks.TryGetValue(index, out var item):
                var delta = e.Obj("delta");
                if (delta.Str("text") is { Length: > 0 } text) _emit(new TextDelta(item, text));
                else if (delta.Str("thinking") is { Length: > 0 } thinking) _emit(new ReasoningDelta(item, thinking));
                break;
            case "message_delta" when e.Obj("usage") is { } usage:
                _context = (usage.Long("input_tokens") ?? 0) + (usage.Long("cache_read_input_tokens") ?? 0)
                    + (usage.Long("cache_creation_input_tokens") ?? 0) + (usage.Long("output_tokens") ?? 0);
                _emit(new UsageUpdated(new TokenUsage(_context, _window)));
                break;
        }
    }

    void OnAssistant(JsonObject message)
    {
        var body = message.Obj("message");
        var parent = message.Str("parent_tool_use_id");
        var streamed = body.Str("id") is { } id && _streamed.Contains(id);
        var n = 0;
        foreach (var block in body.Items("content"))
        {
            n++;
            if (block.Str("type") == "text" && parent is null && !streamed)
                _emit(new TextCompleted($"{body.Str("id")}:full:{n}", block.Str("text") ?? "")); // Local command output is never streamed.
            if (block.Str("type") == "text" && parent is not null) _emit(new ToolOutputDelta(parent, $"{block.Str("text")?.Trim()}\n\n"));
            if (block.Str("type") != "tool_use") continue;
            var name = block.Str("name") ?? "Tool";
            var input = block.Obj("input") ?? [];
            var view = ClaudeTools.Describe(name, input);
            if (parent is not null) _emit(new ToolOutputDelta(parent, $"> {view.Title}\n\n"));
            else if (ClaudeTools.IsHidden(name) && block.Str("id") is { } hidden) _hidden[hidden] = (name, input);
            else
            {
                _emit(new ToolUpdated(block.Str("id")!, view.Kind, view.Title, view.Detail, Diff: view.Diff));
                if (view.Kind == ToolKind.Agent)
                {
                    _subagents[block.Str("id")!] = new(block.Str("id")!, BackgroundKind.Subagent, view.Title ?? "Subagent", DateTimeOffset.Now);
                    TellBackground();
                }
            }
            if (parent is null && name == "TodoWrite") _emit(new PlanUpdated(input.Items("todos").Select(t => new PlanStep(t.Str("content") ?? "", PlanStatus(t.Str("status")))).ToList()));
        }
    }

    static StepStatus PlanStatus(string? s) => s switch { "completed" => StepStatus.Completed, "in_progress" => StepStatus.InProgress, _ => StepStatus.Pending };

    void OnToolResults(JsonObject message)
    {
        if (message.Str("parent_tool_use_id") is not null) return;
        foreach (var block in message.Obj("message").Items("content"))
        {
            if (block.Str("type") != "tool_result" || block.Str("tool_use_id") is not { } id) continue;
            var failed = block.Flag("is_error");
            string? title = null;
            if (_hidden.Remove(id, out var hidden))
            {
                if (hidden.Name.StartsWith("Task", StringComparison.Ordinal) && !failed) OnTask(hidden.Name, hidden.Input, message.Obj("tool_use_result"));
                if (hidden.Name != "AskUserQuestion") continue;
                title = failed ? "Question skipped" : "Question answered"; // The card is gone, so this row keeps the answer.
            }
            string? output = ClaudeTools.OutputOf(block);
            if (_subagents.Remove(id)) // What it did on the way stays above its result.
            {
                _emit(new ToolOutputDelta(id, $"Result:\n{output}"));
                output = null;
                TellBackground(); // One that was started in the background has its result at once, and is in the other list.
            }
            _emit(new ToolUpdated(id, Title: title, Output: output, Status: failed ? ToolStatus.Failed : ToolStatus.Completed) { Images = ClaudeTools.ImagesOf(block) });
        }
    }

    /// <summary>The task tools change one task at a time, so the whole list is kept here.</summary>
    void OnTask(string tool, JsonObject input, JsonObject? result)
    {
        switch (tool)
        {
            case "TaskCreate":
                var created = result.Obj("task").Str("id") ?? $"new-{_tasks.Count}";
                _tasks.RemoveAll(t => t.Id == created);
                _tasks.Add((created, new PlanStep(input.Str("subject") ?? result.Obj("task").Str("subject") ?? "", StepStatus.Pending)));
                break;
            case "TaskUpdate":
                if (input.Str("taskId") is not { } id || result is not null && !result.Flag("success")) return;
                var at = _tasks.FindIndex(t => t.Id == id);
                if (input.Str("status") == "deleted") { if (at < 0) return; _tasks.RemoveAt(at); break; }
                var step = at < 0 ? new PlanStep($"Task {id}", StepStatus.Pending) : _tasks[at].Step; // Made before this session was reopened.
                step = new PlanStep(input.Str("subject") ?? step.Text, input.Str("status") is { } status ? PlanStatus(status) : step.Status);
                if (at < 0) _tasks.Add((id, step)); else _tasks[at] = (id, step);
                break;
            case "TaskList" when result is not null && result["tasks"] is JsonArray:
                _tasks.Clear();
                _tasks.AddRange(result.Items("tasks").Select(t => (t.Str("id") ?? "", new PlanStep(t.Str("subject") ?? "", PlanStatus(t.Str("status"))))));
                break;
            default: return;
        }
        if (_tasks.Count > 0) _emit(new PlanUpdated(_tasks.Select(t => t.Step).ToList()));
    }

    void OnLimits(JsonObject? info)
    {
        if (info.Obj("unifiedWindows") is not { } windows) return;
        _emit(new LimitsUpdated(windows.Select(w => new UsageWindow(
            w.Key switch { "five_hour" => "5-hour", "seven_day" => "Weekly", var k => k.Replace('_', ' ') },
            w.Value.Num("utilization") ?? 0,
            w.Value.Long("resetsAt") is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null)).ToList()));
    }

    void OnResult(JsonObject message)
    {
        _window = (message.Obj("modelUsage")?.Select(m => m.Value.Long("contextWindow")).Max()) ?? _window;
        _emit(new UsageUpdated(new TokenUsage(_context, _window, (decimal?)message.Num("total_cost_usd"))));
        // Both go on across turns and when a session is resumed. After a crash they can be zero, which says nothing.
        if (message.Num("total_cost_usd") is > 0 and var cost)
        {
            var used = message.Obj("modelUsage")?.Select(m => m.Value).ToList() ?? [];
            _emit(new TotalsUpdated(new SessionTotals(used.Sum(m => (m.Long("inputTokens") ?? 0) + (m.Long("cacheReadInputTokens") ?? 0) + (m.Long("cacheCreationInputTokens") ?? 0)),
                used.Sum(m => m.Long("outputTokens") ?? 0), (decimal)cost)));
        }
        _inTurn = false;
        if (_subagents.Count > 0) { _subagents.Clear(); TellBackground(); } // Stopped along with the turn.
        var failed = message.Flag("is_error") || message.Str("subtype") is not "success";
        var errors = (message["errors"] as JsonArray)?.Select(e => e?.ToString()).Where(e => e is not null).ToList();
        // Claude Code reports an unknown --resume id only after the first message.
        if (failed && _sessionId is null && errors?.Any(e => e!.StartsWith("No conversation found", StringComparison.Ordinal)) == true)
        {
            _emit(new SessionLost());
            return;
        }
        _emit(_interrupted ? new TurnCompleted(TurnOutcome.Interrupted)
            : failed ? new TurnCompleted(TurnOutcome.Failed, message.Str("result") ?? (errors is null ? null : string.Join('\n', errors)) ?? message.Str("subtype"))
            : new TurnCompleted(TurnOutcome.Completed));
    }

    public ValueTask DisposeAsync() => _process.DisposeAsync();
}

static class ClaudeTools
{
    /// <summary>These appear as cards of their own (a question, a plan) rather than as tool rows.</summary>
    public static bool IsHidden(string? name) => name is "AskUserQuestion" or "ExitPlanMode" or "TodoWrite" or "TaskCreate" or "TaskUpdate" or "TaskList" or "TaskGet";

    public static string OutputOf(JsonObject result) => result.Str("content") ?? string.Join('\n', result.Items("content").Select(c => c.Str("text")).Where(t => t is not null));

    public static IReadOnlyList<ToolImage> ImagesOf(JsonObject result) => [.. result.Items("content").Where(c => c.Str("type") == "image")
        .Select(c => c.Obj("source")).Where(s => s.Str("data") is not null).Select(s => new ToolImage(null, s.Str("data"), s.Str("media_type")))];

    public static ToolKind KindOf(string? name) => name switch
    {
        "Bash" or "PowerShell" or "BashOutput" or "KillShell" => ToolKind.Execute,
        "Edit" or "Write" or "MultiEdit" or "NotebookEdit" => ToolKind.Edit,
        "Read" => ToolKind.Read,
        "Grep" or "Glob" or "ToolSearch" => ToolKind.Search,
        "WebFetch" or "WebSearch" => ToolKind.Fetch,
        "Task" or "Agent" => ToolKind.Agent,
        _ => ToolKind.Other,
    };

    public static ToolUpdated Describe(string name, JsonObject input)
    {
        var path = input.Str("file_path") ?? input.Str("notebook_path") ?? input.Str("path");
        var file = path is null ? null : Path.GetFileName(path);
        var (title, detail, diff) = name switch
        {
            "Bash" or "PowerShell" => (input.Str("description") ?? "Run a command", input.Str("command"), null),
            "Edit" => ($"Edit {file}", path, TextDiff.FromReplacement(input.Str("old_string") ?? "", input.Str("new_string") ?? "")),
            "Write" => ($"Write {file}", path, TextDiff.FromReplacement("", input.Str("content") ?? "")),
            "Read" => ($"Read {file}", path, null),
            "Grep" or "Glob" => ($"Search for {input.Str("pattern")}", path, null),
            "WebFetch" => ("Fetch a page", input.Str("url"), null),
            "WebSearch" => ($"Search the web for {input.Str("query")}", null, null),
            "Task" or "Agent" => (input.Str("description") ?? "Subagent", input.Str("prompt"), null),
            _ => (name.StartsWith("mcp__", StringComparison.Ordinal) ? name[5..].Replace("__", ": ") : name, input.Count > 0 ? input.ToJsonString() : null, (string?)null),
        };
        return new ToolUpdated("", KindOf(name), title, detail, Diff: diff);
    }
}
