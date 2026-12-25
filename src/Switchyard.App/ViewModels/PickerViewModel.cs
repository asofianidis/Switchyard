using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Switchyard.App.ViewModels;

public sealed record PickerItem(string Title, string? Detail, string? Aside, Func<Task>? Choose);

/// <summary>A list over the window to choose one thing from. Typing narrows it down.</summary>
public sealed partial class PickerViewModel(string title, string? note, string empty, Action close) : ObservableObject
{
    const int Most = 100;
    readonly List<PickerItem> _all = [];

    public string Title { get; } = title;
    [ObservableProperty] public partial string? Note { get; set; } = note;
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<PickerItem> Items { get; set; } = [];
    [ObservableProperty] public partial string? Status { get; set; } = "Looking…";
    [ObservableProperty] public partial bool Busy { get; set; }

    partial void OnFilterChanged(string value) => Show();

    public void Add(IEnumerable<PickerItem> items) { _all.AddRange(items); Show(); }

    bool _done;
    public void Done(string? problem = null)
    {
        _done = true;
        if (problem is not null) Note = string.Join('\n', new[] { Note, problem }.OfType<string>());
        Show();
    }

    void Show()
    {
        var text = Filter.Trim();
        Items = [.. _all.Where(i => $"{i.Title} {i.Detail}".Contains(text, StringComparison.OrdinalIgnoreCase)).Take(Most)];
        Status = Items.Count > 0 ? null : !_done ? "Looking…" : _all.Count == 0 ? empty : "Nothing matches";
    }

    static bool CanChoose(PickerItem? item) => item?.Choose is not null;

    [RelayCommand(CanExecute = nameof(CanChoose))]
    async Task Choose(PickerItem item)
    {
        if (Busy || item.Choose is null) return;
        Busy = true;
        Status = "Opening…";
        try { await item.Choose(); }
        finally { close(); }
    }

    [RelayCommand] void Cancel() => close();
}
