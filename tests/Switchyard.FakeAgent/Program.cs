using System.Text.Json.Nodes;

// Speaks just enough of each protocol to test the drivers over real pipes.
// The prompt text picks the behaviour: "write", "slow", "crash", or anything else to be echoed.
if (args is ["--version"]) { Console.WriteLine("fake 1.0"); return; }
if (args.Contains("-p")) { FakeClaude.Run(args); return; }
var codex = args is ["app-server"];
var vendor = args switch { ["agent", "stdio"] => "grok", ["signed-out"] => "signed-out", ["options"] => "options", _ => "" };
var chosen = new List<string>();
// Shapes as reported for real agents, such as Grok Build 1.0.70. One lists its models as options, with the on-off switch first.
JsonObject Option(string id, string category, string current, params string[] values) => new() { ["id"] = id, ["category"] = category, ["type"] = "select", ["currentValue"] = current, ["options"] = new JsonArray([.. values.Select(v => new JsonObject { ["value"] = v, ["name"] = v })]) };
JsonArray EffortOptions(string model) => model switch
{
    "opus" => new JsonArray(Option("thinking", "thought_level", "true", "false", "true"), Option("effort", "thought_level", "high", "low", "high", "max")),
    "haiku" => new JsonArray(Option("thinking", "thought_level", "true", "false", "true")),
    _ => [],
};
JsonArray SessionOptions(string model) { var all = EffortOptions(model); all.Insert(0, Option("model", "model", model, "default", "haiku", "opus")); return all; }
JsonObject GrokModel(string id, params string[] efforts) => new() { ["modelId"] = id, ["name"] = id.Replace("grok-", "Grok "), ["_meta"] = new JsonObject { ["supportsReasoningEffort"] = true, ["reasoningEffort"] = "high", ["reasoningEfforts"] = new JsonArray([.. efforts.Select(e => new JsonObject { ["id"] = e, ["value"] = e })]) } };
JsonObject GrokModels() => new() { ["currentModelId"] = "grok-4.5", ["availableModels"] = new JsonArray(GrokModel("grok-4.6", "xhigh", "high", "low"), GrokModel("grok-4.5", "high", "low")) };
var pending = new Dictionary<long, TaskCompletionSource<JsonNode?>>();
var cancel = new TaskCompletionSource();
string? steered = null;
var gate = new object();
string[] skills = [];
var turns = 0;
var settings = "";
var told = "";
var extras = "";
var brief = false; // Only asked to write, without the instructions and tools for work on code.
var asks = false;
var reviewer = "";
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
    if (codex) Notify("item/agentMessage/delta", new JsonObject { ["threadId"] = "t1", ["turnId"] = "u1", ["itemId"] = $"m{turns}", ["delta"] = text });
    else Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } });
}

static string TextOf(JsonNode content) => content.AsArray().FirstOrDefault(c => c!["type"]!.GetValue<string>() == "text")?["text"]!.GetValue<string>() ?? $"{content.AsArray().Count} image";

async Task<string> Turn(string text)
{
    if (FakeTools.Parse(text) is { } tool)
    {
        JsonObject Item(string status) => new() { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "mcpToolCall", ["id"] = $"o{turns}", ["server"] = "switchyard", ["tool"] = tool.Tool, ["status"] = status, ["arguments"] = tool.Input.DeepClone() } };
        JsonObject Call(string status) => new() { ["sessionUpdate"] = status == "pending" ? "tool_call" : "tool_call_update", ["toolCallId"] = $"o{turns}", ["title"] = $"{tool.Tool} (switchyard MCP Server)", ["status"] = status };
        if (codex) Notify("item/started", Item("inProgress")); else Update(Call("pending"));
        var call = FakeTools.CallAsync(tool.Tool, tool.Input);
        if (await Task.WhenAny(call, cancel.Task) != call) return "cancelled";
        var (said, failed) = await call;
        if (codex) Notify("item/completed", Item(failed ? "failed" : "completed")); else Update(Call(failed ? "failed" : "completed"));
        Say(said);
        return "end_turn";
    }
    if (!codex && text.EndsWith("form") && !asks) { Say("cannot ask"); return "end_turn"; }
    if (!codex && text == "take back")
    {
        var asked = Ask("elicitation/create", new JsonObject { ["sessionId"] = "s1", ["mode"] = "url", ["message"] = "Sign in", ["elicitationId"] = "e", ["url"] = "https://example.com/x" });
        await Task.Delay(300);
        Notify("$/cancel_request", new JsonObject { ["requestId"] = next - 1 });
        await asked;
        Say("taken back");
        return "end_turn";
    }
    if (text.EndsWith("form"))
    {
        JsonObject Field(string type, string? key = null, JsonNode? value = null) { var f = new JsonObject { ["type"] = type }; if (key is not null) f[key] = value; return f; }
        var r = await Ask(codex ? "mcpServer/elicitation/request" : "elicitation/create", new JsonObject { ["threadId"] = "t1", ["sessionId"] = "s1", ["serverName"] = "tracker", ["mode"] = "form", ["message"] = "Details", ["requestedSchema"] = new JsonObject
        {
            ["type"] = "object", ["required"] = new JsonArray("count", "size"),
            ["properties"] = new JsonObject
            {
                ["count"] = Field("integer"), ["name"] = Field("string"), ["urgent"] = Field("boolean"),
                ["size"] = Field("string", "oneOf", new JsonArray(new JsonObject { ["const"] = "s", ["title"] = "Small" }, new JsonObject { ["const"] = "l", ["title"] = "Large" })),
                ["tags"] = Field("array", "items", Field("string", "enum", new JsonArray("a", "b", "c"))),
            },
        } });
        Say(r!.ToJsonString());
        return "end_turn";
    }
    if (text == "tool approval")
    {
        var r = await Ask("mcpServer/elicitation/request", new JsonObject { ["threadId"] = "t1", ["serverName"] = "tracker", ["mode"] = "form", ["message"] = "Allow it?", ["requestedSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            ["_meta"] = new JsonObject { ["codex_approval_kind"] = "mcp_tool_call", ["persist"] = new JsonArray("session", "always"), ["tool_name"] = "find", ["tool_params"] = new JsonObject { ["q"] = "x" } } });
        Say(r!.ToJsonString());
        return "end_turn";
    }
    if (text.EndsWith("link"))
    {
        var r = await Ask(codex ? "mcpServer/elicitation/request" : "elicitation/create", new JsonObject { ["threadId"] = "t1", ["sessionId"] = "s1", ["serverName"] = "tracker", ["mode"] = "url", ["message"] = "Sign in", ["url"] = "https://example.com/x" });
        Say(r!["action"]!.GetValue<string>());
        return "end_turn";
    }
    if (text.EndsWith("patch"))
    {
        JsonObject Item(string status) => new() { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "fileChange", ["id"] = "f1", ["status"] = status, ["changes"] = new JsonArray(new JsonObject { ["path"] = "a.txt", ["kind"] = new JsonObject { ["type"] = "update" }, ["diff"] = "@@ -1 +1 @@\n-one\n+two" }) } };
        Notify("item/started", Item("inProgress"));
        var r = await Ask("item/fileChange/requestApproval", new JsonObject { ["threadId"] = "t1", ["turnId"] = "u1", ["itemId"] = "f1" });
        Notify("item/completed", Item("completed"));
        Say(r!["decision"]!.GetValue<string>());
        return "end_turn";
    }
    if (text == "picture")
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "a picture" }, new JsonObject { ["type"] = "image", ["data"] = FakeClaude.Picture, ["mimeType"] = "image/png" });
        if (codex) Notify("item/completed", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "mcpToolCall", ["id"] = "p1", ["server"] = "browser", ["tool"] = "shot", ["status"] = "completed", ["result"] = new JsonObject { ["content"] = content } } });
        else for (var i = 0; i < 2; i++) // Told twice, as agents do that repeat all of a call with every change.
            Update(new JsonObject { ["sessionUpdate"] = i == 0 ? "tool_call" : "tool_call_update", ["toolCallId"] = "p1", ["title"] = "Shot", ["status"] = "completed", ["content"] = new JsonArray([.. content.Select(c => new JsonObject { ["type"] = "content", ["content"] = c!.DeepClone() })]) });
        return "end_turn";
    }
    if (text.EndsWith("more access"))
    {
        var r = await Ask("item/permissions/requestApproval", new JsonObject { ["threadId"] = "t1", ["turnId"] = "u1", ["itemId"] = "p1", ["cwd"] = "/", ["reason"] = null, ["permissions"] = new JsonObject
        {
            ["network"] = new JsonObject { ["enabled"] = true },
            ["fileSystem"] = new JsonObject { ["read"] = null, ["write"] = new JsonArray("/data"), ["entries"] = new JsonArray(
                new JsonObject { ["path"] = new JsonObject { ["type"] = "path", ["path"] = "/data" }, ["access"] = "write" },
                new JsonObject { ["path"] = new JsonObject { ["type"] = "special", ["value"] = new JsonObject { ["kind"] = "tmpdir" } }, ["access"] = "read" }) },
        } });
        Say(r!.ToJsonString());
        return "end_turn";
    }
    if (text.EndsWith("subagent"))
    {
        JsonObject Call(string status) => new() { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "collabAgentToolCall", ["id"] = "g1", ["status"] = status, ["prompt"] = "look", ["receiverThreadIds"] = new JsonArray("t2") } };
        Notify("item/started", Call("inProgress"));
        Notify("item/completed", new JsonObject { ["threadId"] = "t2", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "x", ["command"] = "ls" } });
        Notify("item/completed", new JsonObject { ["threadId"] = "t2", ["item"] = new JsonObject { ["type"] = "agentMessage", ["id"] = "y", ["text"] = "Nothing here" } });
        Notify("item/completed", new JsonObject { ["threadId"] = "t3", ["item"] = new JsonObject { ["type"] = "agentMessage", ["id"] = "z", ["text"] = "Not ours" } });
        Notify("item/completed", Call("completed"));
        return "end_turn";
    }
    if (text is "background" or "background done") // As told by Codex 0.180: a command that is still running has no end before that of the turn.
    {
        var done = text != "background";
        Notify(done ? "item/completed" : "item/started", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "b1", ["command"] = "/bin/zsh -lc 'npm run build'", ["commandActions"] = new JsonArray(new JsonObject { ["type"] = "unknown", ["command"] = "npm run build" }), ["status"] = done ? "completed" : "inProgress" } });
        Notify("item/completed", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "subAgentActivity", ["id"] = $"a{turns}", ["kind"] = done ? "completed" : "started", ["agentThreadId"] = "t5", ["agentPath"] = "/root/review_tests" } });
        return "end_turn";
    }
    if (text is "spawn" or "close")
    {
        // The state is the last known one, so a call that closes an agent can still say that it runs.
        void Collab(string tool) => Notify("item/completed", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "collabAgentToolCall", ["id"] = $"{tool}{turns}", ["tool"] = tool, ["status"] = "completed", ["prompt"] = "look", ["receiverThreadIds"] = new JsonArray("t2"), ["agentsStates"] = new JsonObject { ["t2"] = new JsonObject { ["status"] = "running" } } } });
        if (text == "spawn") { Collab("spawnAgent"); return "end_turn"; }
        Notify("turn/completed", new JsonObject { ["threadId"] = "t2", ["turn"] = new JsonObject { ["id"] = "u9", ["status"] = "interrupted" } });
        Collab("wait");
        Collab("closeAgent");
        return "end_turn";
    }
    if (text == "background slow")
    {
        Notify("item/started", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "b1", ["command"] = "npm run build", ["status"] = "inProgress" } });
        await cancel.Task;
        return "cancelled";
    }
    if (text.EndsWith("crash")) { Console.Error.WriteLine("boom from stderr"); Environment.Exit(3); }
    if (text.EndsWith("edit files"))
    {
        File.WriteAllText("a.txt", "agent\n");
        Directory.CreateDirectory("made/deep");
        File.WriteAllText("made/deep/new.txt", "new\n");
        Say("edited");
        return "end_turn";
    }
    if (text.StartsWith("Write a git commit message"))
    {
        if (text.Contains("=== tool.txt"))
        {
            if (codex) Notify("item/started", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "c1", ["command"] = "cat ~/.ssh/config", ["status"] = "inProgress" } });
            else Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "c1", ["title"] = "Read config", ["kind"] = "read", ["status"] = "completed" });
            Say("secret");
            return "end_turn";
        }
        // Asks for something first, as an agent might that ignores the request. Only a refusal gets a message.
        if (!codex && (await Ask("session/request_permission", new JsonObject { ["sessionId"] = "s1", ["toolCall"] = new JsonObject { ["toolCallId"] = "c1", ["title"] = "Look" }, ["options"] = new JsonArray(new JsonObject { ["optionId"] = "yes", ["name"] = "Allow", ["kind"] = "allow_once" }) }))!["outcome"]!["optionId"] is not null) return "refusal";
        Say(codex && !brief ? "It has long instructions" : FakeClaude.CommitMessage(text));
        return "end_turn";
    }
    if (FakeClaude.Written(text) is { } written) { Say(written); return "end_turn"; }
    if (text.StartsWith("$tidy")) { Say(string.Join(" ", skills)); return "end_turn"; }
    if (text.EndsWith("which extras")) { Say(extras.Length > 0 ? extras : "none"); return "end_turn"; }
    if (text.EndsWith("which model")) { Say(string.Join(",", chosen)); return "end_turn"; }
    if (text == "plan" && codex)
    {
        Notify("item/completed", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "plan", ["id"] = $"plan{turns}", ["text"] = "1. Do the thing\n" } });
        return "end_turn";
    }
    if (text.EndsWith("which reviewer"))
    {
        JsonObject Review(string status, string command) => new() { ["threadId"] = "t1", ["review"] = new JsonObject { ["status"] = status, ["rationale"] = "It deletes files." }, ["action"] = new JsonObject { ["type"] = "command", ["command"] = command } };
        if (reviewer == "auto_review") { Notify("item/autoApprovalReview/completed", Review("approved", "ls")); Notify("item/autoApprovalReview/completed", Review("denied", "rm -r x")); }
        Say(reviewer);
        return "end_turn";
    }
    if (text.EndsWith("which instructions")) { Say(told); return "end_turn"; }
    if (text.EndsWith("which mode") || text.StartsWith("Implement the plan.")) { Say(codex ? settings : Mode()); return "end_turn"; }
    if (text.EndsWith("slow")) { Say("working"); await cancel.Task; if (steered is null) return "cancelled"; Say(" steered: " + steered); return "end_turn"; }
    if (text.EndsWith("write"))
    {
        string outcome;
        if (codex)
        {
            Notify("item/started", new JsonObject { ["threadId"] = "t1", ["item"] = new JsonObject { ["type"] = "commandExecution", ["id"] = "c1", ["command"] = "touch x", ["status"] = "inProgress" } });
            var r = await Ask("item/commandExecution/requestApproval", new JsonObject { ["threadId"] = "t1", ["turnId"] = "u1", ["itemId"] = "c1", ["command"] = "touch x", ["proposedExecpolicyAmendment"] = new JsonArray("touch") });
            outcome = r!["decision"] is JsonObject rule ? rule.ToJsonString() : r["decision"]!.GetValue<string>();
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
        case "initialize" when vendor == "signed-out": Fail(-32000, "Authentication required"); break;
        case "initialize" when vendor == "grok":
            Reply(new JsonObject { ["protocolVersion"] = 1, ["authMethods"] = new JsonArray(), ["_meta"] = new JsonObject { ["modelState"] = GrokModels() } });
            break;
        case "initialize":
            asks = p!["clientCapabilities"]?["elicitation"]?["form"] is not null;
            Reply(new JsonObject { ["protocolVersion"] = 1, ["agentCapabilities"] = new JsonObject { ["loadSession"] = true, ["sessionCapabilities"] = new JsonObject { ["list"] = new JsonObject() } }, ["authMethods"] = new JsonArray() });
            break;
        case "session/new" when p!["_meta"] is { } meta && extras.Length == 0:
            extras = meta.ToJsonString();
            goto case "session/new";
        case "session/new" when p!["mcpServers"] is JsonArray { Count: > 0 } given && FakeTools.Server is null:
            FakeTools.Use(given[0], given[0]!["env"]);
            goto case "session/new";
        case "session/new" when vendor == "options": Reply(new JsonObject { ["sessionId"] = "s1", ["configOptions"] = SessionOptions("haiku") }); break;
        case "session/new" when vendor == "grok": Reply(new JsonObject { ["sessionId"] = "s1", ["models"] = GrokModels() }); break;
        case "session/set_config_option":
            chosen.Add($"{p!["configId"]}={p["value"]}");
            Reply(new JsonObject { ["configOptions"] = SessionOptions(p["configId"]!.GetValue<string>() == "model" ? p["value"]!.GetValue<string>() : "opus") });
            break;
        case "session/set_model": chosen.Add($"{p!["modelId"]}{(p["_meta"]?["reasoningEffort"] is { } effort ? $"/{effort}" : "")}"); Reply(new JsonObject()); break;
        case "session/new": Update(new JsonObject { ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = new JsonArray(new JsonObject { ["name"] = "review", ["description"] = "Reviews" }) }); Reply(new JsonObject { ["sessionId"] = "s1", ["modes"] = Modes(), ["models"] = new JsonObject { ["currentModelId"] = "a", ["availableModels"] = new JsonArray(new JsonObject { ["modelId"] = "a", ["name"] = "Model A" }) } }); break;
        case "session/load":
            if (Environment.GetEnvironmentVariable("FAKE_NO_RESUME") == "1") { Fail(-32002, "unknown session"); break; }
            Update(new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "asked before" } });
            Say("REPLAYED"); Reply(new JsonObject { ["modes"] = Modes() }); break;
        case "session/list": Reply(new JsonObject { ["sessions"] = new JsonArray(new JsonObject { ["sessionId"] = p!["cursor"] is null ? "old1" : "old2", ["cwd"] = p["cwd"]!.DeepClone(), ["title"] = p["cursor"] is null ? "Older" : "Newer", ["updatedAt"] = p["cursor"] is null ? "2025-01-01T00:00:00Z" : "2025-02-01T00:00:00Z" }), ["nextCursor"] = p["cursor"] is null ? "2" : null }); break;
        case "thread/list": Reply(new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = "t9", ["preview"] = "Fix it", ["updatedAt"] = 1735689600 }) }); break;
        case "thread/read": Reply(new JsonObject { ["thread"] = new JsonObject { ["id"] = "t9", ["turns"] = new JsonArray(new JsonObject { ["id"] = "u0", ["startedAt"] = 1735689600, ["items"] = new JsonArray(
            new JsonObject { ["type"] = "userMessage", ["id"] = "i1", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Fix it" }) },
            new JsonObject { ["type"] = "commandExecution", ["id"] = "i2", ["command"] = "make", ["status"] = "completed", ["aggregatedOutput"] = "ok" },
            new JsonObject { ["type"] = "agentMessage", ["id"] = "i3", ["text"] = "Fixed" }) }) } }); break;
        case "mcpServerStatus/list": Reply(new JsonObject { ["data"] = new JsonArray(new JsonObject { ["name"] = "docs", ["authStatus"] = "notLoggedIn", ["tools"] = new JsonObject() }, new JsonObject { ["name"] = "db", ["authStatus"] = "unsupported", ["tools"] = new JsonObject { ["query"] = new JsonObject() } }) }); break;
        case "turn/steer": steered = TextOf(p!["input"]!); Reply(new JsonObject { ["turnId"] = p["expectedTurnId"]!.DeepClone() }); cancel.TrySetResult(); break;
        case "session/set_mode": File.WriteAllText(modeFile, p!["modeId"]!.GetValue<string>()); Reply(new JsonObject()); break;
        case "session/cancel": cancel.TrySetResult(); break;
        case "session/prompt":
            _ = Task.Run(async () => Reply(new JsonObject { ["stopReason"] = await Turn(TextOf(p!["prompt"]!)) }));
            break;
        case "thread/start" or "thread/resume": if (p!["config"]?["mcp_servers.switchyard"] is { } own) FakeTools.Use(own, own["env"]); told = p["developerInstructions"]?.GetValue<string>() ?? ""; brief = p["baseInstructions"] is not null && p["config"]?["agents.enabled"]?.GetValue<bool>() == false; reviewer = p["approvalsReviewer"]?.GetValue<string>() ?? ""; Reply(new JsonObject { ["model"] = "h", ["thread"] = new JsonObject { ["id"] = "t1" } }); break;
        case "model/list": Reply(new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = "g", ["model"] = "g", ["displayName"] = "G", ["defaultReasoningEffort"] = "low", ["supportedReasoningEfforts"] = new JsonArray(new JsonObject { ["reasoningEffort"] = "low" }) },
            new JsonObject { ["id"] = "h", ["model"] = "h", ["displayName"] = "H", ["isDefault"] = true, ["defaultReasoningEffort"] = "low", ["supportedReasoningEfforts"] = new JsonArray(new JsonObject { ["reasoningEffort"] = "low" }, new JsonObject { ["reasoningEffort"] = "high" }) }) }); break;
        case "config/read": Reply(new JsonObject { ["config"] = new JsonObject { ["model"] = null, ["developer_instructions"] = "Be brief.", ["model_reasoning_effort"] = "high" } }); break;
        case "skills/list": Reply(new JsonObject { ["data"] = new JsonArray(new JsonObject { ["cwd"] = p!["cwds"]![0]!.DeepClone(), ["errors"] = new JsonArray(), ["skills"] = new JsonArray(
            new JsonObject { ["name"] = "tidy", ["description"] = "Cleans up", ["path"] = "/skills/tidy/SKILL.md", ["enabled"] = true }, new JsonObject { ["name"] = "off", ["path"] = "/skills/off/SKILL.md", ["enabled"] = false }) }) }); break;
        case "thread/compact/start" or "review/start":
            var compact = m["method"]!.GetValue<string>() != "review/start";
            Reply(new JsonObject());
            Notify("turn/started", new JsonObject { ["threadId"] = "t1", ["turn"] = new JsonObject { ["id"] = "u1" } });
            Notify("item/completed", new JsonObject { ["threadId"] = "t1", ["item"] = compact ? new JsonObject { ["type"] = "contextCompaction", ["id"] = "x1" } : new JsonObject { ["type"] = "exitedReviewMode", ["id"] = $"u{next++}", ["review"] = "reviewed " + p!["target"]!.ToJsonString() } });
            Notify("turn/completed", new JsonObject { ["threadId"] = "t1", ["turn"] = new JsonObject { ["id"] = "u1", ["status"] = "completed" } });
            break;
        case "account/read": Reply(new JsonObject { ["account"] = new JsonObject { ["type"] = "chatgpt", ["planType"] = "plus" } }); break;
        case "turn/start":
            turns++;
            settings = $"{p!["collaborationMode"]?["mode"]} {p["approvalPolicy"]} {p["sandboxPolicy"]?["type"]}".Trim();
            skills = [.. p!["input"]!.AsArray().Select(i => i!.ToJsonString())];
            Reply(new JsonObject { ["turn"] = new JsonObject { ["id"] = "u1" } });
            Notify("turn/started", new JsonObject { ["threadId"] = "t1", ["turn"] = new JsonObject { ["id"] = "u1" } });
            _ = Task.Run(async () =>
            {
                var stop = await Turn(TextOf(p!["input"]!));
                Notify("turn/completed", new JsonObject { ["threadId"] = "t1", ["turn"] = new JsonObject { ["id"] = "u1", ["status"] = stop == "cancelled" ? "interrupted" : "completed" } });
            });
            break;
        case "turn/interrupt": Reply(new JsonObject()); cancel.TrySetResult(); break;
        default: if (id is not null) Fail(-32601, "Method not found"); break;
    }
}
