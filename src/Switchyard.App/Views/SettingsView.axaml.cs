using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Switchyard.App.ViewModels;

namespace Switchyard.App.Views;

public sealed partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    async void MoveProject_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ProjectViewModel project || DataContext is not MainViewModel model || TopLevel.GetTopLevel(this) is not { } window) return;
        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Choose the folder of {project.Name}" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) await model.MoveProjectToAsync(project, path);
    }
}
