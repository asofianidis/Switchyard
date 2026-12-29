using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Providers;

public abstract record AgentEvent;

public sealed record SessionStarted(string NativeSessionId) : AgentEvent;
/// <summary>The provider no longer has the session being resumed, so the prompt was not handled.</summary>
public sealed record SessionLost : AgentEvent;
public sealed record TurnStarted : AgentEvent;
public sealed record TextDelta(string ItemId, string Text) : AgentEvent;
/// <summary>The authoritative full text of an item; replaces any streamed deltas.</summary>
public sealed record TextCompleted(string ItemId, string Text) : AgentEvent;
/// <summary>Part of what the user said in a conversation that is being read back.</summary>
public sealed record UserText(string ItemId, string Text, DateTimeOffset? At = null) : AgentEvent;
public sealed record ReasoningDelta(string ItemId, string Text) : AgentEvent;
/// <summary>Adds a tool call or merges into it: null fields keep their earlier value.</summary>
public sealed record ToolUpdated(string ItemId, ToolKind? Kind = null, string? Title = null, string? Detail = null,
    string? Output = null, string? Diff = null, ToolStatus? Status = null) : AgentEvent
{
    /// <summary>The images that it returned. None keeps the earlier ones.</summary>
    public IReadOnlyList<ToolImage> Images { get; init; } = [];
}
/// <summary>An image as a file on disk, or as Base64 data of a type such as "image/png".</summary>
public sealed record ToolImage(string? Path, string? Data = null, string? Type = null)
{
    /// <summary>Those among the content of a tool's result, in the form that MCP and ACP share.</summary>
    internal static IReadOnlyList<ToolImage> In(IEnumerable<JsonObject> content) =>
        [.. content.Where(c => c.Str("type") == "image" && c.Str("data") is { Length: > 0 }).Select(c => new ToolImage(null, c.Str("data"), c.Str("mimeType")))];
}
public sealed record ToolOutputDelta(string ItemId, string Text) : AgentEvent;
public sealed record PlanUpdated(IReadOnlyList<PlanStep> Steps) : AgentEvent;
public sealed record InputRequested(InputRequest Request) : AgentEvent;
public sealed record InputWithdrawn(string RequestId) : AgentEvent;
public sealed record UsageUpdated(TokenUsage Usage) : AgentEvent;
/// <summary>All that the session has used so far, not only in this turn.</summary>
public sealed record TotalsUpdated(SessionTotals Totals) : AgentEvent;
public sealed record LimitsUpdated(IReadOnlyList<UsageWindow> Windows) : AgentEvent;
/// <summary>The slash commands that the agent understands.</summary>
public sealed record CommandsUpdated(IReadOnlyList<AgentCommand> Commands) : AgentEvent;
public sealed record ModelsUpdated(IReadOnlyList<ModelOption> Models) : AgentEvent;
/// <summary>The model that answered last in a conversation that is being read back.</summary>
public sealed record ModelUsed(string Model) : AgentEvent;
/// <summary>The agent itself moved to another mode, for example after a plan was approved.</summary>
public sealed record ModeChanged(PermissionMode Mode) : AgentEvent;
public sealed record Notice(string Text) : AgentEvent;
public sealed record TurnCompleted(TurnOutcome Outcome, string? Error = null) : AgentEvent;
public sealed record SessionExited(string? Error) : AgentEvent;

/// <summary>All that the agent has running next to the conversation. Replaces what was told before.</summary>
public sealed record BackgroundChanged(IReadOnlyList<BackgroundTask> Tasks) : AgentEvent;

public enum BackgroundKind { Shell, Subagent, Other }

/// <summary>A command that goes on while the agent does something else or has ended its turn, or a subagent at work.</summary>
public sealed record BackgroundTask(string Id, BackgroundKind Kind, string Title, DateTimeOffset Since);

public enum TurnOutcome { Completed, Interrupted, Failed }

public enum ChoiceKind { Allow, AllowAlways, Deny }

/// <summary>The agent has a name for the conversation.</summary>
public sealed record TitleSuggested(string Title) : AgentEvent;

public sealed record InputChoice(string Id, string Label, ChoiceKind Kind)
{
    /// <summary>What exactly is allowed, for choices that last.</summary>
    public string? Detail { get; init; }
}

public sealed record QuestionOption(string Label, string? Description);

public sealed record Question(string Id, string Header, string Text, IReadOnlyList<QuestionOption> Options, bool MultiSelect)
{
    /// <summary>Stands between the chosen labels when several are picked.</summary>
    public const string Separator = ", ";

    public bool Optional { get; init; }

    /// <summary>Only the listed options are valid, so there is no free text.</summary>
    public bool OptionsOnly { get; init; }
    public NumberKind Number { get; init; }
}

public enum NumberKind { None, Whole, Any }

/// <summary>The agent is waiting on the user: either an approval (Choices) or questions (Questions).</summary>
public sealed record InputRequest(string Id, string Title, string? Detail, string? Diff,
    IReadOnlyList<InputChoice> Choices, IReadOnlyList<Question> Questions)
{
    /// <summary>Detail is a plan to approve. It stays in the transcript after the answer.</summary>
    public bool IsPlan { get; init; }

    /// <summary>A web page to open when the user allows it.</summary>
    public string? Url { get; init; }
}

/// <summary>
/// ChoiceId answers an approval; Answers (question id to text) answers questions; neither declines.
/// Note is what the user wants the agent to know along with an approval or a denial.
/// </summary>
public sealed record InputAnswer(string? ChoiceId = null, IReadOnlyDictionary<string, string>? Answers = null, string? Note = null);

/// <summary>A message with what is attached to it. Agents get images as they are, and other files by name.</summary>
public sealed record Prompt(string Text, IReadOnlyList<string> ImagePaths)
{
    /// <summary>Another agent wrote it, not the user.</summary>
    public bool ByAgent { get; init; }

    static readonly string[] ImageTypes = [".png", ".jpg", ".jpeg", ".gif", ".webp"];
    public static bool IsImage(string path) => ImageTypes.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Such as "2 images" or "1 file". Empty without attachments.</summary>
    public static string Describe(IReadOnlyCollection<string> attached)
    {
        var noun = attached.All(IsImage) ? "image" : "file";
        return attached.Count switch { 0 => "", 1 => $"1 {noun}", var n => $"{n} {noun}s" };
    }

    /// <summary>What an agent gets: only images are attached, and the text names the other files.</summary>
    public Prompt ForAgent()
    {
        var files = ImagePaths.Where(p => !IsImage(p)).ToList();
        return files.Count == 0 ? this : new($"{Text}\n\nAttached {(files.Count == 1 ? "file" : "files")}, to be read from disk:\n{string.Join('\n', files)}".Trim(), [.. ImagePaths.Where(IsImage)]);
    }
}

public sealed record SessionOptions(string WorkingDirectory, string? Model, string? Effort, PermissionMode Mode, string? ResumeId)
{
    /// <summary>For one question that the prompt holds all of. Agents that can, leave out tools and hooks, and do not remember the session.</summary>
    public bool OneQuestion { get; init; }

    /// <summary>What an agent is told for one question, in place of its long instructions for work on code. With less to send and to read, it answers sooner.</summary>
    internal const string WriterInstructions = "You write one short text, such as a title, a branch name, a commit message or the description of a pull request. The message holds everything you need for it.";

    /// <summary>What Switchyard lets the agent do beyond its own tools. Null for none.</summary>
    public AgentTools? Tools { get; init; }
}

/// <summary>The tools with which an agent calls other agents: an MCP server that the agent starts, as it does those of the user.</summary>
public sealed record AgentTools(string Command, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    public const string Server = "switchyard";
    public const string List = "list_agents", Run = "run_agent", Message = "message_agent", Wait = "wait_for_agents", Stop = "stop_agent";

    /// <summary>These start no work, so the user is not asked about them.</summary>
    public static IReadOnlyList<string> Harmless { get; } = [List, Wait, Stop];

    /// <summary>How long an agent has to wait for a call. More than any call takes.</summary>
    public static TimeSpan Timeout { get; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Whether an agent's name for a tool means one of these. Each agent has its own way to write them, such as "mcp__switchyard__run_agent",
    /// "switchyard: run_agent" or "run_agent (switchyard MCP Server)". It has to be the whole title, because a title can also be a command that only mentions them.
    /// </summary>
    public static bool IsOwn(string title) => OwnName.IsMatch(title);
    static readonly Regex OwnName = new($@"\A(?:(?:mcp_{{1,2}})?{Server}(?:_{{1,2}}|: ?|[/.-])(?:{Names})|(?:{Names}) \({Server}(?: MCP Server)?\))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    const string Names = $"{List}|{Run}|{Message}|{Wait}|{Stop}";

    /// <summary>What a call is about, for when the user is asked to allow it.</summary>
    public static (string Title, string? Detail) Describe(string title, JsonObject input) =>
        title.Contains(Run, StringComparison.OrdinalIgnoreCase) ? ($"Call another agent: {string.Join(", ", new[] { input.Str("agent"), input.Str("model"), input.Str("effort") }.Where(p => p is { Length: > 0 }))}", input.Str("task"))
        : title.Contains(Message, StringComparison.OrdinalIgnoreCase) ? ("Send a message to an agent it called", input.Str("message"))
        : (title, input.Count > 0 ? input.ToJsonString() : null);
}

public interface IAgentSession : IAsyncDisposable
{
    /// <summary>Starts a turn. Progress and the end of the turn arrive as events.</summary>
    Task SendAsync(Prompt prompt);
    Task InterruptAsync();
    Task AnswerAsync(string requestId, InputAnswer answer);

    /// <summary>Hands the agent a message while it works. False when it cannot take one now.</summary>
    Task<bool> SteerAsync(Prompt prompt) => Task.FromResult(false);

    /// <summary>A short name for a conversation that starts with this message. Null when the agent has no way to make one.</summary>
    Task<string?> SuggestTitleAsync(string text) => Task.FromResult<string?>(null);

    /// <summary>A denial can carry the user's note. Otherwise the note follows as a message of its own.</summary>
    bool DenialTakesNote => false;

    /// <summary>Changes the mode of the running turn. False when that has to wait for a new session.</summary>
    Task<bool> SetModeAsync(PermissionMode mode) => Task.FromResult(false);
}

public enum AuthState { Unknown, SignedIn, SignedOut }

public sealed record ProviderStatus(bool Installed, string? ExecutablePath = null, string? Version = null,
    AuthState Auth = AuthState.Unknown, string? Account = null, string? Problem = null, IReadOnlyList<ModelOption>? Models = null, string? Warning = null);

public sealed record DriverInfo(string Id, string Name, string Subscription, string Color)
{
    /// <summary>Shell command that starts the vendor's own sign-in. Switchyard never handles credentials.</summary>
    public string? LoginCommand { get; init; }
    public string? InstallHint { get; init; }
    public string? DocsUrl { get; init; }
    public IReadOnlyList<ModelOption> FallbackModels { get; init; } = [];

    /// <summary>The agent can review its own requests, and approve what looks safe.</summary>
    public bool HasAuto { get; init; }

    /// <summary>How long the agent waits for a tool. Those that do not say may give up after a minute, as many MCP clients do.</summary>
    public TimeSpan ToolPatience { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Describes a model that the agent does not list but runs when asked. Null when the agent runs only what it lists.</summary>
    public Func<string, ModelOption>? Unlisted { get; init; }
}

public enum ServerState { Connected, Starting, NeedsSignIn, Failed, Off }

/// <summary>An MCP server that an agent is set up with.</summary>
public sealed record McpServer(string Name, ServerState State, int Tools, string? Problem = null);

/// <summary>A conversation the agent itself remembers, for example from its own command line.</summary>
public sealed record PastSession(string Id, string Title, DateTimeOffset At);

public interface IAgentDriver
{
    DriverInfo Info { get; }

    /// <summary>Passive check: must not open a session, run hooks or start a login.</summary>
    Task<ProviderStatus> ProbeAsync(CancellationToken ct = default);

    Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default);

    /// <summary>The slash commands in a folder, without sending anything. Null when only a conversation can tell.</summary>
    Task<IReadOnlyList<AgentCommand>?> ListCommandsAsync(string folder, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AgentCommand>?>(null);

    /// <summary>Earlier conversations in a folder, the latest first. Empty when the agent cannot tell.</summary>
    Task<IReadOnlyList<PastSession>> ListSessionsAsync(string folder, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PastSession>>([]);

    /// <summary>The MCP servers an agent has in a folder. Starts them, as a conversation would. Null when the agent cannot tell.</summary>
    Task<IReadOnlyList<McpServer>?> ListServersAsync(string folder, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<McpServer>?>(null);

    /// <summary>Tells what was said and done in one of them, as events.</summary>
    Task ReplayAsync(string folder, string sessionId, Action<AgentEvent> emit, CancellationToken ct = default) => throw new AgentException($"{Info.Name} cannot show earlier conversations.");
}

public class AgentException(string message) : Exception(message);
