using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Switchyard.App.ViewModels;

/// <summary>An agent with the models that it offers. The older ones are folded away until asked for.</summary>
public sealed record ModelGroup(ProviderChoice Provider, IReadOnlyList<AgentOption> Options, IReadOnlyList<AgentOption> Older, bool HasOlder, bool ShowsOlder, bool ShowsName);

/// <summary>Stands for one agent above the list. Chosen counts its models that get the task, when several do.</summary>
public sealed record ProviderTab(ProviderChoice Provider, bool IsOpen, int Chosen);

/// <summary>One of the effort levels that the highlighted model has.</summary>
public sealed record EffortLevel(string Id, string Name, bool IsOn, string? Tip);

/// <summary>
/// The one place to choose who does the work: a tab for every agent with its models, how hard it thinks,
/// and, before the first message, whether several of them get the same task.
/// </summary>
public sealed partial class ModelPickerViewModel(PaneViewModel pane) : ObservableObject
{
    public PaneViewModel Pane { get; } = pane;
    ThreadViewModel? _thread;
    List<AgentOption> _shown = [];
    readonly HashSet<string> _unfolded = [];
    string? _open;

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<ProviderTab> Tabs { get; set; } = [];

    /// <summary>The open tab's models, or what a search found among all agents.</summary>
    [ObservableProperty] public partial IReadOnlyList<ModelGroup> Groups { get; set; } = [];
    [ObservableProperty] public partial bool NothingFound { get; set; }
    [ObservableProperty] public partial bool IsComparing { get; set; }
    [ObservableProperty] public partial string CompareLabel { get; set; } = "";
    [ObservableProperty] public partial AgentOption? Highlighted { get; set; }

    // For the highlighted model, which can be one that is only looked at.
    [ObservableProperty] public partial string EffortTitle { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<EffortLevel> Efforts { get; set; } = [];

    public void Open()
    {
        Close();
        if (Pane.Selected is not { } thread) return;
        _thread = thread;
        thread.PropertyChanged += OnThreadChanged;
        IsComparing = false;
        _unfolded.Clear();
        _open = thread.Provider?.Id;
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
        if (change.PropertyName is nameof(ThreadViewModel.Provider) or nameof(ThreadViewModel.Model)) { MarkCurrent(); ShowEfforts(); }
        else if (change.PropertyName is nameof(ThreadViewModel.Effort) or nameof(ThreadViewModel.EffortLabel)) ShowEfforts();
        // An agent can report its models while the list is open. Most reports change nothing.
        else if (change.PropertyName is nameof(ThreadViewModel.Providers) or nameof(ThreadViewModel.Models) && _thread is { } thread
            && !Pane.Main.OptionsFor(thread).Select(Looks).SequenceEqual(Pane.Main.AgentOptions.Select(Looks))) { Load(); Show(); }

        static object Looks(AgentOption o) => (o.Key, o.Name, o.Detail, string.Join(' ', o.Model.Efforts), o.Model.DefaultEffort);
    }

    void ShowEfforts()
    {
        var option = Highlighted ?? Pane.Main.AgentOptions.FirstOrDefault(o => o.IsCurrent);
        var (levels, standard) = ThreadViewModel.EffortsOf(option?.Model);
        var on = option is { IsCurrent: true } ? _thread?.Effort : standard;
        Efforts = [.. levels.Select(e => new EffortLevel(e, ThreadViewModel.EffortName(e), e == on,
            e == ThreadViewModel.AgentDecides ? "The agent decides" : e == standard ? "What this model uses unless you choose" : null))];
        var name = option is null ? "" : option.Model.Version ?? (option.Model.Name == "Default" ? option.Provider.Name : option.Model.Name);
        EffortTitle = option is null ? "Effort" : levels.Count > 0 ? $"Effort for {name}" : $"No effort levels for {name}";
    }

    /// <summary>A level of a model that is only looked at chooses that model too.</summary>
    [RelayCommand]
    void PickEffort(EffortLevel level)
    {
        if (Highlighted is { IsCurrent: false } option) Pick(option);
        _thread?.PickEffortCommand.Execute(level.Id);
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
        var options = Pane.Main.AgentOptions;
        if (options.All(o => o.Provider.Id != _open)) _open = options.FirstOrDefault()?.Provider.Id;
        var found = !searching ? options.Where(o => o.Provider.Id == _open) : options.Where(o => words.All(w => $"{o.Provider.Name} {o.Model.Name} {o.Model.Id}".Contains(w, StringComparison.OrdinalIgnoreCase)));
        Groups = [.. found.GroupBy(o => o.Provider).Select(g =>
        {
            var older = g.Where(o => o.Model.Older).ToList();
            var open = searching || _unfolded.Contains(g.Key.Id);
            return new ModelGroup(g.Key, [.. g.Where(o => !o.Model.Older)], open ? older : [], !searching && older.Count > 0, open, searching);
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
        ShowEfforts();
    }

    public void Move(int step)
    {
        if (_shown.Count == 0) return;
        var at = Highlighted is null ? -1 : _shown.IndexOf(Highlighted);
        Highlighted = _shown[(at + step + _shown.Count) % _shown.Count];
    }

    /// <summary>Shows an agent's models. Nothing is chosen by that.</summary>
    [RelayCommand]
    void OpenTab(ProviderTab tab)
    {
        _open = tab.Provider.Id;
        if (Filter.Length > 0) Filter = ""; // Shows it too.
        else Show();
    }

    /// <summary>Goes to the tab beside the open one.</summary>
    public void MoveTab(int step)
    {
        var at = Tabs.ToList().FindIndex(t => t.IsOpen);
        if (at >= 0) OpenTab(Tabs[(at + step + Tabs.Count) % Tabs.Count]);
    }

    [RelayCommand]
    void Pick(AgentOption option)
    {
        Highlighted = option;
        _open = option.Provider.Id; // A search may have found it elsewhere.
        if (IsComparing) { option.Chosen = !option.Chosen; CountChosen(); }
        else _thread?.Choose(option.Provider.Id, option.Model.Id);
    }

    [RelayCommand]
    void ToggleOlder(ModelGroup group)
    {
        if (!_unfolded.Remove(group.Provider.Id)) _unfolded.Add(group.Provider.Id);
        Show();
    }

    [RelayCommand] void ToggleComparing() { IsComparing = !IsComparing; CountChosen(); }

    void CountChosen()
    {
        var count = Pane.Main.AgentOptions.Count(o => o.Chosen);
        CompareLabel = count < 2 ? "Choose at least two" : $"Send to {count} agents";
        Tabs = [.. Pane.Main.AgentOptions.GroupBy(o => o.Provider).Select(g => new ProviderTab(g.Key, Filter.Trim().Length == 0 && g.Key.Id == _open, IsComparing ? g.Count(o => o.Chosen) : 0))];
    }
}
