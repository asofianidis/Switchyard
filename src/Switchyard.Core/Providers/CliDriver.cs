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
        var env = new Dictionary<string, string>(await ShellEnvironment.GetAsync());
        if (!settings.For(Info.Id).UseEnvironmentApiKeys)
            foreach (var key in ApiKeyVariables) env.Remove(key);
        return env;
    }

    protected string? Locate(IReadOnlyDictionary<string, string> env)
    {
        if (settings.For(Info.Id).ExecutablePath is { Length: > 0 } custom) return ShellEnvironment.FindExecutable(custom, env);
        return Commands.Select(c => ShellEnvironment.FindExecutable(c, env)).FirstOrDefault(p => p is not null);
    }

    protected string Require(IReadOnlyDictionary<string, string> env) =>
        Locate(env) ?? throw new AgentException($"{Info.Name} is not installed. {Info.InstallHint}".Trim());

    public async Task<ProviderStatus> ProbeAsync(CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        if (Locate(env) is not { } file)
            return new ProviderStatus(false, Problem: settings.For(Info.Id).ExecutablePath is { Length: > 0 } p ? $"Nothing found at {p}" : null);
        try
        {
            var version = await ProcessRunner.RunAsync(file, ["--version"], baseEnv: env, timeout: TimeSpan.FromSeconds(15), ct: ct);
            var status = new ProviderStatus(true, file, version.Ok ? version.Output.Trim().Split('\n')[0] : null);
            return version.Ok ? await InspectAsync(status, env, ct) : status with { Problem = version.Message };
        }
        catch (Exception e) when (e is TimeoutException or AgentException or System.ComponentModel.Win32Exception)
        {
            return new ProviderStatus(true, file, Problem: e.Message);
        }
    }

    protected virtual Task<ProviderStatus> InspectAsync(ProviderStatus status, Dictionary<string, string> env, CancellationToken ct) => Task.FromResult(status);

    public abstract Task<IAgentSession> OpenAsync(SessionOptions options, Action<AgentEvent> emit, CancellationToken ct = default);

    protected static string MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "image/png",
    };
}
