using System.Diagnostics;
using System.Text;

namespace Switchyard.Core;

public sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
    public string Message => (Error.Trim() is { Length: > 0 } e ? e : Output.Trim()) is { Length: > 0 } m ? m : $"exit code {ExitCode}";
}

public static class ProcessRunner
{
    static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Builds a start info with piped streams and exactly the given environment.</summary>
    public static ProcessStartInfo StartInfo(string file, IEnumerable<string> args, string? cwd, IReadOnlyDictionary<string, string> env)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (cwd is not null) info.WorkingDirectory = cwd;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment.Clear();
        foreach (var (key, value) in env) info.Environment[key] = value;
        return info;
    }

    public static async Task<ProcessResult> RunAsync(
        string command, IEnumerable<string> args, string? cwd = null,
        IReadOnlyDictionary<string, string>? extraEnv = null, IReadOnlyDictionary<string, string>? baseEnv = null,
        TimeSpan? timeout = null, string? input = null, CancellationToken ct = default, int? outputLimit = null)
    {
        var env = ShellEnvironment.Copy(baseEnv ?? await ShellEnvironment.GetAsync());
        if (extraEnv is not null) foreach (var (k, v) in extraEnv) env[k] = v;
        string[] arguments = [.. args]; // Here, because they may come from something that only the caller's thread can read.
        using var process = new Process();
        // Finding and starting a program blocks for many milliseconds, and the caller is often the UI.
        await Task.Run(() =>
        {
            var file = ShellEnvironment.FindExecutable(command, env)
                ?? throw new FileNotFoundException($"'{command}' was not found. Install it, or check that it is on your PATH.");
            process.StartInfo = StartInfo(file, arguments, cwd, env);
            process.Start();
        }, CancellationToken.None);
        var output = outputLimit is { } most ? ReadStartAsync(process, most) : process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            if (input is not null) await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
        }
        catch (IOException) { /* The process exited without reading its input. */ }

        var limit = timeout ?? TimeSpan.FromSeconds(60);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            // Ending it early was our choice, so that is not a failure.
            if (outputLimit is { } enough && await output.WaitAsync(cts.Token) is var start && start.Length >= enough) return new ProcessResult(0, start, "");
            return new ProcessResult(process.ExitCode, await output.WaitAsync(cts.Token), await error.WaitAsync(cts.Token));
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"'{System.IO.Path.GetFileName(process.StartInfo.FileName)}' did not finish within {limit.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>Reads up to a number of characters, and ends the process if it has more to say.</summary>
    static async Task<string> ReadStartAsync(Process process, int most)
    {
        var buffer = new char[most];
        var length = await process.StandardOutput.ReadBlockAsync(buffer);
        if (length == most) Kill(process);
        return new string(buffer, 0, length);
    }

    public static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { /* Already gone. */ }
    }
}
