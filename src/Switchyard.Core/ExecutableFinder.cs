using System.IO.Enumeration;

namespace Switchyard.Core;

/// <summary>
/// Finds agent tools outside PATH: version managers, editor extensions and copies that ship inside
/// desktop apps. Nothing is remembered, because many of these folders are renamed by every update.
/// </summary>
public static class ExecutableFinder
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); // On macOS: Application Support.
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Folders where package and version managers put commands. "*" stands for one folder name.</summary>
    static IEnumerable<string> CommandFolders()
    {
        if (OperatingSystem.IsWindows())
            return [$@"{Roaming}\npm", $@"{Local}\pnpm", $@"{Local}\Volta\bin", $@"{Home}\scoop\shims", $@"{Local}\Microsoft\WinGet\Links", $@"{Home}\.local\bin", $@"{Home}\.bun\bin", $@"{Roaming}\nvm\*"];
        return
        [
            $"{Home}/.local/bin", "/opt/homebrew/bin", "/usr/local/bin", "/home/linuxbrew/.linuxbrew/bin", "/snap/bin",
            $"{Home}/.bun/bin", $"{Home}/.volta/bin", $"{Home}/.asdf/shims", $"{Home}/.local/share/mise/shims",
            $"{Home}/Library/pnpm", $"{Home}/.local/share/pnpm", $"{Home}/.npm-global/bin", $"{Home}/.npm/bin", $"{Home}/bin",
            $"{Home}/.nvm/versions/node/*/bin", $"{Home}/.local/share/fnm/node-versions/*/installation/bin",
            $"{Home}/Library/Application Support/fnm/node-versions/*/installation/bin",
        ];
    }

    static readonly string[] Editors = [".vscode", ".vscode-insiders", ".cursor", ".windsurf", ".antigravity"];

    /// <summary>Places that belong to one tool, such as the copy inside its desktop app.</summary>
    static IEnumerable<string> OwnLocations(string command)
    {
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        IEnumerable<string> Extension(string rest) => Editors.Select(e => Path.Combine(Home, e, "extensions", rest));
        return command switch
        {
            "claude" =>
            [
                Path.Combine(Home, ".claude", "local", "claude" + exe),
                Path.Combine(Roaming, "Claude", "claude-code", "*", "*", "claude.app", "Contents", "MacOS", "claude"),
                Path.Combine(Roaming, "Claude", "claude-code", "*", "claude.app", "Contents", "MacOS", "claude"),
                Path.Combine(Roaming, "Claude", "claude-code", "*", "*", "claude" + exe),
                Path.Combine(Roaming, "Claude", "claude-code", "*", "claude" + exe),
                .. Extension(Path.Combine("anthropic.claude-code-*", "resources", "native-binary", "claude" + exe)),
            ],
            "codex" =>
            [
                "/Applications/Codex.app/Contents/Resources/codex",
                "/Applications/ChatGPT.app/Contents/Resources/codex",
                $"{Home}/Applications/Codex.app/Contents/Resources/codex",
                .. Extension(Path.Combine("openai.chatgpt-*", "bin", "*", "codex" + exe)),
            ],
            "agy" => [Path.Combine(Local, "agy", "bin", "agy" + exe)],
            "grok" => [Path.Combine(Home, ".grok", "bin", "grok" + exe)],
            _ => [],
        };
    }

    /// <summary>The user's own install on PATH wins, then other installs, then copies inside other apps.</summary>
    public static string? Find(string command, IReadOnlyDictionary<string, string> env)
    {
        if (ShellEnvironment.FindExecutable(command, env) is { } onPath) return onPath;
        string[] names = OperatingSystem.IsWindows() ? [command + ".exe", command + ".cmd"] : [command];
        return CommandFolders().SelectMany(folder => names.Select(name => Path.Combine(folder, name)))
            .Concat(OwnLocations(command)).SelectMany(Expand).FirstOrDefault(ShellEnvironment.IsExecutable);
    }

    static readonly string[] SystemFolders = ["/bin", "/sbin", "/usr/bin", "/usr/sbin"];

    /// <summary>Folders in which the user can have put scripts of their own, as the shell looks through them.</summary>
    public static IReadOnlyList<string> ScriptFolders(IReadOnlyDictionary<string, string> env) =>
        [.. env.GetValueOrDefault("PATH", "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(CommandFolders().Where(f => !f.Contains('*')))
            .Where(f => !SystemFolders.Contains(f) && !(OperatingSystem.IsWindows() && f.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))).Distinct()];

    /// <summary>Existing files that match a path with "*" in its folder names, newest version first.</summary>
    public static IEnumerable<string> Expand(string pattern)
    {
        var parts = pattern.Split(Path.DirectorySeparatorChar);
        var first = Array.FindIndex(parts, p => p.Contains('*'));
        if (first < 0) return File.Exists(pattern) ? [pattern] : [];
        var root = string.Join(Path.DirectorySeparatorChar, parts[..first]) + Path.DirectorySeparatorChar;
        string[] matches;
        try { matches = Directory.Exists(root) ? Directory.GetDirectories(root) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        return matches.Where(d => FileSystemName.MatchesSimpleExpression(parts[first], Path.GetFileName(d)))
            .OrderByDescending(d => VersionIn(Path.GetFileName(d))).ThenByDescending(Directory.GetLastWriteTimeUtc)
            .SelectMany(d => Expand(Path.Combine([d, .. parts[(first + 1)..]])));
    }

    /// <summary>Compares as numbers, so that 2.1.100 is newer than 2.1.99.</summary>
    static Version VersionIn(string name)
    {
        var start = name.AsSpan().IndexOfAnyInRange('0', '9');
        if (start < 0) return new Version();
        var length = name.AsSpan(start).IndexOfAnyExcept("0123456789.");
        var text = (length < 0 ? name[start..] : name.Substring(start, length)).Trim('.');
        return Version.TryParse(text.Contains('.') ? text : text + ".0", out var version) ? version : new Version();
    }
}
