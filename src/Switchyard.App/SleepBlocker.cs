using System.Diagnostics;
using System.Runtime.InteropServices;
using Switchyard.Core;

namespace Switchyard.App;

/// <summary>
/// Asks the system not to go to sleep by itself. The screen may still turn off, and closing the lid or choosing Sleep works
/// as ever. Always call it from the same thread, because Windows keeps the request for the thread that made it.
/// </summary>
public sealed class SleepBlocker
{
    const uint Continuous = 0x80000000, SystemRequired = 1;

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

    Process? _holder;
    bool _on;

    public void Set(bool on)
    {
        if (on == _on) return;
        _on = on;
        if (OperatingSystem.IsWindows()) { _ = SetThreadExecutionState(on ? Continuous | SystemRequired : Continuous); return; }
        if (_holder is { } holder)
        {
            _holder = null;
            ProcessRunner.Kill(holder);
            holder.Dispose();
        }
        if (!on) return;
        try { _holder = Process.Start(Holder(Environment.ProcessId)); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { Log.Write("The computer may go to sleep while agents work", e); }
    }

    /// <summary>A program that keeps the computer awake for as long as it runs. It ends with the app, also when that crashes.</summary>
    internal static ProcessStartInfo Holder(int app) => OperatingSystem.IsMacOS()
        ? new("/usr/bin/caffeinate", ["-i", "-w", $"{app}"])
        : new("systemd-inhibit", ["--what=idle", "--who=Switchyard", "--why=An agent is working", "--mode=block", "tail", $"--pid={app}", "-f", "/dev/null"]) { RedirectStandardError = true };
}
