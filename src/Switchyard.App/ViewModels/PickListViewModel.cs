using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core.Git;

namespace Switchyard.App.ViewModels;

/// <summary>One name in a list to choose from.</summary>
public sealed partial class PickViewModel(string name, string? detail, bool chosen, Action changed) : ObservableObject
{
    public string Name { get; } = name;
    public string? Detail { get; } = detail;
    [ObservableProperty] public partial bool Chosen { get; set; } = chosen;
    partial void OnChosenChanged(bool value) => changed();
}

/// <summary>Any number of names from a list, such as the labels of a new pull request. Names that are not in it can be typed.</summary>
public sealed partial class PickListViewModel(string name, string hint) : ObservableObject
{
    const int Most = 60;
    IReadOnlyList<PickViewModel> _all = [];

    public string Name { get; } = name;
    public string Hint { get; } = hint;
    public IReadOnlyList<string> Chosen => [.. _all.Where(p => p.Chosen).Select(p => p.Name)];
    public string Label => Chosen.Count == 0 ? Name : $"{Name}: {string.Join(", ", Chosen)}";

    /// <summary>What matches the filter, the chosen ones first.</summary>
    [ObservableProperty] public partial IReadOnlyList<PickViewModel> Shown { get; set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AddLabel))] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string? Problem { get; set; }
    partial void OnFilterChanged(string value) => Show();

    /// <summary>Offers what was typed when nothing has that name. The lists are not always complete, and teams are never in them.</summary>
    public string? AddLabel => Filter.Trim() is { Length: > 0 } typed && _all.All(p => !p.Name.Equals(typed, StringComparison.OrdinalIgnoreCase)) ? $"Add “{typed}”" : null;

    /// <summary>Replaces the list. What was chosen stays, also when it is not in the new one.</summary>
    public void Offer(IEnumerable<PullRequestChoice> choices)
    {
        var chosen = Chosen;
        Fill(choices, chosen);
    }

    /// <summary>Replaces what is chosen.</summary>
    public void Choose(IReadOnlyList<string> chosen) => Fill(_all.Select(p => new PullRequestChoice(p.Name, p.Detail)), chosen);

    void Fill(IEnumerable<PullRequestChoice> choices, IReadOnlyList<string> chosen)
    {
        var listed = choices.ToList();
        _all = [.. listed.Concat(chosen.Where(c => listed.All(l => l.Name != c)).Select(c => new PullRequestChoice(c, null))).Select(c => new PickViewModel(c.Name, c.Detail, chosen.Contains(c.Name), Changed))];
        Show();
        Changed();
    }

    void Changed() { OnPropertyChanged(nameof(Label)); OnPropertyChanged(nameof(AddLabel)); }

    void Show() => Shown = [.. _all.Where(p => p.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase) || p.Detail?.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase) == true).OrderByDescending(p => p.Chosen).Take(Most)];

    [RelayCommand]
    void Add()
    {
        if (AddLabel is null) return;
        _all = [.. _all, new PickViewModel(Filter.Trim(), null, true, Changed)];
        Filter = "";
        Changed();
    }

    /// <summary>Enter takes the only match, or else what was typed.</summary>
    [RelayCommand]
    void Accept()
    {
        if (Filter.Trim().Length == 0) return;
        if ((Shown.FirstOrDefault(p => p.Name.Equals(Filter.Trim(), StringComparison.OrdinalIgnoreCase)) ?? (Shown.Count == 1 ? Shown[0] : null)) is { } match) { match.Chosen = true; Filter = ""; }
        else Add();
    }
}
