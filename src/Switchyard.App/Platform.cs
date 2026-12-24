using System.Diagnostics;

namespace Switchyard.App;

/// <summary>Hands things over to the operating system: links, folders and terminals.</summary>
static class Platform
{
    public static void OpenLink(string? url)
    {
        // Agents write these links, so only web addresses may leave the app.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") Open(uri.AbsoluteUri);
    }

    public static void OpenFolder(string path) { if (Directory.Exists(path)) Open(path); }

    static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Runs one of our own fixed commands, such as a vendor's sign-in, in the system terminal.</summary>
    public static void RunInTerminal(string executable, IEnumerable<string> arguments)
    {
        ProcessStartInfo info;
        if (OperatingSystem.IsWindows())
        {
            info = new ProcessStartInfo("cmd.exe") { UseShellExecute = true };
            foreach (var a in (string[])["/k", executable, .. arguments]) info.ArgumentList.Add(a);
        }
        else
        {
            static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
            var script = Path.Combine(Directory.CreateTempSubdirectory("switchyard-").FullName, "sign-in.command");
            File.WriteAllText(script, $"#!/bin/sh\ncd \"$HOME\"\n{string.Join(' ', arguments.Prepend(executable).Select(Quote))}\nprintf '\\nYou can close this window.\\n'\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            info = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open") : new ProcessStartInfo("x-terminal-emulator");
            if (!OperatingSystem.IsMacOS()) info.ArgumentList.Add("-e");
            info.ArgumentList.Add(script);
        }
        Process.Start(info)?.Dispose();
    }
}
