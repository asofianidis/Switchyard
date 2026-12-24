using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Git;

/// <summary>Some lines of a file's diff. Lines holds positions in the diff as it was shown, counted from zero.</summary>
public sealed partial record DiffPart(string Diff, IReadOnlySet<int> Lines)
{
    /// <summary>Splits only where git does, so that positions mean the same everywhere.</summary>
    public static string[] Split(string? diff)
    {
        var lines = (diff ?? "").Split('\n');
        return lines.Length > 1 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Header();

    /// <summary>Where a hunk starts and how long it is, before and after. Null when the line is not the head of one.</summary>
    public static (int Before, int BeforeCount, int After, int AfterCount)? ParseHeader(string line)
    {
        if (Header().Match(line) is not { Success: true } hunk) return null;
        int Part(int group, int missing) => hunk.Groups[group].Success ? int.Parse(hunk.Groups[group].Value, CultureInfo.InvariantCulture) : missing;
        return (Part(1, 0), Part(2, 1), Part(3, 0), Part(4, 1));
    }

    /// <summary>The hunks with only the chosen lines. A removal that was not chosen stays in the file, and an addition is left out.</summary>
    public string ToHunks()
    {
        var all = Split(Diff);
        var result = new StringBuilder();
        var shift = 0;
        for (var i = 0; i < all.Length;)
        {
            if (ParseHeader(all[i]) is not { } head) { i++; continue; }
            // First the hunk's lines, each with whether the file ends after it without a line break.
            var lines = new List<(char Mark, string Text, bool Chosen, bool Ends)>();
            var (oldLeft, newLeft) = (head.BeforeCount, head.AfterCount);
            for (i++; i < all.Length && (oldLeft > 0 || newLeft > 0 || all[i].StartsWith('\\')); i++)
            {
                if (all[i].StartsWith('\\')) { if (lines.Count > 0) lines[^1] = lines[^1] with { Ends = true }; continue; }
                var mark = all[i].Length > 0 ? all[i][0] : ' ';
                if (mark != '+') oldLeft--;
                if (mark != '-') newLeft--;
                lines.Add((mark, all[i].Length > 0 ? all[i][1..] : "", Lines.Contains(i), false));
            }
            var body = new StringBuilder();
            var (before, after, changed, ended) = (0, 0, false, false);
            foreach (var line in Pair(lines))
            {
                if (line is { Mark: '+', Chosen: false }) continue;
                var mark = line is { Mark: '-', Chosen: false } ? ' ' : line.Mark;
                if (mark != '-' && ended) throw new GitException("The last line has no line break, so choose its old and its new version together.");
                if (mark != '+') before++;
                if (mark != '-') { after++; ended = line.Ends; }
                changed |= mark != ' ';
                body.Append(mark).Append(line.Text).Append('\n');
                if (line.Ends) body.Append("\\ No newline at end of file\n");
            }
            if (!changed) continue;
            // An empty side is counted from the line before it.
            var start = head.Before + (head.BeforeCount == 0 ? 1 : 0) + shift - (after == 0 ? 1 : 0);
            result.Append(CultureInfo.InvariantCulture, $"@@ -{head.Before},{before} +{start},{after} @@\n");
            result.Append(body);
            shift += after - before;
        }
        return result.Length > 0 ? result.ToString() : throw new GitException("The chosen lines contain no changes.");
    }

    /// <summary>
    /// Git lists all removals of a block before its additions. When only some are chosen, that order would put a new
    /// line after old ones that stay, so each addition goes to the removal it most likely replaces.
    /// </summary>
    static IEnumerable<(char Mark, string Text, bool Chosen, bool Ends)> Pair(List<(char Mark, string Text, bool Chosen, bool Ends)> lines)
    {
        for (var i = 0; i < lines.Count;)
        {
            if (lines[i].Mark == ' ') { yield return lines[i++]; continue; }
            var removed = lines.Skip(i).TakeWhile(l => l.Mark == '-').ToList();
            var added = lines.Skip(i + removed.Count).TakeWhile(l => l.Mark == '+').ToList();
            i += removed.Count + added.Count;
            if (removed.All(l => l.Chosen)) { foreach (var line in removed.Concat(added)) yield return line; continue; }
            for (var k = 0; k < Math.Max(removed.Count, added.Count); k++)
            {
                if (k < removed.Count) yield return removed[k];
                if (k < added.Count) yield return added[k];
            }
        }
    }
}
