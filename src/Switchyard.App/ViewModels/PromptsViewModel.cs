using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.Core;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

/// <summary>The user's own messages to use again, as the settings list them.</summary>
public sealed partial class PromptsViewModel(Workspace workspace, Action<string> report) : ObservableObject
{
    [ObservableProperty] public partial IReadOnlyList<SavedPrompt> Prompts { get; set; } = [];
    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Text { get; set; } = "";
    SavedPrompt? _editing;

    public void Sync() => Prompts = workspace.GetPrompts();

    [RelayCommand] void Add() => Start("", "");

    /// <summary>Opens the form with a message in it.</summary>
    public void Start(string name, string text) => (_editing, Name, Text, IsEditing) = (null, name, text, true);

    [RelayCommand] void Edit(SavedPrompt prompt) => (_editing, Name, Text, IsEditing) = (prompt, prompt.Name, prompt.Text, true);
    [RelayCommand] void Cancel() => (_editing, Name, Text, IsEditing) = (null, "", "", false);

    [RelayCommand]
    void Save()
    {
        if (Name.Trim() is not { Length: > 0 } name || Text.Trim() is not { Length: > 0 } text) { report("A prompt needs a name and a text."); return; }
        if (Prompts.Any(p => p != _editing && p.Command == new SavedPrompt(name, "").Command)) { report("Another prompt already has that name."); return; }
        workspace.SavePrompt(_editing, new SavedPrompt(name, text));
        Cancel();
        Sync();
    }

    [RelayCommand]
    void Remove(SavedPrompt prompt)
    {
        workspace.SavePrompt(prompt, null);
        if (_editing == prompt) Cancel();
        Sync();
    }
}
