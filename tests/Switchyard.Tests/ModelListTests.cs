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
        settings.For("cursor").ExecutablePath = settings.For("grok").ExecutablePath = FakeAgent;
        return new Workspace(new AppStore(Path.Combine(host.Root, "vendors")), new ProviderCatalog(settings));
    }

    static string[] Models(Workspace workspace, string agent) => [.. workspace.GetModels(agent).Select(m => $"{m.Id}|{m.Name}|{string.Join(",", m.Efforts)}|{m.DefaultEffort}")];

    static readonly string[] Cursor = ["default|Auto||", "haiku|Haiku|false,true|true", "opus|Opus|low,high,max|high"];
    static readonly string[] Grok = ["default|Default|low,high|high", "grok-4.6|Grok 4.6|low,high,xhigh|high", "grok-4.5|Grok 4.5|low,high|high"];

    [Fact]
    public async Task Models_are_known_before_a_conversation()
    {
        await using var host = new TestHost();
        await using var workspace = Open(host);
        await Task.WhenAll(workspace.ProbeAsync("cursor"), workspace.ProbeAsync("grok"));
        Assert.Equal(Cursor, Models(workspace, "cursor"));
        Assert.Equal(Grok, Models(workspace, "grok"));
    }

    [Theory]
    [InlineData("cursor", "opus", "max", "model=opus,effort=max")]
    [InlineData("cursor", null, null, "model=default")] // Cursor would go on with the last model.
    [InlineData("cursor", "haiku", null, "")]
    [InlineData("cursor", "haiku", "false", "thinking=false")]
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
        Assert.Equal(agent == "cursor" ? Cursor : Grok, Models(workspace, agent)); // The conversation does not replace them with less.
    }

    [Fact]
    public async Task A_missing_list_is_no_problem_but_a_missing_sign_in_shows()
    {
        async Task<ProviderStatus> ProbeAsync(string argument) => await new AcpDriver(new DriverInfo("x", "X", "", ""),
            new AcpLaunch([FakeAgent], [argument], null, []) { ListsModels = true, ModelMethod = "cursor/list_available_models" }, new AppSettings()).ProbeAsync();
        var older = await ProbeAsync("acp");
        Assert.Equal((true, AuthState.Unknown, null, null), (older.Installed, older.Auth, older.Problem, older.Models));
        Assert.Equal(AuthState.SignedOut, (await ProbeAsync("signed-out")).Auth);
    }
}
