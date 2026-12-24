using System.Text.Json.Nodes;

// Speaks just enough of each protocol to test the drivers over real pipes.
// The prompt text picks the behaviour: "write", "slow", "crash", or anything else to be echoed.
if (args is ["--version"]) { Console.WriteLine("fake 1.0"); return; }
if (args.Contains("-p")) { FakeClaude.Run(args); return; }
var codex = args is ["app-server"];
var pending = new Dictionary<long, TaskCompletionSource<JsonNode?>>();
var cancel = new TaskCompletionSource();
var gate = new object();
long next = 100;
// Real agents keep a session's mode across processes, so this one does too.
const string modeFile = ".fake-mode";
string Mode() => File.Exists(modeFile) ? File.ReadAllText(modeFile) : "agent";
JsonObject Modes() => new() { ["currentModeId"] = Mode(), ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "yolo" }, new JsonObject { ["id"] = "agent" }, new JsonObject { ["id"] = "plan" }) };

void Out(JsonObject m) { if (!codex) m["jsonrpc"] = "2.0"; lock (gate) { Console.Out.WriteLine(m.ToJsonString()); Console.Out.Flush(); } }
void Notify(string method, JsonObject p) => Out(new JsonObject { ["method"] = method, ["params"] = p });
Task<JsonNode?> Ask(string method, JsonObject p)
{
    var id = next++;
    var t = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Out(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = p });
    return t.Task;
}
void Update(JsonObject u) => Notify("session/update", new JsonObject { ["sessionId"] = "s1", ["update"] = u });
void Say(string text)
{
    if (codex) Notify("item/agentMessage/delta", new JsonObject { ["threadId"] = "t1", ["turnId"] = "u1", ["itemId"] = "m1", ["delta"] = text });
    else Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } });
}

async Task<string> Turn(string text)
{
    if (text.EndsWith("crash")) { Console.Error.WriteLine("boom from stderr"); Environment.Exit(3); }
    if (text.EndsWith("which mode")) { Say(Mode()); return "end_turn"; }
    if (text.EndsWith("slow")) { Say("working"); await cancel.Task; return "cancelled"; }
    if (text.EndsWith("write"))
    {
        string outcome;
        if (codex)
        {
            Notify("item/started", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "c1", ["command"] = "touch x", ["status"] = "inProgress" } });
            var r = await Ask("item/commandExecution/requestApproval", new JsonObject { ["threadId"] = "t1", ["turnId"] = "u1", ["itemId"] = "c1", ["command"] = "touch x" });
            outcome = r!["decision"]!.GetValue<string>();
            Notify("item/completed", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "c1", ["command"] = "touch x", ["status"] = outcome == "decline" ? "declined" : "completed", ["aggregatedOutput"] = "ok" } });
        }
        else
        {
            var call = new JsonObject { ["toolCallId"] = "c1", ["title"] = "Write x", ["kind"] = "edit", ["status"] = "pending", ["locations"] = new JsonArray(new JsonObject { ["path"] = Path.Combine(Environment.CurrentDirectory, "x") }) };
            var start = (JsonObject)call.DeepClone(); start["sessionUpdate"] = "tool_call"; Update(start);
            var r = await Ask("session/request_permission", new JsonObject { ["sessionId"] = "s1", ["toolCall"] = call, ["options"] = new JsonArray(
                new JsonObject { ["optionId"] = "yes", ["name"] = "Allow", ["kind"] = "allow_once" }, new JsonObject { ["optionId"] = "no", ["name"] = "Reject", ["kind"] = "reject_once" }) });
            outcome = r!["outcome"]!["optionId"]?.GetValue<string>() ?? "cancelled";
            Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "c1", ["status"] = "completed" });
        }
        Say("outcome " + outcome);
        return "end_turn";
    }
    Say("echo: "); Say(text);
    return "end_turn";
}

while (Console.In.ReadLine() is { } line)
{
    var m = (JsonObject)JsonNode.Parse(line)!;
    var id = m["id"]?.DeepClone();
    var p = m["params"] as JsonObject;
    void Reply(JsonNode? result) => Out(new JsonObject { ["id"] = id, ["result"] = result });
    void Fail(int code, string text) => Out(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = text } });
    switch (m["method"]?.GetValue<string>())
    {
        case null: pending[id!.GetValue<long>()].SetResult(m["result"]); break;
        case "initialize":
            Reply(new JsonObject { ["protocolVersion"] = 1, ["agentCapabilities"] = new JsonObject { ["loadSession"] = true }, ["authMethods"] = new JsonArray() });
            break;
        case "session/new": Reply(new JsonObject { ["sessionId"] = "s1", ["modes"] = Modes(), ["models"] = new JsonObject { ["currentModelId"] = "a", ["availableModels"] = new JsonArray(new JsonObject { ["modelId"] = "a", ["name"] = "Model A" }) } }); break;
        case "session/load":
            if (Environment.GetEnvironmentVariable("FAKE_NO_RESUME") == "1") { Fail(-32002, "unknown session"); break; }
            Say("REPLAYED"); Reply(new JsonObject { ["modes"] = Modes() }); break;
        case "session/set_mode": File.WriteAllText(modeFile, p!["modeId"]!.GetValue<string>()); Reply(new JsonObject()); break;
        case "session/cancel": cancel.TrySetResult(); break;
        case "session/prompt":
            _ = Task.Run(async () => Reply(new JsonObject { ["stopReason"] = await Turn(p!["prompt"]![0]!["text"]!.GetValue<string>()) }));
            break;
        case "thread/start" or "thread/resume": Reply(new JsonObject { ["thread"] = new JsonObject { ["id"] = "t1" } }); break;
        case "model/list": Reply(new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = "g", ["model"] = "g", ["displayName"] = "G", ["supportedReasoningEfforts"] = new JsonArray(new JsonObject { ["reasoningEffort"] = "low" }) }) }); break;
        case "account/read": Reply(new JsonObject { ["account"] = new JsonObject { ["type"] = "chatgpt", ["planType"] = "plus" } }); break;
        case "turn/start":
            Reply(new JsonObject { ["turn"] = new JsonObject { ["id"] = "u1" } });
            Notify("turn/started", new JsonObject { ["threadId"] = "t1", ["turn"] = new JsonObject { ["id"] = "u1" } });
            _ = Task.Run(async () =>
            {
                var stop = await Turn(p!["input"]![0]!["text"]!.GetValue<string>());
                Notify("turn/completed", new JsonObject { ["threadId"] = "t1", ["turn"] = new JsonObject { ["id"] = "u1", ["status"] = stop == "cancelled" ? "interrupted" : "completed" } });
            });
            break;
        case "turn/interrupt": Reply(new JsonObject()); cancel.TrySetResult(); break;
        default: if (id is not null) Fail(-32601, "Method not found"); break;
    }
}
