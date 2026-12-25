using Switchyard.Core.Providers;
using System.Globalization;
using System.Text;

namespace Switchyard.Core.Threads;

/// <summary>A conversation as a Markdown document. Names what the agent did, but leaves out output, which can hold secrets.</summary>
public static class Transcript
{
    /// <param name="agent">Who has it now. Earlier parts are under the names of those who had it then.</param>
    public static string ToMarkdown(string title, string agent, IReadOnlyList<ThreadEntry> entries)
    {
        agent = entries.FirstOrDefault(e => e.Switch is not null)?.Switch!.From ?? agent;
        var text = new StringBuilder($"# {title.ReplaceLineEndings(" ")}\n");
        var speaker = EntryKind.Notice;
        foreach (var entry in entries)
        {
            var from = entry.Kind == EntryKind.User ? EntryKind.User : EntryKind.Assistant;
            if (from != speaker || from == EntryKind.User)
                text.Append(CultureInfo.InvariantCulture, $"\n## {(from == EntryKind.User ? $"You, {entry.At.LocalDateTime:yyyy-MM-dd HH:mm}" : agent)}\n");
            speaker = from;
            var part = entry.Kind switch
            {
                EntryKind.User when entry.Images is { Count: > 0 } images => $"{entry.Text}\n\n({Prompt.Describe(images)} attached)".Trim(),
                EntryKind.User or EntryKind.Assistant => entry.Text.Trim(),
                EntryKind.Tool when entry.Tool is { } tool => $"- {tool.Title.ReplaceLineEndings(" ")}{(tool.Detail is { Length: > 0 } detail ? $": {Code(detail)}" : "")}{(tool.Status == ToolStatus.Failed ? " (failed)" : "")}",
                EntryKind.Plan when entry.Plan is { } plan => string.Join('\n', plan.Select(s => $"- [{(s.Status == StepStatus.Completed ? "x" : " ")}] {s.Text.ReplaceLineEndings(" ")}")),
                EntryKind.Notice or EntryKind.Error => $"> {entry.Text.Trim().ReplaceLineEndings("\n> ")}",
                _ => "", // Reasoning is a by-product.
            };
            if (part.Length > 0) text.Append('\n').Append(part).Append('\n');
            if (entry.Switch is { Pending: false } change) agent = change.To;
        }
        return text.ToString();
    }

    static string Code(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        if (line.Length > 300) line = line[..300] + "…";
        var fence = "`";
        while (line.Contains(fence, StringComparison.Ordinal)) fence += "`";
        return fence.Length == 1 ? $"`{line}`" : $"{fence} {line} {fence}";
    }
}
