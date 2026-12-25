using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;

namespace Switchyard.Core.Orchestration;

/// <summary>
/// Lets the agent of one thread call other agents, of any provider. Each one that is called gets a thread of its own, linked to
/// the one that called it, so the user can follow it, answer it and stop it like any other. An agent that was called cannot call
/// further ones, and may never do more without asking than the one that called it.
/// </summary>
sealed class Orchestrator(Workspace workspace, string command, IReadOnlyList<string> arguments) : IToolset, IAsyncDisposable
{
    internal const int MostAtOnce = 8;
    const int LongestAnswer = 40_000;

    readonly Lock _gate = new();
    readonly ConcurrentDictionary<string, string> _callers = new();
    readonly Dictionary<string, AgentTools> _tools = [];
    ToolServer? _server;
    /// <summary>Nobody finds these any more, but agents that connected before still use them.</summary>
    readonly List<ToolServer> _former = [];
    /// <summary>Taken before the lock of any thread, unlike the other one, which threads take within theirs.</summary>
    readonly Lock _starting = new();
    /// <summary>Called agents whose answer their caller did not get yet.</summary>
    readonly ConcurrentDictionary<string, bool> _owed = new();
    volatile bool _closed;

    /// <summary>The tools for a thread's agent, always the same ones. Null when they cannot be offered.</summary>
    public AgentTools? For(ThreadRecord thread)
    {
        lock (_gate)
        {
            if (_closed) return null;
            if (_server is { Works: true } && _tools.TryGetValue(thread.Id, out var made)) return made;
            if (_server is not { Works: true })
            {
                var server = new ToolServer(this, _callers.ContainsKey);
                try { server.Start(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { Log.Write("Agents cannot call other agents", e); return null; }
                if (_server is not null) _former.Add(_server);
                _server = server;
                foreach (var (id, old) in _tools.ToList()) _tools[id] = old with { Arguments = [.. arguments, ToolBridge.Argument, server.Pipe] };
                if (_tools.TryGetValue(thread.Id, out var moved)) return moved;
            }
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            _callers[token] = thread.Id;
            var environment = new Dictionary<string, string> { [ToolBridge.TokenVariable] = token };
            // Agents start their servers with few variables. This one is needed where .NET is not in its usual place.
            if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root) environment["DOTNET_ROOT"] = root;
            return _tools[thread.Id] = new AgentTools(command, [.. arguments, ToolBridge.Argument, _server.Pipe], environment);
        }
    }

    public void Forget(string threadId)
    {
        _owed.TryRemove(threadId, out _);
        lock (_gate)
            if (_tools.Remove(threadId, out var tools)) _callers.TryRemove(tools.Environment[ToolBridge.TokenVariable], out _);
    }

    public string Instructions => """
        Switchyard, the app that this conversation runs in, can start other coding agents for you, from other vendors and with other models.
        Use these tools when the user asks for another agent or model by name, or when the user's instructions tell you to delegate. Do not start agents unasked: each one uses the user's plan with its vendor.
        An agent you start knows nothing of this conversation, so give it everything it needs. It works with at most your own permissions, and the user can see it and may have to approve what it does.
        Check what it reports before you rely on it. Collect the results you need before you end your turn, because nothing wakes you up afterwards.
        """;

    ThreadController Caller(string token) => _callers.TryGetValue(token, out var id) && workspace.FindThread(id) is { } thread ? thread : throw new AgentException("This conversation is no longer open in Switchyard.");

    public JsonArray Describe(string token)
    {
        static JsonObject Text(string about) => new() { ["type"] = "string", ["description"] = about };
        static JsonObject Flag(string about) => new() { ["type"] = "boolean", ["description"] = about };
        static JsonObject Tool(string name, string title, string about, JsonObject properties, string[] required, bool reads, bool open) => new()
        {
            ["name"] = name, ["title"] = title, ["description"] = about,
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]) },
            ["annotations"] = new JsonObject { ["title"] = title, ["readOnlyHint"] = reads, ["destructiveHint"] = false, ["openWorldHint"] = open },
        };
        const string which = "The id that run_agent returned";
        var agents = string.Join(", ", workspace.AvailableProviders().Select(p => $"{p.Id} ({p.Name})"));
        return
        [
            Tool(AgentTools.List, "List agents", "Lists the coding agents that can be started, with their models and effort levels, and the ones you started already.", [], [], true, false),
            Tool(AgentTools.Run, "Call another agent", "Starts another coding agent on a task and returns its final answer. It works in your folder unless it gets a worktree. If it takes long, the call returns early with its id; use wait_for_agents then.", new JsonObject
            {
                ["agent"] = Text($"Which agent: {agents}"),
                ["model"] = Text("Its model, by id or by a name such as \"opus\". Leave it out for the agent's default. list_agents tells what there is."),
                ["effort"] = Text("How hard it thinks, as one of the model's levels. Leave it out for the default."),
                ["task"] = Text("The whole task, with the context, files and constraints it needs, and what to report back. The agent sees nothing else of this conversation."),
                ["title"] = Text("A few words that name the task for the user"),
                ["worktree"] = Flag("Give it a git worktree and branch of its own, from your last commit. Uncommitted changes are not in it. Use this when several agents change files at the same time."),
                ["background"] = Flag("Return at once, without the answer. To run several agents side by side, start each like this and then call wait_for_agents."),
            }, ["agent", "task"], false, true),
            Tool(AgentTools.Message, "Message an agent", "Sends a further message to an agent you started, which remembers its conversation, and returns its answer.", new JsonObject
            {
                ["id"] = Text(which), ["message"] = Text("What to tell it"), ["background"] = Flag("Return at once, without the answer"),
            }, ["id", "message"], false, true),
            Tool(AgentTools.Wait, "Wait for agents", "Waits until agents you started are done, and returns their answers, also of those that were done already. Returns early if they take long; call it again then.", new JsonObject
            {
                ["ids"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Their ids. Leave it out for all whose answer you did not get yet." },
            }, [], true, false),
            Tool(AgentTools.Stop, "Stop an agent", "Stops an agent you started. Its conversation stays, and so do its changes on disk.", new JsonObject { ["id"] = Text(which) }, ["id"], false, false),
        ];
    }

    public async Task<string> CallAsync(string token, string tool, JsonObject arguments, CancellationToken ct)
    {
        var caller = Caller(token);
        // Counted from here, because finding a model takes a while too.
        var patience = Patience ?? workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == caller.Record.UsedProviderId)?.Info.ToolPatience ?? TimeSpan.FromSeconds(45);
        var until = DateTime.UtcNow + patience;
        if (!workspace.Settings.AgentsCallAgents) throw new AgentException("The user has turned this off in Switchyard's settings.");
        return tool switch
        {
            AgentTools.List => List(caller),
            AgentTools.Run => await RunAsync(caller, arguments, until, ct),
            AgentTools.Message => await MessageAsync(caller, arguments, until, ct),
            AgentTools.Wait => await WaitAsync(caller, arguments, until, ct),
            AgentTools.Stop => await StopAsync(caller, arguments),
            _ => throw new AgentException($"There is no tool named {tool}."),
        };
    }

    string List(ThreadController caller)
    {
        var text = new StringBuilder();
        foreach (var provider in workspace.AvailableProviders())
        {
            var status = workspace.GetStatus(provider.Id);
            text.Append($"{provider.Id}: {provider.Name}{(status is { Installed: false } ? " (not installed)" : status is { Auth: AuthState.SignedOut } ? " (signed out)" : "")}\n");
            if (!workspace.KnowsModels(provider.Id)) { text.Append("  It tells its models only when it runs. Name the one you want, and it is looked up then.\n"); continue; }
            foreach (var model in workspace.GetModels(provider.Id))
            {
                var you = provider.Id == caller.Record.UsedProviderId && model.Id == (caller.Record.UsedModel ?? "default") ? " (you)" : "";
                text.Append($"  {model.Id}: {model.Name}{(model.Version is { } version && version != model.Name ? $" ({version})" : "")}{you}{(model.Efforts.Count > 0 ? $". Effort: {string.Join(", ", model.Efforts)}" : "")}\n");
            }
        }
        var started = workspace.ChildrenOf(caller.Record.Id).ToList();
        if (started.Count > 0) text.Append("\nStarted by you:\n").AppendJoin('\n', started.Select(c => $"  {IdOf(c)}: {Name(c)}, “{c.Record.Title}”, {StateOf(c)}"));
        return text.ToString().TrimEnd();
    }

    async Task<string> RunAsync(ThreadController caller, JsonObject arguments, DateTime until, CancellationToken ct)
    {
        var stops = caller.Stops;
        var task = Need(arguments, "task");
        var provider = FindProvider(Need(arguments, "agent"));
        if (workspace.GetStatus(provider.Id) is { Installed: false }) throw new AgentException($"{provider.Name} is not installed. {provider.InstallHint}".Trim());
        if (workspace.GetStatus(provider.Id) is { Auth: AuthState.SignedOut }) throw new AgentException($"{provider.Name} is signed out. The user can sign in from Switchyard's settings, under Agents.");
        var model = arguments.Str("model")?.Trim() is { Length: > 0 } asked ? await FindModelAsync(caller, provider, asked, ct) : null;
        var effort = arguments.Str("effort")?.Trim() is { Length: > 0 } level ? FindEffort(provider, model, level) : null;
        string? start = null;
        if (arguments.Flag("worktree"))
        {
            if (caller.Record.Folder is not null || !GitService.LooksLikeRepository(caller.WorkingDirectory)) throw new AgentException("A worktree needs a project that uses git. Leave it out, and the agent works in your folder.");
            start = (await workspace.Git.GetHeadAsync(caller.WorkingDirectory)).Commit ?? throw new AgentException("A worktree needs at least one commit in the repository.");
        }
        ct.ThrowIfCancellationRequested();
        var child = Start(caller, stops, null, task, () => workspace.CreateChild(caller, provider.Id, model, effort, start, ThreadController.TitleFrom(arguments.Str("title") is { Length: > 0 } title ? title : task)));
        return await FollowAsync(caller, child, task, arguments.Flag("background"), until, ct);
    }

    /// <summary>Gives a message to an agent, unless too many work already or the caller was stopped since it asked for this.</summary>
    ThreadController Start(ThreadController caller, int stops, ThreadController? known, string message, Func<ThreadController> make)
    {
        bool Stopped() => caller.Stops != stops || caller.IsStopping || workspace.FindThread(caller.Record.Id) != caller;
        lock (_starting) // So that calls at the same time cannot go past the limit together.
        {
            if (Stopped()) throw new AgentException("The user stopped this.");
            if (known is not { IsBusy: true } && workspace.ChildrenOf(caller.Record.Id).Count(c => c.IsBusy) >= MostAtOnce) throw new AgentException($"{MostAtOnce} of your agents are working already. Wait for one of them first.");
            var child = known ?? make();
            _owed[child.Record.Id] = true;
            child.Send(new Prompt(message, []) { ByAgent = true });
            if (!Stopped()) return child; // A stop from now on finds this one at work.
            _ = workspace.FindThread(caller.Record.Id) == caller ? child.StopAsync() : workspace.DeleteThreadAsync(child);
            throw new AgentException("The user stopped this.");
        }
    }

    async Task<string> MessageAsync(ThreadController caller, JsonObject arguments, DateTime until, CancellationToken ct)
    {
        var stops = caller.Stops;
        var (child, message) = (Child(caller, Need(arguments, "id")), Need(arguments, "message"));
        // The user may have moved the caller to a stricter mode since, or have allowed the other one more for their own messages.
        var record = child.Record;
        if (workspace.Narrow(record.ProviderId, record.Mode, caller.ModeNow) is var mode && mode != record.Mode) child.Configure(record.ProviderId, record.Model, record.Effort, mode);
        Start(caller, stops, child, message, () => child);
        return await FollowAsync(caller, child, message, arguments.Flag("background"), until, ct);
    }

    /// <summary>Shows the call in the caller's transcript until it is over, whether or not the caller waits for that.</summary>
    async Task<string> FollowAsync(ThreadController caller, ThreadController child, string task, bool background, DateTime until, CancellationToken ct)
    {
        var entry = caller.AddCall(child, Name(child), task);
        _ = Task.Run(async () =>
        {
            for (var needed = false; Works(child) && !_closed; await Task.Delay(150))
                if (child.Status == ThreadStatus.NeedsInput != needed) { needed = !needed; caller.UpdateCall(entry, t => t with { NeedsUser = needed }); }
            if (_closed) return;
            var status = child.LastOutcome switch { TurnOutcome.Completed => ToolStatus.Completed, TurnOutcome.Failed => ToolStatus.Failed, _ => ToolStatus.Cancelled };
            caller.UpdateCall(entry, t => t with { NeedsUser = false, Status = status, Output = child.LastAnswer() });
        }, CancellationToken.None);
        if (background) return $"Agent {IdOf(child)} ({Name(child)}) has started. Use wait_for_agents to get its answer.";
        await WaitAsync([child], until, ct);
        return Report(child);
    }

    async Task<string> WaitAsync(ThreadController caller, JsonObject arguments, DateTime until, CancellationToken ct)
    {
        var ids = (arguments["ids"] as JsonArray)?.Select(i => i?.ToString()).OfType<string>().ToList() ?? [];
        var children = ids.Count > 0 ? [.. ids.Select(id => Child(caller, id)).Distinct()] : workspace.ChildrenOf(caller.Record.Id).Where(c => c.IsBusy || _owed.ContainsKey(c.Record.Id)).ToList();
        if (children.Count == 0) return "None of your agents is working, and you have all their answers.";
        await WaitAsync(children, until, ct);
        return string.Join("\n\n---\n\n", children.Select(Report));
    }

    /// <summary>Until all are done, or for as long as the caller is sure to wait for a tool.</summary>
    async Task WaitAsync(IReadOnlyList<ThreadController> children, DateTime until, CancellationToken ct)
    {
        while (children.Any(Works) && DateTime.UtcNow < until) await Task.Delay(100, ct);
    }

    /// <summary>For the tests, which do not wait that long.</summary>
    internal TimeSpan? Patience { get; set; }

    async Task<string> StopAsync(ThreadController caller, JsonObject arguments)
    {
        var child = Child(caller, Need(arguments, "id"));
        if (!child.IsBusy) return $"Agent {IdOf(child)} was not working.";
        await child.StopAsync();
        return $"Agent {IdOf(child)} was stopped.";
    }

    bool Works(ThreadController child) => child.IsBusy && workspace.FindThread(child.Record.Id) == child;

    string StateOf(ThreadController child) => workspace.FindThread(child.Record.Id) != child ? "deleted by the user"
        : child.Status == ThreadStatus.NeedsInput ? "waiting for the user, who has to answer it in Switchyard"
        : child.IsBusy ? "still working"
        : child.LastOutcome switch { TurnOutcome.Completed => "done", TurnOutcome.Failed => "failed", TurnOutcome.Interrupted => "stopped", _ => "not working" };

    string Report(ThreadController child)
    {
        var text = new StringBuilder($"Agent {IdOf(child)} ({Name(child)}): {StateOf(child)}.");
        if (Works(child)) return text.Append(" Call wait_for_agents to go on waiting.").ToString();
        if (child.Record.WorktreePath is { } path && path != workspace.FindThread(child.Record.ParentId!)?.Record.WorktreePath)
            text.Append($"\nIts worktree is {path}{(GitService.LooksLikeRepository(path) && child.WorktreeBranch is { } branch ? $", on the branch {branch}" : "")}. Changes that it did not commit are only in that folder.");
        _owed.TryRemove(child.Record.Id, out _);
        var answer = child.LastAnswer() ?? "It gave no answer.";
        return text.Append("\n\n").Append(answer.Length <= LongestAnswer ? answer : answer[..LongestAnswer] + "\n(The rest is left out. The user can see it in Switchyard.)").ToString();
    }

    static string IdOf(ThreadController child) => child.Record.Id[..8];

    /// <summary>Such as "Codex, GPT-5.6 Sol".</summary>
    string Name(ThreadController child)
    {
        var (provider, model) = (child.Record.ProviderId, child.Record.Model);
        var name = workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == provider)?.Info.Name ?? provider;
        return model is null or "default" ? name : $"{name}, {workspace.GetModels(provider, model).FirstOrDefault(m => m.Id == model)?.Name ?? model}";
    }

    ThreadController Child(ThreadController caller, string id) =>
        id.Length >= 8 && workspace.ChildrenOf(caller.Record.Id).FirstOrDefault(c => c.Record.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)) is { } child ? child
        : throw new AgentException($"You have no agent with the id {id}. list_agents shows the ones you started.");

    static string Need(JsonObject arguments, string name) => arguments.Str(name)?.Trim() is { Length: > 0 } value ? value : throw new AgentException($"The argument \"{name}\" is missing.");

    DriverInfo FindProvider(string asked)
    {
        var offered = workspace.AvailableProviders();
        return offered.FirstOrDefault(p => p.Id.Equals(asked, StringComparison.OrdinalIgnoreCase)) ?? offered.FirstOrDefault(p => p.Name.Equals(asked, StringComparison.OrdinalIgnoreCase))
            ?? (offered.Where(p => p.Name.Contains(asked, StringComparison.OrdinalIgnoreCase)).ToList() is [var only] ? only : null)
            ?? throw new AgentException($"There is no agent named {asked}. There are: {string.Join(", ", offered.Select(p => p.Id))}.");
    }

    async Task<string> FindModelAsync(ThreadController caller, DriverInfo provider, string asked, CancellationToken ct)
    {
        if (!workspace.KnowsModels(provider.Id)) await workspace.LearnModelsAsync(provider.Id, caller.WorkingDirectory, ct);
        var models = workspace.GetModels(provider.Id);
        return Match(models, asked) ?? (provider.Unlisted?.Invoke(asked) is { Version: not null } unlisted ? unlisted.Id : null)
            ?? throw new AgentException($"{provider.Name} has no single model that “{asked}” stands for. Its models are: {string.Join(", ", models.Select(m => m.Id == m.Name ? m.Id : $"{m.Id} ({m.Name})"))}.");
    }

    /// <summary>The model that somebody means by a name. Null when none fits, or several do.</summary>
    internal static string? Match(IReadOnlyList<ModelOption> models, string asked)
    {
        static string Plain(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        if (models.FirstOrDefault(m => m.Id.Equals(asked, StringComparison.OrdinalIgnoreCase)) is { } same) return same.Id;
        var named = models.Where(m => m.Id != "default").ToList(); // That one stands for another in the list.
        if (named.FirstOrDefault(m => Plain(m.Id) == Plain(asked) || Plain(m.Name) == Plain(asked) || m.Version is { } v && Plain(v) == Plain(asked)) is { } spelled) return spelled.Id;
        var words = asked.Split([' ', '-', '_', '/', ','], StringSplitOptions.RemoveEmptyEntries).Select(Plain).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return null;
        var fits = named.Where(m => words.All(w => Plain($"{m.Id} {m.Name}").Contains(w))).ToList();
        if (fits.Count > 1 && fits.Where(m => !m.Older).ToList() is { Count: > 0 } current) fits = current;
        return fits is [var only] ? only.Id : null;
    }

    string FindEffort(DriverInfo provider, string? model, string asked)
    {
        var option = workspace.GetModels(provider.Id, model).FirstOrDefault(m => m.Id == (model ?? "default"));
        var levels = option?.Efforts ?? [];
        return levels.FirstOrDefault(l => l.Equals(asked, StringComparison.OrdinalIgnoreCase))
            ?? throw new AgentException(levels.Count == 0 ? $"{option?.Name ?? provider.Name} has no effort levels to choose from." : $"{option!.Name} has no effort level “{asked}”. It has: {string.Join(", ", levels)}.");
    }

    public async ValueTask DisposeAsync()
    {
        List<ToolServer> servers;
        lock (_gate) (_closed, servers) = (true, _server is null ? _former : [.. _former, _server]);
        foreach (var server in servers) await server.DisposeAsync();
    }
}
