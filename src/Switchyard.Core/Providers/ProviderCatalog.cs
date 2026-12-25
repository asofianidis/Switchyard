namespace Switchyard.Core.Providers;

public sealed class ProviderCatalog
{
    public ProviderCatalog(AppSettings settings)
    {
        Drivers =
        [
            new ClaudeDriver(settings),
            new CodexDriver(settings),
            // Full command names come first: the Grok CLI also installs a command called "agent".
            new AcpDriver(new DriverInfo("cursor", "Cursor", "Cursor Pro, Ultra or Teams", "#8B8B95")
            {
                LoginCommand = "cursor-agent login",
                InstallHint = "Install the Cursor CLI from https://cursor.com/install",
                DocsUrl = "https://cursor.com/docs/cli/acp",
            }, new AcpLaunch(["cursor-agent"], ["acp"], "cursor_login", ["CURSOR_API_KEY", "CURSOR_AUTH_TOKEN"])
            {
                // The flag makes sessions take the models by the names that this list has, with the effort apart.
                ListsModels = true, ModelMethod = "cursor/list_available_models", ClientFlags = ["parameterizedModelPicker"],
            }, settings),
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
            }, new AcpLaunch(["grok"], ["agent", "stdio"], "cached_token", ["XAI_API_KEY"]) { ListsModels = true }, settings),
            .. settings.CustomAgents.Select(a => new AcpDriver(new DriverInfo(a.Id, a.Name, "Custom ACP agent", "#7A8CA3"),
                new AcpLaunch([a.Command], a.Arguments, null, []), settings)),
        ];
    }

    public ProviderCatalog(IReadOnlyList<IAgentDriver> drivers) => Drivers = drivers;

    public IReadOnlyList<IAgentDriver> Drivers { get; }

    public IAgentDriver Get(string id) => Drivers.FirstOrDefault(d => d.Info.Id == id) ?? throw new AgentException($"The provider '{id}' is no longer configured.");
}
