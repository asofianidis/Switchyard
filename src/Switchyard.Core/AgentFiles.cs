namespace Switchyard.Core;

public sealed record AgentFile(string Name, string Purpose, string Path);

/// <summary>The files in which the user tells agents how to work.</summary>
public static class AgentFiles
{
    public static IReadOnlyList<AgentFile> For(string project, IEnumerable<ProviderInstance>? instances = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claude = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } c ? c : Path.Combine(home, ".claude");
        var codex = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".codex");
        List<AgentFile> files =
        [
            new("AGENTS.md", "This project, for Codex and most other agents", Path.Combine(project, "AGENTS.md")),
            new("CLAUDE.md", "This project, for Claude", Path.Combine(project, "CLAUDE.md")),
            new("CLAUDE.local.md", "This project, for Claude, and only for you. Keep it out of git", Path.Combine(project, "CLAUDE.local.md")),
            new("~/.claude/CLAUDE.md", "All your projects, for Claude", Path.Combine(claude, "CLAUDE.md")),
            new("~/.codex/AGENTS.md", "All your projects, for Codex", Path.Combine(codex, "AGENTS.md")),
        ];
        foreach (var instance in instances ?? [])
            if (instance.Folder is { } folder && instance.ProviderId is "claude" or "codex" && (instance.ProviderId == "claude" ? "CLAUDE.md" : "AGENTS.md") is var name)
                files.Add(new($"{ProviderInstance.Short(folder)}/{name}", $"All your projects, for {instance.Name}", Path.Combine(folder, name)));
        // Not offered before there are any, because an empty one is not valid.
        AgentFile[] rules =
        [
            new(".claude/settings.local.json", "What Claude may always do in this project", Path.Combine(project, ".claude", "settings.local.json")),
            new("~/.codex/rules/default.rules", "What Codex may always do", Path.Combine(codex, "rules", "default.rules")),
        ];
        return [.. files, .. rules.Where(r => File.Exists(r.Path))];
    }

    /// <summary>Makes the file if there is none. Never changes one that is there.</summary>
    public static void Create(AgentFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
        try { new FileStream(file.Path, FileMode.CreateNew).Dispose(); }
        catch (IOException) when (File.Exists(file.Path)) { }
    }
}
