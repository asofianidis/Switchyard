using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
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
        Workspace workspace;
        try
        {
            var store = new AppStore();
            Log.Start(store.Home);
            if (!store.TryLock()) { Stop("Switchyard is already open. Use the window that is running."); return; } // Two copies would overwrite each other's threads.
            workspace = new Workspace(store);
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
