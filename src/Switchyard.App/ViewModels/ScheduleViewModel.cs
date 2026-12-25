using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed record DaysChoice(ScheduleDays Days, string Name);

/// <param name="Id">Null leaves it to the agent.</param>
public sealed record EffortChoice(string? Id, string Name);

public sealed record ScheduledTaskViewModel(ScheduledTask Task, string Title, string Detail, string PauseLabel);

/// <summary>Messages that start threads at set times.</summary>
public sealed partial class ScheduleViewModel(Workspace workspace, ObservableCollection<ProjectViewModel> projects, ProjectViewModel loose, Action<string> report, Action<ThreadController> started) : ObservableObject
{
    public static IReadOnlyList<DaysChoice> AllDays { get; } =
    [
        new(ScheduleDays.EveryDay, "Every day"), new(ScheduleDays.Weekdays, "Monday to Friday"),
        .. Enum.GetValues<ScheduleDays>().Where(d => d >= ScheduleDays.Monday).Select(d => new DaysChoice(d, $"Every {d}")),
    ];

    /// <summary>Where a task can run: the projects, and last none of them.</summary>
    public ObservableCollection<ProjectViewModel> Projects { get; } = [loose];

    /// <summary>Changes only what differs, so that the choice in an open form stays.</summary>
    void SyncProjects()
    {
        foreach (var gone in Projects.Where(p => p != loose && !projects.Contains(p)).ToList()) Projects.Remove(gone);
        for (var i = 0; i < projects.Count; i++)
        {
            var at = Projects.IndexOf(projects[i]);
            if (at < 0) Projects.Insert(i, projects[i]);
            else if (at != i) Projects.Move(at, i);
        }
    }

    [ObservableProperty] public partial IReadOnlyList<ScheduledTaskViewModel> Tasks { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DriverInfo> Agents { get; set; } = [];
    [ObservableProperty] public partial bool IsAdding { get; set; }
    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty] public partial ProjectViewModel? Project { get; set; }
    [ObservableProperty] public partial DriverInfo? Agent { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ModelOption> Models { get; set; } = [];
    [ObservableProperty] public partial ModelOption? Model { get; set; }
    [ObservableProperty] public partial IReadOnlyList<EffortChoice> Efforts { get; set; } = [];
    [ObservableProperty] public partial EffortChoice? Effort { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ModeChoice> Modes { get; set; } = ThreadViewModel.Modes;
    [ObservableProperty] public partial ModeChoice Mode { get; set; } = ThreadViewModel.Modes[0];
    [ObservableProperty] public partial DaysChoice Days { get; set; } = AllDays[0];
    [ObservableProperty] public partial string Time { get; set; } = "09:00";
    [ObservableProperty] public partial bool UseWorktree { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SaveLabel))] public partial ScheduledTask? Editing { get; set; }
    public string SaveLabel => Editing is null ? "Add" : "Save";

    partial void OnAgentChanged(DriverInfo? value)
    {
        Models = value is null ? [] : workspace.GetModels(value.Id);
        var last = value is null ? null : workspace.Settings.For(value.Id);
        Choose(last?.LastModel, last?.LastEffort);
        var mode = Mode; // The list lets go of it when its items change.
        Modes = ThreadViewModel.ModesOf(workspace, value?.Id);
        Mode = Modes.Contains(mode) ? mode : Modes[0];
    }

    partial void OnModelChanged(ModelOption? value)
    {
        // A task can run long after this, so "Default" stays a choice of its own.
        var (levels, standard) = ThreadViewModel.EffortsOf(value);
        Efforts = levels.Count == 0 ? [] : [new(null, standard is null or ThreadViewModel.AgentDecides ? "Default effort" : $"Default ({ThreadViewModel.EffortName(standard).ToLowerInvariant()})"),
            .. value!.Efforts.Select(e => new EffortChoice(e, ThreadViewModel.EffortPhrase(e)))];
        Effort = Efforts.FirstOrDefault();
    }

    void Choose(string? model, string? effort)
    {
        // One that the agent does not list right now stays, so that saving another change does not lose it.
        if (model is not null && Models.All(m => m.Id != model)) Models = [.. Models, new ModelOption(model, model, effort is null ? [] : [effort])];
        Model = Models.FirstOrDefault(m => m.Id == (model ?? "default")) ?? Models.FirstOrDefault();
        Effort = Efforts.FirstOrDefault(e => e.Id == effort) ?? Efforts.FirstOrDefault();
    }

    string? ModelName(ScheduledTask task)
    {
        if (task.Model is null or "default" || workspace.Catalog.Drivers.All(d => d.Info.Id != task.ProviderId)) return null;
        return workspace.GetModels(task.ProviderId).FirstOrDefault(m => m.Id == task.Model)?.Name ?? task.Model;
    }

    public void Sync()
    {
        SyncProjects();
        var now = DateTime.Now;
        List<ScheduledTaskViewModel> tasks = [.. workspace.Settings.Schedule.Select(t => new ScheduledTaskViewModel(t, ThreadController.TitleFrom(t.Text), string.Join("  ", new[]
        {
            workspace.FindProject(t.ProjectId)?.Name ?? "",
            workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == t.ProviderId)?.Info.Name ?? "The agent is gone",
            ModelName(t),
            t.Effort is { } effort ? ThreadViewModel.EffortPhrase(effort) : null,
            $"{AllDays.First(d => d.Days == t.Days).Name} at {t.Time.ToString("t", CultureInfo.CurrentCulture)}",
            t.Paused ? "Paused" : t.IsDue(now) ? "Waits for its last thread" : $"Next on {t.Next(now):dddd}",
        }.OfType<string>()), t.Paused ? "Resume" : "Pause"))];
        if (!tasks.SequenceEqual(Tasks)) Tasks = tasks;
    }

    [RelayCommand]
    void Add()
    {
        SyncProjects();
        Editing = null;
        Text = "";
        Agents = workspace.AvailableProviders();
        Agent = Agents.FirstOrDefault(a => a.Id == workspace.Settings.LastProviderId) ?? Agents.FirstOrDefault();
        Project ??= Projects[0];
        IsAdding = true;
    }

    [RelayCommand]
    void Edit(ScheduledTaskViewModel item)
    {
        SyncProjects();
        var task = item.Task;
        Agents = workspace.AvailableProviders();
        if (Agents.All(a => a.Id != task.ProviderId) && workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == task.ProviderId) is { } absent) Agents = [.. Agents, absent.Info];
        Agent = Agents.FirstOrDefault(a => a.Id == task.ProviderId);
        Choose(task.Model, task.Effort);
        Project = Projects.FirstOrDefault(p => p.Project.Id == task.ProjectId);
        (Text, Time, UseWorktree) = (task.Text, task.Time.ToString("t", CultureInfo.CurrentCulture), task.UseWorktree);
        (Mode, Days) = (Modes.FirstOrDefault(m => m.Mode == task.Mode) ?? Modes[0], AllDays.First(d => d.Days == task.Days));
        (Editing, IsAdding) = (task, true);
    }

    [RelayCommand] void Cancel() => (Text, Editing, IsAdding) = ("", null, false);

    [RelayCommand]
    void Save()
    {
        if (Text.Trim() is not { Length: > 0 } text || Project is null || Agent is null) { report("Say what the agent should do, and where."); return; }
        if (!TimeOnly.TryParse(Time, CultureInfo.CurrentCulture, out var time) && !TimeOnly.TryParse(Time, CultureInfo.InvariantCulture, out time)) { report($"“{Time}” is not a time. Write it like 09:00."); return; }
        lock (workspace.Settings.Gate)
        {
            var task = Editing ?? new ScheduledTask { ProjectId = Project.Project.Id, Text = text, ProviderId = Agent.Id };
            // A new time counts from now on. Otherwise one that has passed today would start at once.
            if ((task.Days, task.Time) != (Days.Days, time)) task.Since = DateTime.Now;
            (task.ProjectId, task.Text, task.ProviderId, task.Mode) = (Project.Project.Id, text, Agent.Id, Mode.Mode);
            (task.Model, task.Effort) = (Model is null or { Id: "default" } ? null : Model.Id, Effort?.Id);
            (task.UseWorktree, task.Days, task.Time) = (UseWorktree, Days.Days, time);
            if (Editing is null) workspace.Settings.Schedule.Add(task);
        }
        workspace.SaveSettings();
        Cancel();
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
        if (Editing == task.Task) Cancel();
        workspace.SaveSettings();
        Sync();
    }
}
