using System.Collections;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Switchyard.Core;

/// <summary>
/// Desktop apps started from Finder or a launcher do not inherit the PATH from the user's shell,
/// so agent CLIs would appear missing. This reads the login shell's environment once.
/// </summary>
public static class ShellEnvironment
{
    const string Marker = "__SWITCHYARD_ENV__";
    static volatile Lazy<Task<Loaded>> _cached = new(LoadAsync);

    sealed record Loaded(IReadOnlyDictionary<string, string> Env, ShellCommands Commands);

    static readonly object Gate = new();
    static volatile string[] _ceilings = [];

    /// <summary>Keeps git, in everything that is started from here, from looking for a repository in this folder or above it. Folders inside can have their own.</summary>
    public static void HideRepositoriesAbove(string folder) { lock (Gate) if (!_ceilings.Contains(folder)) _ceilings = [.. _ceilings, folder]; }
    internal static bool IsCeiling(string folder) => _ceilings.Contains(folder);

    public static async Task<IReadOnlyDictionary<string, string>> GetAsync()
    {
        const string name = "GIT_CEILING_DIRECTORIES";
        var (env, ceilings) = ((await _cached.Value).Env, _ceilings);
        if (ceilings.Length == 0) return env;
        var copy = Copy(env);
        // Ours first, because an empty entry in the user's own list changes how git reads those after it.
        copy[name] = string.Join(Path.PathSeparator, env.GetValueOrDefault(name) is { Length: > 0 } own ? [.. ceilings, own] : ceilings);
        return copy;
    }

    /// <summary>The aliases and functions of the user's shell. Kept in memory only, because they can hold keys.</summary>
    public static async Task<ShellCommands> GetCommandsAsync() => (await _cached.Value).Commands;

    /// <summary>Reads the shell again, for a PATH that changed since the app started.</summary>
    public static void Refresh() => _cached = new(LoadAsync);

    /// <summary>
    /// Copies an environment. Always use this rather than a plain dictionary copy: Windows names the
    /// variable "Path" and ignores case, and a plain copy would lose that, along with every tool on PATH.
    /// </summary>
    public static Dictionary<string, string> Copy(IEnumerable<KeyValuePair<string, string>> env) =>
        new(env, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    static async Task<Loaded> LoadAsync()
    {
        var env = Copy([]);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            env[(string)entry.Key] = (string?)entry.Value ?? "";

        // Removed before the shell runs, so whatever the user's own profile sets still comes through.
        RemoveParentAgent(env);
        var commands = ShellCommands.None;
        if (!OperatingSystem.IsWindows())
        {
            (var own, commands) = await ReadLoginShellAsync(env);
            foreach (var (key, value) in own) env[key] = value;
        }

        env["PATH"] = string.Join(Path.PathSeparator, env.GetValueOrDefault("PATH", "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(OperatingSystem.IsWindows() ? [] : ["/opt/homebrew/bin", "/usr/local/bin"]).Distinct());
        return new Loaded(env, commands);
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

    /// <summary>Tells the aliases and functions of the shells whose way of doing that is known, each after a letter for its kind.</summary>
    static string ListCommands(string shell) => Path.GetFileName(shell) switch
    {
        "zsh" => """
            ; for k v in "${(@kv)aliases}"; do printf 'a%s\0%s\0' "$k" "$v"; done; for k v in "${(@kv)functions}"; do printf 'f%s\0%s\0' "$k" "$v"; done
            """,
        "bash" => """; printf 'A\0'; alias -p; printf '\0F\0'; declare -f; printf '\0'""",
        _ => "",
    };

    /// <summary>Reads what <see cref="ListCommands"/> printed.</summary>
    internal static ShellCommands ReadCommands(string shell, IReadOnlyList<string> parts)
    {
        var (functions, aliases) = (new Dictionary<string, string>(), new Dictionary<string, string>());
        void Add(Dictionary<string, string> to, string name, string text)
        {
            if (Regex.IsMatch(name, @"^[\w.:+-]+$") && !text.Contains("builtin autoload -X", StringComparison.Ordinal)) to[name] = text; // Those are not loaded yet.
        }
        if (parts is ["A", var aliasList, "F", var functionList, ..])
        {
            foreach (Match m in Regex.Matches(aliasList, @"^alias (?:-- )?([^=\s]+)='((?:[^']|'\\'')*)'$", RegexOptions.Multiline)) Add(aliases, m.Groups[1].Value, m.Groups[2].Value.Replace("'\\''", "'"));
            foreach (Match m in Regex.Matches(functionList, @"^(\S+) \(\) *\n\{ *\n(.*?)\n\}$", RegexOptions.Multiline | RegexOptions.Singleline)) Add(functions, m.Groups[1].Value, m.Groups[2].Value);
        }
        else
            for (var i = 0; i + 1 < parts.Count; i += 2)
                if (parts[i] is ['a', .. var alias]) Add(aliases, alias, parts[i + 1]);
                else if (parts[i] is ['f', .. var function]) Add(functions, function, parts[i + 1]);
        return new ShellCommands(shell, functions, aliases);
    }

    static async Task<(Dictionary<string, string> Env, ShellCommands Commands)> ReadLoginShellAsync(IReadOnlyDictionary<string, string> env)
    {
        var result = new Dictionary<string, string>();
        var shell = env.GetValueOrDefault("SHELL") is { Length: > 0 } s && File.Exists(s) ? s : "/bin/sh";
        var commands = ReadCommands(shell, []);
        using var process = new Process
        {
            StartInfo = ProcessRunner.StartInfo(shell, ShellCommands.AsUser($"printf '{Marker}\\0'; env -0; printf '{Marker}\\0'{ListCommands(shell).Trim()}"), null, env),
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
            if (start < 0 || end < 0) return (result, commands);
            foreach (var pair in parts[(start + 1)..end])
                if (pair.IndexOf('=') is > 0 and var i) result[pair[..i]] = pair[(i + 1)..];
            commands = ReadCommands(shell, parts[(end + 1)..]);
        }
        catch (Exception e) when (e is TimeoutException or System.ComponentModel.Win32Exception)
        {
            ProcessRunner.Kill(process); // A slow or broken profile: continue with the inherited environment.
        }
        return (result, commands);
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

    internal static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return true;
        try { return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // Such as a link left behind by an uninstalled app.
    }
}
