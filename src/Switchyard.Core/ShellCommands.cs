using System.Text.RegularExpressions;

namespace Switchyard.Core;

/// <param name="Own">What the command itself says, with the arguments it is given.</param>
/// <param name="Text">The same, after the user's other functions and aliases that it needs, so that it runs in a shell that has none.</param>
public sealed record ShellCommand(string Own, string Text)
{
    public static implicit operator ShellCommand(string text) => new(text, text);
}

/// <summary>The aliases and functions of the user's shell. Kept in memory only, because they can hold keys.</summary>
/// <param name="functions">What is between the braces, by name.</param>
/// <param name="aliases">What each stands for, by name.</param>
public sealed class ShellCommands(string shell, IReadOnlyDictionary<string, string> functions, IReadOnlyDictionary<string, string> aliases)
{
    public static ShellCommands None { get; } = new("", new Dictionary<string, string>(), new Dictionary<string, string>());

    /// <summary>Runs what <see cref="TextOf"/> gives. Shells with a language of their own, such as fish, cannot.</summary>
    public string Runner => shell.Length == 0 || Path.GetFileName(shell) is "zsh" or "bash" ? shell : "/bin/sh";

    /// <summary>The arguments with which a shell reads all of the user's files, those for a login too, and then runs a line.</summary>
    public static string[] AsUser(string line) => ["-ilc", line];

    /// <summary>Those that name one of the agents.</summary>
    public IReadOnlyDictionary<string, ShellCommand> Definitions => field ??= functions.Concat(aliases).Where(c => c.Value.Contains("claude", StringComparison.Ordinal) || c.Value.Contains("codex", StringComparison.Ordinal))
        .Select(c => c.Key).Distinct().ToDictionary(name => name, name => Build(name)!);

    /// <summary>What to have the shell run for a command that is not a file: one of these, or a line such as "AWS_PROFILE=work claude".</summary>
    public string? TextOf(string command) => Build(command)?.Text
        ?? (shell.Length > 0 && command.Any(char.IsWhiteSpace) && !File.Exists(command) ? Line(command).Text : null);

    ShellCommand? Build(string name)
    {
        if (aliases.TryGetValue(name, out var line)) return Line(line); // An alias comes first.
        if (!functions.TryGetValue(name, out var body)) return null;
        var own = $"{Define(name, body)}\n{name} \"$@\"";
        return new(own, Helpers(body, false, name) + own);
    }

    ShellCommand Line(string line) => new($"{line} \"$@\"", $"{Helpers(line, true)}{line} \"$@\"");

    static string Define(string name, string body) => $"{name} () {{\n{body}\n}}";

    /// <summary>The functions that a text can call, and what those can call. Shells put the aliases into a function when they read it, so only a line needs them.</summary>
    string Helpers(string text, bool isLine, string? except = null)
    {
        var found = new Dictionary<string, string>();
        var open = new Queue<(string Text, bool IsLine)>([(text, isLine)]);
        while (open.TryDequeue(out var next))
            foreach (Match word in Regex.Matches(next.Text, @"[\w.:+-]+"))
            {
                if (word.Value == except || found.ContainsKey(word.Value)) continue;
                if (functions.TryGetValue(word.Value, out var body)) open.Enqueue((found[word.Value] = body, false));
                // One that names itself, such as ls for "ls -l", would call itself for ever as a function.
                else if (next.IsLine && aliases.TryGetValue(word.Value, out var line) && !Regex.IsMatch(line, $@"(?<![\w.:+-]){Regex.Escape(word.Value)}(?![\w.:+-])"))
                {
                    found[word.Value] = $"{line} \"$@\"";
                    open.Enqueue((line, true));
                }
            }
        return string.Concat(found.Select(f => Define(f.Key, f.Value) + "\n"));
    }
}
