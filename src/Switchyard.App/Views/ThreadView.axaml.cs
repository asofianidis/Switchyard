using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Switchyard.App.ViewModels;

namespace Switchyard.App.Views;

public sealed partial class ThreadView : UserControl
{
    static readonly string[] Images = [".png", ".jpg", ".jpeg", ".gif", ".webp"];
    bool _follow = true;

    public ThreadView()
    {
        InitializeComponent();
        Input.AddHandler(KeyDownEvent, Input_KeyDown, RoutingStrategies.Tunnel);
        Composer.AddHandler(DragDrop.DropEvent, Composer_Drop);
        // Renaming can start here or from the sidebar's menu, which gives focus back as it closes.
        TitleBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && TitleBox.IsVisible)
                Dispatcher.UIThread.Post(() => { TitleBox.Focus(); TitleBox.SelectAll(); }, DispatcherPriority.Background);
        };
        // Follow new output only while the reader is already at the end.
        Scroller.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) { if (_follow) Scroller.ScrollToEnd(); }
            else _follow = Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - 40;
        };
    }

    MainViewModel? Model => DataContext as MainViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Model is not { } model) return;
        model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(MainViewModel.Selected)) return;
            _follow = true;
            Scroller.ScrollToEnd();
            Input.Focus();
        };
    }

    void Input_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        if (Model?.Selected is { } thread && thread.SendCommand.CanExecute(null)) { _follow = true; thread.SendCommand.Execute(null); }
    }

    void Header_Pressed(object? sender, PointerPressedEventArgs e)
    {
        // On macOS this row is the title bar.
        if (OperatingSystem.IsMacOS() && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1) (TopLevel.GetTopLevel(this) as Window)?.BeginMoveDrag(e);
    }

    void Title_DoubleTapped(object? sender, TappedEventArgs e) => Model?.Selected?.BeginRenameCommand.Execute(null);

    void Title_LostFocus(object? sender, RoutedEventArgs e) { if (Model?.Selected is { IsRenaming: true } thread) thread.EndRenameCommand.Execute(null); }
    void Title_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        if (e.Key == Key.Escape) Model?.Selected?.CancelRenameCommand.Execute(null);
        else Model?.Selected?.EndRenameCommand.Execute(null);
        e.Handled = true;
        Input.Focus();
    }
    void Branch_Click(object? sender, RoutedEventArgs e) => (sender as Control)?.FindAncestorOfType<FlyoutPresenter>()?.FindLogicalPopup()?.Close();
    void AddProject_Click(object? sender, RoutedEventArgs e) => (TopLevel.GetTopLevel(this) as MainWindow)?.AddProject_Click(sender, e);

    async void Attach_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach images", AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = Images.Select(i => "*" + i).ToList(), AppleUniformTypeIdentifiers = ["public.image"] }],
        });
        Attach(files);
    }

    void Composer_Drop(object? sender, DragEventArgs e) => Attach(e.DataTransfer.TryGetFiles() ?? []);

    void Attach(IEnumerable<IStorageItem> files)
    {
        foreach (var file in files)
            if (file.TryGetLocalPath() is { } path && Images.Contains(Path.GetExtension(path).ToLowerInvariant())) Model?.Selected?.Attach(path);
    }
}

static class PopupExtensions
{
    public static Avalonia.Controls.Primitives.Popup? FindLogicalPopup(this Control control)
    {
        for (StyledElement? c = control; c is not null; c = c.Parent) if (c is Avalonia.Controls.Primitives.Popup popup) return popup;
        return null;
    }
}
