using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchyard.Core.Providers;

/// <summary>Reads the conversations that Claude Code keeps on disk, one file of JSON lines each. Never writes there.</summary>
static partial class ClaudeHistory
{
    const int Most = 50;

    [GeneratedRegex("[^a-zA-Z0-9]")]
    private static partial Regex Special();

    [GeneratedRegex("<system-reminder>.*?</system-reminder>", RegexOptions.Singleline)]
    private static partial Regex Reminder();

    static IEnumerable<string> FoldersFor(string home, string folder)
    {
        List<string> names = [folder];
        // Claude Code goes by the real path, as in /private/tmp for /tmp.
        try { if (OperatingSystem.IsMacOS() && Directory.Exists("/private" + folder)) names.Add("/private" + folder); } catch (IOException) { }
        return names.Select(n => Path.Combine(home, "projects", Special().Replace(n, "-"))).Distinct().Where(Directory.Exists);
    }

    public static IReadOnlyList<PastSession> List(string home, string folder)
    {
        var files = FoldersFor(home, folder).SelectMany(d => new DirectoryInfo(d).EnumerateFiles("*.jsonl")).Where(f => Guid.TryParse(Path.GetFileNameWithoutExtension(f.Name), out _));
        var found = new List<PastSession>();
        foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (found.Count == Most) break;
            try { if (TitleOf(file.FullName) is { } title) found.Add(new PastSession(Path.GetFileNameWithoutExtension(file.Name), title, file.LastWriteTime)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>The name it was given, or else its first message. Null when nothing was said. Looks only at both ends, as files can be very large.</summary>
    static string? TitleOf(string path)
    {
        const int part = 256 * 1024;
        using var file = Open(path);
        string? custom = null, generated = null, first = null;
        void Scan(bool start)
        {
            using var reader = new StreamReader(file, leaveOpen: true);
            if (!start) reader.ReadLine(); // Likely the end of a line.
            for (long read = 0; read < part && reader.ReadLine() is { } line; read += line.Length)
            {
                if (Parse(line) is not { } m) continue;
                custom = m.Str("customTitle") ?? custom;
                generated = m.Str("aiTitle") ?? generated;
                if (start && first is null && m.Str("type") == "user") first = Said(m);
            }
        }
        Scan(true);
        if (file.Length > part)
        {
            file.Position = Math.Max(0, file.Length - part);
            Scan(false);
        }
        return first is null && file.Length <= part ? null : custom ?? generated ?? first ?? "Conversation";
    }

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    static JsonObject? Parse(string line)
    {
        try { return JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; } // Still being written.
    }

    /// <summary>What the user typed in a message, or null when Claude Code wrote it.</summary>
    static string? Said(JsonObject message)
    {
        if (message.Flag("isMeta") || message.Flag("isSidechain") || message.Flag("isCompactSummary")) return null;
        var body = message.Obj("message");
        var text = body.Str("content") ?? string.Join("\n\n", body.Items("content").Where(b => b.Str("type") == "text").Select(b => b.Str("text")));
        text = Reminder().Replace(text, "").Trim();
        if (text.StartsWith("<command-", StringComparison.Ordinal) || text.StartsWith("<bash-", StringComparison.Ordinal))
        {
            string? Part(string tag) => Regex.Match(text, $"<{tag}>(.*?)</{tag}>", RegexOptions.Singleline) is { Success: true } m ? m.Groups[1].Value.Trim() : null;
            if (Part("bash-input") is { Length: > 0 } typed) return $"!{typed}";
            return $"{Part("command-name")} {Part("command-args")}".Trim() is { Length: > 0 } command ? command : null;
        }
        return text.Length == 0 || text.StartsWith("<local-command", StringComparison.Ordinal) || text.StartsWith("<task-notification", StringComparison.Ordinal) || text.StartsWith("[Request interrupted", StringComparison.Ordinal) ? null : text;
    }

    public static void Replay(string home, string folder, string id, Action<AgentEvent> emit)
    {
        var path = FoldersFor(home, folder).Select(d => Path.Combine(d, id + ".jsonl")).FirstOrDefault(File.Exists) ?? throw new AgentException("This conversation is no longer there.");
        var parents = new Dictionary<string, string?>();
        var messages = new Dictionary<string, JsonObject>();
        var results = new Dictionary<string, JsonObject>();
        string? last = null;
        using (var reader = new StreamReader(Open(path)))
            while (reader.ReadLine() is { } line)
            {
                if (Parse(line) is not { } m || m.Str("uuid") is not { } uuid || m.Flag("isSidechain")) continue;
                parents[uuid] = m.Str("parentUuid") ?? m.Str("logicalParentUuid");
                if (m.Str("type") is not ("user" or "assistant")) continue;
                foreach (var result in m.Obj("message").Items("content").Where(b => b.Str("type") == "tool_result")) if (result.Str("tool_use_id") is { } tool) results[tool] = result;
                messages[uuid] = m;
                last = uuid;
            }
        // Going back in a conversation leaves the old branch in the file, so only what leads to the end counts.
        var chain = new List<JsonObject>();
        var seen = new HashSet<string>();
        for (var at = last; at is not null && seen.Add(at); at = parents.GetValueOrDefault(at)) if (messages.TryGetValue(at, out var m)) chain.Add(m);
        chain.Reverse();
        // Claude Code signs the messages that it makes up itself, such as errors, with "<synthetic>".
        if (chain.Select(m => m.Obj("message").Str("model")).LastOrDefault(m => m is { Length: > 0 } && m[0] != '<') is { } model) emit(new ModelUsed(model));
        foreach (var m in chain)
        {
            var uuid = m.Str("uuid")!;
            if (m.Str("type") == "user")
            {
                if (Said(m) is { } said) emit(new UserText(uuid, said, DateTimeOffset.TryParse(m.Str("timestamp"), out var at) ? at : null));
                continue;
            }
            var n = 0;
            foreach (var block in m.Obj("message").Items("content"))
            {
                n++;
                if (block.Str("type") == "text") emit(new TextCompleted($"{uuid}:{n}", block.Str("text") ?? ""));
                if (block.Str("type") != "tool_use" || block.Str("id") is not { } tool || ClaudeTools.IsHidden(block.Str("name"))) continue;
                var result = results.GetValueOrDefault(tool);
                emit(ClaudeTools.Describe(block.Str("name") ?? "Tool", block.Obj("input") ?? []) with
                {
                    ItemId = tool, Output = result is null ? null : ClaudeTools.OutputOf(result), Images = result is null ? [] : ClaudeTools.ImagesOf(result),
                    Status = result is null ? ToolStatus.Cancelled : result.Flag("is_error") ? ToolStatus.Failed : ToolStatus.Completed,
                });
            }
        }
    }
}
