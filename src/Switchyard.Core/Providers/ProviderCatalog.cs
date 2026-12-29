using System.Text.Json.Nodes;

namespace Switchyard.Core.Providers;

public sealed class ProviderCatalog
{
    public ProviderCatalog(AppSettings settings)
    {
        List<ProviderInstance> instances;
        lock (settings.Gate) instances = [.. settings.Instances];
        IEnumerable<ProviderInstance> Of(string provider) => instances.Where(i => i.ProviderId == provider);
        Drivers =
        [
            new ClaudeDriver(settings),
            .. Of("claude").Select(i => new ClaudeDriver(settings, i)),
            new CodexDriver(settings),
            .. Of("codex").Select(i => new CodexDriver(settings, i)),
            new AcpDriver(new DriverInfo("antigravity", "Antigravity", "Google AI Pro or Ultra", "#4285F4")
            {
                LoginCommand = "agy",
                InstallHint = "Install the Antigravity CLI from https://antigravity.google",
                DocsUrl = "https://antigravity.google/docs/getting-started",
            }, new AcpLaunch(["agy"], ["acp"], "oauth-personal", ["GEMINI_API_KEY", "GOOGLE_API_KEY"]), settings),
            new AcpDriver(new DriverInfo("grok", "Grok Build", "SuperGrok or Grok Build", "#B48EF0")
            {
                LoginCommand = "grok login",
                InstallHint = "Install the Grok CLI; see https://docs.grok.com",
                DocsUrl = "https://docs.grok.com/build/cli/headless-scripting",
            }, new AcpLaunch(["grok"], ["agent", "stdio"], "cached_token", ["XAI_API_KEY"]) { ListsModels = true, ForOneQuestion = GrokAsWriter }, settings),
            .. settings.CustomAgents.Select(a => new AcpDriver(new DriverInfo(a.Id, a.Name, "Custom ACP agent", "#7A8CA3"),
                new AcpLaunch([a.Command], a.Arguments, null, []), settings)),
        ];
    }

    /// <summary>
    /// Grok takes an empty list of tools for its usual ones, and ignores names it does not know. So one tool is allowed, and then taken away.
    /// AGENTS.md is still sent, as it can say how to write commits.
    /// </summary>
    static JsonObject GrokAsWriter() => new()
    {
        ["systemPromptOverride"] = SessionOptions.WriterInstructions,
        ["agentProfile"] = new JsonObject { ["name"] = "writer", ["description"] = "Writes a short text", ["tools"] = new JsonArray("todo_write"), ["disallowedTools"] = new JsonArray("todo_write") },
    };

    public ProviderCatalog(IReadOnlyList<IAgentDriver> drivers) => Drivers = drivers;

    public IReadOnlyList<IAgentDriver> Drivers { get; }

    public IAgentDriver Get(string id) => Drivers.FirstOrDefault(d => d.Info.Id == id) ?? throw new AgentException($"The provider '{id}' is no longer configured.");
}
