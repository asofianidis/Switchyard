using System.Text.Json.Nodes;
using Switchyard.Core;
using Switchyard.Core.Orchestration;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Agents that call other agents: from a fake agent, through the app's own executable, to another fake agent.</summary>
public class CallTests
{
    static TestHost Host()
    {
        var host = new TestHost();
        host.Workspace.OfferTools(Path.Combine(AppContext.BaseDirectory, "Switchyard" + (OperatingSystem.IsWindows() ? ".exe" : "")), []);
        return host;
    }

    static Prompt Call(string tool, JsonObject? input = null) => new($"call {tool} {(input ?? []).ToJsonString()}", []);
    static JsonObject Task(string agent, string task) => new() { ["agent"] = agent, ["task"] = task };

    static async Task<string> DoAsync(ThreadController thread, Prompt prompt)
    {
        thread.Send(prompt);
        await WaitAsync(() => !thread.IsBusy);
        return thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text;
    }

    static ThreadController Child(TestHost host, ThreadController parent) => Assert.Single(host.Workspace.ChildrenOf(parent.Record.Id));
    static ThreadEntry Row(ThreadController parent) => Assert.Single(parent.Snapshot().Entries, e => e.Kind == EntryKind.Tool);

    [Theory]
    [InlineData("claude", "codex")]
    [InlineData("codex", "acp")]
    [InlineData("acp", "claude")]
    [InlineData("claude", "claude")]
    public async Task An_agent_calls_another_and_gets_its_answer(string from, string to)
    {
        await using var host = Host();
        var parent = host.Thread(from, PermissionMode.AutoEdit);
        var answer = await DoAsync(parent, Call("run_agent", Task(to, "hello there")));
        Assert.Contains("done", answer);
        Assert.EndsWith("echo: hello there", answer);

        var child = Child(host, parent);
        Assert.Equal((to, PermissionMode.AutoEdit, "hello there"), (child.Record.ProviderId, child.Record.Mode, child.Record.Title));
        Assert.Equal(parent.WorkingDirectory, child.WorkingDirectory);
        await WaitAsync(() => Row(parent).Tool!.Status != ToolStatus.Running);
        var tool = Row(parent).Tool!; // The agent's own row for the call would only repeat it.
        Assert.Equal((ToolKind.Agent, ToolStatus.Completed, child.Record.Id, "hello there", "echo: hello there"), (tool.Kind, tool.Status, tool.ThreadId, tool.Detail, tool.Output));
    }

    [Fact]
    public async Task An_agent_that_was_called_cannot_call_others()
    {
        await using var host = Host();
        var answer = await DoAsync(host.Thread("codex"), Call("run_agent", Task("claude", "call list_agents {}")));
        Assert.EndsWith("no tools", answer);
    }

    [Fact]
    public async Task Without_the_setting_there_are_no_tools()
    {
        await using var host = Host();
        host.Workspace.Settings.AgentsCallAgents = false;
        var thread = host.Thread("claude");
        Assert.Equal("no tools", await DoAsync(thread, Call("list_agents")));
        host.Workspace.Settings.AgentsCallAgents = true; // Counts from the next message.
        Assert.Contains("codex: Codex", await DoAsync(thread, Call("list_agents")));
    }

    [Fact]
    public async Task What_the_called_agent_needs_is_asked_in_its_thread()
    {
        await using var host = Host();
        var parent = host.Thread("codex");
        parent.Send(Call("run_agent", Task("acp", "write")));
        await WaitAsync(() => host.Workspace.ChildrenOf(parent.Record.Id).Any(c => c.Status == ThreadStatus.NeedsInput));
        await WaitAsync(() => Row(parent).Tool!.NeedsUser);
        Assert.Equal(ThreadStatus.Running, parent.Status);
        var worked = parent.Worked;
        await System.Threading.Tasks.Task.Delay(300);
        Assert.Equal(worked, parent.Worked); // It waits for the user too.
        var child = Child(host, parent);
        await child.AnswerAsync(Assert.Single(child.Snapshot().Requests).Id, new InputAnswer("yes"));
        await WaitAsync(() => !parent.IsBusy);
        Assert.True(parent.Worked > worked);
        Assert.EndsWith("outcome yes", Said(parent));
        await WaitAsync(() => Row(parent).Tool is { NeedsUser: false, Status: ToolStatus.Completed });
    }

    [Fact]
    public async Task Deleting_a_called_agent_that_waits_lets_the_time_of_its_caller_go_on()
    {
        await using var host = Host();
        var parent = host.Thread("codex");
        var input = Task("acp", "write");
        input["background"] = true;
        await DoAsync(parent, Call("run_agent", input));
        await WaitAsync(() => Child(host, parent).Status == ThreadStatus.NeedsInput);
        parent.Send(new Prompt("slow", []));
        await WaitAsync(() => parent.Status == ThreadStatus.Running);
        Assert.Equal(TimeSpan.Zero, parent.Worked);
        await host.Workspace.DeleteThreadAsync(Child(host, parent));
        await WaitAsync(() => parent.Worked > TimeSpan.Zero);
        await parent.StopAsync();
    }

    [Fact]
    public async Task Several_agents_work_side_by_side()
    {
        await using var host = Host();
        var parent = host.Thread("claude");
        foreach (var agent in (string[])["codex", "acp"])
        {
            var input = Task(agent, $"for {agent}");
            input["background"] = true;
            Assert.Contains("has started", await DoAsync(parent, Call("run_agent", input)));
        }
        var ids = new JsonArray([.. host.Workspace.ChildrenOf(parent.Record.Id).Select(c => (JsonNode)c.Record.Id[..8])]);
        var answer = await DoAsync(parent, Call("wait_for_agents", new JsonObject { ["ids"] = ids }));
        Assert.Contains("echo: for codex", answer);
        Assert.Contains("echo: for acp", answer);
        Assert.Equal("None of your agents is working, and you have all their answers.", await DoAsync(parent, Call("wait_for_agents")));
    }

    [Fact]
    public async Task A_call_returns_early_when_the_caller_would_not_wait_longer()
    {
        await using var host = Host();
        host.Workspace.Orchestrator!.Patience = TimeSpan.FromMilliseconds(300);
        var parent = host.Thread("acp");
        var answer = await DoAsync(parent, Call("run_agent", Task("codex", "slow")));
        Assert.Contains("still working", answer);
        Assert.DoesNotContain("done", answer);
        var child = Child(host, parent);
        Assert.True(child.IsBusy);
        Assert.Equal(ToolStatus.Running, Row(parent).Tool!.Status); // Although the turn is over.
        Assert.Contains("was stopped", await DoAsync(parent, Call("stop_agent", new JsonObject { ["id"] = child.Record.Id[..8] })));
        Assert.False(child.IsBusy);
        await WaitAsync(() => Row(parent).Tool!.Status == ToolStatus.Cancelled);
    }

    [Fact]
    public async Task Stopping_a_thread_stops_the_agents_it_called()
    {
        await using var host = Host();
        var parent = host.Thread("codex");
        parent.Send(Call("run_agent", Task("acp", "slow")));
        await WaitAsync(() => host.Workspace.ChildrenOf(parent.Record.Id).Any(c => Said(c) == "working"));
        await parent.StopAsync();
        var child = Child(host, parent);
        await WaitAsync(() => !child.IsBusy);
        Assert.Equal((TurnOutcome.Interrupted, TurnOutcome.Interrupted), (parent.LastOutcome, child.LastOutcome));
    }

    [Fact]
    public async Task A_further_message_keeps_to_the_permissions_of_the_caller()
    {
        await using var host = Host();
        var parent = host.Thread("codex", PermissionMode.FullAccess);
        await DoAsync(parent, Call("run_agent", Task("claude", "first")));
        var child = Child(host, parent);
        Assert.Equal(PermissionMode.FullAccess, child.Record.Mode);
        parent.Configure("codex", null, null, PermissionMode.Ask);
        await DoAsync(parent, Call("message_agent", new JsonObject { ["id"] = child.Record.Id[..8], ["message"] = "second" }));
        Assert.EndsWith("echo: first|echo: second", Said(child));
        Assert.Equal(PermissionMode.Ask, child.Record.Mode);
        Assert.Equal(2, child.Snapshot().Entries.Count(e => e.Kind == EntryKind.User));
    }

    [Fact]
    public async Task Agents_of_another_thread_are_out_of_reach()
    {
        await using var host = Host();
        var first = host.Thread("claude");
        await DoAsync(first, Call("run_agent", Task("codex", "hello")));
        var second = host.Thread("claude");
        Assert.Contains("You have no agent", await DoAsync(second, Call("message_agent", new JsonObject { ["id"] = Child(host, first).Record.Id, ["message"] = "x" })));
        Assert.Equal(("Call another agent", ToolStatus.Failed), (Row(second).Tool!.Title, Row(second).Tool!.Status)); // Failed calls do show.
    }

    [Fact]
    public async Task An_agent_can_get_a_worktree_of_its_own()
    {
        await using var host = Host();
        await host.InitRepoAsync();
        var parent = host.Thread("claude");
        var input = Task("codex", "edit files");
        input["worktree"] = true;
        var answer = await DoAsync(parent, Call("run_agent", input));
        var child = Child(host, parent);
        Assert.NotEqual(parent.WorkingDirectory, child.WorkingDirectory);
        Assert.Contains(child.Record.WorktreePath!, answer);
        Assert.Contains("on the branch switchyard/edit-files", answer);
        Assert.True(File.Exists(Path.Combine(child.WorkingDirectory, "made", "deep", "new.txt")));
        Assert.False(Directory.Exists(Path.Combine(host.Project.Path, "made")));
    }

    [Fact]
    public async Task A_model_can_be_named_loosely_and_a_wrong_one_is_refused()
    {
        await using var host = Host();
        var parent = host.Thread("claude");
        var input = Task("acp", "hello"); // This agent tells its models only in a conversation.
        input["model"] = "model a";
        Assert.EndsWith("echo: hello", await DoAsync(parent, Call("run_agent", input)));
        Assert.Equal("a", Child(host, parent).Record.Model);
        input["model"] = "neon";
        Assert.Contains("no single model that “neon” stands for. Its models are: default (Default), a (Model A)", await DoAsync(parent, Call("run_agent", input)));
        Assert.Contains("There is no agent named gemini", await DoAsync(parent, Call("run_agent", Task("gemini", "hello"))));
        Child(host, parent); // Nothing was started for these.
    }

    [Theory]
    [InlineData("accept", """{"action":"accept","content":{}}""")]
    [InlineData("acceptForSession", """{"action":"accept","content":{},"_meta":{"persist":"session"}}""")]
    [InlineData("decline", """{"action":"decline","content":null}""")]
    public async Task Codex_asks_before_it_uses_a_tool_of_a_server(string choice, string reply)
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        thread.Send(new Prompt("tool approval", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        var request = Assert.Single(thread.Snapshot().Requests);
        Assert.Equal(("tracker: find", """{"q":"x"}"""), (request.Title, request.Detail));
        Assert.Equal(["accept", "acceptForSession", "decline"], request.Choices.Select(c => c.Id));
        await thread.AnswerAsync(request.Id, new InputAnswer(choice));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(reply, Said(thread));
    }

    /// <summary>A call by the agent of a thread, whatever that agent is doing.</summary>
    static Task<string> CallAsync(TestHost host, ThreadController caller, string tool, JsonObject input) =>
        host.Workspace.Orchestrator!.CallAsync(host.Workspace.ToolsFor(caller.Record)!.Environment[ToolBridge.TokenVariable], tool, input, TestContext.Current.CancellationToken);

    static async Task<ThreadController> BusyAsync(TestHost host, string provider)
    {
        var thread = host.Thread(provider);
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        return thread;
    }

    [Fact]
    public async Task A_mode_for_the_next_message_does_not_count_for_a_call_yet()
    {
        await using var host = Host();
        var parent = await BusyAsync(host, "codex");
        parent.Configure("codex", null, null, PermissionMode.FullAccess); // Codex cannot change in the middle of a turn.
        await CallAsync(host, parent, "run_agent", Task("claude", "hello"));
        Assert.Equal(PermissionMode.Ask, Child(host, parent).Record.Mode);
        parent.Configure("codex", null, null, PermissionMode.Plan); // A stricter one does.
        await CallAsync(host, parent, "message_agent", new JsonObject { ["id"] = Child(host, parent).Record.Id, ["message"] = "again" });
        Assert.Equal(PermissionMode.Plan, Child(host, parent).Record.Mode);
    }

    [Fact]
    public async Task Waiting_brings_the_answers_of_agents_that_were_done_already()
    {
        await using var host = Host();
        var parent = await BusyAsync(host, "codex");
        var input = Task("claude", "hello");
        input["background"] = true;
        await CallAsync(host, parent, "run_agent", input);
        await WaitAsync(() => !Child(host, parent).IsBusy);
        Assert.EndsWith("echo: hello", await CallAsync(host, parent, "wait_for_agents", []));
        Assert.StartsWith("None of your agents is working", await CallAsync(host, parent, "wait_for_agents", [])); // Once is enough.
    }

    [Fact]
    public async Task No_agent_starts_for_a_thread_that_was_stopped_meanwhile()
    {
        await using var host = Host();
        var parent = await BusyAsync(host, "codex");
        var input = Task("acp", "hello");
        input["model"] = "a"; // This agent has to be opened first to know that.
        var call = CallAsync(host, parent, "run_agent", input);
        Assert.False(call.IsCompleted);
        await parent.StopAsync();
        Assert.Equal("The user stopped this.", (await Assert.ThrowsAsync<AgentException>(() => call)).Message);
        Assert.Empty(host.Workspace.ChildrenOf(parent.Record.Id));
    }

    [Fact]
    public async Task Messages_count_towards_the_agents_that_can_work_at_once()
    {
        await using var host = Host();
        var parent = await BusyAsync(host, "codex");
        await CallAsync(host, parent, "run_agent", Task("claude", "hello"));
        var first = Child(host, parent);
        var input = Task("claude", "slow");
        input["background"] = true;
        for (var i = 0; i < Orchestrator.MostAtOnce; i++) await CallAsync(host, parent, "run_agent", input);
        var message = new JsonObject { ["id"] = first.Record.Id, ["message"] = "again", ["background"] = true };
        Assert.Contains("working already", (await Assert.ThrowsAsync<AgentException>(() => CallAsync(host, parent, "message_agent", message))).Message);
        Assert.False(first.IsBusy);
    }

    [Fact]
    public async Task A_call_does_not_need_the_user_after_a_restart()
    {
        await using var host = Host();
        var parent = host.Thread("codex");
        parent.Send(Call("run_agent", Task("acp", "write")));
        await WaitAsync(() => parent.Snapshot().Entries.Any(e => e.Tool is { NeedsUser: true }));
        var id = parent.Record.Id;
        await host.ReopenAsync();
        Assert.True(Row(host.Workspace.FindThread(id)!).Tool is { NeedsUser: false, Status: ToolStatus.Cancelled });
    }

    [Fact]
    public async Task A_thread_knows_its_branch_after_its_agent_called_another()
    {
        await using var host = Host();
        await host.InitRepoAsync();
        var parent = host.Thread("claude");
        parent.Send(Call("run_agent", Task("codex", "slow")));
        await WaitAsync(() => host.Workspace.ChildrenOf(parent.Record.Id).Any(c => Said(c) == "working"));
        await ProcessRunner.RunAsync("git", ["checkout", "-b", "mine"], host.Project.Path);
        await Child(host, parent).StopAsync();
        await WaitAsync(() => !parent.IsBusy);
        await WaitAsync(() => parent.Record.Branch == "mine");
    }

    [Fact]
    public async Task The_tools_come_back_when_the_system_cleaned_up_their_socket()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Pipes are no files there.");
        await using var host = Host();
        var thread = host.Thread("claude");
        Assert.Contains("codex: Codex", await DoAsync(thread, Call("list_agents")));
        File.Delete(host.Workspace.ToolsFor(thread.Record)!.Arguments[^1]);
        Assert.Contains("codex: Codex", await DoAsync(thread, Call("list_agents")));
    }

    [Theory]
    [InlineData("mcp__switchyard__run_agent", true)]
    [InlineData("switchyard: wait_for_agents", true)]
    [InlineData("run_agent (switchyard MCP Server)", true)]
    [InlineData("rm -rf build # switchyard run_agent", false)]
    [InlineData("grep -r run_agent src/Switchyard.Core", false)]
    [InlineData("Search the web for switchyard: run_agent", false)]
    [InlineData("mcp__switchyard__run_agent\nrm -rf build", false)]
    public void Only_the_name_of_a_tool_means_the_tool(string title, bool own) => Assert.Equal(own, AgentTools.IsOwn(title));

    [Fact]
    public void Names_of_models_are_matched()
    {
        ModelOption[] models = [new("default", "Default", [], "GPT-5.6 Sol"), new("gpt-5.6-sol", "GPT-5.6 Sol", []), new("gpt-5.6-astra", "GPT-5.6 Astra", []), new("gpt-5.5-astra", "GPT-5.5 Astra", [], Older: true), new("gpt-5.6-astra-mini", "GPT-5.6 Astra Mini", [])];
        Assert.Equal("gpt-5.6-sol", Orchestrator.Match(models, "sol"));
        Assert.Equal("gpt-5.6-sol", Orchestrator.Match(models, "GPT 5.6 Sol"));
        Assert.Equal("gpt-5.5-astra", Orchestrator.Match(models, "5.5 astra"));
        Assert.Equal("default", Orchestrator.Match(models, "default"));
        Assert.Null(Orchestrator.Match(models, "gpt")); // Could be any of them.
        Assert.Null(Orchestrator.Match(models, "neon"));
        Assert.Null(Orchestrator.Match(models, " "));
    }

    [Fact]
    public async Task Threads_of_called_agents_stay_linked_and_go_with_their_caller()
    {
        await using var host = Host();
        await host.InitRepoAsync();
        var parent = host.Thread("claude", worktree: true);
        await DoAsync(parent, Call("run_agent", Task("codex", "hello")));
        var id = parent.Record.Id;
        await host.ReopenAsync();
        parent = host.Workspace.FindThread(id)!;
        var child = Child(host, parent);
        Assert.Equal(parent.Record.WorktreePath, child.Record.WorktreePath);
        Assert.False(host.Workspace.CanRemoveWorktree(child.Record)); // The caller works there.
        Assert.True(host.Workspace.CanRemoveWorktree(parent.Record));
        await host.Workspace.DeleteThreadAsync(parent);
        Assert.Empty(host.Workspace.Threads);
    }

    [Fact]
    public async Task Only_threads_get_an_answer_from_the_tools()
    {
        await using var host = Host();
        var thread = host.Thread("claude");
        var tools = host.Workspace.ToolsFor(thread.Record)!;
        Assert.Same(tools, host.Workspace.ToolsFor(thread.Record)); // Another one would restart the agent.
        async Task<string> AskAsync(string token) => (await ProcessRunner.RunAsync(tools.Command, tools.Arguments, extraEnv: new Dictionary<string, string>(tools.Environment) { [ToolBridge.TokenVariable] = token },
            input: """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""" + "\n", timeout: TimeSpan.FromSeconds(20))).Output;
        Assert.Equal("", await AskAsync("guess"));
        await host.Workspace.DeleteThreadAsync(thread);
        Assert.Equal("", await AskAsync(tools.Environment[ToolBridge.TokenVariable]));
    }
}
