using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class AgentSetupTests
{
    [Theory]
    [InlineData("claude", "Looking\n\n> Run a command\n\nResult:\nNothing here")]
    [InlineData("codex", "> ls\n\nNothing here\n\n")]
    public async Task What_a_subagent_does_is_kept(string provider, string expected)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt("subagent", []));
        await WaitAsync(() => !thread.IsBusy);
        var tool = Assert.Single(thread.Snapshot().Entries, e => e.Kind == EntryKind.Tool).Tool!;
        Assert.Equal((ToolKind.Agent, ToolStatus.Completed, expected), (tool.Kind, tool.Status, tool.Output));
    }

    [Theory]
    [InlineData("claude", "Shell Wait for the build|Subagent Review the tests|Subagent Look for other uses")]
    [InlineData("codex", "Shell npm run build|Subagent review tests")]
    public async Task What_outlasts_a_turn_is_known_until_it_ends(string provider, string expected)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        string Running() => string.Join('|', thread.Background.Select(b => $"{b.Kind} {b.Title}").Order());
        async Task SendAsync(string text) { var before = thread.TurnsEnded; thread.Send(new Prompt(text, [])); await WaitAsync(() => thread.TurnsEnded > before); }
        expected = string.Join('|', expected.Split('|').Order());
        await SendAsync("background");
        Assert.Equal(expected, Running());
        await SendAsync("hello"); // Another turn changes nothing about it.
        Assert.Equal(expected, Running());
        await SendAsync("background done");
        Assert.Equal("", Running());
        await SendAsync("background");
        Assert.NotEqual("", Running());
        await thread.CloseSessionAsync(); // They end with the agent.
        Assert.Equal("", Running());
    }

    [Fact]
    public async Task A_command_of_Codex_goes_on_when_its_turn_is_stopped()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        thread.Send(new Prompt("background slow", []));
        await WaitAsync(() => thread.Snapshot().Entries.Any(e => e.Kind == EntryKind.Tool));
        await thread.StopAsync();
        Assert.Equal("npm run build", Assert.Single(thread.Background).Title);
        thread.Send(new Prompt("background done", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Empty(thread.Background);
    }

    [Fact]
    public async Task A_subagent_of_Codex_that_was_closed_is_not_running()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        thread.Send(new Prompt("spawn", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("look", Assert.Single(thread.Background).Title);
        thread.Send(new Prompt("close", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Empty(thread.Background);
    }

    [Fact]
    public async Task A_subagent_that_the_agent_waits_for_is_running_until_the_turn_is_stopped()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        thread.Send(new Prompt("long subagent", []));
        await WaitAsync(() => thread.Background.Count > 0);
        Assert.Equal(("Look around", BackgroundKind.Subagent), (thread.Background[0].Title, thread.Background[0].Kind));
        await thread.StopAsync();
        Assert.Empty(thread.Background);
    }

    [Theory]
    [InlineData("claude", "run", "always", "\"destination\":\"session\"", "setMode")]
    [InlineData("claude", "run", "here", "\"destination\":\"localSettings\"", "npm test:*")]
    [InlineData("codex", "write", "rule", "acceptWithExecpolicyAmendment", "touch")]
    public async Task Lasting_permissions_reach_the_agent(string provider, string prompt, string choice, string expected, string also)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        thread.Send(new Prompt(prompt, []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        var request = Assert.Single(thread.Snapshot().Requests);
        var picked = Assert.Single(request.Choices, c => c.Id == choice);
        if (choice != "always") Assert.Contains(also, picked.Detail);
        await thread.AnswerAsync(request.Id, new InputAnswer(choice));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Contains(expected, Said(thread));
        Assert.Contains(also, Said(thread));
        if (choice == "here") Assert.DoesNotContain("setMode", Said(thread)); // Only rules are saved.
    }

    [Fact]
    public async Task Servers_are_listed_with_their_state()
    {
        await using var host = new TestHost();
        Assert.Equal([new McpServer("tracker", ServerState.Connected, 1), new McpServer("broken", ServerState.Failed, 0, "exit 1")], await host.Workspace.Catalog.Get("claude").ListServersAsync(host.Project.Path));
        Assert.Equal([new McpServer("docs", ServerState.NeedsSignIn, 0), new McpServer("db", ServerState.Connected, 1)], await host.Workspace.Catalog.Get("codex").ListServersAsync(host.Project.Path));
        Assert.Null(await host.Workspace.Catalog.Get("acp").ListServersAsync(host.Project.Path));
    }

    [Fact]
    public async Task Instruction_files_are_made_but_never_emptied()
    {
        await using var host = new TestHost();
        var file = AgentFiles.For(host.Project.Path).First(f => f.Name == "CLAUDE.md");
        AgentFiles.Create(file);
        Assert.Equal("", await File.ReadAllTextAsync(file.Path));
        await File.WriteAllTextAsync(file.Path, "Be brief.");
        AgentFiles.Create(file);
        Assert.Equal("Be brief.", await File.ReadAllTextAsync(file.Path));
        Assert.DoesNotContain(AgentFiles.For(host.Project.Path), f => f.Name.StartsWith(".claude/"));
    }
}
