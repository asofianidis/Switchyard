using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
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
        Input.PastingFromClipboard += Input_Pasting;
        // Renaming can start here or from the sidebar's menu, which gives focus back as it closes.
        TitleBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && TitleBox.IsVisible)
                Dispatcher.UIThread.Post(() => { TitleBox.Focus(); TitleBox.SelectAll(); }, DispatcherPriority.Background);
        };
        // Working in a pane makes it the active one, before the click itself is handled.
        AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (Model is not { IsActive: false } pane) return;
            pane.Activate();
            // The caret comes along, or typing would still go to the other thread.
            Dispatcher.UIThread.Post(() => { if (pane.IsActive && !IsKeyboardFocusWithin) Input.Focus(); }, DispatcherPriority.Input);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, (_, _) => Model?.Activate(), RoutingStrategies.Bubble, handledEventsToo: true);
        // Follow new output only while the reader is already at the end.
        Scroller.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) { if (_follow) Scroller.ScrollToEnd(); }
            else _follow = Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - 40;
        };
    }

    PaneViewModel? Model => DataContext as PaneViewModel;
    PaneViewModel? _pane;

    protected override void OnDataContextChanged(EventArgs e) { base.OnDataContextChanged(e); Follow(Model); }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Follow(Model); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Follow(null); } // Threads outlive a closed pane.

    void Follow(PaneViewModel? pane)
    {
        if (_pane == pane) return;
        if (_pane is not null)
        {
            _pane.PropertyChanged -= OnPaneChanged;
            _pane.FocusRequested -= FocusInput;
            _pane.FindRequested -= FocusFind;
        }
        _pane = pane;
        Watch(pane?.Selected);
        if (pane is null) return;
        pane.PropertyChanged += OnPaneChanged;
        pane.FocusRequested += FocusInput;
        pane.FindRequested += FocusFind;
    }

    void FocusInput() => Input.Focus();

    void OnPaneChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(PaneViewModel.Selected)) return;
        Watch(_pane?.Selected);
        _follow = true;
        Scroller.ScrollToEnd();
    }

    ThreadViewModel? _watched;
    Control? _marked;

    void Watch(ThreadViewModel? thread)
    {
        if (_watched is not null) _watched.Reveal -= OnReveal;
        _watched = thread;
        if (thread is not null) thread.Reveal += OnReveal;
        OnReveal(null);
    }

    void OnReveal(EntryViewModel? entry)
    {
        _marked?.Classes.Remove("found");
        _marked = null;
        if (entry is null) return;
        _follow = false;
        Dispatcher.UIThread.Post(() => // After the layout has made room for it.
        {
            if (Transcript.ContainerFromItem(entry) is not { } container) return;
            _marked?.Classes.Remove("found");
            (_marked = container).Classes.Add("found");
            if (container.TranslatePoint(default, Scroller) is { } at) Scroller.Offset = Scroller.Offset.WithY(Math.Max(0, Scroller.Offset.Y + at.Y - 60));
            _follow = false;
        }, DispatcherPriority.Background);
    }

    void FocusFind() => Dispatcher.UIThread.Post(() => { FindBox.Focus(); FindBox.SelectAll(); }, DispatcherPriority.Background);

    void Find_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || Model?.Selected is not { } thread) return;
        e.Handled = true;
        if (e.Key == Key.Escape) { thread.CloseFindCommand.Execute(null); Input.Focus(); }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) thread.FindNewerCommand.Execute(null);
        else thread.FindOlderCommand.Execute(null);
    }

    void Input_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        if (Model?.Main.SendWithModifier == true && !e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) return;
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

    bool _pastingText;

    /// <summary>The text box only takes text, so images and image files are attached here.</summary>
    async void Input_Pasting(object? sender, RoutedEventArgs e)
    {
        if (_pastingText || Model?.Selected is not { } thread || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        e.Handled = true; // Decided now, because reading the clipboard takes a moment.
        try
        {
            var files = (await clipboard.TryGetFilesAsync() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().Where(IsImage).ToList();
            if (files.Count > 0) { foreach (var file in files) thread.Attach(file); return; }
            if (string.IsNullOrEmpty(await clipboard.TryGetTextAsync()) && await clipboard.TryGetBitmapAsync() is { } bitmap)
            {
                using (bitmap) thread.AttachNew(path => bitmap.Save(path, new PngBitmapEncoderOptions()));
                return;
            }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Model?.Main.Report($"The image could not be saved: {x.Message}"); return; }
        _pastingText = true;
        try { Input.Paste(); }
        finally { _pastingText = false; }
    }

    static bool IsImage(string path) => Images.Contains(Path.GetExtension(path).ToLowerInvariant());

    void Composer_Drop(object? sender, DragEventArgs e) => Attach(e.DataTransfer.TryGetFiles() ?? []);

    void Attach(IEnumerable<IStorageItem> files)
    {
        foreach (var file in files)
            if (file.TryGetLocalPath() is { } path && IsImage(path)) Model?.Selected?.Attach(path);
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
