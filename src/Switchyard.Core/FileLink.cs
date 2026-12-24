using System.Text.RegularExpressions;

namespace Switchyard.Core;

/// <summary>A file that an agent mentions, such as src/app.ts:42.</summary>
public sealed partial record FileLink(string Path, int? Line)
{
    [GeneratedRegex(@"^(?<path>.+?)(?:#L(?<line>\d{1,7})(?:-L?\d+)?|:(?<line>\d{1,7})(?:[:-]\d+)*)$")]
    private static partial Regex WithLine();

    /// <summary>Null unless the text names a file that exists.</summary>
    public static FileLink? Find(string text, string folder)
    {
        text = text.Trim();
        if (text.Length is 0 or > 1000 || text.Any(char.IsControl)) return null;
        if (Resolve(text, folder) is { } whole) return new FileLink(whole, null);
        return WithLine().Match(text) is { Success: true } m && Resolve(m.Groups["path"].Value, folder) is { } path ? new FileLink(path, int.Parse(m.Groups["line"].Value)) : null;
    }

    /// <summary>The same for the target of a link, which can be escaped or a file address.</summary>
    public static FileLink? FindTarget(string url, string folder)
    {
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            url = url[7..];
            if (OperatingSystem.IsWindows()) url = url.TrimStart('/'); // file:///C:/x
        }
        return Find(url, folder) ?? Find(Uri.UnescapeDataString(url), folder);
    }

    static string? Resolve(string text, string folder)
    {
        try
        {
            var path = System.IO.Path.GetFullPath(text, folder);
            // Merely looking at a network path makes Windows sign in to a server that the agent chose.
            if (path.StartsWith(@"\\", StringComparison.Ordinal) && !folder.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return File.Exists(path) ? path : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return null; }
    }
}
