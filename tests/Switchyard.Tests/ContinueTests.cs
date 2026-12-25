using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class ContinueTests
{
    [Theory]
    [InlineData("codex", "working steered: over here")]
    [InlineData("claude", "working|echo: over here")]
    [InlineData("acp", "working|echo: over here")] // Stopped first.
    public async Task A_queued_message_can_be_sent_now(string provider, string expected)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        var (later, now) = (new Prompt("last", []), new Prompt("over here", []));
        thread.Send(later);
        thread.Send(now);
        await thread.SendNowAsync(now);
        await WaitAsync(() => !thread.IsBusy);
        Assert.StartsWith(expected, Said(thread));
        Assert.EndsWith("echo: last", Said(thread));
        Assert.Equal(["slow", "over here", "last"], thread.Snapshot().Entries.Where(e => e.Kind == EntryKind.User).Select(e => e.Text));
        Assert.Equal(provider == "acp", thread.Snapshot().Entries.Any(e => e.Text == "Stopped."));
        await thread.SendNowAsync(now); // No longer there: nothing happens.
        Assert.False(thread.IsBusy);
    }

    [Theory, InlineData("codex", "Fix it", "Fixed"), InlineData("acp", "asked before", "REPLAYED")]
    public async Task Conversations_from_elsewhere_go_on_here(string provider, string asked, string answered)
    {
        await using var host = new TestHost();
        var sessions = await host.Workspace.ListSessionsAsync(host.Project, provider);
        Assert.Equal(provider == "acp" ? ["Newer", "Older"] : ["Fix it"], sessions.Select(s => s.Title));
        var thread = await host.Workspace.ContinueSessionAsync(host.Project, provider, sessions[0], PermissionMode.Ask);
        Assert.Equal(sessions[0].Title, thread.Record.Title);
        Assert.Equal(sessions[0].Id, thread.Record.NativeSessionId);
        var entries = thread.Snapshot().Entries;
        Assert.Equal((EntryKind.User, asked), (entries[0].Kind, entries[0].Text));
        Assert.Equal(answered, Said(thread));
        Assert.DoesNotContain(entries, e => e.Streaming);
        if (provider == "codex") Assert.Equal("make", Assert.Single(entries, e => e.Kind == EntryKind.Tool).Tool!.Detail);
        Assert.DoesNotContain(await host.Workspace.ListSessionsAsync(host.Project, provider), s => s.Id == sessions[0].Id);
        thread.Send(new Prompt("more", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal($"{answered}|echo: more", Said(thread)); // Resumed, without the transcript in front of it.
    }

    [Fact]
    public void Claude_conversations_are_read_from_disk()
    {
        var home = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try
        {
            const string id = "11111111-2222-3333-4444-555555555555";
            var folder = Directory.CreateDirectory(Path.Combine(home, "projects", "-work-my-app")).FullName;
            File.WriteAllLines(Path.Combine(folder, id + ".jsonl"),
            [
                """{"type":"mode","mode":"normal"}""",
                """{"type":"user","uuid":"m","isMeta":true,"message":{"content":"caveat"}}""",
                """{"type":"user","uuid":"a","parentUuid":"m","timestamp":"2025-01-01T10:00:00Z","message":{"content":"First <system-reminder>secret</system-reminder>"}}""",
                """{"type":"assistant","uuid":"x","parentUuid":"a","message":{"model":"claude-sonnet-5-6","content":[{"type":"text","text":"Abandoned"}]}}""",
                """{"type":"attachment","uuid":"h","parentUuid":"a"}""",
                """{"type":"assistant","uuid":"b","parentUuid":"h","message":{"model":"claude-haiku-5-5","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"ls"}}]}}""",
                """{"type":"user","uuid":"c","parentUuid":"b","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"a.txt"}]}}""",
                """{"type":"assistant","uuid":"s","parentUuid":"b","isSidechain":true,"message":{"content":[{"type":"text","text":"Subagent"}]}}""",
                """{"type":"assistant","uuid":"d","parentUuid":"c","message":{"model":"<synthetic>","content":[{"type":"text","text":"Done"}]}}""",
                """{"type":"system","subtype":"compact_boundary","uuid":"e","parentUuid":null,"logicalParentUuid":"d"}""",
                """{"type":"user","uuid":"f","parentUuid":"e","isCompactSummary":true,"message":{"content":"Summary"}}""",
                """{"type":"user","uuid":"g","parentUuid":"f","message":{"content":"<command-name>/review</command-name><command-args>all</command-args>"}}""",
                """{"type":"user","uuid":"i","parentUuid":"g","message":{"content":"<bash-input>ls</bash-input>"}}""",
                """{"type":"user","uuid":"j","parentUuid":"i","message":{"content":"<bash-stdout>a.txt</bash-stdout><bash-stderr></bash-stderr>"}}""",
                """{"type":"ai-title","aiTitle":"A better name"}""",
                """{"type":"assist""",
            ]);
            File.WriteAllText(Path.Combine(folder, Guid.NewGuid() + ".jsonl"), """{"type":"mode"}""" + "\n"); // Nothing was said.
            File.WriteAllText(Path.Combine(folder, "agent-1.jsonl"), """{"type":"user","uuid":"a","message":{"content":"x"}}""" + "\n");
            var session = Assert.Single(ClaudeHistory.List(home, "/work/my app"));
            Assert.Equal((id, "A better name"), (session.Id, session.Title));

            var events = new List<AgentEvent>();
            ClaudeHistory.Replay(home, "/work/my app", id, events.Add);
            Assert.Equal("claude-haiku-5-5", Assert.Single(events.OfType<ModelUsed>()).Model); // Not from the abandoned branch, nor made up.
            events.RemoveAll(e => e is ModelUsed);
            Assert.Equal(["First", "ls=a.txt", "Done", "/review all", "!ls"], events.Select(e => e switch { UserText u => u.Text, TextCompleted t => t.Text, ToolUpdated t => $"{t.Detail}={t.Output}", _ => "?" }));
            Assert.Throws<AgentException>(() => ClaudeHistory.Replay(home, "/work/my app", "none", events.Add));
        }
        finally { Directory.Delete(home, true); }
    }
}
