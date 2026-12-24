using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Switchyard.App.Controls;

/// <summary>Draws a unified diff directly, which stays quick where one control per line would not.</summary>
public sealed class DiffView : Control
{
    const int MaxLines = 3000;
    const double LineHeight = 18, Inset = 10;

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(Text));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<DiffView>();
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = TextBlock.FontFamilyProperty.AddOwner<DiffView>();
    public static readonly StyledProperty<IBrush?> AddedProperty = AvaloniaProperty.Register<DiffView, IBrush?>(nameof(Added));
    public static readonly StyledProperty<IBrush?> RemovedProperty = AvaloniaProperty.Register<DiffView, IBrush?>(nameof(Removed));
    public static readonly StyledProperty<IBrush?> MutedProperty = AvaloniaProperty.Register<DiffView, IBrush?>(nameof(Muted));

    string[] _lines = [];
    double _charWidth;

    static DiffView()
    {
        AffectsMeasure<DiffView>(TextProperty, FontFamilyProperty);
        AffectsRender<DiffView>(TextProperty, ForegroundProperty, AddedProperty, RemovedProperty, MutedProperty);
    }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public IBrush? Added { get => GetValue(AddedProperty); set => SetValue(AddedProperty, value); }
    public IBrush? Removed { get => GetValue(RemovedProperty); set => SetValue(RemovedProperty, value); }
    public IBrush? Muted { get => GetValue(MutedProperty); set => SetValue(MutedProperty, value); }

    FormattedText Format(string text, IBrush? brush) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily), 12, brush);

    protected override Size MeasureOverride(Size availableSize)
    {
        var all = (Text ?? "").ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        _lines = all.Length <= MaxLines ? all : [.. all[..MaxLines], $"@@ {all.Length - MaxLines} more lines @@"];
        for (var i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i].Replace("\t", "    ");
            _lines[i] = line.Length > 600 ? line[..600] + "…" : line;
        }
        _charWidth = Format("MMMMMMMMMM", null).Width / 10;
        return new Size(_lines.Max(l => l.Length) * _charWidth + Inset * 2, _lines.Length * LineHeight);
    }

    public override void Render(DrawingContext context)
    {
        for (var i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            if (line.Length == 0) continue;
            var y = i * LineHeight;
            var (background, brush) = line[0] switch { '+' => (Added, Foreground), '-' => (Removed, Foreground), '@' or '\\' => (null, Muted), _ => ((IBrush?)null, Foreground) };
            if (background is not null) context.FillRectangle(background, new Rect(0, y, Bounds.Width, LineHeight));
            context.DrawText(Format(line, brush), new Point(Inset, y + 1.5));
        }
    }
}
