using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Switchyard.App.ViewModels;
using Switchyard.App.Views;
using Switchyard.Core;
using Switchyard.Core.Threads;

namespace Switchyard.App;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) { base.OnFrameworkInitializationCompleted(); return; }
        Safety.WatchProcess();
        var thread = ThreadLink.Find(desktop.Args);
        Workspace workspace;
        try
        {
            var store = new AppStore();
            Log.Start(store.Home);
            if (!store.TryLock())
            {
                Platform.LetOthersComeToFront();
                if (store.CallRunning(thread)) { Environment.Exit(0); return; }
                Stop("Switchyard is already open. Use the window that is running."); // Two copies would overwrite each other's threads.
                return;
            }
            workspace = new Workspace(store);
            // Run through `dotnet`, the process is not the app, which then has to be named as well.
            if (Environment.ProcessPath is { } self)
                workspace.OfferTools(self, Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? [Path.Combine(AppContext.BaseDirectory, "Switchyard.dll")] : []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Could not start", e);
            Stop($"Switchyard cannot read its data, so it did not start. {e.Message}");
            return;
        }
        var model = new MainViewModel(workspace);
        Safety.WatchWindow(model.Report);
        var window = new MainWindow { DataContext = model };
        window.RestoreSize(workspace.Settings);
        desktop.MainWindow = window;
        model.WatchForUpdates();
        model.WatchSchedule();
        void Show() => Dispatcher.UIThread.Post(model.ShowWindow);
        workspace.Store.OnCalled(id => { if (id is null) Show(); else Dispatcher.UIThread.Post(() => model.ShowThread(id)); });
        if (thread is not null) model.ShowThread(thread);
        if (this.TryGetFeature<IActivatableLifetime>() is { } activation) activation.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) Show(); }; // A click in the Dock.
        TrayIcon? tray = null;
        void ShowTray()
        {
            if (tray is null && model.KeepRunning)
            {
                NativeMenuItem Item(string text, Action action) { var item = new NativeMenuItem(text); item.Click += (_, _) => action(); return item; }
                tray = new TrayIcon
                {
                    Icon = window.Icon, ToolTipText = "Switchyard",
                    Menu = new NativeMenu { Item("Open Switchyard", Show), Item("New thread", () => { Show(); model.NewThread(null); }), new NativeMenuItemSeparator(), Item("Quit", () => { if (!model.MayQuit(() => desktop.TryShutdown())) Show(); else desktop.TryShutdown(); }) },
                };
                tray.Clicked += (_, _) => Show();
                TrayIcon.SetIcons(this, [tray]);
            }
            if (tray is not null) tray.IsVisible = model.KeepRunning;
        }
        ShowTray();
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.KeepRunning)) ShowTray(); };
        var closing = false;
        desktop.ShutdownRequested += async (_, e) =>
        {
            if (closing) return;
            if (!model.MayQuit(() => desktop.TryShutdown())) { e.Cancel = true; return; }
            // End agent processes and finish writing threads before the app goes away.
            closing = true;
            e.Cancel = true;
            window.Hide();
            model.CloseTerminals();
            await Task.WhenAny(workspace.DisposeAsync().AsTask(), Task.Delay(5000));
            desktop.Shutdown();
        };
        base.OnFrameworkInitializationCompleted();

        void Stop(string why)
        {
            desktop.MainWindow = new Window
            {
                Title = "Switchyard", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new SelectableTextBlock { Text = why, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24) },
            };
            base.OnFrameworkInitializationCompleted();
        }
    }
}
