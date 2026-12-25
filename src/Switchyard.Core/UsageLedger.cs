namespace Switchyard.Core;

/// <summary>What a provider's session has used since it began. Null where the agent does not tell.</summary>
public sealed record SessionTotals(long? Input, long? Output, decimal? CostUsd);

/// <summary>One agent's work in one project on one day. It outlives the threads it came from.</summary>
public sealed class UsageDay
{
    public DateOnly Date { get; set; }
    public required string ProviderId { get; set; }
    public required string ProjectId { get; set; }

    /// <summary>As it was called then, for when the project is gone.</summary>
    public string ProjectName { get; set; } = "";
    public int Turns { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
    public decimal CostUsd { get; set; }
}

public static class UsageLedger
{
    /// <summary>
    /// What was used since the last totals. A resumed session goes on counting where it was, but one whose process ended
    /// badly starts from zero again, and then all of it is new.
    /// </summary>
    public static SessionTotals Since(SessionTotals? before, SessionTotals now)
    {
        // The parts are reset together, so any of them tells.
        if (before is null || now.Input < before.Input || now.Output < before.Output || now.CostUsd < before.CostUsd) return now;
        return new(now.Input - (before.Input ?? 0), now.Output - (before.Output ?? 0), now.CostUsd - (before.CostUsd ?? 0));
    }
}
