using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Switchyard.Core;

namespace Switchyard.App;

/// <summary>Hands things over to the operating system: links, folders and terminals.</summary>
static class Platform
{
    public static void OpenLink(string? url)
    {
        // Agents write these links, so only web addresses may leave the app.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") Open(uri.AbsoluteUri);
    }

    public static void OpenImage(string path) { if (File.Exists(path)) Open(path); }
    public static void OpenFolder(string path) { if (Directory.Exists(path)) Open(path); }

    /// <summary>Opens a download of a new version: the disk image, or the installer. On Linux the folder it is in, because each system installs in its own way.</summary>
    public static void OpenInstaller(string path) => Open(OperatingSystem.IsLinux() ? Path.GetDirectoryName(path)! : path);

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
    public static bool RunInTerminal(string executable, IEnumerable<string> arguments, (string Name, string Value)? variable = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = variable is null }; // Either way it gets a window of its own.
            if (variable is { } extra) info.Environment[extra.Name] = extra.Value;
            foreach (var a in (string[])["/k", executable, .. arguments]) info.ArgumentList.Add(a);
            return TryStart(info);
        }
        else
        {
            static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
            var script = Path.Combine(Directory.CreateTempSubdirectory("switchyard-").FullName, "sign-in.command");
            File.WriteAllText(script, $"#!/bin/sh\ncd \"$HOME\"\n{(variable is { } extra ? $"export {extra.Name}={Quote(extra.Value)}\n" : "")}{string.Join(' ', arguments.Prepend(executable).Select(Quote))}\nprintf '\\nYou can close this window.\\n'\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string[][] openers = OperatingSystem.IsMacOS() ? [["open"]] : LinuxTerminals;
            return openers.Any(o => TryStart(new ProcessStartInfo(o[0], [.. o[1..], script])));
        }
    }

    // The text comes from agents and users, so it travels as arguments or variables, never as part of a script.
    const string BuildToast = """
        $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        $xml = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText02)
        $lines = $xml.GetElementsByTagName('text')
        $null = $lines.Item(0).AppendChild($xml.CreateTextNode($env:SWITCHYARD_TITLE))
        $null = $lines.Item(1).AppendChild($xml.CreateTextNode($env:SWITCHYARD_TEXT))
        if ($env:SWITCHYARD_LINK) { $xml.DocumentElement.SetAttribute('activationType', 'protocol'); $xml.DocumentElement.SetAttribute('launch', $env:SWITCHYARD_LINK) }

        """;
    const string ShowToast = """
        $app = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app).Show([Windows.UI.Notifications.ToastNotification]::new($xml))
        """;

    /// <summary>Shows a system notification through what each system already has. Does nothing where that is missing.</summary>
    public static void Notify(string threadId, string title, string text, Action clicked)
    {
        if (OperatingSystem.IsLinux()) _ = NotifyLinuxAsync(title, text, clicked);
        else if (OperatingSystem.IsWindows()) TryStart(Toast(title, text, LinksComeHere() ? ThreadLink.To(threadId) : null));
        else if (MacNotifications.Available) MacNotifications.Show(threadId, title, text, clicked);
        else TryStart(new ProcessStartInfo("osascript", ["-e", "on run argv", "-e", "display notification (item 2 of argv) with title (item 1 of argv)", "-e", "end run", "--", title, text])); // Run from its source.
    }

    /// <summary>A click opens the link, which starts the app again, and that calls the copy that is running.</summary>
    internal static ProcessStartInfo Toast(string title, string text, string? link, string then = ShowToast)
    {
        var info = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", BuildToast + then]) { CreateNoWindow = true };
        (info.Environment["SWITCHYARD_TITLE"], info.Environment["SWITCHYARD_TEXT"], info.Environment["SWITCHYARD_LINK"]) = (title, text, link ?? "");
        return info;
    }

    /// <summary>Whether the installer registered our links for this copy of the app. The zip does not, and a link would lead nowhere.</summary>
    [SupportedOSPlatform("windows")]
    static bool LinksComeHere() =>
        Microsoft.Win32.Registry.GetValue($@"HKEY_CURRENT_USER\Software\Classes\{ThreadLink.Scheme}\shell\open\command", "", null) is string command
        && Environment.ProcessPath is { } path && command.Contains(path, StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Windows lets only the program that the user just used come to the front. This passes that on to the copy that is running.</summary>
    public static void LetOthersComeToFront() { if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1); }

    static async Task NotifyLinuxAsync(string title, string text, Action clicked)
    {
        try
        {
            // Prints the name of the action once the user clicks. Versions without actions refuse the option.
            using var process = Process.Start(new ProcessStartInfo("notify-send", ["--app-name=Switchyard", "--action=default=Open", "--", title, text]) { RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null) return;
            _ = process.StandardError.ReadToEndAsync();
            var chosen = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) TryStart(new ProcessStartInfo("notify-send", ["--app-name=Switchyard", "--", title, text]));
            else if (chosen.Trim() == "default") clicked();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { } // Not installed.
    }

    static bool TryStart(ProcessStartInfo info)
    {
        try { Process.Start(info)?.Dispose(); return true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { return false; }
    }
}
