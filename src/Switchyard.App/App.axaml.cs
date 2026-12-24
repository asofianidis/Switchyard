using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Switchyard.App.ViewModels;
using Switchyard.App.Views;
using Switchyard.Core.Threads;

namespace Switchyard.App;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var workspace = new Workspace();
            var window = new MainWindow { DataContext = new MainViewModel(workspace) };
            desktop.MainWindow = window;
            var closing = false;
            desktop.ShutdownRequested += async (_, e) =>
            {
                if (closing) return;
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
