using Avalonia;
using Switchyard.Core.Orchestration;

namespace Switchyard.App;

static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        ToolBridge.Handles(args) ? ToolBridge.RunAsync(args).GetAwaiter().GetResult() // An agent started it, and there is no window.
        : BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
