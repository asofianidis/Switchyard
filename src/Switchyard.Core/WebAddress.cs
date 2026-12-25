using System.Text.RegularExpressions;

namespace Switchyard.Core;

public static partial class WebAddress
{
    [GeneratedRegex(@"https?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\])(?::\d{1,5})?(?:/[^\s""'<>`)\]]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex Local();

    [GeneratedRegex(@"^(localhost|127\.0\.0\.1|\[::1\]|[\w-]+\.(localhost|local|test))(:\d+)?(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LocalName();

    /// <summary>The addresses of servers on this computer that a text names, the latest first.</summary>
    public static IEnumerable<string> FindLocal(string text) => Local().Matches(text).Select(m => m.Value.TrimEnd('.', ',', ';', ':').Replace("0.0.0.0", "localhost").Replace("[::]", "localhost")).Reverse().Distinct();

    /// <summary>What a user means by "3000", "localhost:3000" or "example.com". Null when it is no web address.</summary>
    public static Uri? Read(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return null;
        if (int.TryParse(text.TrimStart(':'), out var port)) text = port is > 0 and < 65536 ? $"http://localhost:{port}" : "";
        else if (!text.Contains("://", StringComparison.Ordinal)) text = (LocalName().IsMatch(text) ? "http://" : "https://") + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? uri : null;
    }
}
