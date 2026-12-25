using System.Text;

namespace Switchyard.Core.Terminal;

[Flags]
public enum CellFlags : byte { None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Inverse = 16, Hidden = 32, Strike = 64 }

/// <summary>Colours are -1 for the default, 0 to 255 for the palette, or a colour with bit 24 set.</summary>
public readonly record struct CellStyle(int Foreground, int Background, CellFlags Flags)
{
    public static CellStyle Default { get; } = new(-1, -1, CellFlags.None);
}

/// <summary>Which mouse events a program wants to hear of.</summary>
public enum MouseTracking { Off, Clicks, Drags, All }

public enum MouseAction { Press, Release, Move }

/// <summary>Rune is 0 when nothing was written, and -1 for the right half of a wide character.</summary>
public readonly record struct Cell(int Rune, CellStyle Style);

/// <summary>
/// What a terminal shows. Understands the xterm sequences that shells and full-screen programs use. It never
/// touches the clipboard or the window title on their behalf. Callers hold <see cref="Gate"/>.
/// </summary>
public sealed class Screen
{
    const int MaxHistory = 5000;
    public object Gate { get; } = new();

    readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();
    readonly List<Cell[]> _history = [];
    Cell[][] _lines;
    Cell[][]? _main; // Set while a full-screen program uses the other screen.
    (int X, int Y, CellStyle Style) _saved, _mainSaved;
    CellStyle _style = CellStyle.Default;
    int _top, _bottom;
    bool _wrapNext, _autoWrap = true, _insert, _origin, _shiftOut;
    readonly bool[] _drawing = new bool[2]; // Line drawing characters, for both character sets.
    int _last = ' ';

    enum State { Text, Escape, Sequence, Command, CommandEscape, Charset, Skip }
    State _state;
    int _charset;
    readonly StringBuilder _parameters = new();
    char _high;

    public Screen(int columns, int rows)
    {
        (Columns, Rows, _bottom) = (columns, rows, rows - 1);
        _lines = NewLines(rows);
    }

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public int X { get; private set; }
    public int Y { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool ApplicationCursor { get; private set; }
    public bool BracketedPaste { get; private set; }
    public MouseTracking Mouse { get; private set; }
    bool _mouseAsText;

    /// <summary>What to tell the program about the mouse, or null when it does not want to know. Button is 0 to 2 from left to right, 3 for none, and 64 or 65 for the wheel. Modifiers are 4 for Shift, 8 for Alt and 16 for Control.</summary>
    public string? DescribeMouse(MouseAction action, int button, int modifiers, int column, int row)
    {
        if (Mouse == MouseTracking.Off || action == MouseAction.Move && !(Mouse == MouseTracking.All || Mouse == MouseTracking.Drags && button != 3)) return null;
        var code = button + modifiers + (action == MouseAction.Move ? 32 : 0);
        if (_mouseAsText) return $"\x1b[<{code};{column + 1};{row + 1}{(action == MouseAction.Release ? 'm' : 'M')}";
        if (column > 93 || row > 93) return null; // The old form has no room for more.
        if (action == MouseAction.Release) code = 3 + modifiers;
        return $"\x1b[M{(char)(32 + code)}{(char)(33 + column)}{(char)(33 + row)}";
    }

    public bool FullScreen => _main is not null;
    public int HistoryCount => FullScreen ? 0 : _history.Count;

    /// <summary>How many lines have left the history, so that positions can be kept.</summary>
    public long Dropped { get; private set; }

    /// <summary>What programs asked the terminal, answered in its place.</summary>
    public event Action<string>? Reply;

    Cell Blank => new(0, new CellStyle(-1, _style.Background, CellFlags.None));
    Cell[] NewLine() { var line = new Cell[Columns]; Array.Fill(line, Blank); return line; }
    Cell[][] NewLines(int count) => [.. Enumerable.Range(0, count).Select(_ => NewLine())];

    /// <summary>A line counted from the start of the history. It can be longer than the screen is wide.</summary>
    public ReadOnlySpan<Cell> Line(int index)
    {
        var line = index < HistoryCount ? _history[index] : _lines[index - HistoryCount];
        return line.AsSpan(0, Math.Min(Columns, line.Length));
    }

    /// <summary>The text between two places, the last one included.</summary>
    public string TextBetween((int Line, int Column) from, (int Line, int Column) to)
    {
        var text = new StringBuilder();
        for (var l = Math.Max(0, from.Line); l <= to.Line && l < HistoryCount + Rows; l++)
        {
            var line = Line(l);
            var part = new StringBuilder();
            for (var c = l == from.Line ? from.Column : 0; c < line.Length && (l != to.Line || c <= to.Column); c++)
                if (line[c].Rune >= 0) part.Append(line[c].Rune == 0 ? " " : new Rune(line[c].Rune).ToString());
            if (l != from.Line) text.Append('\n');
            text.Append(part.ToString().TrimEnd());
        }
        return text.ToString();
    }

    public override string ToString() => TextBetween((0, 0), (HistoryCount + Rows - 1, Columns)).TrimEnd();

    public void Resize(int columns, int rows)
    {
        if (columns == Columns && rows == Rows) return;
        Columns = columns;
        // Lines keep what no longer fits, so it is back when the window gets wider.
        static Cell[] Widen(Cell[] line, int columns)
        {
            var old = line.Length;
            if (old < columns) { Array.Resize(ref line, columns); Array.Fill(line, new Cell(0, CellStyle.Default), old, columns - old); }
            return line;
        }
        Cell[][] Fit(Cell[][] lines, int cursor, bool history)
        {
            var result = lines.Select(l => Widen(l, columns)).ToList();
            var above = Math.Clamp(cursor - rows + 1, 0, Math.Max(0, result.Count - rows)); // Keeps the cursor on screen.
            if (history) for (var i = 0; i < above; i++) Remember(result[i]);
            result.RemoveRange(0, above);
            if (result.Count > rows) result.RemoveRange(rows, result.Count - rows);
            while (result.Count < rows) result.Add(NewLine());
            return [.. result];
        }
        if (_main is not null) _main = Fit(_main, _mainSaved.Y, true);
        _mainSaved.Y = Math.Min(_mainSaved.Y, rows - 1);
        var y = Math.Min(Y, rows - 1);
        _lines = Fit(_lines, Y, !FullScreen);
        (Rows, X, Y, _top, _bottom, _wrapNext) = (rows, Math.Min(X, columns - 1), y, 0, rows - 1, false);
    }

    void Remember(Cell[] line)
    {
        _history.Add(line);
        if (_history.Count <= MaxHistory + 500) return;
        _history.RemoveRange(0, 500); // Not one by one, which would move the whole list each time.
        Dropped += 500;
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[_utf8.GetCharCount(bytes, false)];
        _utf8.GetChars(bytes, chars, false);
        foreach (var c in chars) Take(c);
    }

    void Take(char c)
    {
        switch (_state)
        {
            case State.Command: // Titles, links and the clipboard: read to the end and ignored.
                if (c is '\a' or '\x9c') _state = State.Text;
                else if (c == '\x1b') _state = State.CommandEscape;
                return;
            case State.CommandEscape: _state = c == '\\' ? State.Text : State.Command; return;
            case State.Charset: _drawing[_charset] = c == '0'; _state = State.Text; return;
            case State.Skip: _state = State.Text; return;
        }
        if (c < ' ') { Control(c); return; }
        switch (_state)
        {
            case State.Escape: Escape(c); return;
            case State.Sequence:
                if (c is >= '@' and <= '~') { _state = State.Text; Sequence(c, _parameters.ToString()); }
                else if (_parameters.Length < 200) _parameters.Append(c);
                return;
        }
        if (c == '\x7f') return;
        if (char.IsHighSurrogate(c)) { _high = c; return; }
        if (char.IsLowSurrogate(c)) { if (_high != 0) Put(char.ConvertToUtf32(_high, c)); _high = '\0'; return; }
        Put(_drawing[_shiftOut ? 1 : 0] && c is >= '`' and <= '~' ? "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·"[c - '`'] : c);
    }

    void Control(char c)
    {
        switch (c)
        {
            case '\r': X = 0; _wrapNext = false; break;
            case '\n' or '\v' or '\f': LineFeed(); break;
            case '\b': X = Math.Max(0, X - 1); _wrapNext = false; break;
            case '\t': X = Math.Min(Columns - 1, (X / 8 + 1) * 8); break;
            case '\x0e': _shiftOut = true; break;
            case '\x0f': _shiftOut = false; break;
            case '\x1b': _state = State.Escape; break;
            case '\x18' or '\x1a': _state = State.Text; break;
        }
    }

    void Escape(char c)
    {
        _state = State.Text;
        switch (c)
        {
            case '[': _parameters.Clear(); _state = State.Sequence; break;
            case ']' or 'P' or '_' or '^' or 'X': _state = State.Command; break;
            case '(' or ')': _charset = c == '(' ? 0 : 1; _state = State.Charset; break;
            case '#' or ' ' or '%' or '*' or '+': _state = State.Skip; break;
            case '7': Save(); break;
            case '8': Restore(); break;
            case 'D': LineFeed(); break;
            case 'E': X = 0; LineFeed(); break;
            case 'M': _wrapNext = false; if (Y == _top) Scroll(_top, -1); else Y = Math.Max(0, Y - 1); break;
            case 'c': Reset(); break;
        }
    }

    void Reset()
    {
        LeaveFullScreen();
        _style = CellStyle.Default;
        (X, Y, _top, _bottom, _wrapNext, _autoWrap, _insert, _origin, _shiftOut) = (0, 0, 0, Rows - 1, false, true, false, false, false);
        (_drawing[0], _drawing[1], CursorVisible, ApplicationCursor, BracketedPaste) = (false, false, true, false, false);
        (Mouse, _mouseAsText) = (MouseTracking.Off, false);
        _lines = NewLines(Rows);
    }

    void Save() => _saved = (X, Y, _style);
    void Restore() { (X, Y, _style) = (Math.Min(_saved.X, Columns - 1), Math.Min(_saved.Y, Rows - 1), _saved.Style == default ? CellStyle.Default : _saved.Style); _wrapNext = false; }

    void Put(int rune)
    {
        var width = WidthOf(rune);
        if (width == 0) return;
        if (_wrapNext || X + width > Columns)
        {
            if (_autoWrap) { X = 0; LineFeed(); }
            else X = Math.Max(0, Columns - width);
            _wrapNext = false;
        }
        if (width > Columns) return;
        var line = _lines[Y];
        if (_insert) { Array.Copy(line, X, line, X + width, Columns - X - width); }
        Part(line, X);
        Part(line, X + width);
        line[X] = new Cell(rune, _style);
        if (width == 2) line[X + 1] = new Cell(-1, _style);
        _last = rune;
        if (X + width >= Columns) { X = Columns - 1; _wrapNext = true; }
        else X += width;
    }

    /// <summary>Half of a wide character cannot stay behind.</summary>
    void Part(Cell[] line, int at)
    {
        if (at <= 0 || at >= Columns || line[at].Rune != -1) return;
        line[at - 1] = line[at - 1] with { Rune = 0 };
        line[at] = line[at] with { Rune = 0 };
    }

    public static int WidthOf(int rune)
    {
        if (rune < 0x300) return 1;
        if (rune is >= 0x300 and <= 0x36F or >= 0x200B and <= 0x200F or >= 0x20D0 and <= 0x20FF or >= 0xFE00 and <= 0xFE0F or 0xFEFF or >= 0xE0100 and <= 0xE01EF or >= 0x1F3FB and <= 0x1F3FF) return 0;
        return rune is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE6F
            or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F or >= 0x1F680 and <= 0x1F6FF or >= 0x1F900 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD
            or 0x2705 or 0x274C or 0x2728 or 0x26A1 or 0x2B50 or 0x231A or 0x231B or 0x23F0 or 0x23F3 ? 2 : 1;
    }

    void LineFeed()
    {
        _wrapNext = false;
        if (Y == _bottom) Scroll(_top, 1);
        else if (Y < Rows - 1) Y++;
    }

    /// <summary>Moves the lines from here to the end of the region up, or down when the count is negative.</summary>
    void Scroll(int from, int count)
    {
        var height = _bottom - from + 1;
        var by = Math.Min(Math.Abs(count), height);
        if (by == 0) return;
        var region = _lines.AsSpan(from, height);
        if (count > 0)
        {
            if (from == 0 && !FullScreen && _scrollKeeps) for (var i = 0; i < by; i++) Remember(region[i]);
            region[by..].CopyTo(region);
            for (var i = height - by; i < height; i++) region[i] = NewLine();
        }
        else
        {
            region[..(height - by)].CopyTo(region[by..]);
            for (var i = 0; i < by; i++) region[i] = NewLine();
        }
    }

    bool _scrollKeeps = true;

    void Erase(int line, int from, int to) { Array.Fill(_lines[line], Blank, from, Math.Max(0, Math.Min(to, _lines[line].Length) - from)); }

    void Sequence(char final, string raw)
    {
        var mark = raw.Length > 0 && raw[0] is '?' or '>' or '=' or '<' ? raw[0] : '\0';
        if (raw.Length > 0 && raw[^1] is >= ' ' and <= '/') return; // Such as the cursor's shape.
        var body = mark == 0 ? raw : raw[1..];
        var values = body.Split(';').Select(p => int.TryParse(p.Split(':')[0], out var v) ? Math.Clamp(v, 0, 1 << 24) : 0).ToArray();
        int At(int index) => index < values.Length ? values[index] : 0;
        var n = Math.Max(1, At(0));
        if (mark is '?' && final is 'h' or 'l') { foreach (var mode in values) SetMode(mode, final == 'h'); return; }
        if (mark == '>' && final == 'c') { Reply?.Invoke("\x1b[>0;0;0c"); return; }
        if (mark != 0) return;
        if (final is not 'm' and not 'b') _wrapNext = false;
        var (low, high) = Y >= _top && Y <= _bottom ? (_top, _bottom) : (0, Rows - 1);
        switch (final)
        {
            case 'A': Y = Math.Max(low, Y - n); break;
            case 'B' or 'e': Y = Math.Min(high, Y + n); break;
            case 'C' or 'a': X = Math.Min(Columns - 1, X + n); break;
            case 'D': X = Math.Max(0, X - n); break;
            case 'E': X = 0; Y = Math.Min(high, Y + n); break;
            case 'F': X = 0; Y = Math.Max(low, Y - n); break;
            case 'G' or '`': X = Math.Min(Columns, n) - 1; break;
            case 'd': GoTo(n, X + 1); break;
            case 'H' or 'f': GoTo(n, Math.Max(1, At(1))); break;
            case 'J':
                if (At(0) == 0) { Erase(Y, X, int.MaxValue); for (var i = Y + 1; i < Rows; i++) Erase(i, 0, int.MaxValue); }
                else if (At(0) == 1) { for (var i = 0; i < Y; i++) Erase(i, 0, int.MaxValue); Erase(Y, 0, X + 1); }
                else if (At(0) == 2) for (var i = 0; i < Rows; i++) Erase(i, 0, int.MaxValue);
                else if (At(0) == 3) { Dropped += _history.Count; _history.Clear(); }
                break;
            case 'K': Erase(Y, At(0) == 0 ? X : 0, At(0) == 1 ? X + 1 : int.MaxValue); break;
            case 'X': Erase(Y, X, Math.Min(Columns, X + n)); break;
            case 'P': n = Math.Min(n, Columns - X); Array.Copy(_lines[Y], X + n, _lines[Y], X, Columns - X - n); Erase(Y, Columns - n, Columns); break;
            case '@': n = Math.Min(n, Columns - X); Array.Copy(_lines[Y], X, _lines[Y], X + n, Columns - X - n); Erase(Y, X, X + n); break;
            case 'L' or 'M' when Y >= _top && Y <= _bottom: _scrollKeeps = false; Scroll(Y, final == 'M' ? n : -n); _scrollKeeps = true; X = 0; break;
            case 'S': Scroll(_top, n); break;
            case 'T': Scroll(_top, -n); break;
            case 'b': for (var i = 0; i < Math.Min(n, Columns * Rows); i++) Put(_last); break;
            case 'r':
                var (top, bottom) = (n - 1, (At(1) == 0 ? Rows : Math.Min(Rows, At(1))) - 1);
                if (top < bottom) { (_top, _bottom) = (top, bottom); GoTo(1, 1); }
                break;
            case 's': Save(); break;
            case 'u': Restore(); break;
            case 'h' or 'l' when At(0) == 4: _insert = final == 'h'; break;
            case 'c': Reply?.Invoke("\x1b[?62;22c"); break;
            case 'n' when At(0) == 5: Reply?.Invoke("\x1b[0n"); break;
            case 'n' when At(0) == 6: Reply?.Invoke($"\x1b[{Y + 1 - (_origin ? _top : 0)};{X + 1}R"); break;
            case 'm': Paint(body); break;
        }
    }

    void GoTo(int row, int column)
    {
        var (low, high) = _origin ? (_top, _bottom) : (0, Rows - 1);
        Y = (int)Math.Clamp((long)low + row - 1, low, high);
        X = Math.Clamp(column - 1, 0, Columns - 1);
    }

    void SetMode(int mode, bool on)
    {
        switch (mode)
        {
            case 1: ApplicationCursor = on; break;
            case 6: _origin = on; GoTo(1, 1); break;
            case 7: _autoWrap = on; break;
            case 25: CursorVisible = on; break;
            case 47 or 1047 or 1049 when on && _main is null:
                (_main, _mainSaved) = (_lines, (X, Y, _style));
                _lines = NewLines(Rows);
                break;
            case 47 or 1047 or 1049 when !on: LeaveFullScreen(); break;
            case 1000: Mouse = on ? MouseTracking.Clicks : MouseTracking.Off; break;
            case 1002: Mouse = on ? MouseTracking.Drags : MouseTracking.Off; break;
            case 1003: Mouse = on ? MouseTracking.All : MouseTracking.Off; break;
            case 1006: _mouseAsText = on; break;
            case 2004: BracketedPaste = on; break;
        }
    }

    void LeaveFullScreen()
    {
        if (_main is not { } main) return;
        (_lines, _main) = (main, null);
        (X, Y, _style) = (Math.Min(_mainSaved.X, Columns - 1), Math.Min(_mainSaved.Y, Rows - 1), _mainSaved.Style);
        (_top, _bottom, _wrapNext) = (0, Rows - 1, false);
    }

    void Paint(string body)
    {
        // Colons group the parts of one colour, with an empty place for the colour space.
        var codes = body.Split(';').SelectMany(p =>
        {
            var parts = p.Split(':');
            if (parts.Length >= 6 && parts[1] == "2") parts = [parts[0], parts[1], .. parts[3..]];
            if (parts.Length > 1 && parts[0] == "4") parts = [parts[1] == "0" ? "24" : "4"];
            return parts.Select(v => int.TryParse(v, out var number) ? number : 0);
        }).ToArray();
        for (var i = 0; i < codes.Length; i++)
        {
            var code = codes[i];
            CellStyle With(CellFlags on = 0, CellFlags off = 0) => _style with { Flags = (_style.Flags | on) & ~off };
            switch (code)
            {
                case 0: _style = CellStyle.Default; break;
                case 1: _style = With(CellFlags.Bold); break;
                case 2: _style = With(CellFlags.Dim); break;
                case 3: _style = With(CellFlags.Italic); break;
                case 4 or 21: _style = With(CellFlags.Underline); break;
                case 7: _style = With(CellFlags.Inverse); break;
                case 8: _style = With(CellFlags.Hidden); break;
                case 9: _style = With(CellFlags.Strike); break;
                case 22: _style = With(off: CellFlags.Bold | CellFlags.Dim); break;
                case 23: _style = With(off: CellFlags.Italic); break;
                case 24: _style = With(off: CellFlags.Underline); break;
                case 27: _style = With(off: CellFlags.Inverse); break;
                case 28: _style = With(off: CellFlags.Hidden); break;
                case 29: _style = With(off: CellFlags.Strike); break;
                case >= 30 and <= 37: _style = _style with { Foreground = code - 30 }; break;
                case >= 90 and <= 97: _style = _style with { Foreground = code - 82 }; break;
                case 39: _style = _style with { Foreground = -1 }; break;
                case >= 40 and <= 47: _style = _style with { Background = code - 40 }; break;
                case >= 100 and <= 107: _style = _style with { Background = code - 92 }; break;
                case 49: _style = _style with { Background = -1 }; break;
                case 38 or 48:
                    int colour;
                    if (i + 2 < codes.Length && codes[i + 1] == 5) { colour = Math.Clamp(codes[i + 2], 0, 255); i += 2; }
                    else if (i + 4 < codes.Length && codes[i + 1] == 2)
                    {
                        colour = 1 << 24 | Math.Clamp(codes[i + 2], 0, 255) << 16 | Math.Clamp(codes[i + 3], 0, 255) << 8 | Math.Clamp(codes[i + 4], 0, 255);
                        i += 4;
                    }
                    else return;
                    _style = code == 38 ? _style with { Foreground = colour } : _style with { Background = colour };
                    break;
            }
        }
    }
}
