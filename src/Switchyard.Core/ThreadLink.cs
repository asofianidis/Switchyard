namespace Switchyard.Core;

/// <summary>An address that opens a thread, such as switchyard:0f3a. Anything can open one, so it does no more than show the thread.</summary>
public static class ThreadLink
{
    public const string Scheme = "switchyard";
    public static string To(string threadId) => $"{Scheme}:{threadId}";

    /// <summary>The thread that the app was started for, if any.</summary>
    public static string? Find(IEnumerable<string>? arguments) =>
        arguments?.FirstOrDefault(a => a.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase)) is { } link
        && link[(Scheme.Length + 1)..].Trim('/') is { Length: > 0 and <= 64 } id && id.All(char.IsAsciiLetterOrDigit) ? id : null;
}
