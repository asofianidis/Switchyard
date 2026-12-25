using CommunityToolkit.Mvvm.ComponentModel;
using Switchyard.Core;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

/// <param name="Id">Null leaves it to each thread's own agent.</param>
public sealed record WriterChoice(string? Id, string Name);

/// <summary>The setting for which model writes thread titles, commit messages and pull requests.</summary>
public sealed partial class TextModelViewModel(Workspace workspace) : ObservableObject
{
    bool _syncing;

    [ObservableProperty] public partial IReadOnlyList<WriterChoice> Agents { get; set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasModels))] public partial WriterChoice? Agent { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ModelOption> Models { get; set; } = [];
    [ObservableProperty] public partial ModelOption? Model { get; set; }
    /// <summary>The levels that the model has. Empty when it has none.</summary>
    [ObservableProperty] public partial IReadOnlyList<EffortChoice> Efforts { get; set; } = [];
    [ObservableProperty] public partial EffortChoice? Effort { get; set; }
    public bool HasModels => Agent?.Id is not null;

    /// <summary>Shows what is saved, among what the agents offer now.</summary>
    public void Sync()
    {
        var saved = workspace.Settings.TextProviderId;
        List<WriterChoice> agents = [new(null, "The thread's own agent"), .. workspace.AvailableProviders().Select(p => new WriterChoice(p.Id, p.Name))];
        // A choice that cannot be used right now is kept, for when the agent is back.
        if (agents.All(a => a.Id != saved)) agents.Add(new(saved, $"{workspace.Catalog.Drivers.FirstOrDefault(d => d.Info.Id == saved)?.Info.Name ?? saved} (not available)"));
        _syncing = true;
        try
        {
            // A new list closes one that is open, so an equal one stays.
            if (!agents.SequenceEqual(Agents)) Agents = agents;
            Agent = Agents.First(a => a.Id == saved);
            LoadModels(workspace.Settings.TextModel);
            LoadEfforts(workspace.Settings.TextEffort);
        }
        finally { _syncing = false; }
    }

    void LoadModels(string? model)
    {
        List<ModelOption> models = Agent?.Id is { } id && workspace.Catalog.Drivers.Any(d => d.Info.Id == id) ? [.. workspace.GetModels(id, model)] : [];
        if (model is not null && models.All(m => m.Id != model)) models.Add(new ModelOption(model, model, []));
        if (!models.Select(Looks).SequenceEqual(Models.Select(Looks))) Models = models;
        Model = Models.FirstOrDefault(m => m.Id == (model ?? "default")) ?? Models.FirstOrDefault();

        static object Looks(ModelOption m) => (m.Id, m.Name, string.Join(' ', m.Efforts));
    }

    void LoadEfforts(string? effort)
    {
        var levels = Model?.Efforts ?? [];
        List<EffortChoice> efforts = [.. levels.Select(e => new EffortChoice(e, ThreadViewModel.EffortPhrase(e)))];
        if (levels.Count > 0 && !levels.Contains("low")) efforts.Insert(0, new(null, "Default effort")); // Otherwise low is what it starts with.
        if (!efforts.SequenceEqual(Efforts)) Efforts = efforts;
        Effort = Efforts.FirstOrDefault(e => e.Id == effort) ?? Efforts.FirstOrDefault(e => e.Id is null or "low");
    }

    partial void OnAgentChanged(WriterChoice? value)
    {
        if (_syncing || value is null) return; // The list is being replaced.
        _syncing = true;
        try { LoadModels(null); LoadEfforts(null); }
        finally { _syncing = false; }
        Save();
    }

    partial void OnModelChanged(ModelOption? value)
    {
        if (_syncing || value is null) return;
        _syncing = true;
        try { LoadEfforts(Effort?.Id); } // Stays when the new model has the same level.
        finally { _syncing = false; }
        Save();
    }

    partial void OnEffortChanged(EffortChoice? value) { if (!_syncing && value is not null) Save(); }

    void Save() => workspace.SetTextModel(Agent?.Id, Model is null or { Id: "default" } ? null : Model.Id, Effort?.Id);
}
