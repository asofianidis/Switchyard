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

    /// <summary>Linux has no single way to open a terminal, so these are tried in order.</summary>
    static readonly string[][] LinuxTerminals =
    [
        ["xdg-terminal-exec"], ["x-terminal-emulator", "-e"], ["gnome-terminal", "--"], ["konsole", "-e"],
        ["xfce4-terminal", "-x"], ["kitty"], ["alacritty", "-e"], ["xterm", "-e"],
    ];

    /// <summary>Runs one of our own fixed commands, such as a vendor's sign-in, in the system terminal. False when none opened.</summary>
    public static bool RunInTerminal(string executable, IEnumerable<string> arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = true };
            foreach (var a in (string[])["/k", executable, .. arguments]) info.ArgumentList.Add(a);
            return TryStart(info);
        }
        else
        {
            static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
            var script = Path.Combine(Directory.CreateTempSubdirectory("switchyard-").FullName, "sign-in.command");
            File.WriteAllText(script, $"#!/bin/sh\ncd \"$HOME\"\n{string.Join(' ', arguments.Prepend(executable).Select(Quote))}\nprintf '\\nYou can close this window.\\n'\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string[][] openers = OperatingSystem.IsMacOS() ? [["open"]] : LinuxTerminals;
            return openers.Any(o => TryStart(new ProcessStartInfo(o[0], [.. o[1..], script])));
        }
    }

    static bool TryStart(ProcessStartInfo info)
    {
        try { Process.Start(info)?.Dispose(); return true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { return false; }
    }
}
