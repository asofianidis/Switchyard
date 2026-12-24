using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Switchyard.Core.Terminal;

/// <summary>
/// Uses posix_spawn, because forking a .NET process and running managed code in the child is not safe. The new
/// session opens the terminal itself, which makes it the one that Ctrl+C and window sizes go to.
/// </summary>
sealed class UnixPty : Pty
{
    const string C = "libc";
    const int ReadWrite = 2, Hangup = 1, Kill = 9;
    static readonly bool Mac = OperatingSystem.IsMacOS();
    static readonly int NoControllingTerminal = Mac ? 0x20000 : 0x100;
    static readonly nuint SetSize = Mac ? 0x80087467u : 0x5414u;

    [StructLayout(LayoutKind.Sequential)] struct Size { public ushort Rows, Columns, X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct PollItem { public int Fd; public short Events, Returned; }

    [DllImport(C, SetLastError = true)] static extern int posix_openpt(int flags);
    [DllImport(C, SetLastError = true)] static extern int grantpt(int fd);
    [DllImport(C, SetLastError = true)] static extern int unlockpt(int fd);
    [DllImport(C, SetLastError = true)] static extern int ptsname_r(int fd, byte[] name, nuint length);
    [DllImport(C, SetLastError = true)] static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport(C, SetLastError = true)] static extern int close(int fd);
    [DllImport(C, SetLastError = true)] static extern nint read(int fd, byte[] buffer, nuint count);
    [DllImport(C, SetLastError = true)] static extern nint write(int fd, ref byte buffer, nuint count);
    [DllImport(C, SetLastError = true)] static extern int poll(ref PollItem item, nuint count, int timeout);
    [DllImport(C, SetLastError = true)] static extern int kill(int pid, int signal);
    [DllImport(C, SetLastError = true)] static extern int tcgetpgrp(int fd);
    [DllImport(C, SetLastError = true)] static extern int waitpid(int pid, out int status, int options);
    [DllImport(C, SetLastError = true)] static extern int ioctl(int fd, nuint request, ref Size size);
    [DllImport(C, SetLastError = true)] static extern int fcntl(int fd, int command, nint value);

    // Apple's ARM convention passes variable arguments on the stack, so the registers before it are filled up first.
    [DllImport(C, EntryPoint = "ioctl", SetLastError = true)] static extern int ioctl_apple(int fd, nuint request, nint a, nint b, nint c, nint d, nint e, nint f, ref Size size);
    [DllImport(C, EntryPoint = "fcntl", SetLastError = true)] static extern int fcntl_apple(int fd, int command, nint a, nint b, nint c, nint d, nint e, nint f, nint value);

    [DllImport(C)] static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] actions, byte[] attributes, nint[] arguments, nint[] environment);
    [DllImport(C)] static extern int posix_spawn_file_actions_init(byte[] actions);
    [DllImport(C)] static extern int posix_spawn_file_actions_destroy(byte[] actions);
    [DllImport(C)] static extern int posix_spawn_file_actions_addopen(byte[] actions, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport(C)] static extern int posix_spawn_file_actions_adddup2(byte[] actions, int fd, int to);
    [DllImport(C)] static extern int posix_spawnattr_init(byte[] attributes);
    [DllImport(C)] static extern int posix_spawnattr_destroy(byte[] attributes);
    [DllImport(C)] static extern int posix_spawnattr_setflags(byte[] attributes, short flags);
    [DllImport(C)] static extern int posix_spawnattr_setsigdefault(byte[] attributes, byte[] signals);
    [DllImport(C)] static extern int posix_spawnattr_setsigmask(byte[] attributes, byte[] signals);
    [DllImport(C)] static extern int sigfillset(byte[] signals);
    [DllImport(C)] static extern int sigemptyset(byte[] signals);

    readonly object _gate = new();
    readonly int _pid;
    int _master;
    bool _reaped;
    volatile bool _disposed;

    static int Check(int result) => result >= 0 ? result : throw new Win32Exception(Marshal.GetLastPInvokeError());
    static void CheckCode(int error) { if (error != 0) throw new Win32Exception(error); }

    static bool AppleArm => Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    static int SetWindowSize(int fd, int columns, int rows)
    {
        var size = new Size { Columns = (ushort)columns, Rows = (ushort)rows };
        return AppleArm ? ioctl_apple(fd, SetSize, 0, 0, 0, 0, 0, 0, ref size) : ioctl(fd, SetSize, ref size);
    }

    public UnixPty(string shell, string folder, Dictionary<string, string> env, int columns, int rows)
    {
        _master = Check(posix_openpt(ReadWrite | NoControllingTerminal));
        var slave = -1;
        var strings = new List<nint>();
        nint[] Strings(IEnumerable<string> values)
        {
            var pointers = values.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
            strings.AddRange(pointers);
            return [.. pointers, 0];
        }
        try
        {
            // Agents that start later must not hold on to this terminal.
            Check(AppleArm ? fcntl_apple(_master, 2, 0, 0, 0, 0, 0, 0, 1) : fcntl(_master, 2, 1));
            Check(grantpt(_master));
            Check(unlockpt(_master));
            var buffer = new byte[256];
            CheckCode(ptsname_r(_master, buffer, (nuint)buffer.Length));
            var name = System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
            slave = Check(open(name, ReadWrite | NoControllingTerminal)); // Holds the size until the shell has opened it too.
            Check(SetWindowSize(slave, columns, rows));

            // Larger than these types are on any system.
            byte[] actions = new byte[1024], attributes = new byte[1024], signals = new byte[256];
            CheckCode(posix_spawn_file_actions_init(actions));
            CheckCode(posix_spawnattr_init(attributes));
            try
            {
                CheckCode(posix_spawn_file_actions_addopen(actions, 0, name, ReadWrite, 0));
                CheckCode(posix_spawn_file_actions_adddup2(actions, 0, 1));
                CheckCode(posix_spawn_file_actions_adddup2(actions, 0, 2));
                sigfillset(signals);
                CheckCode(posix_spawnattr_setsigdefault(attributes, signals)); // .NET ignores some signals, and a shell would pass that on.
                sigemptyset(signals);
                CheckCode(posix_spawnattr_setsigmask(attributes, signals));
                const int signalDefaults = 0x4, signalMask = 0x8;
                // A new session, and on macOS also no files but these three.
                CheckCode(posix_spawnattr_setflags(attributes, (short)(signalDefaults | signalMask | (Mac ? 0x400 | 0x4000 : 0x80))));
                CheckCode(posix_spawn(out _pid, "/bin/sh", actions, attributes, Strings(["sh", "-c", "cd -- \"$1\" && exec \"$2\" -l", "sh", folder, shell]), Strings(env.Select(e => $"{e.Key}={e.Value}"))));
            }
            finally
            {
                posix_spawn_file_actions_destroy(actions);
                posix_spawnattr_destroy(attributes);
            }
        }
        catch { close(_master); throw; }
        finally
        {
            if (slave >= 0) close(slave);
            foreach (var pointer in strings) Marshal.FreeCoTaskMem(pointer);
        }
    }

    protected override void ReadAll(Action<ReadOnlyMemory<byte>> deliver)
    {
        var buffer = new byte[32 * 1024];
        while (!_disposed)
        {
            // Not blocked in read, because a program left in the background can keep the terminal open for good.
            var item = new PollItem { Fd = _master, Events = 1 };
            var ready = poll(ref item, 1, 200);
            if (ready < 0 && Marshal.GetLastPInvokeError() == 4) continue;
            if (ready == 0 && !Reap()) continue;
            if (ready <= 0) break;
            var count = read(_master, buffer, (nuint)buffer.Length);
            if (count <= 0) break; // Linux reports an error once the last program has gone.
            deliver(buffer.AsMemory(0, (int)count).ToArray());
        }
        for (var i = 0; i < 20 && !Reap(); i++) { if (_disposed || i == 10) Signal(Hangup); Thread.Sleep(100); }
        if (!Reap()) { Signal(Kill); for (var i = 0; i < 20 && !Reap(); i++) Thread.Sleep(50); }
        lock (_gate) { close(_master); _master = -1; }
    }

    bool Reap()
    {
        lock (_gate)
        {
            const int doNotWait = 1;
            if (!_reaped && waitpid(_pid, out _, doNotWait) != 0) _reaped = true;
            return _reaped;
        }
    }

    /// <summary>Never after the process was reaped, when its number may belong to another one.</summary>
    void Signal(int signal) { lock (_gate) if (!_reaped) kill(_pid, signal); }

    public override void Write(byte[] data)
    {
        for (var at = 0; at < data.Length;)
        {
            lock (_gate)
            {
                if (_disposed || _master < 0) return;
                var item = new PollItem { Fd = _master, Events = 4 };
                if (poll(ref item, 1, 50) > 0)
                {
                    // Small pieces, so that a program that reads slowly does not hold the lock.
                    var written = write(_master, ref data[at], (nuint)Math.Min(512, data.Length - at));
                    if (written < 0 && Marshal.GetLastPInvokeError() != 4) return;
                    at += (int)Math.Max(0, written);
                }
            }
        }
    }

    public override void Resize(int columns, int rows) { lock (_gate) if (_master >= 0) SetWindowSize(_master, columns, rows); }

    // The shell leads its own group, and hands the terminal to the group of what it runs.
    public override bool HasProgram { get { lock (_gate) return _master >= 0 && !_reaped && tcgetpgrp(_master) is > 0 and var group && group != _pid; } }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true; // The reading thread cleans up.
        Signal(Hangup);
    }
}
