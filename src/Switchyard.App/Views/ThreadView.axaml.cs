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
using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;

namespace Switchyard.App.Views;

public sealed partial class ThreadView : UserControl
{
    bool _follow = true;

    public ThreadView()
    {
        InitializeComponent();
        Input.AddHandler(KeyDownEvent, Input_KeyDown, RoutingStrategies.Tunnel);
        Input.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty || e.Property == TextBox.CaretIndexProperty) Suggest(); };
        Composer.AddHandler(DragDrop.DropEvent, Composer_Drop);
        AddHandler(MarkdownView.FileOpenedEvent, (_, e) => { if (Model is { Selected.Folder: { } folder } pane) _ = pane.Main.OpenFileAsync(folder, e.File); });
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

    /// <summary>The older rows go above the first one, which stays where it is on screen, whatever is added below it.</summary>
    void ShowEarlier_Click(object? sender, RoutedEventArgs e)
    {
        if (Model?.Selected is not { } thread) return;
        var row = Transcript.ContainerFromIndex(0);
        double Top() => row?.TranslatePoint(default, (Visual)Scroller.Content!)?.Y ?? 0;
        var (top, offset) = (Top(), Scroller.Offset);
        thread.ShowEarlierCommand.Execute(null);
        UpdateLayout(); // Now, so that the rows are never seen in the wrong place.
        Scroller.Offset = offset.WithY(offset.Y + Top() - top);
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
            _pane.ModelPickerRequested -= OpenModels;
        }
        _pane = pane;
        Watch(pane?.Selected);
        if (pane is null) return;
        pane.PropertyChanged += OnPaneChanged;
        pane.FocusRequested += FocusInput;
        pane.FindRequested += FocusFind;
        pane.ModelPickerRequested += OpenModels;
    }

    void FocusInput() => Input.Focus();

    void OnPaneChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(PaneViewModel.Selected)) return;
        ModelButton.Flyout?.Hide(); // It belongs to the thread that was here.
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
            if (entry is ToolEntry && _watched?.FindText.Trim() is { Length: > 0 } text) ShowMatch(container, text);
            _follow = false;
        }, DispatcherPriority.Background);
    }

    /// <summary>Selects the text in the open row of a tool, and scrolls to it there, because output can be long.</summary>
    static void ShowMatch(Control row, string text)
    {
        row.UpdateLayout();
        foreach (var part in row.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            if (part is DiffView diff && diff.Find(text) is { } line) { diff.BringIntoView(line); return; }
            if (part is not SelectableTextBlock block || block.Text?.IndexOf(text, StringComparison.OrdinalIgnoreCase) is not (>= 0 and var at)) continue;
            (block.SelectionStart, block.SelectionEnd) = (at, at + text.Length);
            block.BringIntoView(block.TextLayout.HitTestTextPosition(at).Inflate(8));
            return;
        }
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

    void OpenModels() => ModelButton.Flyout?.ShowAt(ModelButton);

    void Models_Opened(object? sender, EventArgs e)
    {
        Model?.ModelPicker.Open();
        Dispatcher.UIThread.Post(() => { ModelFilter.Focus(); ShowHighlighted(); }, DispatcherPriority.Background);
    }

    void Models_Closed(object? sender, EventArgs e) => Model?.ModelPicker.Close();

    void ShowHighlighted()
    {
        if (Model?.ModelPicker.Highlighted is { } option) ModelList.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.DataContext == option)?.BringIntoView();
    }

    /// <summary>Once its rows are there.</summary>
    void ShowOpenTab() => Dispatcher.UIThread.Post(ShowHighlighted, DispatcherPriority.Background);

    void ModelTab_Click(object? sender, RoutedEventArgs e) => ShowOpenTab();

    void ModelFilter_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Model?.ModelPicker is not { } picker) return;
        switch (e.Key)
        {
            case Key.Down: picker.Move(1); ShowHighlighted(); break;
            case Key.Up: picker.Move(-1); ShowHighlighted(); break;
            // With text, these move the cursor in it.
            case Key.Left or Key.Right when picker.Filter.Length == 0: picker.MoveTab(e.Key == Key.Left ? -1 : 1); ShowOpenTab(); break;
            case Key.Enter when picker.Highlighted is { } option:
                picker.PickCommand.Execute(option);
                if (!picker.IsComparing) CloseModels();
                break;
            case Key.Escape: CloseModels(); break;
            default: return;
        }
        e.Handled = true;
    }

    void CloseModels() { ModelButton.Flyout?.Hide(); Input.Focus(); }

    void Suggest()
    {
        if (Input.IsKeyboardFocusWithin && Model?.Selected is { } thread) _ = thread.SuggestAsync(Input.Text ?? "", Input.CaretIndex);
    }

    void Accept(Suggestion suggestion)
    {
        if (Model?.Selected is not { } thread) return;
        var caret = thread.Accept(suggestion);
        Input.CaretIndex = caret;
        Input.Focus();
    }

    void Suggestion_Tapped(object? sender, TappedEventArgs e) { if ((sender as Control)?.DataContext is Suggestion suggestion) Accept(suggestion); }

    /// <summary>True when the key was for the list of suggestions.</summary>
    bool SuggestionKey(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || Model?.Selected is not { Suggestions.Count: > 0 and var count } thread) return false;
        switch (e.Key)
        {
            case Key.Down: thread.SuggestionIndex = (thread.SuggestionIndex + 1) % count; break;
            case Key.Up: thread.SuggestionIndex = (thread.SuggestionIndex - 1 + count) % count; break;
            case Key.Escape: thread.ClearSuggestions(); break;
            case Key.Enter or Key.Tab: Accept(thread.Suggestions[Math.Clamp(thread.SuggestionIndex, 0, count - 1)]); break;
            default: return false;
        }
        return true;
    }

    void ShowChanges_Click(object? sender, RoutedEventArgs e)
    {
        if (Model is { Selected: { } thread } pane) pane.Main.ShowChanges(thread, ((sender as Control)?.DataContext as UserEntry)?.Entry);
    }

    async void CopyMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AssistantEntry message } button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(message.Text);
        if (button.Content is not Icon icon) return;
        icon.Kind = IconKind.Check;
        await Task.Delay(1500);
        icon.Kind = IconKind.Copy;
    }

    async void Export_Click(object? sender, RoutedEventArgs e) { if (Model?.Selected is { } thread && TopLevel.GetTopLevel(this) is MainWindow window) await window.ExportAsync(thread); }

    async void Changes_Click(object? sender, RoutedEventArgs e)
    {
        if (Model is { Selected: { } thread } pane) await pane.Main.ToggleChangesAsync(thread, ((sender as Control)?.DataContext as UserEntry)?.Entry);
    }

    void OpenCalled_Click(object? sender, RoutedEventArgs e) { if ((sender as Control)?.DataContext is ToolEntry { ThreadId: { } id } && Model is { } pane) pane.Main.OpenCalled(id); }

    void UseAgain_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not UserEntry message || Model?.Selected is not { } thread) return;
        thread.UseAgain(message.Entry);
        Input.Focus();
        Input.CaretIndex = Input.Text?.Length ?? 0;
    }

    void SavePrompt_Click(object? sender, RoutedEventArgs e) { if ((sender as Control)?.DataContext is UserEntry message && Model is { } pane) pane.Main.SaveAsPrompt(message.Entry.Text); }

    void Fork_Click(object? sender, RoutedEventArgs e) { if ((sender as Control)?.DataContext is UserEntry message && Model is { Selected: { } thread } pane) pane.Main.Fork(thread, message.Entry); }

    void Input_KeyDown(object? sender, KeyEventArgs e)
    {
        if (SuggestionKey(e)) { e.Handled = true; return; }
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

    void CloseFlyout_Click(object? sender, RoutedEventArgs e)
    {
        // A button's command runs after its click, and has lost its parameter if the flyout is gone by then.
        var popup = (sender as Control)?.FindAncestorOfType<FlyoutPresenter>()?.FindLogicalPopup();
        Dispatcher.UIThread.Post(() => popup?.Close());
    }

    void AddProject_Click(object? sender, RoutedEventArgs e) => (TopLevel.GetTopLevel(this) as MainWindow)?.AddProject_Click(sender, e);

    async void Attach_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach images or files", AllowMultiple = true,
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
            var files = (await clipboard.TryGetFilesAsync() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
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

    void Composer_Drop(object? sender, DragEventArgs e) => Attach(e.DataTransfer.TryGetFiles() ?? []);

    void Attach(IEnumerable<IStorageItem> files)
    {
        foreach (var file in files)
            if (file.TryGetLocalPath() is { } path) Model?.Selected?.Attach(path);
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
