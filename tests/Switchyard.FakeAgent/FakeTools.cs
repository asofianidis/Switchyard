using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>Uses an MCP server over stdio the way agents do: starts it with what it was given and little else.</summary>
static class FakeTools
{
    /// <summary>The server that the agent was told about, or null.</summary>
    public static (string Command, string[] Arguments, Dictionary<string, string> Environment)? Server { get; private set; }

    /// <param name="environment">An object, or a list of names and values as ACP has it.</param>
    public static void Use(JsonNode? server, JsonNode? environment)
    {
        if (server is null) return;
        Server = (server["command"]!.GetValue<string>(), [.. server["args"]!.AsArray().Select(a => a!.GetValue<string>())], environment is JsonArray list
            ? list.ToDictionary(e => e!["name"]!.GetValue<string>(), e => e!["value"]!.GetValue<string>())
            : environment!.AsObject().ToDictionary(e => e.Key, e => e.Value!.GetValue<string>()));
    }

    /// <summary>"call run_agent {...}" as the tool and what goes with it. Null for any other message.</summary>
    public static (string Tool, JsonObject Input)? Parse(string text)
    {
        if (!text.StartsWith("call ")) return null;
        var parts = text.Split(' ', 3);
        return (parts[1], parts.Length > 2 ? (JsonObject)JsonNode.Parse(parts[2])! : []);
    }

    /// <summary>Several calls can be made at once with "all" and a list of tasks.</summary>
    public static async Task<(string Text, bool Failed)> CallAsync(string tool, JsonObject input)
    {
        if (Server is not { } server) return ("no tools", true);
        var info = new ProcessStartInfo(server.Command) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in server.Arguments) info.ArgumentList.Add(argument);
        foreach (var name in info.Environment.Keys.Where(k => k is not ("PATH" or "HOME" or "SystemRoot" or "SYSTEMROOT" or "TEMP" or "TMP" or "USERPROFILE")).ToList()) info.Environment.Remove(name);
        foreach (var (name, value) in server.Environment) info.Environment[name] = value;
        using var process = Process.Start(info)!;
        void Send(JsonObject message) { message["jsonrpc"] = "2.0"; process.StandardInput.WriteLine(message.ToJsonString()); process.StandardInput.Flush(); }
        async Task<JsonNode> AnswerAsync(int id)
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
                if (JsonNode.Parse(line) is { } message && message["id"]?.GetValue<int>() == id) return message["result"] ?? message["error"]!;
            return new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "the server ended" }) };
        }
        Send(new JsonObject { ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" } } });
        await AnswerAsync(1);
        Send(new JsonObject { ["method"] = "notifications/initialized" });
        if (tool == "describe") { Send(new JsonObject { ["id"] = 2, ["method"] = "tools/list" }); return ((await AnswerAsync(2)).ToJsonString(), false); }
        Send(new JsonObject { ["id"] = 2, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = input.DeepClone() } });
        var result = await AnswerAsync(2);
        process.StandardInput.Close();
        return (result["content"]?[0]?["text"]?.GetValue<string>() ?? result.ToJsonString(), result["isError"]?.GetValue<bool>() == true);
    }
}
