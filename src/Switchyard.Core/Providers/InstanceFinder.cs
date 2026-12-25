using System.Text.RegularExpressions;

namespace Switchyard.Core.Providers;

/// <summary>A tool that can be set up more than once on a computer, each time with its own account.</summary>
/// <param name="HomeVariable">Points the tool at another settings folder.</param>
/// <param name="Marks">Files that show that a folder is such a settings folder.</param>
/// <param name="Account">What a command sets when it is for another account, and not only for other options.</param>
public sealed record InstanceTool(string ProviderId, string Name, string Command, string HomeVariable, IReadOnlyList<string> Marks, string Account);

/// <summary>
/// Finds the further instances of a tool that the user has made: a shell alias or function, or a script, that starts it with
/// another account, and settings folders of their own next to the usual one. Only reads, and runs nothing.
/// </summary>
public static class InstanceFinder
{
    const int LargestScript = 64 * 1024;

    public static IReadOnlyList<InstanceTool> Tools { get; } =
    [
        new("claude", "Claude", "claude", "CLAUDE_CONFIG_DIR", [".claude.json", ".credentials.json"],
            @"\b(?:CLAUDE_CONFIG_DIR|CLAUDE_CODE_USE_\w+|ANTHROPIC_(?:API_KEY|AUTH_TOKEN|PROFILE|\w*BASE_URL)|AWS_\w+)\s*=|\s--settings\b"),
        new("codex", "Codex", "codex", "CODEX_HOME", ["config.toml", "auth.json"], @"\b(?:CODEX_HOME|CODEX_API_KEY|OPENAI_(?:API_KEY|BASE_URL)|AWS_\w+)\s*="),
    ];

    /// <summary>These set up an account too, for either tool: reading variables from a file, and aws-vault.</summary>
    const string SharedAccount = @"(?:^|[;&{]|\s)(?:source|\.)\s+\S|\baws-vault\s+exec\b";

    /// <param name="definitions">The aliases and functions of the user's shell, by name.</param>
    /// <param name="scriptFolders">Where commands are, in the order in which the shell looks.</param>
    public static IReadOnlyList<ProviderInstance> Find(string home, IReadOnlyDictionary<string, string> env, IReadOnlyDictionary<string, ShellCommand> definitions, IEnumerable<string> scriptFolders)
    {
        // The shell goes by its own aliases and functions before it looks for a file.
        var commands = new Dictionary<string, ShellCommand>(definitions);
        foreach (var file in scriptFolders.SelectMany(Files))
            if (ReadScript(file) is { } text) commands.TryAdd(OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(file) : Path.GetFileName(file), text);

        var found = new List<ProviderInstance>();
        foreach (var tool in Tools)
        {
            var own = commands.Where(c => c.Key != tool.Command && Starts(tool, c.Value.Own, c.Value.Text)).OrderBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => Make(tool, c.Key, c.Key, FolderIn(tool, c.Value.Own, home) ?? FolderIn(tool, c.Value.Text, home))).ToList();
            var usual = env.GetValueOrDefault(tool.HomeVariable) is { Length: > 0 } set ? Normal(set) : null;
            var folders = SettingsFolders(tool, home).Where(f => f != usual && own.All(o => o.Folder != f)).Select(f => Make(tool, Path.GetFileName(f), null, f));
            found.AddRange([.. own, .. folders]);
        }
        return found;
    }

    static ProviderInstance Make(InstanceTool tool, string label, string? command, string? folder) =>
        new() { Id = $"{tool.ProviderId}:{Regex.Replace(label.TrimStart('.'), @"[^\w.-]", "-")}", ProviderId = tool.ProviderId, Name = NameFor(tool, label), Command = command, Folder = folder, Found = true };

    /// <summary>"claude-bedrock" and ".claude-bedrock" as "Claude Bedrock", and "ergo" as "Claude Ergo".</summary>
    internal static string NameFor(InstanceTool tool, string label)
    {
        var words = Regex.Replace(label, @"\.(?:sh|zsh|bash|cmd|bat|exe)$", "").Split(['-', '_', '.', ' ', ':'], StringSplitOptions.RemoveEmptyEntries).Where(w => !w.Equals(tool.Command, StringComparison.OrdinalIgnoreCase));
        return string.Join(' ', words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]).Prepend(tool.Name));
    }

    /// <summary>Whether a command hands what it is given to the tool, with an account of its own.</summary>
    /// <param name="all">The text with the functions that it calls, which can be what sets the account.</param>
    internal static bool Starts(InstanceTool tool, string text, string? all = null)
    {
        return Regex.IsMatch(Code(text), $"""(?:^|[\s"'/\\;&|(]){tool.Command}(?:\.exe|\.cmd)?["']?[ \t][^\n]*(?:\$@|\$\*|\$\{"{"}@|%\*)""", RegexOptions.Multiline)
            && Regex.IsMatch(Code(all ?? text), $"{tool.Account}|{SharedAccount}", RegexOptions.Multiline);
    }

    /// <summary>Without comments, and with every statement on one line.</summary>
    static string Code(string text) => Regex.Replace(text.ReplaceLineEndings("\n").Replace("\\\n", " "), @"^[ \t]*(?:#|::|rem\s).*$", "", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>
    /// Whether a command only sets variables and starts the tool, so that running it to see its version does nothing else.
    /// Anything that is not understood counts as more, such as a sign-in that would open a browser, or another file that is read.
    /// </summary>
    internal static bool OnlyStarts(InstanceTool tool, string? text)
    {
        if (text is null) return false;
        text = Regex.Replace(Code(text), @"\$\{\w+\}", "$V");
        if (text.Contains("$(", StringComparison.Ordinal) || text.Contains('`') || text.Contains("<(", StringComparison.Ordinal)) return false;
        // What is quoted is one word. Only whether it is the tool matters.
        text = Regex.Replace(text, @"""[^""\n]*""|'[^'\n]*'", m => Regex.IsMatch(m.Value, $@"[/\\]{tool.Command}(?:\.exe|\.cmd)?.$") ? tool.Command : "Q");
        var functions = Regex.Matches(text, @"^[ \t]*(?:function[ \t]+)?([\w.:+-]+)[ \t]*\(\)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToHashSet();
        var start = $@"^@?(?:(?:exec|command|call|env)\s+|\w+=\S*\s+)*(?:\S*[/\\])?{tool.Command}(?:\.exe|\.cmd)?(?:\s[^|]*)?$";
        const string harmless = @"^@?(?:(?:export|local|typeset|declare|readonly|set|setlocal|endlocal|unset|shift|return|exit|echo)(?:\s[^|]*)?|(?:\w+=\S*\s*)+|(?:function\s+)?[\w.:+-]+\s*\(\))$";
        return Regex.Split(text, @"[\n;{}]|&&|(?<!>)&(?!>)").Select(s => s.Trim()).Where(s => s.Length > 0)
            .All(s => Regex.IsMatch(s, start) || Regex.IsMatch(s, harmless, RegexOptions.IgnoreCase) || !s.Contains('|') && functions.Contains(s.Split(' ', '\t')[0]));
    }

    const string Bypass = @"(?<![\w-])--(?:dangerously-skip-permissions|dangerously-bypass-approvals-and-sandbox|yolo)(?:=\w+)?(?![\w-])";

    /// <summary>Takes out the options that turn off all questions. They win over the mode that a thread is in, which has a choice for that itself.</summary>
    internal static string WithoutBypass(string text) => Regex.Replace(text, Bypass, "");
    internal static bool HasBypass(string? text) => text is not null && Regex.IsMatch(Code(text), Bypass);

    /// <summary>Whether a command picks an AWS account, and so counts on what the shell says about using Bedrock.</summary>
    internal static bool PicksAws(string? text) => text is not null && Regex.IsMatch(Code(text), @"\bAWS_\w+=|\baws-vault\s+exec\b");

    /// <summary>The settings folder that a command names. Null when it names none, or in a way that only a shell can work out.</summary>
    internal static string? FolderIn(InstanceTool tool, string text, string home)
    {
        if (Regex.Match(text, $"""\b{tool.HomeVariable}=(?:"(?<v>[^"\n]*)"|'(?<v>[^'\n]*)'|(?<v>[^\s;&|"']+))""") is not { Success: true } match) return null;
        var path = match.Groups["v"].Value.Replace("${HOME}", home).Replace("$HOME", home).Replace("%USERPROFILE%", home, StringComparison.OrdinalIgnoreCase);
        if (path.StartsWith("~/", StringComparison.Ordinal)) path = Path.Combine(home, path[2..]);
        return path.AsSpan().ContainsAny('$', '%', '`') || !Path.IsPathFullyQualified(path) ? null : Normal(path);
    }

    static string Normal(string path) => Path.IsPathFullyQualified(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : path;

    /// <summary>Such as ~/.claude-work. Other programs name their folders like that too, so it has to hold what the tool itself puts there.</summary>
    static IEnumerable<string> SettingsFolders(InstanceTool tool, string home)
    {
        string[] folders;
        try { folders = Directory.GetDirectories(home, $".{tool.Command}*"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        return folders.Where(f => Path.GetFileName(f) is var name && name.Length > tool.Command.Length + 2 && name[tool.Command.Length + 1] is '-' or '_' or '.')
            .Where(f => tool.Marks.Any(m => File.Exists(Path.Combine(f, m))) || SetsAccount(tool, Path.Combine(f, "settings.json"))).Select(Normal).Order(StringComparer.Ordinal);
    }

    /// <summary>A folder that was prepared but not used yet, with a cloud account in its settings.</summary>
    static bool SetsAccount(InstanceTool tool, string settings)
    {
        try { return tool.ProviderId == "claude" && File.Exists(settings) && File.ReadAllText(settings).Contains("\"CLAUDE_CODE_USE_", StringComparison.Ordinal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static IEnumerable<string> Files(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetFiles(folder) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>What a script says. Null for programs and for anything too large to be a small wrapper.</summary>
    internal static string? ReadScript(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows() && Path.GetExtension(path).ToLowerInvariant() is not (".cmd" or ".bat")) return null;
            // Opening a pipe would wait for someone to write to it. Unlike scripts, pipes and devices have no length.
            var info = new FileInfo(path);
            if ((info.ResolveLinkTarget(true) as FileInfo ?? info).Length == 0) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > LargestScript) return null;
            if (!OperatingSystem.IsWindows() && (file.ReadByte() != '#' || file.ReadByte() != '!' || !ShellEnvironment.IsExecutable(path))) return null;
            file.Position = 0;
            return new StreamReader(file).ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}
