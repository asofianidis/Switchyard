using System.Text;

namespace Switchyard.Core.Terminal;

/// <summary>A shell in a folder and what it shows. It goes on while nobody looks at it.</summary>
public sealed class TerminalSession(string folder) : IDisposable
{
    readonly object _gate = new();
    Task _writing = Task.CompletedTask;
    Pty? _pty;
    bool _starting, _disposed;

    public string Folder { get; } = folder;
    public Screen Screen { get; } = new(80, 24);
    public bool IsRunning { get { lock (_gate) return _pty is not null; } }

    /// <summary>A program is running, not just the shell.</summary>
    public bool IsBusy { get { lock (_gate) return _pty?.HasProgram == true; } }

    /// <summary>There is something new to show. Raised from any thread.</summary>
    public event Action? Changed;

    /// <summary>Starts the shell at first, and later tells it about a new size.</summary>
    public void Fit(int columns, int rows)
    {
        lock (Screen.Gate) Screen.Resize(columns, rows);
        lock (_gate)
        {
            if (_pty is { } pty) { pty.Resize(columns, rows); return; }
            if (_ended) return;
        }
        _ = StartAsync();
    }

    bool _ended;

    async Task StartAsync()
    {
        lock (_gate)
        {
            if (_starting || _disposed || _pty is not null) return;
            (_starting, _ended) = (true, false);
        }
        try
        {
            var (columns, rows) = (Screen.Columns, Screen.Rows);
            var pty = await Pty.StartAsync(Folder, columns, rows);
            lock (_gate)
            {
                _starting = false;
                if (_disposed) { pty.Begin(); pty.Dispose(); return; }
                _pty = pty;
            }
            Screen.Reply -= Send;
            Screen.Reply += Send;
            pty.Output += data => { lock (Screen.Gate) Screen.Write(data.Span); Changed?.Invoke(); };
            pty.Exited += () => End(pty, "The shell has ended.");
            pty.Begin();
            if ((columns, rows) != (Screen.Columns, Screen.Rows)) pty.Resize(Screen.Columns, Screen.Rows); // It changed meanwhile.
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or EntryPointNotFoundException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Could not start a terminal", e);
            End(null, $"The shell could not be started. {e.Message}");
        }
    }

    void End(Pty? pty, string why)
    {
        lock (_gate)
        {
            if (_pty != pty || _disposed) return;
            (_pty, _starting, _ended) = (null, false, true);
        }
        lock (Screen.Gate) Screen.Write(Encoding.UTF8.GetBytes($"\x1b[?1049l\x1b[?1000l\x1b[?1006l\x1b[?2004l\x1b[?1l\x1b[?25h\x1b[0m\r\n{why} Press Enter to start a new one.\r\n"));
        Changed?.Invoke();
    }

    public void Send(string text)
    {
        lock (_gate)
        {
            if (_pty is { } pty)
            {
                // In order, and never on the caller's thread, which a program that does not read could block.
                _writing = _writing.ContinueWith(_ => pty.Write(Encoding.UTF8.GetBytes(text)), TaskScheduler.Default);
                return;
            }
            if (!_ended || !text.Contains('\r')) return;
        }
        _ = StartAsync();
    }

    /// <summary>Pasted text must not be able to end the paste early and run something.</summary>
    public void Paste(string text)
    {
        text = text.ReplaceLineEndings("\r").Replace("\x1b", "");
        bool bracketed;
        lock (Screen.Gate) bracketed = Screen.BracketedPaste;
        Send(bracketed ? $"\x1b[200~{text}\x1b[201~" : text);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pty?.Dispose();
            _pty = null;
        }
    }
}
