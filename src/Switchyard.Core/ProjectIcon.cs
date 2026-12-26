using System.Text.RegularExpressions;
using Switchyard.Core.Git;

namespace Switchyard.Core;

/// <summary>Finds the picture that a project has for itself, and letters for one that has none.</summary>
public static partial class ProjectIcon
{
    /// <summary>Where an icon is likely the project's own, and not one of many that it shows.</summary>
    static readonly HashSet<string> Homes = new(StringComparer.OrdinalIgnoreCase)
        { "", "public", "static", "assets", "app", "src", "www", "web", "images", "img", "icons", "build", "packaging", "resources", "media", ".github" };

    /// <summary>Folders with the files of others, or with samples.</summary>
    static readonly HashSet<string> Foreign = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", "vendor", "third_party", "bin", "obj", "dist", "out", "target", "test", "tests", "__tests__", "fixtures", "testdata", "examples", "example", "samples", "templates" };

    [GeneratedRegex(@"^(?:(?<favicon>favicon)|(?<touch>apple-touch-icon)|(?<icon>(?:app-?)?icon)|(?<logo>logo))(?:[-_@.]?(?<size>\d{1,4})(?:x\d+)?)?\.(?<type>svg|png|ico|webp|jpe?g)$", RegexOptions.IgnoreCase)]
    private static partial Regex Name();

    /// <summary>The files that can be the icon, the likeliest first. Paths have forward slashes.</summary>
    public static IReadOnlyList<string> Rank(IEnumerable<string> files)
    {
        var found = new List<(string Path, int Kind, int Depth, int Type, int Size)>();
        foreach (var file in files)
        {
            var parts = file.Split('/');
            if (Name().Match(parts[^1]) is not { Success: true } name || parts[..^1].Any(Foreign.Contains)) continue;
            var kind = name.Groups["favicon"].Success ? 0 : name.Groups["touch"].Success ? 1 : name.Groups["icon"].Success ? 2 : 3;
            if (kind >= 2 && !Homes.Contains(parts.Length > 1 ? parts[^2] : "")) continue;
            var type = name.Groups["type"].Value.ToLowerInvariant() switch { "svg" => 0, "png" => 1, "ico" => 2, _ => 3 };
            // Without a size in the name it is unknown. A number below 16 is not one.
            var size = int.TryParse(name.Groups["size"].Value, out var number) && number >= 16 ? number : 0;
            found.Add((file, kind, parts.Length, type, size));
        }
        return [.. found.OrderBy(f => f.Size is > 0 and < 32) // Blurred when it is shown, so only for want of another.
            .ThenBy(f => f.Kind).ThenBy(f => f.Depth).ThenBy(f => f.Type).ThenByDescending(f => f.Size).ThenBy(f => f.Path.Length).ThenBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Path)];
    }

    /// <summary>The full paths of the files that can be the icon of the project in this folder, the likeliest first.</summary>
    public static Task<IReadOnlyList<string>> FindAsync(GitService git, string folder) => Task.Run<IReadOnlyList<string>>(async () => // Ranking many files takes a while.
    {
        await Turns.WaitAsync();
        try
        {
            if (!Directory.Exists(folder)) return [];
            // Without git nothing says what to leave out, and the folder can be as big as the user's own. So only the usual places count.
            // The same goes for a folder that git leaves out itself.
            var files = GitService.LooksLikeRepository(folder) ? await git.ListFilesAsync(folder) : null;
            return [.. Rank(files is { Count: > 0 } ? files : UsualFiles(folder)).Select(f => Path.Combine(folder, f))];
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException) { return []; }
        finally { Turns.Release(); }
    });

    /// <summary>All projects look for theirs when the app starts.</summary>
    static readonly SemaphoreSlim Turns = new(4);

    static List<string> UsualFiles(string folder) =>
        [.. Homes.Where(h => Directory.Exists(Path.Combine(folder, h))).SelectMany(h => Directory.EnumerateFiles(Path.Combine(folder, h), "*", new EnumerationOptions()).Select(f => h.Length == 0 ? Path.GetFileName(f) : $"{h}/{Path.GetFileName(f)}"))];

    [GeneratedRegex(@"\p{Lu}+(?!\p{Ll})|\p{Lu}?[\p{L}-[\p{Lu}]]+|\p{Nd}+")]
    private static partial Regex Word();

    /// <summary>Two letters for a name: the first ones of its first two words, or the first two of its only word.</summary>
    public static string Letters(string name)
    {
        var words = Word().Matches(name).Select(m => m.Value).ToList();
        return (words.Count switch { 0 => "#", 1 => words[0][..Math.Min(2, words[0].Length)], _ => $"{words[0][0]}{words[1][0]}" }).ToUpperInvariant();
    }

    /// <summary>One of so many colours, always the same one for a name.</summary>
    public static int Tint(string name, int count) => (int)(name.Aggregate(2166136261u, (hash, c) => unchecked((hash ^ c) * 16777619)) % (uint)count);
}
