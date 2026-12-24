using System.Text;

namespace Switchyard.Core;

public static class TextDiff
{
    /// <summary>A compact diff for a single replacement: shared leading and trailing lines become context.</summary>
    public static string FromReplacement(string oldText, string newText)
    {
        var a = Lines(oldText);
        var b = Lines(newText);
        var head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
        var tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;

        var diff = new StringBuilder();
        foreach (var line in a[Math.Max(0, head - 3)..head]) diff.Append(' ').Append(line).Append('\n');
        foreach (var line in a[head..(a.Length - tail)]) diff.Append('-').Append(line).Append('\n');
        foreach (var line in b[head..(b.Length - tail)]) diff.Append('+').Append(line).Append('\n');
        foreach (var line in a[(a.Length - tail)..Math.Min(a.Length, a.Length - tail + 3)]) diff.Append(' ').Append(line).Append('\n');
        return diff.ToString().TrimEnd('\n');
    }

    static string[] Lines(string text) => text.Length == 0 ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
}
