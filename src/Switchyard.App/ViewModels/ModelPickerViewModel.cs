using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Switchyard.App.ViewModels;

/// <summary>An agent with the models that it offers. The older ones are folded away until asked for.</summary>
public sealed record ModelGroup(ProviderChoice Provider, IReadOnlyList<AgentOption> Options, IReadOnlyList<AgentOption> Older, bool HasOlder, bool ShowsOlder);

/// <summary>
/// The one place to choose who does the work: every agent with its models, how hard it thinks,
/// and, before the first message, whether several of them get the same task.
/// </summary>
public sealed partial class ModelPickerViewModel(PaneViewModel pane) : ObservableObject
{
    public PaneViewModel Pane { get; } = pane;
    ThreadViewModel? _thread;
    List<AgentOption> _shown = [];
    readonly HashSet<string> _unfolded = [];

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<ModelGroup> Groups { get; set; } = [];
    [ObservableProperty] public partial bool NothingFound { get; set; }
    [ObservableProperty] public partial bool IsComparing { get; set; }
    [ObservableProperty] public partial string CompareLabel { get; set; } = "";
    [ObservableProperty] public partial AgentOption? Highlighted { get; set; }

    public void Open()
    {
        Close();
        if (Pane.Selected is not { } thread) return;
        _thread = thread;
        thread.PropertyChanged += OnThreadChanged;
        IsComparing = false;
        _unfolded.Clear();
        Load();
        // What is in use is never hidden.
        if (Pane.Main.AgentOptions.FirstOrDefault(o => o.IsCurrent) is { Model.Older: true } current) _unfolded.Add(current.Provider.Id);
        Filter = "";
        Show();
    }

    public void Close()
    {
        if (_thread is not null) _thread.PropertyChanged -= OnThreadChanged;
        _thread = null;
    }

    void Load()
    {
        var chosen = Pane.Main.AgentOptions.Where(o => o.Chosen).Select(o => o.Key).ToHashSet();
        Pane.Main.LoadAgentOptionsCommand.Execute(_thread);
        if (IsComparing) foreach (var option in Pane.Main.AgentOptions) option.Chosen = chosen.Contains(option.Key);
        MarkCurrent();
    }

    void OnThreadChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName is nameof(ThreadViewModel.Provider) or nameof(ThreadViewModel.Model)) MarkCurrent();
        // An agent can report its models while the list is open. Most reports change nothing.
        else if (change.PropertyName is nameof(ThreadViewModel.Providers) or nameof(ThreadViewModel.Models) && _thread is { } thread
            && !Pane.Main.OptionsFor(thread).Select(o => (o.Key, o.Name, o.Detail)).SequenceEqual(Pane.Main.AgentOptions.Select(o => (o.Key, o.Name, o.Detail)))) { Load(); Show(); }
    }

    void MarkCurrent()
    {
        foreach (var option in Pane.Main.AgentOptions) option.IsCurrent = option.Provider.Id == _thread?.Provider?.Id && option.Model.Id == _thread?.Model?.Id;
    }

    partial void OnFilterChanged(string value) => Show();

    void Show()
    {
        var words = Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var searching = words.Length > 0;
        var found = Pane.Main.AgentOptions.Where(o => words.All(w => $"{o.Provider.Name} {o.Model.Name} {o.Model.Id}".Contains(w, StringComparison.OrdinalIgnoreCase)));
        Groups = [.. found.GroupBy(o => o.Provider).Select(g =>
        {
            var older = g.Where(o => o.Model.Older).ToList();
            var open = searching || _unfolded.Contains(g.Key.Id);
            return new ModelGroup(g.Key, [.. g.Where(o => !o.Model.Older)], open ? older : [], !searching && older.Count > 0, open);
        })];
        _shown = [.. Groups.SelectMany(g => g.Options.Concat(g.Older))];
        NothingFound = _shown.Count == 0;
        Highlighted = !searching ? _shown.FirstOrDefault(o => o.IsCurrent) ?? _shown.FirstOrDefault() : _shown.FirstOrDefault();
        CountChosen();
    }

    partial void OnHighlightedChanged(AgentOption? oldValue, AgentOption? newValue)
    {
        if (oldValue is not null) oldValue.IsHighlighted = false;
        if (newValue is not null) newValue.IsHighlighted = true;
    }

    public void Move(int step)
    {
        if (_shown.Count == 0) return;
        var at = Highlighted is null ? -1 : _shown.IndexOf(Highlighted);
        Highlighted = _shown[(at + step + _shown.Count) % _shown.Count];
    }

    [RelayCommand]
    void Pick(AgentOption option)
    {
        Highlighted = option;
        if (IsComparing) { option.Chosen = !option.Chosen; CountChosen(); }
        else _thread?.Choose(option.Provider.Id, option.Model.Id);
    }

    [RelayCommand]
    void ToggleOlder(ModelGroup group)
    {
        if (!_unfolded.Remove(group.Provider.Id)) _unfolded.Add(group.Provider.Id);
        Show();
    }

    [RelayCommand] void ToggleComparing() => IsComparing = !IsComparing;

    void CountChosen()
    {
        var count = Pane.Main.AgentOptions.Count(o => o.Chosen);
        CompareLabel = count < 2 ? "Choose at least two" : $"Send to {count} agents";
    }
}
