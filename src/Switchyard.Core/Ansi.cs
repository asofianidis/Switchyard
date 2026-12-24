using System.Text.RegularExpressions;

namespace Switchyard.Core;

/// <summary>Turns terminal output into plain text.</summary>
public static partial class Ansi
{
    // Colours and cursor moves, then window titles and links, then the short forms, then one that was cut off at the end.
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[ -/]*[0-Z\\^-~]|\x1B[^\n]{0,40}$")]
    private static partial Regex Sequence();

    public static string Plain(string text)
    {
        if (text.Contains('\x1B')) text = Sequence().Replace(text, "");
        if (!text.Contains('\r')) return text;
        text = text.Replace("\r\n", "\n");
        // Progress bars go back to the start of their line and write over it, so only the last version counts.
        return text.Contains('\r') ? string.Join('\n', text.Split('\n').Select(l => l.TrimEnd('\r') is var line && line.LastIndexOf('\r') is >= 0 and var at ? line[(at + 1)..] : line)) : text;
    }
}
