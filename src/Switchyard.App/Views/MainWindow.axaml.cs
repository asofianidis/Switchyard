using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Git;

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
        SizeChanged += (_, e) =>
        {
            if (Model is { } model && WindowState == WindowState.Normal) (model.Workspace.Settings.WindowWidth, model.Workspace.Settings.WindowHeight) = (e.NewSize.Width, e.NewSize.Height);
            if (e.WidthChanged) FitPanel();
        };
        // Dragging the splitter changes this column, so that is what is remembered.
        Layout.ColumnDefinitions[2].PropertyChanged += (_, e) =>
        {
            if (e.Property == ColumnDefinition.WidthProperty) MoveMessages();
            if (e.Property == ColumnDefinition.WidthProperty && Model is { ShowPanel: true, Selected: not null } model && Layout.ColumnDefinitions[2].Width is { IsAbsolute: true, Value: >= 280 } width) model.Workspace.Settings.PanelWidth = width.Value;
        };
        Layout.RowDefinitions[2].PropertyChanged += (_, e) =>
        {
            if (e.Property == RowDefinition.HeightProperty && Model is { Terminal: not null } model && Layout.RowDefinitions[2].Height is { IsAbsolute: true, Value: >= 80 } height) model.Workspace.Settings.TerminalHeight = height.Value;
        };
        Activated += (_, _) => SetActive(true);
        Deactivated += (_, _) => SetActive(false);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    MainViewModel? Model => DataContext as MainViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Model is not { } model) return;
        ShowPanel(model);
        model.PropertyChanged += (_, change) => { if (change.PropertyName is nameof(MainViewModel.ShowPanel) or nameof(MainViewModel.Selected) or nameof(MainViewModel.ShowSettings)) ShowPanel(model); };
        ShowTerminal(model);
        model.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(MainViewModel.Terminal)) ShowTerminal(model); };
        model.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(MainViewModel.Picker)) Dispatcher.UIThread.Post(() => { if (model.Picker is null) model.ActivePane.Focus(); else PickerFilter.Focus(); }, DispatcherPriority.Background); };
        model.PropertyChanged += (_, change) => { if (change.PropertyName is nameof(MainViewModel.Picker) or nameof(MainViewModel.ConfirmText) or nameof(MainViewModel.Comparison)) Panel.Web.IsVisible = model is { Picker: null, ConfirmText: null, Comparison: null }; };
        model.ShowWindowRequested += () => { Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); };
        model.Panes.CollectionChanged += (_, _) => FitPanel();
    }

    void ShowPanel(MainViewModel model)
    {
        Layout.ColumnDefinitions[2].Width = new GridLength(model is { ShowPanel: true, Selected: not null } ? Math.Max(280, model.Workspace.Settings.PanelWidth) : 0);
        MoveMessages();
    }

    /// <summary>Messages stay clear of the panel, where a web page would cover them.</summary>
    void MoveMessages() => Away.Margin = Alert.Margin = new Thickness(20, 58, 20 + (Model?.ShowSettings == true ? 0 : Layout.ColumnDefinitions[2].Width.Value), 20);

    void ShowTerminal(MainViewModel model)
    {
        var open = model.Terminal is not null;
        if (open != Layout.RowDefinitions[2].Height.Value > 0 || !open) Layout.RowDefinitions[2].Height = new GridLength(open ? Math.Clamp(model.Workspace.Settings.TerminalHeight, 80, Math.Max(80, ClientSize.Height - 300)) : 0);
        Layout.RowDefinitions[2].MinHeight = open ? 80 : 0;
    }

    /// <summary>Where the side panel would squeeze the conversations, it steps aside until there is room again.</summary>
    void FitPanel()
    {
        if (Model is not { } model || Bounds.Width == 0) return;
        var fits = ClientSize.Width / model.Scale.ScaleX >= 1080 + (model.Panes.Count - 1) * 360;
        if (!fits && model.ShowPanel) { model.ShowPanel = false; _panelHidden = true; }
        else if (fits && _panelHidden) { model.ShowPanel = true; _panelHidden = false; }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (Model is { KeepRunning: true } staying && e.CloseReason == WindowCloseReason.WindowClosing) { e.Cancel = true; staying.WindowActive = false; Hide(); }
        else if (Model is { } model && !model.MayQuit(Close)) e.Cancel = true;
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
        if (Model is { Comparison: not null, ConfirmText: null } comparing && e.Key == Key.Escape) { comparing.Comparison = null; e.Handled = true; }
        if (Model is not { Picker: null, Comparison: null } model) return;
        if (e is { KeyModifiers: KeyModifiers.Control, Key: Key.OemTilde } && !model.ShowSettings)
        {
            model.ToggleTerminalCommand.Execute(null);
            if (model.ShowTerminal) Dispatcher.UIThread.Post(() => Shell.Focus(), DispatcherPriority.Background);
            else model.ActivePane.Focus();
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers != command) return;
        if (!OperatingSystem.IsMacOS() && Shell.IsFocused) return; // The shell uses the same keys, such as Ctrl+D and Ctrl+W.
        if (Panel.IsEditing && e.Key == Key.F) return; // Finds in the file instead.
        switch (e.Key)
        {
            case Key.S when Panel.IsEditing: model.Repository.Browser.SaveCommand.Execute(null); break;
            case Key.N: model.NewThread(null); break;
            case Key.K: SearchBox.Focus(); SearchBox.SelectAll(); break;
            case Key.L when !model.ShowSettings: model.ActivePane.ChooseModel(); break;
            case Key.F when !model.ShowSettings: model.ActivePane.Find(); break;
            case Key.D when !model.ShowSettings: model.Split(); break;
            case Key.W when model.Panes.Count > 1 && !model.ShowSettings: model.ClosePane(model.ActivePane); break;
            case >= Key.D1 and <= Key.D4 when !model.ShowSettings && e.Key - Key.D1 < model.Panes.Count: model.Activate(model.Panes[e.Key - Key.D1]); model.ActivePane.Focus(); break;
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

    void Picker_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Model?.Picker is not { } picker) return;
        if (e.Key == Key.Escape) picker.CancelCommand.Execute(null);
        else if (e.Key == Key.Enter && picker.Items.Count > 0) picker.ChooseCommand.Execute(picker.Items[0]);
        else return;
        e.Handled = true;
    }

    async void Export_Click(object? sender, RoutedEventArgs e) { if ((sender as Control)?.DataContext is ThreadViewModel thread) await ExportAsync(thread); }

    /// <summary>Asks where to save a conversation as Markdown.</summary>
    public async Task ExportAsync(ThreadViewModel thread)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export the conversation", SuggestedFileName = GitService.Slug(thread.Title), DefaultExtension = "md",
            FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown"], AppleUniformTypeIdentifiers = ["net.daringfireball.markdown"] }],
        });
        if (file is null) return;
        try
        {
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0); // The file may have been longer before.
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(thread.ToMarkdown());
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Model?.Report($"The conversation could not be saved. {x.Message}"); }
    }

    static PaneGrid? GridOf(object? divider) => (divider as Control)?.FindAncestorOfType<PaneGrid>();

    void Divider_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(sender as Control);
        e.Handled = true;
    }

    void Divider_Moved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Captured == sender && sender is Control { DataContext: PaneViewModel pane } && GridOf(sender) is { } grid) grid.MoveEdge(pane, e.GetPosition(grid).X);
    }

    void Divider_Released(object? sender, PointerReleasedEventArgs e) { e.Pointer.Capture(null); Model?.SavePaneWeights(); }
    void Divider_DoubleTapped(object? sender, TappedEventArgs e) { GridOf(sender)?.Even(); Model?.SavePaneWeights(); }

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
