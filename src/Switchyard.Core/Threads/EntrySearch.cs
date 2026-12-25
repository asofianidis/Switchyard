namespace Switchyard.Core.Threads;

/// <summary>Where a search found its text: the entry, and what to show of it. For a title both are null.</summary>
public sealed record SearchResult(ThreadController Thread, ThreadEntry? Entry, string? Snippet);

/// <summary>Finds text in what a transcript shows: messages, and the commands, output and changes of tools.</summary>
public static class EntrySearch
{
    public static bool IsMessage(ThreadEntry entry) => entry.Kind is EntryKind.User or EntryKind.Assistant;

    public static bool Matches(ThreadEntry entry, string text) => Find(entry, text) is not null;

    /// <summary>The part of the entry that has the text, and what that part is called. A message needs no name.</summary>
    public static (string? Name, string Text)? Find(ThreadEntry entry, string text)
    {
        bool Has(string? part) => part?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
        if (IsMessage(entry)) return Has(entry.Text) ? (null, entry.Text) : null;
        if (entry.Tool is not { } tool) return null;
        var kind = tool.Kind == ToolKind.Execute ? "Command" : "Tool";
        if (Has(tool.Detail)) return (kind, tool.Detail!);
        if (Has(tool.Title)) return (kind, tool.Title);
        // Colours can be in the middle of a word, so this looks at what is shown.
        if (tool.Output is { } raw && Ansi.Plain(raw) is var output && Has(output)) return ("Output", output);
        return Has(tool.Diff) ? ("Changes", tool.Diff!) : null;
    }

    public static string Snippet((string? Name, string Text) found, string match)
    {
        var text = found.Text;
        var at = Math.Max(0, text.IndexOf(match, StringComparison.OrdinalIgnoreCase));
        var start = Math.Max(0, at - 30);
        var end = Math.Min(text.Length, at + match.Length + 80);
        return $"{(found.Name is { } name ? name + ": " : "")}{(start > 0 ? "…" : "")}{text[start..end].ReplaceLineEndings(" ")}{(end < text.Length ? "…" : "")}";
    }
}
