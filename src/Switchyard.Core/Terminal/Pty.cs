namespace Switchyard.Core.Terminal;

/// <summary>A shell attached to a terminal that exists only in memory.</summary>
public abstract class Pty : IDisposable
{
    /// <summary>Raised from a thread of its own, in order.</summary>
    public event Action<ReadOnlyMemory<byte>>? Output;

    /// <summary>The shell has ended and all of its output was delivered.</summary>
    public event Action? Exited;

    /// <summary>Starts delivering output, once the listeners are in place.</summary>
    public void Begin() => new Thread(() =>
    {
        try { ReadAll(data => Output?.Invoke(data)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        Exited?.Invoke();
    }) { IsBackground = true, Name = "Terminal" }.Start();

    protected abstract void ReadAll(Action<ReadOnlyMemory<byte>> deliver);
    public abstract void Write(byte[] data);
    public abstract void Resize(int columns, int rows);

    /// <summary>The shell is running a program that ends with it.</summary>
    public abstract bool HasProgram { get; }

    /// <summary>Ends the shell. Safe to call more than once.</summary>
    public abstract void Dispose();

    /// <summary>Opens the user's own shell in a folder.</summary>
    public static async Task<Pty> StartAsync(string folder, int columns, int rows)
    {
        if (!Directory.Exists(folder)) throw new IOException($"The folder {folder} does not exist.");
        var env = ShellEnvironment.Copy(await ShellEnvironment.GetAsync());
        (env["TERM_PROGRAM"], env["PWD"]) = ("Switchyard", folder);
        if (OperatingSystem.IsWindows())
        {
            var shell = ShellEnvironment.FindExecutable("pwsh", env) ?? ShellEnvironment.FindExecutable("powershell", env) ?? env.GetValueOrDefault("COMSPEC") ?? "cmd.exe";
            return new WindowsPty(shell, folder, env, columns, rows);
        }
        (env["TERM"], env["COLORTERM"]) = ("xterm-256color", "truecolor");
        var chosen = env.GetValueOrDefault("SHELL") is { Length: > 0 } s && File.Exists(s) ? s : File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        return new UnixPty(chosen, folder, env, columns, rows);
    }
}
