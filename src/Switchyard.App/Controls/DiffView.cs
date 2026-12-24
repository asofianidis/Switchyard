using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;

namespace Switchyard.App.Controls;

/// <summary>
/// Draws a unified diff directly, which stays quick where one control per line would not. Dragging
/// selects whole lines, and copying leaves out line numbers and the +/- column.
/// </summary>
public sealed partial class DiffView : Control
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
    string[] _numbers = [];
    double _gutter;
    int _anchor = -1, _end = -1;
    double _charWidth;

    static DiffView()
    {
        FocusableProperty.OverrideDefaultValue<DiffView>(true);
        TextProperty.Changed.AddClassHandler<DiffView>((view, _) => view._anchor = view._end = -1);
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
        _numbers = Numbers(_lines);
        _charWidth = Format("MMMMMMMMMM", null).Width / 10;
        _gutter = _numbers.Max(n => n.Length) is > 0 and var digits ? (digits + 2) * _charWidth : 0;
        return new Size(_gutter + _lines.Max(l => l.Length) * _charWidth + Inset * 2, _lines.Length * LineHeight);
    }

    /// <summary>The number each line has in the new file, or in the old one when it was removed. Empty outside hunks.</summary>
    public static string[] Numbers(IReadOnlyList<string> lines)
    {
        var numbers = new string[lines.Count];
        int before = 0, after = 0, beforeLeft = 0, afterLeft = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            numbers[i] = "";
            if (beforeLeft <= 0 && afterLeft <= 0)
            {
                if (Header().Match(line) is not { Success: true } hunk) continue;
                int Part(int group, int missing) => hunk.Groups[group].Success ? int.Parse(hunk.Groups[group].Value, CultureInfo.InvariantCulture) : missing;
                (before, beforeLeft, after, afterLeft) = (Part(1, 0), Part(2, 1), Part(3, 0), Part(4, 1));
            }
            else if (line.StartsWith('\\')) continue;
            else if (line.StartsWith('-')) { numbers[i] = $"{before++}"; beforeLeft--; }
            else if (line.StartsWith('+')) { numbers[i] = $"{after++}"; afterLeft--; }
            else { numbers[i] = $"{after++}"; before++; beforeLeft--; afterLeft--; }
        }
        return numbers;
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Header();

    int LineAt(PointerEventArgs e) => Math.Clamp((int)(e.GetPosition(this).Y / LineHeight), 0, Math.Max(0, _lines.Length - 1));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        _end = LineAt(e);
        if (_anchor < 0 || !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _anchor = _end;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer.Captured != this || LineAt(e) is var line && line == _end) return;
        _end = line;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); e.Pointer.Capture(null); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var keys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        if (keys?.SelectAll.Any(g => g.Matches(e)) == true) { (_anchor, _end) = (0, _lines.Length - 1); InvalidateVisual(); e.Handled = true; }
        else if (keys?.Copy.Any(g => g.Matches(e)) == true && SelectedText is { } text) { _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text); e.Handled = true; }
    }

    /// <summary>The selected lines as they are in the file, taken from the original text and not the shortened one on screen.</summary>
    public string? SelectedText
    {
        get
        {
            if (_anchor < 0) return null;
            var (first, last) = (Math.Min(_anchor, _end), Math.Max(_anchor, _end));
            var all = (Text ?? "").ReplaceLineEndings("\n").Split('\n');
            return string.Join('\n', Enumerable.Range(first, last - first + 1).Where(i => i < all.Length && i < _numbers.Length).Select(i => _numbers[i].Length > 0 && all[i].Length > 0 ? all[i][1..] : all[i]));
        }
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // So that empty space takes clicks too.
        var (first, last) = (Math.Min(_anchor, _end), Math.Max(_anchor, _end));
        for (var i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            var y = i * LineHeight;
            var selected = _anchor >= 0 && i >= first && i <= last;
            if (line.Length == 0 && !selected) continue;
            var (background, brush) = (line.Length > 0 ? line[0] : ' ') switch { '+' => (Added, Foreground), '-' => (Removed, Foreground), '@' or '\\' => (null, Muted), _ => ((IBrush?)null, Foreground) };
            if (background is not null) context.FillRectangle(background, new Rect(0, y, Bounds.Width, LineHeight));
            if (selected && Muted is { } muted) using (context.PushOpacity(0.25)) context.FillRectangle(muted, new Rect(0, y, Bounds.Width, LineHeight));
            if (_numbers[i].Length > 0) context.DrawText(Format(_numbers[i], Muted), new Point(Inset + _gutter - (_numbers[i].Length + 2) * _charWidth, y + 1.5));
            context.DrawText(Format(line, brush), new Point(Inset + _gutter, y + 1.5));
        }
    }
}
