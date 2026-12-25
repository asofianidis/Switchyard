using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Switchyard.App.ViewModels;
using Switchyard.Core;

namespace Switchyard.App.Controls;

/// <summary>
/// Shows the page of a preview in the system's own web view, which is only made once there is a page. The system
/// draws it above everything else in the window, so it has to step aside for anything that opens over it.
/// </summary>
public sealed class WebPreview : Decorator
{
    public static readonly StyledProperty<PreviewViewModel?> PreviewProperty = AvaloniaProperty.Register<WebPreview, PreviewViewModel?>(nameof(Preview));

    NativeWebView? _view;

    static WebPreview() => PreviewProperty.Changed.AddClassHandler<WebPreview>((view, change) => view.Follow(change.OldValue as PreviewViewModel, change.NewValue as PreviewViewModel));

    public PreviewViewModel? Preview { get => GetValue(PreviewProperty); set => SetValue(PreviewProperty, value); }

    void Follow(PreviewViewModel? before, PreviewViewModel? now)
    {
        if (before is not null) { before.PropertyChanged -= OnChanged; before.ReloadRequested -= Reload; before.BackRequested -= Back; }
        if (now is not null) { now.PropertyChanged += OnChanged; now.ReloadRequested += Reload; now.BackRequested += Back; }
        ShowPage();
    }

    void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(PreviewViewModel.Page)) ShowPage(); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); ShowPage(); }

    void Reload(bool afresh) => Try(() =>
    {
        if (_view is null) ShowPage(); // Whatever was missing may be installed by now.
        else if ((afresh || !_view.Refresh()) && WebAddress.Read(Preview?.Address ?? "") is { } page) _view.Navigate(page);
    });
    void Back() => Try(() => { if (_view is { CanGoBack: true } view) view.GoBack(); });

    void ShowPage()
    {
        if (VisualRoot is null || Preview is not { } preview) return;
        if (preview.Page is not { } page) { Child = _view = null; return; }
        if (_view is not null) { if (_view.Source != page) Try(() => _view.Navigate(page)); return; }
        Try(() =>
        {
            if (Missing() is { } missing) { preview.Problem = missing; return; }
            var view = new NativeWebView();
            view.EnvironmentRequested += (_, e) =>
            {
                e.EnableDevTools = true;
                // By default this would be beside the program, where it may not write.
                if (e is WindowsWebView2EnvironmentRequestedEventArgs windows) windows.UserDataFolder = preview.DataFolder;
                if (e is GtkWebViewEnvironmentRequestedEventArgs linux) (linux.BaseDataDirectory, linux.BaseCacheDirectory) = (preview.DataFolder, Path.Combine(preview.DataFolder, "cache"));
            };
            view.NavigationStarted += (_, e) => e.Cancel = e.Request?.Scheme is not (null or "http" or "https" or "about" or "blob" or "data");
            view.NavigationCompleted += (_, e) => { if (view == _view) Preview?.Arrived(e.Request ?? view.Source, e.IsSuccess); };
            view.NewWindowRequested += (_, e) => { e.Handled = true; Platform.OpenLink(e.Request?.ToString()); };
            view.ProcessTerminated += (_, _) => { Child = _view = null; preview.Problem = "The page crashed. Reload brings it back."; };
            view.Source = page;
            Child = _view = view;
        });
    }

    static string? Missing()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return null;
        var kinds = OperatingSystem.IsWindows() ? new[] { WebViewAdapterType.WebView2 } : [WebViewAdapterType.WebKitGtk, WebViewAdapterType.WpeWebKit];
        if (Application.Current?.ApplicationLifetime is null || kinds.Any(k => WebViewAdapterInfo.GetAdapterInfo(k).IsInstalled)) return null;
        return OperatingSystem.IsWindows() ? "Install the Microsoft Edge WebView2 Runtime to see pages here, or open them in your browser."
            : "Install WebKitGTK, such as the package libwebkit2gtk-4.1-0, to see pages here, or open them in your browser.";
    }

    void Try(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is not OutOfMemoryException) // Whatever the system's web view throws, the conversation goes on.
        {
            Log.Write("The preview failed", e);
            Child = _view = null;
            if (Preview is { } preview) preview.Problem = $"Pages cannot be shown here. {e.Message}";
        }
    }
}
