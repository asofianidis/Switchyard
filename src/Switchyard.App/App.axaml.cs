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
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var store = new AppStore();
            if (!store.TryLock())
            {
                // Two copies would overwrite each other's threads.
                desktop.MainWindow = new Window
                {
                    Title = "Switchyard", Width = 380, Height = 130, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new TextBlock { Text = "Switchyard is already open. Use the window that is running.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24) },
                };
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var workspace = new Workspace(store);
            var model = new MainViewModel(workspace);
            var window = new MainWindow { DataContext = model };
            window.RestoreSize(workspace.Settings);
            desktop.MainWindow = window;
            var closing = false;
            desktop.ShutdownRequested += async (_, e) =>
            {
                if (closing) return;
                if (!model.MayQuit(() => desktop.TryShutdown())) { e.Cancel = true; return; }
                // End agent processes and finish writing threads before the app goes away.
                closing = true;
                e.Cancel = true;
                window.Hide();
                await Task.WhenAny(workspace.DisposeAsync().AsTask(), Task.Delay(5000));
                desktop.Shutdown();
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
