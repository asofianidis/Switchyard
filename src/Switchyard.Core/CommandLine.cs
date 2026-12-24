using System.Text;

namespace Switchyard.Core;

/// <summary>Splits a typed command into words. Quotes group words; a backslash is just a character, as in Windows paths.</summary>
public static class CommandLine
{
    /// <summary>Null when a quote is never closed.</summary>
    public static IReadOnlyList<string>? Split(string text)
    {
        var words = new List<string>();
        StringBuilder? word = null;
        char? quote = null;
        foreach (var c in text)
        {
            if (c == quote) quote = null;
            else if (quote is not null) word!.Append(c);
            else if (c is '"' or '\'') { quote = c; word ??= new(); }
            else if (!char.IsWhiteSpace(c)) (word ??= new()).Append(c);
            else if (word is not null) { words.Add(word.ToString()); word = null; }
        }
        if (quote is not null) return null;
        if (word is not null) words.Add(word.ToString());
        return words;
    }

    public static string Join(IEnumerable<string> words) => string.Join(' ', words.Select(w =>
        w.Length > 0 && !w.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? w : $"\"{w.Replace("\"", "\"'\"'\"")}\""));
}
