using Avalonia.Threading;
using Switchyard.Core;

namespace Switchyard.App;

/// <summary>Keeps the app open after an unexpected error, and writes down what happened.</summary>
public static class Safety
{
    const int Most = 5;
    static readonly Queue<DateTime> Recent = new();

    /// <summary>Errors outside the window's thread. Those cannot always be survived, but they can be logged.</summary>
    public static void WatchProcess()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("The app had to close", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Background work failed", e.Exception); e.SetObserved(); };
    }

    public static void WatchWindow(Action<string> report) => Dispatcher.UIThread.UnhandledException += (_, e) =>
    {
        Log.Write("Unexpected error", e.Exception);
        // One failed action is survivable. The same error over and over, as when drawing fails, is not.
        var now = DateTime.UtcNow;
        while (Recent.Count > 0 && now - Recent.Peek() > TimeSpan.FromSeconds(10)) Recent.Dequeue();
        Recent.Enqueue(now);
        if (Recent.Count > Most) return;
        e.Handled = true;
        report($"Something went wrong, and the last action may not have finished. {e.Exception.Message}\nThe details are in the log, which you can open from the settings.");
    };
}
