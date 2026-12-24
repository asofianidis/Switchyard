using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Switchyard.App.ViewModels;

namespace Switchyard.App.Views;

public sealed partial class MainWindow : Window
{
    bool _panelHidden;

    public MainWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsMacOS())
        {
            // The sidebar runs up to the top edge, with room for the window buttons.
            ExtendClientAreaToDecorationsHint = true;
            Sidebar.Margin = new Thickness(0, 26, 0, 0);
        }
        // Below this width the side panel would squeeze the conversation, so it steps aside.
        SizeChanged += (_, e) =>
        {
            if (Model is not { } model || !e.WidthChanged) return;
            if (e.NewSize.Width < 1080 && model.ShowPanel) { model.ShowPanel = false; _panelHidden = true; }
            else if (e.NewSize.Width >= 1080 && _panelHidden) { model.ShowPanel = true; _panelHidden = false; }
        };
        Activated += (_, _) => SetActive(true);
        Deactivated += (_, _) => SetActive(false);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    MainViewModel? Model => DataContext as MainViewModel;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (Model is { } model && !model.MayQuit(Close)) e.Cancel = true;
        base.OnClosing(e);
    }

    void SetActive(bool active)
    {
        if (Model is not { } model) return;
        model.WindowActive = active;
        if (active) model.RescanSoon();
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != command || Model is not { } model) return;
        switch (e.Key)
        {
            case Key.N: model.NewThread(null); break;
            case Key.J: model.TogglePanelCommand.Execute(null); break;
            case Key.OemPeriod: model.Selected?.StopCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    public async void AddProject_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a project folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) Model?.AddProject(path);
    }
}
