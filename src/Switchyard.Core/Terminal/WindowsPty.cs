using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Switchyard.Core.Terminal;

/// <summary>The pseudoconsole of Windows 10 and later.</summary>
sealed class WindowsPty : Pty
{
    const string K = "kernel32.dll";

    [StructLayout(LayoutKind.Sequential)] struct Coord { public short X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, Reserved2;
        public nint Reserved3, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport(K, SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, int size);
    [DllImport(K)] static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out nint console);
    [DllImport(K)] static extern int ResizePseudoConsole(nint console, Coord size);
    [DllImport(K)] static extern void ClosePseudoConsole(nint console);
    [DllImport(K, SetLastError = true)] static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport(K, SetLastError = true)] static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returned);
    [DllImport(K)] static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport(K, SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? application, char[] command, nint process, nint thread, bool inherit, uint flags, char[] environment, string folder, ref StartupInfo startup, out ProcessInfo info);
    [DllImport(K, SetLastError = true)] static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport(K, SetLastError = true)] static extern bool TerminateProcess(nint process, uint code);
    [DllImport(K)] static extern bool CloseHandle(nint handle);
    [DllImport(K)] static extern nint CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport(K, CharSet = CharSet.Unicode)] static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport(K, CharSet = CharSet.Unicode)] static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
    {
        public int Size, Usage, Id;
        public nint Heap;
        public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string File;
    }

    readonly object _gate = new();
    readonly FileStream _input, _output;
    readonly nint _process;
    readonly int _processId;
    nint _console;
    volatile bool _disposed;

    static Coord SizeOf(int columns, int rows) => new() { X = (short)columns, Y = (short)rows };
    static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    public WindowsPty(string shell, string folder, Dictionary<string, string> env, int columns, int rows)
    {
        Check(CreatePipe(out var inputRead, out var inputWrite, 0, 0));
        Check(CreatePipe(out var outputRead, out var outputWrite, 0, 0));
        nint list = 0;
        try
        {
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(SizeOf(columns, rows), inputRead, outputWrite, 0, out _console));
            nint size = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref size); // Fails, but says how much room it needs.
            var room = Marshal.AllocHGlobal(size);
            try
            {
                Check(InitializeProcThreadAttributeList(room, 1, 0, ref size));
                list = room;
                const nint pseudoConsole = 0x20016;
                Check(UpdateProcThreadAttribute(list, 0, pseudoConsole, _console, nint.Size, 0, 0));
                // Naming no standard handles keeps the shell from taking over ours when those lead to a file.
                const int useHandles = 0x100;
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = useHandles, Attributes = list };
                const uint extendedStartup = 0x80000, unicodeEnvironment = 0x400;
                var block = string.Concat(env.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(e => $"{e.Key}={e.Value}\0")) + "\0";
                Check(CreateProcessW(null, $"\"{shell}\"\0".ToCharArray(), 0, 0, false, extendedStartup | unicodeEnvironment, block.ToCharArray(), folder, ref startup, out var info));
                CloseHandle(info.Thread);
                (_process, _processId) = (info.Process, info.ProcessId);
            }
            finally
            {
                if (list != 0) DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(room);
            }
            _input = new FileStream(inputWrite, FileAccess.Write, 0);
            _output = new FileStream(outputRead, FileAccess.Read, 0);
        }
        catch
        {
            if (_console != 0) ClosePseudoConsole(_console);
            inputWrite.Dispose();
            outputRead.Dispose();
            throw;
        }
        finally { inputRead.Dispose(); outputWrite.Dispose(); } // The console has its own copies.
    }

    protected override void ReadAll(Action<ReadOnlyMemory<byte>> deliver)
    {
        // The output only ends once the console is closed, and closing waits for the output to be read.
        new Thread(() =>
        {
            while (WaitForSingleObject(_process, 200) == 0x102 && !_disposed) { }
            CloseConsole();
            if (WaitForSingleObject(_process, 2000) == 0x102) TerminateProcess(_process, 1);
        }) { IsBackground = true, Name = "Terminal exit" }.Start();
        var buffer = new byte[32 * 1024];
        try
        {
            while (_output.Read(buffer) is > 0 and var count) deliver(buffer.AsMemory(0, count).ToArray());
        }
        finally
        {
            _output.Dispose();
            lock (_gate) _input.Dispose();
        }
    }

    void CloseConsole()
    {
        nint console;
        lock (_gate) (console, _console) = (_console, 0);
        if (console != 0) ClosePseudoConsole(console);
    }

    public override void Write(byte[] data)
    {
        try { if (!_disposed) { _input.Write(data); _input.Flush(); } }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { } // The shell has just ended.
    }

    public override void Resize(int columns, int rows) { lock (_gate) if (_console != 0) ResizePseudoConsole(_console, SizeOf(columns, rows)); }

    public override bool HasProgram
    {
        get
        {
            const uint processes = 2;
            if (_disposed || CreateToolhelp32Snapshot(processes, 0) is var snapshot && snapshot == -1) return false;
            try
            {
                var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
                for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                    if (entry.Parent == _processId && !entry.File.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            finally { CloseHandle(snapshot); }
        }
    }

    public override void Dispose() => _disposed = true; // The waiting thread cleans up.
}
