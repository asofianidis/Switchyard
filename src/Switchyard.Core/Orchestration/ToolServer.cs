using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Switchyard.Core.Providers;

namespace Switchyard.Core.Orchestration;

/// <summary>What a caller can do. The token that it came with says who it is.</summary>
interface IToolset
{
    string Instructions { get; }
    JsonArray Describe(string token);

    /// <exception cref="AgentException">The message is for the agent that called.</exception>
    Task<string> CallAsync(string token, string tool, JsonObject arguments, CancellationToken ct);
}

/// <summary>Speaks the Model Context Protocol with the agents, through a pipe that only this user can open.</summary>
sealed class ToolServer(IToolset toolset, Func<string, bool> knows) : IAsyncDisposable
{
    static readonly string[] Versions = ["2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"];
    readonly CancellationTokenSource _closing = new();
    readonly ConcurrentDictionary<NamedPipeServerStream, bool> _open = new();

    /// <summary>How often a call that takes long says that it goes on, so that the agent does not give up on it.</summary>
    internal static TimeSpan ProgressEvery { get; set; } = TimeSpan.FromSeconds(15);

    public string Pipe { get; } = NewName();

    /// <summary>False when nobody can connect any more: it gave up, or the system cleaned up its temporary files and the socket with them.</summary>
    public bool Works => !_ended && (OperatingSystem.IsWindows() || File.Exists(Pipe));
    volatile bool _ended;

    static string NewName()
    {
        var name = $"switchyard-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
        if (OperatingSystem.IsWindows()) return name;
        // In full, because agents may start the bridge with another folder for temporary files. Sockets allow only about 100 characters.
        var path = Path.Combine(Path.GetTempPath(), name);
        return path.Length <= 90 ? path : $"/tmp/{name}";
    }

    NamedPipeServerStream Create() => new(Pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <exception cref="IOException">The system does not allow it.</exception>
    public void Start() => _ = ListenAsync(Create());

    async Task ListenAsync(NamedPipeServerStream pipe)
    {
        while (!_closing.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(_closing.Token);
                var connected = pipe;
                pipe = Create(); // Before this one can close, so that there is always one to connect to.
                _ = ServeAsync(connected);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write($"An agent could not connect to its tools: {e.Message}");
                await pipe.DisposeAsync();
                try { await Task.Delay(500, _closing.Token); pipe = Create(); }
                catch (OperationCanceledException) { return; }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException) { Log.Write("Agents cannot call other agents for now", again); _ended = true; return; }
            }
        }
        await pipe.DisposeAsync();
    }

    async Task ServeAsync(NamedPipeServerStream pipe)
    {
        _open[pipe] = true;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        using var writing = new SemaphoreSlim(1, 1);
        var calls = new ConcurrentDictionary<string, CancellationTokenSource>();
        var running = new ConcurrentDictionary<Task, bool>();
        try
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var token = await reader.ReadLineAsync(ended.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ended.Token);
            if (token is null || !knows(token)) return;
            while (await reader.ReadLineAsync(ended.Token) is { } line)
            {
                JsonObject? message = null;
                try { message = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { }
                if (message.Str("method") is not { } method) continue;
                var parameters = message.Obj("params") ?? [];
                if (message!["id"] is not { } id)
                {
                    if (method == "notifications/cancelled" && parameters["requestId"] is { } stopped && calls.TryGetValue(stopped.ToJsonString(), out var call)) await call.CancelAsync();
                    continue;
                }
                if (method == "tools/call")
                {
                    var task = CallAsync(token, id, parameters);
                    running[task] = true;
                    _ = task.ContinueWith(t => running.TryRemove(t, out _), TaskScheduler.Default);
                    continue;
                }
                await SendAsync(method switch
                {
                    "initialize" => Result(id, new JsonObject
                    {
                        ["protocolVersion"] = parameters.Str("protocolVersion") is { } asked && Versions.Contains(asked) ? asked : Versions[^1],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = AgentTools.Server, ["title"] = "Switchyard", ["version"] = Updates.Current.ToString() },
                        ["instructions"] = toolset.Instructions,
                    }),
                    "ping" => Result(id, []),
                    "tools/list" => Result(id, new JsonObject { ["tools"] = toolset.Describe(token) }),
                    _ => new JsonObject { ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } },
                });
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException) { } // The agent is gone.
        finally
        {
            await ended.CancelAsync(); // Nobody is left to hear the answers.
            await Task.WhenAll(running.Keys);
            _open.TryRemove(pipe, out _);
            await pipe.DisposeAsync();
        }

        static JsonObject Result(JsonNode id, JsonObject result) => new() { ["id"] = id.DeepClone(), ["result"] = result };

        async Task SendAsync(JsonObject message)
        {
            message.Insert(0, "jsonrpc", "2.0");
            var line = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await writing.WaitAsync(ended.Token);
            try { await pipe.WriteAsync(line, ended.Token); }
            finally { writing.Release(); }
        }

        async Task CallAsync(string token, JsonNode id, JsonObject parameters)
        {
            await Task.Yield(); // The next message does not wait for this one.
            var key = id.ToJsonString();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ended.Token);
            calls[key] = cancel;
            try
            {
                var (text, failed) = ("", false);
                try
                {
                    var work = toolset.CallAsync(token, parameters.Str("name") ?? "", parameters.Obj("arguments") ?? [], cancel.Token);
                    if (parameters.Obj("_meta")?["progressToken"] is { } progress)
                        for (var step = 1; await Task.WhenAny(work, Task.Delay(ProgressEvery, cancel.Token)) != work && !cancel.IsCancellationRequested; step++)
                            await SendAsync(new JsonObject { ["method"] = "notifications/progress", ["params"] = new JsonObject { ["progressToken"] = progress.DeepClone(), ["progress"] = step, ["message"] = "Still working" } });
                    text = await work;
                }
                catch (AgentException e) { (text, failed) = (e.Message, true); }
                catch (Exception e) when (e is not (OperationCanceledException or IOException or ObjectDisposedException))
                {
                    Log.Write("A tool for calling agents failed", e);
                    (text, failed) = ($"Switchyard could not do that: {e.Message}", true);
                }
                await SendAsync(Result(id, new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = failed }));
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { } // Cancelled calls get no answer.
            finally { calls.TryRemove(key, out _); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        foreach (var pipe in _open.Keys) await pipe.DisposeAsync();
    }
}
