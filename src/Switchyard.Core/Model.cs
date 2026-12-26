using System.Text.Json.Serialization;
using Switchyard.Core.Providers;

namespace Switchyard.Core;

/// <summary>What the agent may do without asking. Each driver maps this to its own native controls.</summary>
public enum PermissionMode { Ask, AutoEdit, Plan, FullAccess, Auto }

public enum ThreadStatus { Idle, Starting, Running, NeedsInput, Failed }

public enum EntryKind { User, Assistant, Reasoning, Tool, Plan, Notice, Error }

public enum ToolKind { Read, Edit, Execute, Search, Fetch, Agent, Other }

public enum ToolStatus { Running, Completed, Failed, Cancelled }

public sealed record ToolCall(string Id, ToolKind Kind, string Title)
{
    public string? Detail { get; init; }
    public string? Output { get; init; }
    public string? Diff { get; init; }
    /// <summary>Files with the images that it returned, such as screenshots.</summary>
    public IReadOnlyList<string>? Images { get; init; }
    public ToolStatus Status { get; init; } = ToolStatus.Running;

    /// <summary>The thread of the agent that this call started or sent a message to.</summary>
    public string? ThreadId { get; init; }

    /// <summary>That agent waits for the user.</summary>
    public bool NeedsUser { get; init; }
}

public enum StepStatus { Pending, InProgress, Completed }

public sealed record PlanStep(string Text, StepStatus Status);

/// <param name="Version">The exact model behind a name that moves with new releases, such as "Opus 5.6" for the default.</param>
/// <param name="Older">Replaced by a newer model, but still offered.</param>
public sealed record ModelOption(string Id, string Name, IReadOnlyList<string> Efforts, string? Description = null, string? Version = null, bool Older = false)
{
    /// <summary>The level that the model uses unless told otherwise. Null when the agent does not say.</summary>
    public string? DefaultEffort { get; init; }

    static readonly string[] Ranks = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    /// <summary>From least to most, as agents list them either way. Levels with other names stay as they came.</summary>
    public static List<string> InOrder(IEnumerable<string> efforts)
    {
        List<string> all = [.. efforts.Distinct()];
        return all.All(e => Ranks.Contains(e)) ? [.. all.OrderBy(e => Array.IndexOf(Ranks, e))] : all;
    }
}

public sealed record UsageWindow(string Name, double UsedFraction, DateTimeOffset? ResetsAt);

public sealed record TokenUsage(long ContextTokens, long? ContextWindow, decimal? CostUsd = null);

public sealed class Project
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public required string Name { get; set; }
    public required string Path { get; set; }

    /// <summary>Runs in every new worktree before its agent starts, such as `npm install`.</summary>
    public string? SetupCommand { get; set; }
}

/// <summary>
/// What changed on disk during a turn, as two snapshots of the files. Names holds the first few. Shared means that
/// another thread worked in the same folder at the time, so some of it may be that thread's work.
/// </summary>
public sealed record TurnChanges(string Before, string After, int Count, IReadOnlyList<string> Names, bool Undone = false, bool Shared = false);

/// <summary>Another agent or model takes over. The names are those of the agents. Pending until the first message that it gets.</summary>
public sealed record AgentSwitch(string From, string To, bool Pending);

/// <summary>One item in a thread's transcript. Mutated only while the owning controller holds its lock.</summary>
public sealed class ThreadEntry
{
    /// <summary>On a message of the user: what its turn changed.</summary>
    public TurnChanges? Changes { get; set; }
    /// <summary>On a notice that says who goes on with the conversation.</summary>
    public AgentSwitch? Switch { get; set; }
    public required string Id { get; init; }
    public required EntryKind Kind { get; init; }
    public string Text { get; set; } = "";
    public ToolCall? Tool { get; set; }
    public IReadOnlyList<PlanStep>? Plan { get; set; }
    public IReadOnlyList<string>? Images { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;
    public bool Streaming { get; set; }
}

public sealed record AgentCommand(string Name, string? Description);

public sealed class ThreadRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public required string ProjectId { get; set; }
    public string Title { get; set; } = "New thread";
    /// <summary>The title as it was made without the user, who may have changed it since.</summary>
    public string? AutoTitle { get; set; }
    public required string ProviderId { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public PermissionMode Mode { get; set; } = PermissionMode.Ask;

    /// <summary>Create an isolated git worktree when the first message is sent.</summary>
    public bool UseWorktree { get; set; }
    public string? WorktreePath { get; set; }

    /// <summary>The name of the folder that a thread without a project works in, so that it is still found when the data folder moves. Its forks work there too.</summary>
    public string? Folder { get; set; }

    /// <summary>The ref a new worktree starts from; null means the commit that is checked out.</summary>
    public string? WorktreeBase { get; set; }

    /// <summary>The provider's own session id, and the provider that issued it.</summary>
    public string? NativeSessionId { get; set; }
    public string? NativeProviderId { get; set; }

    /// <summary>Who got the last message. The provider and model above are for the next one. Null before the first.</summary>
    public string? UsedProviderId { get; set; }
    public string? UsedModel { get; set; }

    /// <summary>The conversation so far still has to be told to the provider's session, which did not take part in it.</summary>
    public bool Untold { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public bool Archived { get; set; }
    public bool Pinned { get; set; }

    /// <summary>When the user, or a merged pull request, marked it as done. Null while it is open.</summary>
    public DateTimeOffset? SettledAt { get; set; }

    /// <summary>When the user last took that back. Pull requests merged before then do not settle it again.</summary>
    public DateTimeOffset? ReopenedAt { get; set; }

    /// <summary>The last branch it worked on, other than the default one. Its pull request is this thread's.</summary>
    public string? Branch { get; set; }

    /// <summary>The thread whose agent started this one. Null for those that the user started.</summary>
    public string? ParentId { get; set; }

    /// <summary>The latest message came from that agent, so the answer is for it and not for the user.</summary>
    public bool ByAgent { get; set; }

    /// <summary>Shared by the threads that were given the same task to compare.</summary>
    public string? GroupId { get; set; }
    public TokenUsage? Usage { get; set; }

    /// <summary>What the agents before the current one cost. Usage includes it, while an agent only tells its own.</summary>
    public decimal? EarlierCostUsd { get; set; }

    /// <summary>What the provider's session had used when it last told, so that only what is new gets counted.</summary>
    public SessionTotals? Counted { get; set; }

    /// <summary>The session began outside of Switchyard, and what it used there is not known yet.</summary>
    public bool CountsFromNext { get; set; }
    public List<ThreadEntry> Entries { get; set; } = [];

    /// <summary>Messages waiting for the current turn to end.</summary>
    public List<Prompt> Queue { get; set; } = [];

    /// <summary>Queued messages that will not be sent on their own any more, for the composer to pick up.</summary>
    public List<Prompt> Returned { get; set; } = [];

    /// <summary>The page shown beside the conversation.</summary>
    public string? PreviewUrl { get; set; }

    /// <summary>What the user has typed but not sent.</summary>
    public string Draft { get; set; } = "";
    public List<string> DraftImages { get; set; } = [];
}

public sealed class ProviderSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Overrides the executable found on PATH.</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>
    /// Off by default: an API key left in the shell would make the CLI bill the key
    /// instead of using the subscription the user signed in with.
    /// </summary>
    public bool UseEnvironmentApiKeys { get; set; }

    /// <summary>What new threads with this provider start with.</summary>
    public string? LastModel { get; set; }
    public string? LastEffort { get; set; }
}

/// <summary>
/// The same tool once more, with another account. It starts through a command of the user's own (an alias, a function or a
/// script), or else as usual but with another settings folder.
/// </summary>
public sealed class ProviderInstance
{
    public required string Id { get; set; }

    /// <summary>The provider that it is an instance of, such as "claude".</summary>
    public required string ProviderId { get; set; }
    public required string Name { get; set; }

    /// <summary>What it says is never kept, because it can hold a key.</summary>
    public string? Command { get; set; }

    /// <summary>Its settings folder. With a command, only as far as that can be told, and only to read from.</summary>
    public string? Folder { get; set; }

    /// <summary>Found by looking, and not entered by the user.</summary>
    public bool Found { get; set; }

    /// <summary>A folder as people write it, such as ~/.claude-work.</summary>
    public static string Short(string? folder)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + Path.DirectorySeparatorChar;
        return folder is null ? "" : folder.StartsWith(home, StringComparison.Ordinal) ? "~" + folder[(home.Length - 1)..] : folder;
    }
}

public sealed class CustomAgent
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Command { get; set; }
    public List<string> Arguments { get; set; } = [];
}

public enum ScheduleDays { EveryDay, Weekdays, Monday, Tuesday, Wednesday, Thursday, Friday, Saturday, Sunday }

/// <summary>A message that starts a thread of its own at a set time, while the app is open.</summary>
public sealed class ScheduledTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public required string ProjectId { get; set; }
    public required string Text { get; set; }
    public required string ProviderId { get; set; }

    /// <summary>Null is the agent's own default. Never what the user happened to pick last in some thread.</summary>
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public PermissionMode Mode { get; set; }
    public bool UseWorktree { get; set; }
    public ScheduleDays Days { get; set; }
    public TimeOnly Time { get; set; }
    public bool Paused { get; set; }

    /// <summary>Everything due until then is settled.</summary>
    public DateTime Since { get; set; } = DateTime.Now;
    public string? LastThreadId { get; set; }

    bool On(DayOfWeek day) => Days switch
    {
        ScheduleDays.EveryDay => true,
        ScheduleDays.Weekdays => day is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
        _ => day == (DayOfWeek)(((int)Days - (int)ScheduleDays.Monday + 1) % 7),
    };

    /// <summary>The first time after a moment, by the clock on the wall.</summary>
    public DateTime Next(DateTime after)
    {
        for (var day = after.Date; ; day = day.AddDays(1))
            if (On(day.DayOfWeek) && day + Time.ToTimeSpan() is var at && at > after) return at;
    }

    /// <summary>Missed ones, such as during sleep, still count on the same day, and only once.</summary>
    public bool IsDue(DateTime now) => !Paused && On(now.DayOfWeek) && now.Date + Time.ToTimeSpan() is var at && at > Since && at <= now;
}

/// <summary>A message of the user's own to use again.</summary>
public sealed record SavedPrompt(string Name, string Text)
{
    /// <summary>What to type after a slash to find it.</summary>
    [JsonIgnore]
    public string Command => string.Join('-', Name.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

public enum AppTheme { System, Light, Dark }

public sealed class AppSettings
{
    public Dictionary<string, ProviderSettings> Providers { get; set; } = [];
    public List<CustomAgent> CustomAgents { get; set; } = [];
    public List<ProviderInstance> Instances { get; set; } = [];
    public Dictionary<string, List<ModelOption>> ModelCache { get; set; } = [];

    /// <summary>The last known slash commands, by provider and project, because projects can add their own.</summary>
    public Dictionary<string, List<AgentCommand>> CommandCache { get; set; } = [];
    public string? LastProviderId { get; set; }

    /// <summary>The agent that writes thread titles, commit messages and pull requests. Null leaves that to each thread's own.</summary>
    public string? TextProviderId { get; set; }

    /// <summary>Its model for that. Null is the agent's own default.</summary>
    public string? TextModel { get; set; }

    /// <summary>How hard it thinks for that. Null is "low" where the model has it, and otherwise up to the agent.</summary>
    public string? TextEffort { get; set; }
    public PermissionMode LastMode { get; set; } = PermissionMode.Ask;

    /// <summary>What new threads may do. Null is what was chosen last.</summary>
    public PermissionMode? DefaultMode { get; set; }

    [JsonIgnore] public PermissionMode NewThreadMode => DefaultMode ?? LastMode;
    public string? LastThreadId { get; set; }

    /// <summary>The threads shown side by side, from left to right.</summary>
    public List<string> OpenThreadIds { get; set; } = [];

    public double TerminalHeight { get; set; } = 260;
    public bool ShowTerminal { get; set; }

    /// <summary>How wide each of them is, relative to the others.</summary>
    public List<double> PaneWeights { get; set; } = [];

    /// <summary>Tell the user when an agent finishes or needs them while they are in another app.</summary>
    public bool Notifications { get; set; } = true;

    /// <summary>The computer does not go to sleep by itself while an agent works.</summary>
    public bool KeepAwake { get; set; } = true;

    /// <summary>Ask GitHub once a day whether there is a newer version.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public List<ScheduledTask> Schedule { get; set; } = [];
    public List<SavedPrompt> Prompts { get; set; } = [];

    /// <summary>Closing the window leaves the app running, with an icon to bring it back.</summary>
    public bool KeepRunning { get; set; }

    public AppTheme Theme { get; set; }

    /// <summary>The sidebar groups threads by what they wait for instead of by project.</summary>
    public bool InboxSidebar { get; set; }
    public double Zoom { get; set; } = 1;

    /// <summary>Enter adds a line, and Ctrl or Command with Enter sends.</summary>
    public bool SendWithModifier { get; set; }
    public bool WorktreeByDefault { get; set; }

    /// <summary>Agents get tools with which they can call the other agents.</summary>
    public bool AgentsCallAgents { get; set; } = true;

    /// <summary>The command of a known editor, or a command line of the user's own. Null picks the first one found.</summary>
    public string? Editor { get; set; }

    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool Maximized { get; set; }
    public double PanelWidth { get; set; } = 380;

    [JsonIgnore]
    public object Gate { get; } = new();

    public ProviderSettings For(string providerId)
    {
        lock (Gate)
        {
            if (!Providers.TryGetValue(providerId, out var settings))
                Providers[providerId] = settings = new ProviderSettings();
            return settings;
        }
    }
}
