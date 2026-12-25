using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Switchyard.Core;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

/// <param name="Days">Null means all of it.</param>
public sealed record UsagePeriod(string Name, int? Days);
public sealed record UsageRow(string Name, string Turns, string Tokens, string Cost);
public sealed record UsageTable(string Title, IReadOnlyList<UsageRow> Rows);

/// <summary>What the agents used, added up by agent, project and day.</summary>
public sealed partial class UsageViewModel(Workspace workspace) : ObservableObject
{
    const int MostRows = 31;

    public static IReadOnlyList<UsagePeriod> Periods { get; } = [new("Today", 1), new("Last 7 days", 7), new("Last 30 days", 30), new("Everything", null)];
    [ObservableProperty] public partial UsagePeriod Period { get; set; } = Periods[1];
    [ObservableProperty] public partial IReadOnlyList<UsageTable> Tables { get; set; } = [];
    [ObservableProperty] public partial UsageRow? Total { get; set; }
    partial void OnPeriodChanged(UsagePeriod value) { if (value is not null) Sync(); }

    public void Sync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var days = workspace.GetUsage().Where(d => Period.Days is not { } n || d.Date > today.AddDays(-n)).ToList();
        Total = days.Count == 0 ? null : Row("Total", days);
        if (days.Count == 0) { Tables = []; return; }
        string Agent(string id) => workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == id)?.Info.Name ?? "An agent that was removed";
        string Project(IEnumerable<UsageDay> of) => of.MaxBy(d => d.Date) is var last && workspace.Projects.FirstOrDefault(p => p.Id == last!.ProjectId)?.Name is { } name ? name : $"{last!.ProjectName} (removed)";
        Tables =
        [
            new("By agent", [.. days.GroupBy(d => d.ProviderId).OrderByDescending(g => g.Sum(d => d.Turns)).Select(g => Row(Agent(g.Key), g))]),
            new("By project", [.. days.GroupBy(d => d.ProjectId).OrderByDescending(g => g.Sum(d => d.Turns)).Select(g => Row(Project(g), g))]),
            new("By day", [.. days.GroupBy(d => d.Date).OrderByDescending(g => g.Key).Take(MostRows).Select(g => Row(g.Key.ToString("ddd d MMM", CultureInfo.CurrentCulture), g))]),
        ];
    }

    static UsageRow Row(string name, IEnumerable<UsageDay> of)
    {
        var days = of.ToList();
        var (turns, tokens, cost) = (days.Sum(d => d.Turns), days.Sum(d => d.Input + d.Output), days.Sum(d => d.CostUsd));
        return new(name, turns == 1 ? "1 turn" : $"{turns:N0} turns", tokens == 0 ? "" : $"{Short(tokens)} tokens", cost == 0 ? "" : $"about ${cost.ToString("N2", CultureInfo.InvariantCulture)}");
    }

    public static string Short(long count) => count switch
    {
        < 1000 => $"{count}",
        < 999_950 => $"{(count / 1000.0).ToString("0.#", CultureInfo.InvariantCulture)}k",
        _ => $"{(count / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture)}M",
    };
}
