namespace Switchyard.Core;

/// <summary>What the caret is in: a slash command or an @file, starting at Start, with Query typed so far.</summary>
public sealed record CompletionToken(int Start, string Query, bool IsCommand);

/// <param name="Insert">What goes into the message instead of Text.</param>
public sealed record Suggestion(string Text, string? Detail, string? Insert = null);

/// <summary>Finds and ranks what to offer while a message is being typed.</summary>
public static class Completion
{
    const int Limit = 8;

    public static CompletionToken? At(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        if (start == caret) return null;
        var word = text[start..caret];
        // Agents read a command only at the very start of a message.
        if (word[0] == '/' && start == 0) return new(start, word[1..], true);
        return word[0] == '@' ? new(start, word[1..], false) : null;
    }

    /// <summary>The agent's commands and the user's saved prompts. A command goes first where both fit equally well, so that no prompt can hide it.</summary>
    public static IReadOnlyList<Suggestion> Commands(IEnumerable<AgentCommand> commands, string query, IEnumerable<SavedPrompt>? prompts = null) =>
        [.. commands.Select(c => (Suggestion: new Suggestion("/" + c.Name, c.Description?.ReplaceLineEndings(" ")), Rank: Rank(c.Name, query)))
            .Concat((prompts ?? []).Select(p => (Suggestion: new Suggestion("/" + p.Command, $"Saved prompt: {p.Text.ReplaceLineEndings(" ")}", p.Text), Rank: Rank(p.Command, query))))
            .Where(c => c.Rank < 3).OrderBy(c => c.Rank).Take(Limit).Select(c => c.Suggestion)];

    public static IReadOnlyList<Suggestion> Files(IEnumerable<string> files, string query) =>
        [.. files.Select(f => (File: f, Rank: Math.Min(Rank(f[(f.LastIndexOf('/') + 1)..], query), f.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2.5 : 3)))
            .Where(f => f.Rank < 3).OrderBy(f => f.Rank).ThenBy(f => f.File.Length).ThenBy(f => f.File, StringComparer.Ordinal).Take(Limit)
            .Select(f => new Suggestion(f.File.Any(char.IsWhiteSpace) ? $"@\"{f.File}\"" : "@" + f.File, null))];

    static double Rank(string name, string query) =>
        name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0 : name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
}
