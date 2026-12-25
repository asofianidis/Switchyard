using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

/// <summary>A child process that exchanges one JSON value per line over stdio.</summary>
public sealed class AgentProcess : IAsyncDisposable
{
    readonly Process _process;
    readonly SemaphoreSlim _write = new(1, 1);
    readonly Queue<string> _stderr = new();
    Task _reader = Task.CompletedTask, _errors = Task.CompletedTask;
    volatile bool _disposing;

    AgentProcess(Process process) => _process = process;

    /// <summary>Called in order, from one reader task.</summary>
    public Action<JsonObject>? OnMessage { get; set; }

    /// <summary>Stdout that is not JSON, such as a sign-in URL printed by the CLI.</summary>
    public Action<string>? OnPlainText { get; set; }

    /// <summary>Called once after stdout closes, unless we closed the process ourselves.</summary>
    public Action<string>? OnUnexpectedExit { get; set; }

    public static AgentProcess Create(string file, IEnumerable<string> args, string cwd, IReadOnlyDictionary<string, string> env) =>
        new(new Process { StartInfo = ProcessRunner.StartInfo(file, args, cwd, env) });

    public void Start()
    {
        _process.Start();
        _errors = Task.Run(ReadErrorsAsync);
        _reader = Task.Run(ReadAsync);
    }

    async Task ReadErrorsAsync()
    {
        while (await _process.StandardError.ReadLineAsync() is { } line)
            lock (_stderr)
            {
                _stderr.Enqueue(line);
                if (_stderr.Count > 30) _stderr.Dequeue();
            }
    }

    async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? message = null;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { }
                if (message is null) { OnPlainText?.Invoke(line); continue; }
                try { OnMessage?.Invoke(message); }
                catch (Exception e) when (e is InvalidOperationException or FormatException or KeyNotFoundException)
                {
                    // One message with an unexpected shape must not end the session.
                    Log.Write($"Ignored an agent message: {e.GetType().Name}"); // Its text could quote the conversation.
                }
            }
        }
        catch (IOException) { }
        if (_disposing) return;
        using var wait = new CancellationTokenSource(2000);
        try { await _process.WaitForExitAsync(wait.Token); } catch (OperationCanceledException) { }
        await Task.WhenAny(_errors, Task.Delay(1000)); // The last lines say why. A program it started can keep the stream open.
        if (_disposing) return;
        string tail;
        lock (_stderr) tail = string.Join('\n', _stderr.TakeLast(8)).Trim();
        var code = _process.HasExited ? $"exit code {_process.ExitCode}" : "its output closed";
        OnUnexpectedExit?.Invoke(tail.Length > 0 ? $"The agent process ended ({code}).\n{tail}" : $"The agent process ended ({code}).");
    }

    public async Task SendAsync(JsonNode message)
    {
        var line = message.ToJsonString() + "\n";
        await _write.WaitAsync();
        try
        {
            await _process.StandardInput.WriteAsync(line);
            await _process.StandardInput.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new AgentException("The agent process is no longer running.");
        }
        finally { _write.Release(); }
    }

    /// <summary>Ends it at once, without the time to finish that it gets otherwise.</summary>
    public void Stop()
    {
        _ = DisposeAsync().AsTask();
        ProcessRunner.Kill(_process);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposing) return;
        _disposing = true;
        try { _process.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
        using var grace = new CancellationTokenSource(1500);
        try { await _process.WaitForExitAsync(grace.Token); }
        catch (OperationCanceledException) { ProcessRunner.Kill(_process); }
        catch (InvalidOperationException) { return; } // Never started.
        await Task.WhenAny(_reader, Task.Delay(500));
        _process.Dispose();
    }
}
