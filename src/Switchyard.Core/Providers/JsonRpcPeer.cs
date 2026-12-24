using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

public sealed class RpcException(int code, string message) : AgentException(message)
{
    public int Code { get; } = code;
}

/// <summary>JSON-RPC over an <see cref="AgentProcess"/>. Codex leaves out the "jsonrpc" member; ACP needs it.</summary>
public sealed class JsonRpcPeer : IAsyncDisposable
{
    readonly AgentProcess _process;
    readonly bool _versioned;
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    long _nextId;
    volatile string? _exit;

    public JsonRpcPeer(AgentProcess process, bool versioned)
    {
        _process = process;
        _versioned = versioned;
        process.OnMessage = Receive;
        process.OnUnexpectedExit = reason =>
        {
            _exit = reason;
            FailPending(reason);
            OnExit?.Invoke(reason);
        };
    }

    public Action<string, JsonObject>? OnNotification { get; set; }

    /// <summary>Method, params, request id. The handler answers later with <see cref="ReplyAsync"/>.</summary>
    public Action<string, JsonObject, JsonNode>? OnRequest { get; set; }
    public Action<string>? OnExit { get; set; }

    void Receive(JsonObject message)
    {
        var id = message["id"];
        var parameters = message["params"] as JsonObject ?? [];
        if (message.Str("method") is { } method)
        {
            if (id is null) OnNotification?.Invoke(method, parameters);
            else OnRequest?.Invoke(method, parameters, id.DeepClone());
        }
        else if (id.AsLong() is { } key && _pending.TryRemove(key, out var waiter))
        {
            if (message["error"] is JsonObject error)
                waiter.TrySetException(new RpcException((int)(error["code"].AsLong() ?? 0), ErrorText(error)));
            else waiter.TrySetResult(message["result"]);
        }
    }

    static string ErrorText(JsonObject error)
    {
        var message = error.Str("message") ?? "The agent reported an error.";
        var detail = error["data"] is JsonObject data ? data.Str("details") ?? data.Str("message") : error.Str("data");
        return detail is null || detail == message ? message : $"{message}: {detail}";
    }

    public async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        if (_exit is { } reason) throw new AgentException(reason);
        try
        {
            await _process.SendAsync(Envelope(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }));
            return await waiter.Task.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, ct);
        }
        catch (TimeoutException) { throw new AgentException($"The agent did not answer '{method}' in time."); }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, JsonObject parameters) =>
        _process.SendAsync(Envelope(new JsonObject { ["method"] = method, ["params"] = parameters }));

    public Task ReplyAsync(JsonNode id, JsonNode? result) =>
        _process.SendAsync(Envelope(new JsonObject { ["id"] = id.DeepClone(), ["result"] = result }));

    public Task ReplyErrorAsync(JsonNode id, int code, string message) =>
        _process.SendAsync(Envelope(new JsonObject { ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }));

    JsonObject Envelope(JsonObject message)
    {
        if (_versioned) message.Insert(0, "jsonrpc", "2.0");
        return message;
    }

    void FailPending(string reason)
    {
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var waiter)) waiter.TrySetException(new AgentException(reason));
    }

    public async ValueTask DisposeAsync()
    {
        await _process.DisposeAsync();
        FailPending("The agent session was closed.");
    }
}

/// <summary>Tolerant readers: agents add and change fields between releases.</summary>
public static class JsonExtensions
{
    public static string? Str(this JsonNode? node, string key) => (node as JsonObject)?[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    public static JsonObject? Obj(this JsonNode? node, string key) => (node as JsonObject)?[key] as JsonObject;
    public static IEnumerable<JsonObject> Items(this JsonNode? node, string key) => ((node as JsonObject)?[key] as JsonArray)?.OfType<JsonObject>() ?? [];
    public static bool Flag(this JsonNode? node, string key) => (node as JsonObject)?[key] is JsonValue v && v.TryGetValue(out bool b) && b;
    public static long? Long(this JsonNode? node, string key) => (node as JsonObject)?[key].AsLong();
    public static double? Num(this JsonNode? node, string key) => (node as JsonObject)?[key] is JsonValue v && v.TryGetValue(out double d) ? d : null;
    public static long? AsLong(this JsonNode? node) => node is JsonValue v ? v.TryGetValue(out long l) ? l : v.TryGetValue(out double d) ? (long)d : null : null;
}
