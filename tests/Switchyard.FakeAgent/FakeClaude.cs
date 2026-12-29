using System.Text.Json.Nodes;

/// <summary>Speaks enough of Claude Code's streaming JSON to test its driver. The prompt text picks the behaviour.</summary>
static class FakeClaude
{
    /// <summary>A small orange PNG.</summary>
    public const string Picture = "iVBORw0KGgoAAAANSUhEUgAAAEAAAAAoCAIAAADBrGu+AAAAPUlEQVR42u3PQQkAAAgEsGtpFLPaxgw+hcEKLNP1WgQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQELhZEcIbxuEz/ZgAAAABJRU5ErkJggg==";

    static void Out(JsonObject m) { Console.Out.WriteLine(m.ToJsonString()); Console.Out.Flush(); }
    static void Assistant(JsonObject block) => Out(new JsonObject { ["type"] = "assistant", ["message"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["content"] = new JsonArray(block) } });
    static void Say(string text) => Assistant(new JsonObject { ["type"] = "text", ["text"] = text });
    static void Use(string id, string tool, JsonObject input) => Assistant(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = tool, ["input"] = input });
    static void Done(string id, string text, JsonObject? structured = null) => Out(new JsonObject
    {
        ["type"] = "user", ["tool_use_result"] = structured,
        ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = text }) },
    });
    static void Result(bool failed = false) => Out(new JsonObject { ["type"] = "result", ["subtype"] = failed ? "error" : "success", ["is_error"] = failed, ["result"] = failed ? "limit reached" : "" });
    static void Ask(string tool, JsonObject input) => Out(new JsonObject { ["type"] = "control_request", ["request_id"] = tool, ["request"] = new JsonObject { ["subtype"] = "can_use_tool", ["tool_name"] = tool, ["input"] = input } });

    static void Elicit(JsonObject request)
    {
        (request["subtype"], request["mcp_server_name"], request["message"]) = ("elicitation", "tracker", "Details");
        Out(new JsonObject { ["type"] = "control_request", ["request_id"] = Guid.NewGuid().ToString(), ["request"] = request });
    }

    /// <summary>Names the files whose diffs it was given, in the code block that models like to add.</summary>
    public static string CommitMessage(string question) => $"```\nChange {string.Join(" and ", question.Split('\n').Where(l => l.StartsWith("=== ")).Select(l => l[4..]))}\n\nWith a body.\n```";

    /// <summary>A title or a pull request, naming what it was given. Null for any other message.</summary>
    public static string? Written(string question)
    {
        if ((question.StartsWith("Write a title for a conversation") || question.StartsWith("Write a name for the git branch")) && question.ReplaceLineEndings("\n").Split('\n').FirstOrDefault(l => l.StartsWith("hang: ")) is { } hang)
        {
            File.WriteAllText(hang[6..], Environment.ProcessId.ToString());
            Thread.Sleep(60_000); // Does not notice that its input was closed.
        }
        if (question.StartsWith("Write the title and the description") && question.Contains("=== slow.txt")) Thread.Sleep(1500);
        if (question.StartsWith("Write a name for the git branch")) return question.Contains("no name please") ? "I am sorry, but I cannot think of any name for this" : "`feature/Written-name`";
        if (question.StartsWith("Write a name for a new git branch"))
        {
            if (question.Contains("=== slow.txt")) Thread.Sleep(1500);
            return question.Contains("=== unnamed.txt") ? "I cannot tell" : $"`{(question.Contains("=== bug.txt") ? "fix" : "feat")}/Change {string.Join(" ", question.Split('\n').Where(l => l.StartsWith("=== ")).Select(l => l[4..]))}`";
        }
        return question.StartsWith("Write a title for a conversation") ? question.Contains("no title please") ? "" : "Written title"
        : question.StartsWith("Write the title and the description of a pull request") ? $"# Change {string.Join(" and ", question.Split('\n').Where(l => l.StartsWith("=== ")).Select(l => l[4..]))}{(question.Contains("=== short.txt") ? "" : "\n\nWith a description.")}"
        : null;
    }

    static JsonNode? Settings() => Path.Combine(".claude", "settings.json") is var path && File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;

    static JsonArray Models()
    {
        static JsonObject Model(string value, string resolved, string name, string about, bool older = false) => new()
        {
            ["value"] = value, ["resolvedModel"] = resolved, ["displayName"] = name, ["description"] = about, ["overflow"] = older,
            ["supportedEffortLevels"] = new JsonArray("low", "medium", "high", "xhigh", "max"),
        };
        return
        [
            Model("default", "claude-opus-5-6", "Default (recommended)", "Opus 5.6 · For complex work and everyday tasks"),
            Model("opus", "claude-opus-5-6", "Opus 5.6", "For complex work and everyday tasks"),
            Model("sonnet", "claude-sonnet-5-6", "Sonnet", "Most efficient for simpler tasks"), // Not every version says which one.
            Model("claude-opus-5-5", "claude-opus-5-5", "Opus 5.5", "For complex work and everyday tasks", true),
            Model("claude-opus-4-6", "claude-opus-4-6", "Opus 4.6", "For complex work and everyday tasks", true),
        ];
    }

    public static void Run(string[] args)
    {
        // As in the real one, this option wins over the mode.
        var started = args.Contains("--dangerously-skip-permissions") ? "bypassPermissions" : args[Array.IndexOf(args, "--permission-mode") + 1];
        var mode = started;
        if (Array.IndexOf(args, "--mcp-config") is >= 0 and var config && JsonNode.Parse(args[config + 1])!["mcpServers"]!["switchyard"] is { } own) FakeTools.Use(own, own["env"]);
        var old = args[Array.IndexOf(args, "--model") + 1] == "claude-opus-4-6"; // Stands for a model without auto mode.
        while (Console.In.ReadLine() is { } line)
        {
            var m = (JsonObject)JsonNode.Parse(line)!;
            switch (m["type"]!.GetValue<string>())
            {
                case "control_request":
                    var request = m["request"]!;
                    var wanted = request["mode"]?.GetValue<string>();
                    var refused = (wanted == "bypassPermissions" && started != wanted) || (wanted == "auto" && old);
                    if (wanted is not null && !refused) mode = wanted;
                    Out(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = refused ? "error" : "success", ["request_id"] = m["request_id"]!.DeepClone(), ["error"] = refused ? "refused" : null, ["response"] = new JsonObject { ["title"] = request["description"] is { } about ? "About " + about.GetValue<string>().Length : null, ["models"] = Models(), ["effective"] = Settings(), ["commands"] = new JsonArray(new JsonObject { ["name"] = "compact", ["description"] = "Shortens" }), ["mcpServers"] = new JsonArray(new JsonObject { ["name"] = "tracker", ["status"] = "connected", ["tools"] = new JsonArray(new JsonObject { ["name"] = "find" }) }, new JsonObject { ["name"] = "broken", ["status"] = "failed", ["error"] = "exit 1" }) } } });
                    if (wanted is not null && !refused) Say("now " + mode);
                    if (request["subtype"]!.GetValue<string>() == "interrupt") Result();
                    break;
                case "control_response":
                    var answer = m["response"]!["response"]!;
                    if (answer["updatedPermissions"]?[0]?["mode"] is { } next) mode = next.GetValue<string>();
                    if (answer["updatedPermissions"]?.AsArray().Any(u => u!["rules"] is not null) == true) { Say(answer["updatedPermissions"]!.ToJsonString()); Result(); break; }
                    if (answer["action"] is not null) { Say(answer.ToJsonString()); Result(); break; }
                    Done("c1", "answered");
                    if (answer["message"] is { } told) Say(told.GetValue<string>());
                    Result();
                    break;
                case "user":
                    Out(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["session_id"] = "s1", ["permissionMode"] = mode });
                    if (mode == "auto" && old) Out(new JsonObject { ["type"] = "system", ["subtype"] = "status", ["status"] = null, ["permissionMode"] = mode = "default" });
                    var plan = new JsonObject { ["plan"] = "1. Do the thing" };
                    var questions = new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["question"] = "Which?", ["options"] = new JsonArray(new JsonObject { ["label"] = "A" }) }) };
                    switch (m["message"]!["content"]!.AsArray()[^1]!["text"]?.GetValue<string>() ?? "image only")
                    {
                        case "plan": Use("c1", "ExitPlanMode", plan); Ask("ExitPlanMode", (JsonObject)plan.DeepClone()); break;
                        case "question": Use("c1", "AskUserQuestion", questions); Ask("AskUserQuestion", (JsonObject)questions.DeepClone()); break;
                        case "picture":
                            Use("p1", "Read", new JsonObject { ["file_path"] = "shot.png" });
                            Out(new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "p1", ["content"] = new JsonArray(
                                new JsonObject { ["type"] = "text", ["text"] = "a picture" },
                                new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/png", ["data"] = Picture } }) }) } });
                            Result();
                            break;
                        case "tasks":
                            foreach (var id in (string[])["1", "2"])
                            {
                                Use("t" + id, "TaskCreate", new JsonObject { ["subject"] = "step " + id });
                                Done("t" + id, "created", new JsonObject { ["task"] = new JsonObject { ["id"] = id, ["subject"] = "step " + id } });
                            }
                            Use("t3", "TaskUpdate", new JsonObject { ["taskId"] = "1", ["status"] = "completed" });
                            Done("t3", "updated", new JsonObject { ["success"] = true, ["taskId"] = "1" });
                            Result();
                            break;
                        case "run":
                            Out(new JsonObject { ["type"] = "control_request", ["request_id"] = "r1", ["request"] = new JsonObject { ["subtype"] = "can_use_tool", ["tool_name"] = "Bash", ["input"] = new JsonObject { ["command"] = "npm test" }, ["permission_suggestions"] = new JsonArray(
                                new JsonObject { ["type"] = "setMode", ["mode"] = "acceptEdits", ["destination"] = "session" },
                                new JsonObject { ["type"] = "addRules", ["behavior"] = "allow", ["destination"] = "localSettings", ["rules"] = new JsonArray(new JsonObject { ["toolName"] = "Bash", ["ruleContent"] = "npm test:*" }) }) } });
                            break;
                        case "subagent":
                            Use("g1", "Task", new JsonObject { ["description"] = "Look around", ["prompt"] = "look" });
                            Out(new JsonObject { ["type"] = "assistant", ["parent_tool_use_id"] = "g1", ["message"] = new JsonObject { ["id"] = "sub", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Looking" }, new JsonObject { ["type"] = "tool_use", ["id"] = "g2", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "ls" } }) } });
                            Done("g1", "Nothing here");
                            Result();
                            break;
                        case "background" or "background done":
                            JsonObject Task(string id, string type, string about) => new() { ["task_id"] = id, ["task_type"] = type, ["description"] = about, ["start_time"] = DateTimeOffset.UtcNow.AddSeconds(-75).ToUnixTimeMilliseconds() };
                            var all = m["message"]!["content"]!.AsArray()[^1]!["text"]!.GetValue<string>() == "background";
                            Out(new JsonObject { ["type"] = "system", ["subtype"] = "background_tasks_changed", ["tasks"] = all ? new JsonArray(Task("b1", "local_bash", "Wait for the build"), Task("a1", "local_agent", "Review the tests"), Task("a2", "local_agent", "Look for other uses"), Ambient()) : new JsonArray(Ambient()) });
                            JsonObject Ambient() { var own = Task("w1", "local_bash", "Watch for updates"); own["ambient"] = true; return own; }
                            Result();
                            break;
                        case "long subagent": Use("g1", "Task", new JsonObject { ["description"] = "Look around", ["prompt"] = "look" }); break;
                        case "form": Elicit(new JsonObject { ["mode"] = "form", ["requested_schema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["count"] = new JsonObject { ["type"] = "integer" } }, ["required"] = new JsonArray("count") } }); break;
                        case "link": Elicit(new JsonObject { ["mode"] = "url", ["url"] = "https://example.com/x", ["elicitation_id"] = "e" }); break;
                        case "bad link": Elicit(new JsonObject { ["mode"] = "url", ["url"] = "file:///etc/hosts", ["elicitation_id"] = "e" }); break;
                        case "slow": Say("working"); break;
                        case "wake later": // Background work starts a turn that nobody asked for.
                            Result();
                            Thread.Sleep(1500);
                            Out(new JsonObject { ["type"] = "stream_event", ["event"] = new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = "woken" } } });
                            Say("woken");
                            Result();
                            break;
                        case "fail later": Say("working"); Thread.Sleep(500); Result(failed: true); break;
                        case "which account": Say(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? "the usual one"); Result(); break;
                        case "which cloud": Say(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK") is "1" ? "Bedrock" : "the plan"); Result(); break;
                        case "which mode": Say(mode); Result(); break;
                        case "which model": Say(Array.IndexOf(args, "--model") is >= 0 and var at ? args[at + 1] : "from the user's settings"); Result(); break;
                        case var q when FakeTools.Parse(q) is { } tool:
                            var call = Guid.NewGuid().ToString();
                            Use(call, "mcp__switchyard__" + tool.Tool, tool.Input);
                            var (text, failed) = FakeTools.CallAsync(tool.Tool, tool.Input).GetAwaiter().GetResult();
                            Out(new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = call, ["content"] = text, ["is_error"] = failed }) } });
                            Say(text);
                            Result();
                            break;
                        case var q when q.StartsWith("Write a git commit message"):
                            if (q.Contains("=== fail.txt")) { Result(failed: true); break; }
                            if (q.Contains("=== effort.txt")) { Say("Effort " + args[Array.IndexOf(args, "--effort") + 1]); Result(); break; }
                            if (q.Contains("=== slow.txt")) Thread.Sleep(1500);
                            Say(args.Contains("--no-session-persistence") && args[Array.IndexOf(args, "--tools") + 1] == "" && args.Contains("--system-prompt") ? CommitMessage(q) : "It has tools or long instructions");
                            Result();
                            break;
                        case var q when Written(q) is { } written: Say(written); Result(); break;
                        case var other: Say("echo: " + other); Result(); break;
                    }
                    break;
            }
        }
    }
}
