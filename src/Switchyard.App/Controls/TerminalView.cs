using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Switchyard.Core.Terminal;

namespace Switchyard.App.Controls;

/// <summary>
/// Draws a terminal and passes on what is typed. Scrolling and selecting work as in other terminals: a program that
/// follows the mouse gets it, unless Shift is held.
/// </summary>
public sealed class TerminalView : Control
{
    const double FontSize = 12.5, Inset = 10;

    public static readonly StyledProperty<TerminalSession?> SessionProperty = AvaloniaProperty.Register<TerminalView, TerminalSession?>(nameof(Session));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<TerminalView>();
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = TextBlock.FontFamilyProperty.AddOwner<TerminalView>();

    static readonly Color[] Dark = [.. new uint[] { 0x3A4048, 0xF0716A, 0x4CC38A, 0xF0B13B, 0x7FB4E8, 0xC4A7F2, 0x5CC8D0, 0xD0D4DA, 0x7C838D, 0xFF938D, 0x74DCA8, 0xFFCB69, 0xA3CCF4, 0xD9C3FA, 0x86DEE4, 0xFFFFFF }.Select(c => Color.FromUInt32(0xFF000000 | c))];
    static readonly Color[] Light = [.. new uint[] { 0x1C1F24, 0xC93A32, 0x1C7A4C, 0x8A5A00, 0x1F6DB5, 0x7A4FCB, 0x0F727C, 0x6E7580, 0x565D67, 0xB3261E, 0x0A6640, 0x7A4A00, 0x17558F, 0x6D3FC0, 0x0A5C65, 0x3A4048 }.Select(c => Color.FromUInt32(0xFF000000 | c))];
    static readonly Dictionary<Color, IBrush> Brushes = [];

    double _cellWidth, _cellHeight;
    int _offset; // How many lines the view is scrolled back.
    int _pending;
    double _wheel;
    (long Line, int Column)? _anchor, _end; // Lines are counted from the first one ever, so that new output does not move the selection.

    static TerminalView()
    {
        FocusableProperty.OverrideDefaultValue<TerminalView>(true);
        CursorProperty.OverrideDefaultValue<TerminalView>(new Cursor(StandardCursorType.Ibeam));
        ClipToBoundsProperty.OverrideDefaultValue<TerminalView>(true);
        AffectsRender<TerminalView>(ForegroundProperty, SessionProperty);
        SessionProperty.Changed.AddClassHandler<TerminalView>((view, change) => view.Follow(change.OldValue as TerminalSession, change.NewValue as TerminalSession));
        FontFamilyProperty.Changed.AddClassHandler<TerminalView>((view, _) => { view._cellWidth = 0; view.InvalidateArrange(); });
    }

    readonly InputMethod _input;
    string? _composing; // What an input method has not finished yet, such as Japanese before it is converted.
    int _held = 3; // The mouse button that a program was told about.
    (int, int) _told;

    public TerminalView()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        _input = new InputMethod(this);
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = _input);
    }

    /// <summary>Lets input methods show what they compose, and place their window, at the cursor.</summary>
    sealed class InputMethod(TerminalView view) : TextInputMethodClient
    {
        public override Visual TextViewVisual => view;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override TextSelection Selection { get; set; }
        public override Rect CursorRectangle => view.CursorPlace;
        public override void SetPreeditText(string? text) => view.Compose(text);
        public void Moved() => RaiseCursorRectangleChanged();
    }

    Rect CursorPlace
    {
        get
        {
            if (Session?.Screen is not { } screen) return default;
            lock (screen.Gate) return new Rect(Inset + screen.X * _cellWidth, 4 + screen.Y * _cellHeight, Math.Max(1, _cellWidth), Math.Max(1, _cellHeight));
        }
    }

    void Compose(string? text)
    {
        _composing = string.IsNullOrEmpty(text) ? null : text;
        _offset = 0;
        _input.Moved();
        InvalidateVisual();
    }

    public TerminalSession? Session { get => GetValue(SessionProperty); set => SetValue(SessionProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }

    void Follow(TerminalSession? before, TerminalSession? now)
    {
        if (before is not null) before.Changed -= OnChanged;
        if (now is not null && VisualRoot is not null) now.Changed += OnChanged;
        (_offset, _anchor, _end, _composing, _held) = (0, null, null, null, 3);
        Fit(Bounds.Size);
    }

    // Terminals live on while the panel is closed, so they must not hold on to this view.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); if (Session is { } session) { session.Changed -= OnChanged; session.Changed += OnChanged; } }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); if (Session is { } session) session.Changed -= OnChanged; }

    void OnChanged()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return; // One drawing for any amount of output.
        Dispatcher.UIThread.Post(() => { _pending = 0; InvalidateVisual(); if (IsFocused) _input.Moved(); }, DispatcherPriority.Background);
    }

    FormattedText Format(string text, IBrush? brush, CellFlags flags = 0) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily, flags.HasFlag(CellFlags.Italic) ? FontStyle.Italic : FontStyle.Normal, flags.HasFlag(CellFlags.Bold) ? FontWeight.Bold : FontWeight.Normal), FontSize, brush);

    void MeasureCell()
    {
        if (_cellWidth > 0) return;
        var sample = Format("MMMMMMMMMM", null);
        (_cellWidth, _cellHeight) = (sample.Width / 10, Math.Ceiling(sample.Height) + 1);
    }

    protected override Size ArrangeOverride(Size finalSize) { Fit(finalSize); return finalSize; }

    void Fit(Size size)
    {
        MeasureCell();
        if (Session is not { } session || size.Width < 60 || size.Height < 30) return; // Closed, or about to open.
        session.Fit(Math.Clamp((int)((size.Width - Inset * 2) / _cellWidth), 2, 500), Math.Clamp((int)((size.Height - 8) / _cellHeight), 1, 300));
    }

    Color[] Palette => ActualThemeVariant == ThemeVariant.Dark ? Dark : Light;

    static IBrush Solid(Color color) => Brushes.TryGetValue(color, out var brush) ? brush : Brushes.Count < 2000 ? Brushes[color] = new SolidColorBrush(color).ToImmutable() : new SolidColorBrush(color);

    IBrush? Paint(int colour, IBrush? otherwise)
    {
        if (colour < 0) return otherwise;
        if (colour < 16) return Solid(Palette[colour]);
        if (colour >= 1 << 24) return Solid(Color.FromUInt32(0xFF000000 | (uint)(colour & 0xFFFFFF)));
        if (colour >= 232) { var grey = (byte)(8 + (colour - 232) * 10); return Solid(Color.FromRgb(grey, grey, grey)); }
        static byte Step(int value) => (byte)(value == 0 ? 0 : 55 + value * 40);
        colour -= 16;
        return Solid(Color.FromRgb(Step(colour / 36), Step(colour / 6 % 6), Step(colour % 6)));
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Avalonia.Media.Brushes.Transparent, new Rect(Bounds.Size));
        if (Session is not { } session) return;
        MeasureCell();
        this.TryFindResource("Sunken", ActualThemeVariant, out var found);
        var ground = found as IBrush;
        var screen = session.Screen;
        lock (screen.Gate)
        {
            _offset = Math.Clamp(_offset, 0, screen.HistoryCount);
            var first = screen.HistoryCount - _offset;
            for (var row = 0; row < screen.Rows; row++) DrawLine(context, screen, first + row, 4 + row * _cellHeight, ground);
            var place = CursorPlace;
            if (_composing is not null)
            {
                var text = Format(_composing, Foreground);
                var box = new Rect(Math.Max(Inset, Math.Min(place.X, Bounds.Width - Inset - text.Width)), place.Y, text.Width, _cellHeight);
                context.FillRectangle(ground ?? Avalonia.Media.Brushes.Gray, box);
                context.DrawText(text, box.TopLeft);
                context.FillRectangle(Foreground ?? Avalonia.Media.Brushes.Gray, new Rect(box.X, box.Bottom - 2, box.Width, 1));
                return;
            }
            if (!screen.CursorVisible || _offset > 0) return;
            if (!IsFocused) { context.DrawRectangle(new Pen(Foreground), place.Deflate(0.5)); return; }
            context.FillRectangle(Foreground ?? Avalonia.Media.Brushes.Gray, place);
            if (screen.Line(screen.HistoryCount + screen.Y)[screen.X] is { Rune: > ' ' } under) context.DrawText(Format(new Rune(under.Rune).ToString(), ground), place.TopLeft);
        }
    }

    void DrawLine(DrawingContext context, Screen screen, int index, double y, IBrush? ground)
    {
        var line = screen.Line(index);
        var text = new StringBuilder();
        for (var start = 0; start < line.Length;)
        {
            var (style, selected) = (line[start].Style, IsSelected(screen.Dropped + index, start));
            var end = start;
            text.Clear();
            // One piece for plain text of one look. Other characters go alone, because their width can differ from the grid.
            while (end < line.Length && line[end].Style == style && IsSelected(screen.Dropped + index, end) == selected)
            {
                var rune = line[end].Rune;
                if (rune is < 0 or > 126 && end > start) break;
                text.Append(rune <= 0 ? " " : new Rune(rune).ToString());
                end++;
                if (rune <= 126) continue;
                if (end < line.Length && line[end].Rune < 0) end++;
                break;
            }
            var (ink, paper) = (Paint(style.Flags.HasFlag(CellFlags.Bold) && style.Foreground is >= 0 and < 8 ? style.Foreground + 8 : style.Foreground, Foreground), Paint(style.Background, null));
            if (style.Flags.HasFlag(CellFlags.Inverse)) (ink, paper) = (paper ?? ground, ink);
            var place = new Rect(Inset + start * _cellWidth, y, (end - start) * _cellWidth, _cellHeight);
            if (paper is not null) context.FillRectangle(paper, place);
            if (selected) using (context.PushOpacity(0.3)) context.FillRectangle(Solid(Palette[4]), place);
            if (!style.Flags.HasFlag(CellFlags.Hidden) && !string.IsNullOrWhiteSpace(text.ToString()))
                using (context.PushOpacity(style.Flags.HasFlag(CellFlags.Dim) ? 0.6 : 1)) context.DrawText(Format(text.ToString(), ink, style.Flags), place.TopLeft);
            if (style.Flags.HasFlag(CellFlags.Underline)) context.FillRectangle(ink ?? Avalonia.Media.Brushes.Gray, new Rect(place.X, place.Bottom - 2, place.Width, 1));
            if (style.Flags.HasFlag(CellFlags.Strike)) context.FillRectangle(ink ?? Avalonia.Media.Brushes.Gray, new Rect(place.X, place.Center.Y, place.Width, 1));
            start = end;
        }
    }

    ((long Line, int Column) From, (long Line, int Column) To)? Range => _anchor is { } a && _end is { } b && a != b ? a.CompareTo(b) < 0 ? (a, b) : (b, a) : null;

    bool IsSelected(long line, int column) => Range is { } range && (line, column).CompareTo(range.From) >= 0 && (line, column).CompareTo(range.To) < 0;

    public string? SelectedText
    {
        get
        {
            if (Session is not { } session || Range is not { } range) return null;
            lock (session.Screen.Gate)
            {
                var gone = session.Screen.Dropped;
                return range.To.Line < gone ? null : session.Screen.TextBetween(((int)Math.Max(0, range.From.Line - gone), range.From.Line < gone ? 0 : range.From.Column), ((int)(range.To.Line - gone), range.To.Column - 1));
            }
        }
    }

    (long, int) PlaceOf(PointerEventArgs e, Screen screen)
    {
        var at = e.GetPosition(this);
        lock (screen.Gate)
            return (screen.Dropped + screen.HistoryCount - _offset + Math.Clamp((int)((at.Y - 4) / _cellHeight), 0, screen.Rows - 1), Math.Clamp((int)Math.Round((at.X - Inset) / _cellWidth), 0, screen.Columns));
    }

    /// <summary>Tells the program about the mouse. False when it does not care, or while the user looks at earlier output.</summary>
    bool Tell(PointerEventArgs e, MouseAction action, int button, int times = 1)
    {
        if (Session is not { } session || _offset > 0 || e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _held == 3) return false;
        var at = e.GetPosition(this);
        string? text;
        lock (session.Screen.Gate)
        {
            if (session.Screen.Mouse == MouseTracking.Off) return false;
            var cell = (Math.Clamp((int)((at.X - Inset) / _cellWidth), 0, session.Screen.Columns - 1), Math.Clamp((int)((at.Y - 4) / _cellHeight), 0, session.Screen.Rows - 1));
            if (action == MouseAction.Move && cell == _told) return true;
            _told = cell;
            text = session.Screen.DescribeMouse(action, button, (e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? 8 : 0) + (e.KeyModifiers.HasFlag(KeyModifiers.Control) ? 16 : 0), cell.Item1, cell.Item2);
        }
        if (text is not null) session.Send(string.Concat(Enumerable.Repeat(text, times)));
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var button = e.GetCurrentPoint(this).Properties.PointerUpdateKind switch { PointerUpdateKind.LeftButtonPressed => 0, PointerUpdateKind.MiddleButtonPressed => 1, PointerUpdateKind.RightButtonPressed => 2, _ => 3 };
        if (_held == 3 && button != 3 && Tell(e, MouseAction.Press, button))
        {
            (_held, _anchor, _end) = (button, null, null);
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }
        if (Session is not { } session || _held != 3 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _anchor = _end = PlaceOf(e, session.Screen);
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_held != 3 || e.Pointer.Captured != this) { Tell(e, MouseAction.Move, _held); return; }
        if (Session is not { } session) return;
        _end = PlaceOf(e, session.Screen);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_held != 3)
        {
            if (e.InitialPressMouseButton != _held switch { 0 => MouseButton.Left, 1 => MouseButton.Middle, _ => MouseButton.Right }) return;
            Tell(e, MouseAction.Release, _held);
            _held = 3;
        }
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _held = 3; }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Session is not { } session) return;
        e.Handled = true;
        _wheel += e.Delta.Y * 3; // Trackpads send small parts of a step.
        var lines = (int)_wheel;
        _wheel -= lines;
        if (lines == 0) return;
        if (Tell(e, MouseAction.Press, lines > 0 ? 64 : 65, Math.Abs(lines))) return;
        if (session.Screen.FullScreen) session.Send(string.Concat(Enumerable.Repeat(Arrow(lines > 0 ? 'A' : 'B'), Math.Abs(lines)))); // Pagers and editors scroll themselves.
        else Scroll(lines);
    }

    void Scroll(int lines) { _offset = Math.Max(0, _offset + lines); InvalidateVisual(); }

    string Arrow(char direction) => $"\x1b{(Session?.Screen.ApplicationCursor == true ? 'O' : '[')}{direction}";

    void Type(string text)
    {
        (_offset, _anchor, _end) = (0, null, null);
        Session?.Send(text);
        InvalidateVisual();
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        _composing = null;
        if (e.Text is not { Length: > 0 } text || text[0] < ' ') return;
        Type(text);
        e.Handled = true;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

    async Task PasteAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && await clipboard.TryGetTextAsync() is { Length: > 0 } text) { _offset = 0; Session?.Paste(text); }
    }

    void Copy()
    {
        if (SelectedText is { Length: > 0 } text) _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text);
        (_anchor, _end) = (null, null);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Session is null || _composing is not null) return; // The input method uses the keys until it is done.
        e.Handled = Press(e.Key, e.KeyModifiers);
    }

    bool Press(Key key, KeyModifiers modifiers)
    {
        // On macOS, Command belongs to the app. Elsewhere, Control belongs to the shell, so copying and pasting add Shift.
        if (OperatingSystem.IsMacOS() ? modifiers == KeyModifiers.Meta : modifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            if (key == Key.C) { Copy(); return true; }
            if (key == Key.V) { _ = PasteAsync(); return true; }
            if (OperatingSystem.IsMacOS()) return false;
        }
        if (!OperatingSystem.IsMacOS() && modifiers == KeyModifiers.Control && key == Key.C && Range is not null) { Copy(); return true; }
        if (OperatingSystem.IsWindows() && modifiers == KeyModifiers.Control && key == Key.V) { _ = PasteAsync(); return true; }
        var (shift, control, alt) = (modifiers.HasFlag(KeyModifiers.Shift), modifiers.HasFlag(KeyModifiers.Control), modifiers.HasFlag(KeyModifiers.Alt));
        if (shift && !control && !alt && key is Key.PageUp or Key.PageDown && Session!.Screen is var screen) { Scroll(key == Key.PageUp ? screen.Rows - 1 : 1 - screen.Rows); return true; }
        var code = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (control ? 4 : 0);
        string Letter(char final) => code > 1 ? $"\x1b[1;{code}{final}" : Arrow(final);
        string Number(int number) => code > 1 ? $"\x1b[{number};{code}~" : $"\x1b[{number}~";
        string? text = key switch
        {
            Key.Enter => alt ? "\x1b\r" : "\r",
            Key.Back => alt ? "\x1b\x7f" : control ? "\b" : "\x7f",
            Key.Tab => shift ? "\x1b[Z" : "\t",
            Key.Escape => "\x1b",
            Key.Left when alt && !shift && !control => "\x1b" + "b", // By words, as shells expect it.
            Key.Right when alt && !shift && !control => "\x1b" + "f",
            Key.Up => Letter('A'), Key.Down => Letter('B'), Key.Right => Letter('C'), Key.Left => Letter('D'), Key.Home => Letter('H'), Key.End => Letter('F'),
            Key.Insert => Number(2), Key.Delete => Number(3), Key.PageUp => Number(5), Key.PageDown => Number(6),
            >= Key.F1 and <= Key.F4 => code > 1 ? $"\x1b[1;{code}{(char)('P' + (key - Key.F1))}" : $"\x1bO{(char)('P' + (key - Key.F1))}",
            >= Key.F5 and <= Key.F12 => Number(new[] { 15, 17, 18, 19, 20, 21, 23, 24 }[key - Key.F5]),
            Key.Space when control => "\0",
            >= Key.A and <= Key.Z when control && !alt => ((char)(key - Key.A + 1)).ToString(),
            Key.OemOpenBrackets when control => "\x1b",
            Key.OemCloseBrackets when control => "\x1d",
            Key.OemBackslash or Key.OemPipe when control => "\x1c",
            _ => null,
        };
        // On macOS, Option types special characters, so it is not the shell's Alt key there.
        if (text is null && alt && !control && !OperatingSystem.IsMacOS() && key is >= Key.A and <= Key.Z) text = $"\x1b{(char)((shift ? 'A' : 'a') + (key - Key.A))}";
        if (text is null) return false;
        Type(text);
        return true;
    }
}
