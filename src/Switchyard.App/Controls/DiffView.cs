using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Switchyard.Core.Git;

namespace Switchyard.App.Controls;

/// <summary>Lines picked in a diff. Text has their +/- column. Where names them as the file numbers them, such as "lines 3 to 5".</summary>
public sealed record DiffSelection(int First, int Last, string Text, string Where, bool HasChanges)
{
    /// <summary>The same lines by number: in the old file when all of them were removed, else in the new one.</summary>
    public (int First, int Last, bool Removed) Numbers { get; init; }
}

/// <summary>
/// Draws a unified diff directly, which stays quick where one control per line would not. Dragging
/// selects whole lines, and copying leaves out line numbers and the +/- column.
/// </summary>
public sealed class DiffView : Control
{
    const int MaxLines = 3000;
    const int Spare = 20; // Lines drawn above and below those in view, so that a short scroll needs no new drawing.
    const double LineHeight = 18, Inset = 10;

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(Text));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<DiffView>();
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = TextBlock.FontFamilyProperty.AddOwner<DiffView>();
    public static readonly StyledProperty<IBrush?> AddedProperty = AvaloniaProperty.Register<DiffView, IBrush?>(nameof(Added));
    public static readonly StyledProperty<IBrush?> RemovedProperty = AvaloniaProperty.Register<DiffView, IBrush?>(nameof(Removed));
    public static readonly StyledProperty<IBrush?> MutedProperty = AvaloniaProperty.Register<DiffView, IBrush?>(nameof(Muted));

    /// <summary>Tells which language to colour. It may hold more than one line; the first counts.</summary>
    public static readonly StyledProperty<string?> FilePathProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(FilePath));
    public static readonly StyledProperty<DiffSelection?> SelectionProperty = AvaloniaProperty.Register<DiffView, DiffSelection?>(nameof(Selection), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    string[] _lines = [];
    string[] _numbers = [];
    double _gutter;
    int _anchor = -1, _end = -1;
    double _charWidth;
    IReadOnlyList<Token>?[] _tokens = [];
    FormattedText?[] _texts = [], _numberTexts = [];
    Rect? _viewport; // The part in view. Null until the first layout in a window has told, and then every line is drawn.
    (int First, int End) _drawn;

    static DiffView()
    {
        FocusableProperty.OverrideDefaultValue<DiffView>(true);
        TextProperty.Changed.AddClassHandler<DiffView>((view, _) => { view._anchor = view._end = -1; view.SetCurrentValue(SelectionProperty, null); });
        SelectionProperty.Changed.AddClassHandler<DiffView>((view, change) => { if (change.NewValue is null && view._anchor >= 0) { view._anchor = view._end = -1; view.InvalidateVisual(); } });
        ForegroundProperty.Changed.AddClassHandler<DiffView>((view, _) => view.ForgetTexts()); // Also when the theme changes.
        MutedProperty.Changed.AddClassHandler<DiffView>((view, _) => view.ForgetTexts());
        AffectsMeasure<DiffView>(TextProperty, FontFamilyProperty, FilePathProperty);
        AffectsRender<DiffView>(TextProperty, ForegroundProperty, AddedProperty, RemovedProperty, MutedProperty);
    }

    public DiffView() => EffectiveViewportChanged += (_, e) =>
    {
        _viewport = e.EffectiveViewport;
        var (first, end) = LinesInView();
        if (first < end && (first < _drawn.First || end > _drawn.End)) InvalidateVisual();
    };

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? FilePath { get => GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }
    public DiffSelection? Selection { get => GetValue(SelectionProperty); set => SetValue(SelectionProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public IBrush? Added { get => GetValue(AddedProperty); set => SetValue(AddedProperty, value); }
    public IBrush? Removed { get => GetValue(RemovedProperty); set => SetValue(RemovedProperty, value); }
    public IBrush? Muted { get => GetValue(MutedProperty); set => SetValue(MutedProperty, value); }

    FormattedText Format(string text, IBrush? brush) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily), 12, brush);

    void ForgetTexts() => (_texts, _numberTexts) = (new FormattedText?[_lines.Length], new FormattedText?[_lines.Length]);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _viewport = null; // It may come back somewhere else.
    }

    /// <summary>The lines in view, also those in part. The end is the line after the last.</summary>
    (int First, int End) LinesInView() => _viewport is not { } view ? (0, _lines.Length)
        : view.Height <= 0 || view.Width <= 0 ? (0, 0)
        : (Math.Clamp((int)Math.Floor(view.Top / LineHeight), 0, _lines.Length), Math.Clamp((int)Math.Ceiling(view.Bottom / LineHeight), 0, _lines.Length));

    protected override Size MeasureOverride(Size availableSize)
    {
        var all = DiffPart.Split(Text);
        _lines = all.Length <= MaxLines ? all : [.. all[..MaxLines], $"@@ {all.Length - MaxLines} more lines @@"];
        for (var i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i].TrimEnd('\r').Replace("\t", "    ");
            _lines[i] = line.Length > 600 ? line[..600] + "…" : line;
        }
        _numbers = Numbers(_lines);
        _tokens = Colour(_lines, _numbers, Highlighter.For(FilePath?.Split('\n')[0]));
        ForgetTexts();
        _charWidth = Format("MMMMMMMMMM", null).Width / 10;
        _gutter = _numbers.Max(n => n.Length) is > 0 and var digits ? (digits + 2) * _charWidth : 0;
        return new Size(_gutter + _lines.Max(l => l.Length) * _charWidth + Inset * 2, _lines.Length * LineHeight);
    }

    /// <summary>Where the first line with a text is.</summary>
    public Rect? Find(string text)
    {
        var at = Array.FindIndex(_lines, l => l.Contains(text, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? null : new Rect(0, at * LineHeight, 1, LineHeight);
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
                if (DiffPart.ParseHeader(line) is { } hunk) (before, beforeLeft, after, afterLeft) = hunk;
            }
            else if (line.StartsWith('\\')) continue;
            else if (line.StartsWith('-')) { numbers[i] = $"{before++}"; beforeLeft--; }
            else if (line.StartsWith('+')) { numbers[i] = $"{after++}"; afterLeft--; }
            else { numbers[i] = $"{after++}"; before++; beforeLeft--; afterLeft--; }
        }
        return numbers;
    }

    static IReadOnlyList<Token>?[] Colour(string[] lines, string[] numbers, Highlighter? highlighter)
    {
        var tokens = new IReadOnlyList<Token>?[lines.Length];
        if (highlighter is null) return tokens;
        bool before = false, after = false; // Whether a comment is still open, in the old and in the new file.
        for (var i = 0; i < lines.Length; i++)
        {
            if (numbers[i].Length == 0) { if (lines[i].StartsWith('@')) before = after = false; continue; }
            if (lines[i].Length < 2) continue;
            tokens[i] = lines[i][0] == '-' ? highlighter.Scan(lines[i][1..], ref before) : highlighter.Scan(lines[i][1..], ref after);
            if (lines[i][0] == ' ') before = after;
        }
        return tokens;
    }

    /// <summary>The part of the selection that is in the file, for whoever shows this.</summary>
    void PublishSelection()
    {
        var all = DiffPart.Split(Text);
        var picked = _anchor < 0 ? [] : Enumerable.Range(Math.Min(_anchor, _end), Math.Abs(_end - _anchor) + 1).Where(i => i < _numbers.Length && i < all.Length && _numbers[i].Length > 0).ToList();
        if (picked.Count == 0) { SetCurrentValue(SelectionProperty, null); return; }
        // A removed line has its number in the old file, so prefer lines that still exist.
        var numbered = picked.Where(i => !all[i].StartsWith('-')).ToList();
        var from = numbered.Count > 0 ? numbered : picked;
        var (first, last) = (_numbers[from[0]], _numbers[from[^1]]);
        var where = $"{(numbered.Count == 0 ? "removed " : "")}{(first == last ? $"line {first}" : $"lines {first} to {last}")}";
        SetCurrentValue(SelectionProperty, new DiffSelection(picked[0], picked[^1], string.Join('\n', picked.Select(i => all[i].TrimEnd('\r'))), where, picked.Any(i => all[i].StartsWith('+') || all[i].StartsWith('-')))
            { Numbers = (int.Parse(first, CultureInfo.InvariantCulture), int.Parse(last, CultureInfo.InvariantCulture), numbered.Count == 0) });
    }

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

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); if (e.Pointer.Captured != this) return; e.Pointer.Capture(null); PublishSelection(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var keys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        if (keys?.SelectAll.Any(g => g.Matches(e)) == true) { (_anchor, _end) = (0, _lines.Length - 1); PublishSelection(); InvalidateVisual(); e.Handled = true; }
        else if (keys?.Copy.Any(g => g.Matches(e)) == true && SelectedText is { } text) { _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text); e.Handled = true; }
    }

    /// <summary>The selected lines as they are in the file, taken from the original text and not the shortened one on screen.</summary>
    public string? SelectedText
    {
        get
        {
            if (_anchor < 0) return null;
            var (first, last) = (Math.Min(_anchor, _end), Math.Max(_anchor, _end));
            var all = DiffPart.Split(Text).Select(l => l.TrimEnd('\r')).ToArray();
            return string.Join('\n', Enumerable.Range(first, last - first + 1).Where(i => i < all.Length && i < _numbers.Length).Select(i => _numbers[i].Length > 0 && all[i].Length > 0 ? all[i][1..] : all[i]));
        }
    }

    FormattedText TextOf(int line, IBrush? brush)
    {
        var text = Format(_lines[line], brush);
        foreach (var token in _tokens[line] ?? [])
            if (this.TryFindResource($"Code{token.Kind}", ActualThemeVariant, out var found) && found is IBrush colour) text.SetForegroundBrush(colour, token.Start + 1, token.Length);
        return text;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // So that empty space takes clicks too.
        var (first, last) = (Math.Min(_anchor, _end), Math.Max(_anchor, _end));
        var view = LinesInView();
        _drawn = view.First < view.End ? (Math.Max(0, view.First - Spare), Math.Min(_lines.Length, view.End + Spare)) : (0, 0);
        for (var i = _drawn.First; i < _drawn.End; i++)
        {
            var line = _lines[i];
            var y = i * LineHeight;
            var selected = _anchor >= 0 && i >= first && i <= last;
            if (line.Length == 0 && !selected) continue;
            var (background, brush) = (line.Length > 0 ? line[0] : ' ') switch { '+' => (Added, Foreground), '-' => (Removed, Foreground), '@' or '\\' => (null, Muted), _ => ((IBrush?)null, Foreground) };
            if (background is not null) context.FillRectangle(background, new Rect(0, y, Bounds.Width, LineHeight));
            if (selected && Muted is { } muted) using (context.PushOpacity(0.25)) context.FillRectangle(muted, new Rect(0, y, Bounds.Width, LineHeight));
            if (_numbers[i].Length > 0) context.DrawText(_numberTexts[i] ??= Format(_numbers[i], Muted), new Point(Inset + _gutter - (_numbers[i].Length + 2) * _charWidth, y + 1.5));
            context.DrawText(_texts[i] ??= TextOf(i, brush), new Point(Inset + _gutter, y + 1.5));
        }
    }
}
