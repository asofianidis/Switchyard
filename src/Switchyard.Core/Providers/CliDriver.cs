namespace Switchyard.Core.Providers;

/// <summary>Shared executable lookup and environment rules for drivers that wrap an installed CLI.</summary>
public abstract class CliDriver(AppSettings settings) : IAgentDriver
{
    public abstract DriverInfo Info { get; }
    protected abstract IReadOnlyList<string> Commands { get; }

    /// <summary>Variables that would silently move billing from the subscription to an API key.</summary>
    protected virtual IReadOnlyList<string> ApiKeyVariables => [];

    protected async Task<Dictionary<string, string>> EnvironmentAsync()
    {
        var env = ShellEnvironment.Copy(await ShellEnvironment.GetAsync());
        if (!settings.For(Info.Id).UseEnvironmentApiKeys)
            foreach (var key in ApiKeyVariables) env.Remove(key);
        return env;
    }

    protected string? Locate(IReadOnlyDictionary<string, string> env)
    {
        if (Override is { } custom && ShellEnvironment.FindExecutable(custom, env) is { } chosen) return chosen;
        return Commands.Select(c => ExecutableFinder.Find(c, env)).FirstOrDefault(p => p is not null);
    }

    string? Override => settings.For(Info.Id).ExecutablePath is { Length: > 0 } path ? path : null;

    /// <summary>Finds the tool, and lets it find what is installed next to it, such as nvm's node.</summary>
    string? Prepare(Dictionary<string, string> env)
    {
        if (Locate(env) is not { } file) return null;
        var folder = Path.GetDirectoryName(file)!;
        var path = env.GetValueOrDefault("PATH", "");
        if (!path.Split(Path.PathSeparator).Contains(folder)) env["PATH"] = $"{path}{Path.PathSeparator}{folder}";
        return file;
    }

    protected string Require(Dictionary<string, string> env) =>
        Prepare(env) ?? throw new AgentException($"{Info.Name} is not installed. {Info.InstallHint}".Trim());

    public async Task<ProviderStatus> ProbeAsync(CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        if (Prepare(env) is not { } file) return new ProviderStatus(false);
        // An override that no longer exists must not hide a working install, but the user should know.
        var warning = Override is { } custom && ShellEnvironment.FindExecutable(custom, env) is null ? $"Nothing was found at {custom}, so the detected copy is used." : null;
        try
        {
            var version = await ProcessRunner.RunAsync(file, ["--version"], baseEnv: env, timeout: TimeSpan.FromSeconds(15), ct: ct);
            var status = new ProviderStatus(true, file, version.Ok ? version.Output.Trim().Split('\n')[0] : null);
            return version.Ok ? await InspectAsync(status, env, ct) with { Warning = warning } : status with { Problem = version.Message };
        }
        catch (Exception e) when (e is TimeoutException or AgentException or System.ComponentModel.Win32Exception)
        {
            return new ProviderStatus(true, file, Problem: e.Message);
        }
    }

    protected virtual Task<ProviderStatus> InspectAsync(ProviderStatus status, Dictionary<string, string> env, CancellationToken ct) => Task.FromResult(status);

    public abstract Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default);

    public virtual Task<IReadOnlyList<AgentCommand>?> ListCommandsAsync(string folder, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AgentCommand>?>(null);

    public virtual Task<IReadOnlyList<PastSession>> ListSessionsAsync(string folder, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PastSession>>([]);
    public virtual Task ReplayAsync(string folder, string sessionId, Action<AgentEvent> emit, CancellationToken ct = default) => throw new AgentException($"{Info.Name} cannot show earlier conversations.");

    public virtual Task<IReadOnlyList<McpServer>?> ListServersAsync(string folder, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<McpServer>?>(null);

    protected static string MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "image/png",
    };
}
