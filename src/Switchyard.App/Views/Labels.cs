using Avalonia.Data.Converters;

namespace Switchyard.App.Views;

public static class Labels
{
    public static FuncValueConverter<bool, string> Thinking { get; } = new(streaming => streaming ? "Thinking…" : "Thought process");
    public static FuncValueConverter<bool, string> Send { get; } = new(busy => busy ? "Queue" : "Send");
    public static FuncValueConverter<bool, double> Turned { get; } = new(open => open ? 90 : 0);
    public static FuncValueConverter<int, double> Shown { get; } = new(count => count > 0 ? 1 : 0);
    public static FuncValueConverter<string?, string?> OneLine { get; } = new(text => text?.ReplaceLineEndings(" ") is { } t ? t.Length > 200 ? t[..200] : t : null);
}
