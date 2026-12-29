using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.App.Controls;
using Switchyard.Core;

namespace Switchyard.App.ViewModels;

public abstract class EntryViewModel(ThreadEntry entry) : ObservableObject
{
    public ThreadEntry Entry { get; } = entry;
    public abstract void Sync();

    public static EntryViewModel Create(ThreadEntry entry) => entry.Kind switch
    {
        EntryKind.User => new UserEntry(entry),
        EntryKind.Assistant => new AssistantEntry(entry),
        EntryKind.Reasoning => new ReasoningEntry(entry),
        EntryKind.Tool => new ToolEntry(entry),
        EntryKind.Plan => new PlanEntry(entry),
        EntryKind.Error => new ErrorEntry(entry),
        _ when entry.Switch is not null => new SwitchEntry(entry),
        _ => new NoticeEntry(entry),
    };
}

public abstract partial class TextEntry(ThreadEntry entry) : EntryViewModel(entry)
{
    [ObservableProperty] public partial string Text { get; set; } = entry.Text;
    [ObservableProperty] public partial bool Streaming { get; set; } = entry.Streaming;
    public override void Sync() { Text = Entry.Text; Streaming = Entry.Streaming; }
}

public sealed partial class UserEntry(ThreadEntry entry) : TextEntry(entry)
{
    [ObservableProperty] public partial TurnChanges? Changes { get; set; } = entry.Changes;
    public string? ChangesAction => ActionFor(Changes);
    public string? ChangesTip => TipFor(Changes);
    public bool HasChanges => Changes is not null;
    partial void OnChangesChanged(TurnChanges? value) { OnPropertyChanged(nameof(ChangesAction)); OnPropertyChanged(nameof(ChangesTip)); OnPropertyChanged(nameof(HasChanges)); }
    public override void Sync() { base.Sync(); Changes = Entry.Changes; }

    public static string Files(int count) => count == 1 ? "1 file" : $"{count} files";
    public static string? ActionFor(TurnChanges? changes) => changes is null ? null : changes.Undone ? "Redo changes" : "Undo changes";
    public static string? TipFor(TurnChanges? changes) => changes is null ? null
        : $"{(changes.Undone ? "Puts back" : "Takes back")} what changed on disk during this turn, in {Files(changes.Count)}:\n{string.Join('\n', changes.Names)}{(changes.Count > changes.Names.Count ? $"\nand {changes.Count - changes.Names.Count} more" : "")}\nCommits stay.{(changes.Shared ? "\nAnother thread worked in this folder at the same time, so some of this may be its work." : "")}";

    public IReadOnlyList<ImageViewModel> Images { get; } = entry.Images?.Select(p => new ImageViewModel(p)).ToList() ?? [];
}
public sealed class AssistantEntry(ThreadEntry entry) : TextEntry(entry);
public sealed class NoticeEntry(ThreadEntry entry) : TextEntry(entry);
/// <summary>Another agent or model goes on from here.</summary>
public sealed class SwitchEntry(ThreadEntry entry) : TextEntry(entry);
public sealed class ErrorEntry(ThreadEntry entry) : TextEntry(entry);

public sealed partial class ReasoningEntry(ThreadEntry entry) : TextEntry(entry)
{
    [ObservableProperty] public partial bool Expanded { get; set; }
    [RelayCommand] void Toggle() => Expanded = !Expanded;
}

public sealed partial class ToolEntry : EntryViewModel
{
    ToolCall? _shown;

    public ToolEntry(ThreadEntry entry) : base(entry) => Sync();

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string? Detail { get; set; }
    [ObservableProperty] public partial string? Output { get; set; }
    [ObservableProperty] public partial string? Diff { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ImageViewModel> Images { get; set; } = [];
    [ObservableProperty] public partial IconKind Icon { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsFailed { get; set; }
    [ObservableProperty] public partial string? Counts { get; set; }
    [ObservableProperty] public partial int Added { get; set; }
    [ObservableProperty] public partial int Removed { get; set; }
    [ObservableProperty] public partial bool Expanded { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "";

    /// <summary>The thread of the agent that was called, if this is such a call.</summary>
    public string? ThreadId => Entry.Tool?.ThreadId;
    [ObservableProperty] public partial bool NeedsUser { get; set; }

    [RelayCommand] void Toggle() => Expanded = !Expanded;

    public override void Sync()
    {
        if (Entry.Tool is not { } tool || ReferenceEquals(tool, _shown)) return;
        _shown = tool;
        Title = tool.Title;
        Detail = tool.Detail;
        Output = Ansi.Plain(tool.Output ?? "").TrimEnd() is { Length: > 0 } output ? output : null;
        Diff = tool.Diff;
        if (!(tool.Images ?? []).SequenceEqual(Images.Select(i => i.Path))) Images = [.. (tool.Images ?? []).Select(p => new ImageViewModel(p))];
        IsRunning = tool.Status == ToolStatus.Running;
        IsFailed = tool.Status == ToolStatus.Failed;
        NeedsUser = tool.NeedsUser;
        StatusText = tool.NeedsUser ? "Needs you" : tool.Status switch { ToolStatus.Running => "Running", ToolStatus.Failed => "Failed", ToolStatus.Cancelled => "Stopped", _ => "" };
        Icon = tool.Kind switch
        {
            ToolKind.Execute => IconKind.Terminal, ToolKind.Edit => IconKind.Edit, ToolKind.Read => IconKind.File, ToolKind.Search => IconKind.Search,
            ToolKind.Fetch => IconKind.Globe, ToolKind.Agent => IconKind.Agent, _ => IconKind.Dot,
        };
        if (Images.Count > 0) Counts = Images.Count == 1 ? "1 image" : $"{Images.Count} images";
        if (tool.Diff is { } diff)
        {
            var lines = diff.Split('\n');
            (Added, Removed) = (lines.Count(l => l.StartsWith('+')), lines.Count(l => l.StartsWith('-')));
        }
    }
}

public sealed record StepViewModel(string Text, bool Done, bool Current)
{
    public bool Ahead => !Done && !Current;
}

public sealed partial class PlanEntry : EntryViewModel
{
    public PlanEntry(ThreadEntry entry) : base(entry) => Sync();
    [ObservableProperty] public partial IReadOnlyList<StepViewModel> Steps { get; set; } = [];
    [ObservableProperty] public partial string Summary { get; set; } = "";
    IReadOnlyList<PlanStep>? _shown;

    public override void Sync()
    {
        if (Entry.Plan is not { } plan || ReferenceEquals(plan, _shown)) return;
        _shown = plan;
        Steps = plan.Select(s => new StepViewModel(s.Text, s.Status == StepStatus.Completed, s.Status == StepStatus.InProgress)).ToList();
        Summary = $"{plan.Count(s => s.Status == StepStatus.Completed)} of {plan.Count} done";
    }
}
