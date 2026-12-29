using System.Text.Json.Nodes;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Agents that speak ACP tell their models before the first message, and take what was chosen.</summary>
public class ModelListTests
{
    static Workspace Open(TestHost host)
    {
        var settings = new AppSettings();
        settings.For("grok").ExecutablePath = FakeAgent;
        return new Workspace(new AppStore(Path.Combine(host.Root, "vendors")), new ProviderCatalog(
            [.. new ProviderCatalog(settings).Drivers, new AcpDriver(new DriverInfo("options", "Options", "", ""), new AcpLaunch([FakeAgent], ["options"], null, []), settings)]));
    }

    static string[] Models(Workspace workspace, string agent) => [.. workspace.GetModels(agent).Select(m => $"{m.Id}|{m.Name}|{string.Join(",", m.Efforts)}|{m.DefaultEffort}")];

    static readonly string[] Options = ["default|default|false,true|true", "haiku|haiku|false,true|true", "opus|opus|false,true|true"]; // It only tells the levels of the model in use.
    static readonly string[] Grok = ["default|Default|low,high|high", "grok-4.6|Grok 4.6|low,high,xhigh|high", "grok-4.5|Grok 4.5|low,high|high"];

    [Fact]
    public async Task Models_are_known_before_a_conversation()
    {
        await using var host = new TestHost();
        await using var workspace = Open(host);
        await workspace.ProbeAsync("grok");
        Assert.Equal(Grok, Models(workspace, "grok"));
    }

    [Theory]
    [InlineData("options", "opus", "max", "model=opus,effort=max")]
    [InlineData("options", null, null, "model=default")] // It would go on with the last model.
    [InlineData("options", "haiku", null, "")]
    [InlineData("options", "haiku", "false", "thinking=false")]
    [InlineData("grok", "grok-4.6", "xhigh", "grok-4.6,grok-4.6/xhigh")]
    [InlineData("grok", null, "low", "grok-4.5/low")]
    [InlineData("grok", "grok-4.5", "xhigh", "")] // Not a level of this model.
    public async Task The_chosen_model_and_effort_reach_the_agent(string agent, string? model, string? effort, string expected)
    {
        await using var host = new TestHost();
        await using var workspace = Open(host);
        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, agent, model, effort, PermissionMode.Ask, false);
        thread.Send(new Prompt("which model", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(expected, Said(thread));
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind == EntryKind.Error);
        Assert.Equal(agent == "options" ? Options : Grok, Models(workspace, agent)); // The conversation does not replace them with less.
    }

    [Fact]
    public async Task A_missing_list_is_no_problem_but_a_missing_sign_in_shows()
    {
        async Task<ProviderStatus> ProbeAsync(string argument) => await new AcpDriver(new DriverInfo("x", "X", "", ""),
            new AcpLaunch([FakeAgent], [argument], null, []) { ListsModels = true }, new AppSettings()).ProbeAsync();
        var older = await ProbeAsync("acp");
        Assert.Equal((true, AuthState.Unknown, null, null), (older.Installed, older.Auth, older.Problem, older.Models));
        Assert.Equal(AuthState.SignedOut, (await ProbeAsync("signed-out")).Auth);
    }

    [Fact]
    public async Task Grok_leaves_out_what_a_short_text_has_no_use_for()
    {
        await using var host = new TestHost();
        await using var workspace = Open(host);
        Task<string> AskAsync(string agent) => AgentWriter.AskAsync(workspace.Catalog.Get(agent), null, null, "a title", "which extras", TestContext.Current.CancellationToken);
        var meta = JsonNode.Parse(await AskAsync("grok"))!;
        Assert.Equal(SessionOptions.WriterInstructions, meta["systemPromptOverride"]!.GetValue<string>());
        Assert.Equal("""["todo_write"]["todo_write"]""", meta["agentProfile"]!["tools"]!.ToJsonString() + meta["agentProfile"]!["disallowedTools"]!.ToJsonString());
        Assert.Equal("none", await AskAsync("options")); // Others may not know what it means.

        var thread = workspace.CreateThread(workspace.AddProject(host.Project.Path).Id, "grok", null, null, PermissionMode.Ask, false);
        thread.Send(new Prompt("which extras", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("none", thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text); // A conversation keeps all of it.
    }
}
