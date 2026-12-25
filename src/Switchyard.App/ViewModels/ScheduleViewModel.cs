using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed record DaysChoice(ScheduleDays Days, string Name);

public sealed record ScheduledTaskViewModel(ScheduledTask Task, string Title, string Detail, string PauseLabel);

/// <summary>Messages that start threads at set times.</summary>
public sealed partial class ScheduleViewModel(Workspace workspace, ObservableCollection<ProjectViewModel> projects, Action<string> report, Action<ThreadController> started) : ObservableObject
{
    public static IReadOnlyList<DaysChoice> AllDays { get; } =
    [
        new(ScheduleDays.EveryDay, "Every day"), new(ScheduleDays.Weekdays, "Monday to Friday"),
        .. Enum.GetValues<ScheduleDays>().Where(d => d >= ScheduleDays.Monday).Select(d => new DaysChoice(d, $"Every {d}")),
    ];

    public ObservableCollection<ProjectViewModel> Projects => projects;
    [ObservableProperty] public partial IReadOnlyList<ScheduledTaskViewModel> Tasks { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DriverInfo> Agents { get; set; } = [];
    [ObservableProperty] public partial bool IsAdding { get; set; }
    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty] public partial ProjectViewModel? Project { get; set; }
    [ObservableProperty] public partial DriverInfo? Agent { get; set; }
    [ObservableProperty] public partial ModeChoice Mode { get; set; } = ThreadViewModel.Modes[0];
    [ObservableProperty] public partial DaysChoice Days { get; set; } = AllDays[0];
    [ObservableProperty] public partial string Time { get; set; } = "09:00";
    [ObservableProperty] public partial bool UseWorktree { get; set; } = true;

    public void Sync()
    {
        var now = DateTime.Now;
        List<ScheduledTaskViewModel> tasks = [.. workspace.Settings.Schedule.Select(t => new ScheduledTaskViewModel(t, ThreadController.TitleFrom(t.Text), string.Join("  ", new[]
        {
            workspace.Projects.FirstOrDefault(p => p.Id == t.ProjectId)?.Name ?? "",
            workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == t.ProviderId)?.Info.Name ?? "The agent is gone",
            $"{AllDays.First(d => d.Days == t.Days).Name} at {t.Time.ToString("t", CultureInfo.CurrentCulture)}",
            t.Paused ? "Paused" : t.IsDue(now) ? "Waits for its last thread" : $"Next on {t.Next(now):dddd}",
        }), t.Paused ? "Resume" : "Pause"))];
        if (!tasks.SequenceEqual(Tasks)) Tasks = tasks;
    }

    [RelayCommand]
    void Add()
    {
        Agents = workspace.AvailableProviders();
        Agent = Agents.FirstOrDefault(a => a.Id == workspace.Settings.LastProviderId) ?? Agents.FirstOrDefault();
        Project ??= projects.FirstOrDefault();
        IsAdding = true;
    }

    [RelayCommand] void Cancel() => IsAdding = false;

    [RelayCommand]
    void Save()
    {
        if (Text.Trim() is not { Length: > 0 } text || Project is null || Agent is null) { report("Say what the agent should do, and in which project."); return; }
        if (!TimeOnly.TryParse(Time, CultureInfo.CurrentCulture, out var time) && !TimeOnly.TryParse(Time, CultureInfo.InvariantCulture, out time)) { report($"“{Time}” is not a time. Write it like 09:00."); return; }
        lock (workspace.Settings.Gate) workspace.Settings.Schedule.Add(new ScheduledTask { ProjectId = Project.Project.Id, Text = text, ProviderId = Agent.Id, Mode = Mode.Mode, UseWorktree = UseWorktree, Days = Days.Days, Time = time });
        workspace.SaveSettings();
        (Text, IsAdding) = ("", false);
        Sync();
    }

    [RelayCommand]
    void TogglePause(ScheduledTaskViewModel task)
    {
        (task.Task.Paused, task.Task.Since) = (!task.Task.Paused, DateTime.Now);
        workspace.SaveSettings();
        Sync();
    }

    [RelayCommand] void RunNow(ScheduledTaskViewModel task) { started(workspace.Start(task.Task, DateTime.Now)); Sync(); }

    [RelayCommand]
    void Remove(ScheduledTaskViewModel task)
    {
        lock (workspace.Settings.Gate) workspace.Settings.Schedule.Remove(task.Task);
        workspace.SaveSettings();
        Sync();
    }
}
