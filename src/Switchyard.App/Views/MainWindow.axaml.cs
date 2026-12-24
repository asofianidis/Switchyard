using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Switchyard.App.ViewModels;
using Switchyard.Core;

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
            if (Model is not { } model) return;
            if (WindowState == WindowState.Normal) (model.Workspace.Settings.WindowWidth, model.Workspace.Settings.WindowHeight) = (e.NewSize.Width, e.NewSize.Height);
            var width = e.NewSize.Width / model.Scale.ScaleX;
            if (width < 1080 && model.ShowPanel) { model.ShowPanel = false; _panelHidden = true; }
            else if (width >= 1080 && _panelHidden) { model.ShowPanel = true; _panelHidden = false; }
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
            case Key.K: SearchBox.Focus(); SearchBox.SelectAll(); break;
            case Key.F when model is { Selected: { } thread, ShowSettings: false }: thread.IsFinding = true; Thread.FocusFind(); break;
            case Key.E: model.OpenInEditorCommand.Execute(null); break;
            case Key.OemPlus or Key.Add: model.ZoomInCommand.Execute(null); break;
            case Key.OemMinus or Key.Subtract: model.ZoomOutCommand.Execute(null); break;
            case Key.D0 or Key.NumPad0: model.ResetZoomCommand.Execute(null); break;
            case Key.J: model.TogglePanelCommand.Execute(null); break;
            case Key.OemPeriod: model.Selected?.StopCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    void Search_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Model is not { } model) return;
        if (e.Key == Key.Escape) model.ClearSearchCommand.Execute(null);
        else if (e.Key == Key.Enter && model.SearchHits.Count > 0) model.OpenHitCommand.Execute(model.SearchHits[0]);
        else return;
        e.Handled = true;
    }

    /// <summary>Opens at the size it had last time.</summary>
    public void RestoreSize(AppSettings settings)
    {
        if (settings.WindowWidth >= MinWidth && settings.WindowHeight >= MinHeight) (Width, Height) = (settings.WindowWidth, settings.WindowHeight);
        if (settings.Maximized) WindowState = WindowState.Maximized;
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized) settings.Maximized = WindowState == WindowState.Maximized; };
    }

    public async void AddProject_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a project folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) Model?.AddProject(path);
    }
}
