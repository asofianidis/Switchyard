using System.Collections;
using System.Diagnostics;

namespace Switchyard.Core;

/// <summary>
/// Desktop apps started from Finder or a launcher do not inherit the PATH from the user's shell,
/// so agent CLIs would appear missing. This reads the login shell's environment once.
/// </summary>
public static class ShellEnvironment
{
    const string Marker = "__SWITCHYARD_ENV__";
    static readonly Lazy<Task<IReadOnlyDictionary<string, string>>> Cached = new(LoadAsync);

    public static Task<IReadOnlyDictionary<string, string>> GetAsync() => Cached.Value;

    static async Task<IReadOnlyDictionary<string, string>> LoadAsync()
    {
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            env[(string)entry.Key] = (string?)entry.Value ?? "";

        // Removed before the shell runs, so whatever the user's own profile sets still comes through.
        RemoveParentAgent(env);
        if (!OperatingSystem.IsWindows())
            foreach (var (key, value) in await ReadLoginShellAsync(env))
                env[key] = value;

        env["PATH"] = string.Join(Path.PathSeparator, env.GetValueOrDefault("PATH", "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(WellKnownDirectories()).Distinct());
        return env;
    }

    /// <summary>
    /// An agent must not believe that it runs inside another agent's session. CLAUDECODE marks that case;
    /// without it, CLAUDE_CODE_ variables are the user's own settings and stay.
    /// </summary>
    public static void RemoveParentAgent(IDictionary<string, string> env)
    {
        if (!env.ContainsKey("CLAUDECODE") && !env.ContainsKey("CLAUDE_CODE_CHILD_SESSION") && !env.ContainsKey("CLAUDE_AGENT_SDK_VERSION")) return;
        foreach (var key in env.Keys.Where(k => k is "CLAUDECODE" or "CLAUDE_AGENT_SDK_VERSION" || k.StartsWith("CLAUDE_CODE_", StringComparison.Ordinal)).ToList())
            env.Remove(key);
    }

    static IEnumerable<string> WellKnownDirectories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".local", "bin");
        yield return Path.Combine(home, ".grok", "bin");
        yield return Path.Combine(home, ".bun", "bin");
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin");
        }
        else
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
        }
    }

    static async Task<Dictionary<string, string>> ReadLoginShellAsync(IReadOnlyDictionary<string, string> env)
    {
        var result = new Dictionary<string, string>();
        var shell = env.GetValueOrDefault("SHELL") is { Length: > 0 } s && File.Exists(s) ? s : "/bin/sh";
        using var process = new Process
        {
            StartInfo = ProcessRunner.StartInfo(shell, ["-ilc", $"printf '{Marker}\\0'; env -0; printf '{Marker}\\0'"], null, env),
        };
        try
        {
            process.Start();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            var parts = (await output.WaitAsync(TimeSpan.FromSeconds(8))).Split('\0');
            var start = Array.FindIndex(parts, p => p.EndsWith(Marker, StringComparison.Ordinal));
            var end = Array.FindIndex(parts, start + 1, p => p == Marker);
            if (start < 0 || end < 0) return result;
            foreach (var pair in parts[(start + 1)..end])
                if (pair.IndexOf('=') is > 0 and var i) result[pair[..i]] = pair[(i + 1)..];
        }
        catch (Exception e) when (e is TimeoutException or System.ComponentModel.Win32Exception)
        {
            ProcessRunner.Kill(process); // A slow or broken profile: continue with the inherited environment.
        }
        return result;
    }

    public static string? FindExecutable(string command, IReadOnlyDictionary<string, string> env)
    {
        if (command.StartsWith("~/", StringComparison.Ordinal))
            command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), command[2..]);
        if (Path.IsPathFullyQualified(command)) return File.Exists(command) ? command : null;

        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [""];
        foreach (var directory in env.GetValueOrDefault("PATH", "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, command + extension);
                if (File.Exists(candidate) && IsExecutable(candidate)) return candidate;
            }
        return null;
    }

    static bool IsExecutable(string path) => OperatingSystem.IsWindows() ||
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
}
