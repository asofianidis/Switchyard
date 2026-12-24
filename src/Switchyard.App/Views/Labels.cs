using Avalonia.Data.Converters;

namespace Switchyard.App.Views;

public static class Labels
{
    public static FuncValueConverter<bool, string> Thinking { get; } = new(streaming => streaming ? "Thinking…" : "Thought process");
    public static FuncValueConverter<bool, string> Send { get; } = new(busy => busy ? "Queue" : "Send");
    public static FuncValueConverter<string?, string?> OneLine { get; } = new(text => text?.ReplaceLineEndings(" ") is { } t ? t.Length > 200 ? t[..200] : t : null);
}
