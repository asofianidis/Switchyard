using Avalonia.Data.Converters;

namespace Switchyard.App.Views;

public static class Labels
{
    public static FuncValueConverter<bool, string> Thinking { get; } = new(streaming => streaming ? "Thinking…" : "Thought process");
    public static FuncValueConverter<bool, string> Send { get; } = new(busy => busy ? "Queue" : "Send");
    public static FuncValueConverter<bool, double> Turned { get; } = new(open => open ? 90 : 0);
    /// <summary>The most that a list at the bottom of the inbox takes: with both full, about half is left for what waits.</summary>
    public static FuncValueConverter<double, double> FootList { get; } = new(height => Math.Max(48, height * 0.18));
    /// <summary>All the room there is, but enough for the bottom lists at their smallest and a thread that waits.</summary>
    public static FuncValueConverter<double, double> InboxHeight { get; } = new(height => Math.Max(300, height));
    /// <summary>The line below a thread's title. Its project comes first, but only where the list is not by project.</summary>
    public static FuncMultiValueConverter<object?, string> ThreadDetail { get; } = new(values => values.ToList() is [var byInbox, var project, .. var rest]
        ? string.Join(" · ", rest.Prepend(byInbox is true ? project : null).OfType<string>().Where(t => t.Length > 0)) : "");
    public static FuncValueConverter<bool, Avalonia.Media.FontWeight> Emphasis { get; } = new(on => on ? Avalonia.Media.FontWeight.Medium : Avalonia.Media.FontWeight.Normal);
    public static FuncValueConverter<int, double> Shown { get; } = new(count => count > 0 ? 1 : 0);
    public static FuncValueConverter<string?, string?> OneLine { get; } = new(text => text?.ReplaceLineEndings(" ") is { } t ? t.Length > 200 ? t[..200] : t : null);
}
