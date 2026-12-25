namespace Switchyard.Core.Providers;

/// <summary>How to start an installed tool. An alias or function of the user's shell starts through that shell, with arguments of its own first.</summary>
/// <param name="Text">What the user's own command says, if this is one.</param>
public sealed record Tool(string File, IReadOnlyList<string> Before, string? Text = null)
{
    public IReadOnlyList<string> With(params IEnumerable<string> arguments) => [.. Before, .. arguments];
}

/// <summary>Shared executable lookup and environment rules for drivers that wrap an installed CLI.</summary>
public abstract class CliDriver(AppSettings settings, ProviderInstance? instance = null) : IAgentDriver
{
    /// <summary>Holds the text of a shell command on its way to the shell, because arguments can be read by other users of the computer.</summary>
    const string TextVariable = "SWITCHYARD_COMMAND";
    const string RunText = $"text=${TextVariable}; unset {TextVariable}; eval \"$text\"";

    protected ProviderInstance? Instance => instance;

    /// <summary>The usual provider's details with the name of the instance, and what tells it apart.</summary>
    protected static DriverInfo Describe(DriverInfo usual, ProviderInstance? instance) => instance is null ? usual : usual with
    {
        Id = instance.Id, Name = instance.Name, Subscription = instance.Command is { } command ? command : ProviderInstance.Short(instance.Folder),
        InstallHint = instance.Command is { } gone ? $"The command {gone} was not found." : $"The folder {ProviderInstance.Short(instance.Folder)} was not found.",
        DocsUrl = null,
    };

    public abstract DriverInfo Info { get; }
    protected abstract IReadOnlyList<string> Commands { get; }

    /// <summary>Variables that would silently move billing from the subscription to an API key.</summary>
    protected virtual IReadOnlyList<string> ApiKeyVariables => [];

    /// <summary>Those among them that choose an AWS account instead of a key.</summary>
    protected virtual IReadOnlyList<string> AwsVariables => [];

    protected async Task<Dictionary<string, string>> EnvironmentAsync()
    {
        var env = ShellEnvironment.Copy(await ShellEnvironment.GetAsync());
        if (!settings.For(Info.Id).UseEnvironmentApiKeys)
            foreach (var key in ApiKeyVariables) env.Remove(key);
        if (instance is { Command: null, Folder: { } folder }) env[InstanceFinder.Tools.First(t => t.ProviderId == instance.ProviderId).HomeVariable] = folder;
        return env;
    }

    string? Locate(IReadOnlyDictionary<string, string> env)
    {
        if (Override is { } custom && ShellEnvironment.FindExecutable(custom, env) is { } chosen) return chosen;
        return Commands.Select(c => ExecutableFinder.Find(c, env)).FirstOrDefault(p => p is not null);
    }

    string? Override => settings.For(Info.Id).ExecutablePath is { Length: > 0 } path ? path : null;

    /// <summary>Finds the tool, and lets it find what is installed next to it, such as nvm's node.</summary>
    async Task<Tool?> PrepareAsync(Dictionary<string, string> env)
    {
        if (instance is { Command: null, Folder: { } own } && !Directory.Exists(own)) return null;
        var file = Locate(env);
        if (file is not null) // For the user's own command too, which goes on to start the tool by its name.
        {
            var folder = Path.GetDirectoryName(file)!;
            var path = env.GetValueOrDefault("PATH", "");
            if (!path.Split(Path.PathSeparator).Contains(folder)) env["PATH"] = $"{path}{Path.PathSeparator}{folder}";
        }
        if (instance?.Command is not { } command) return file is null ? null : new Tool(file, []);
        var shell = await ShellEnvironment.GetCommandsAsync();
        Tool tool;
        if (shell.TextOf(command) is { } text)
        {
            env[TextVariable] = text = InstanceFinder.WithoutBypass(text);
            tool = new Tool(shell.Runner, ["-c", RunText, command], text);
        }
        else if (ExecutableFinder.Find(command, env) is { } script) tool = new Tool(script, [], InstanceFinder.ReadScript(script));
        else return null;
        if (InstanceFinder.PicksAws(tool.Text)) // With another AWS account it is not meant for the plan.
        {
            var all = await ShellEnvironment.GetAsync();
            foreach (var key in AwsVariables) if (all.TryGetValue(key, out var value)) env[key] = value;
        }
        return tool;
    }

    protected async Task<Tool> RequireAsync(Dictionary<string, string> env) =>
        await PrepareAsync(env) ?? throw new AgentException($"{Info.Name} is not installed. {Info.InstallHint}".Trim());

    public async Task<ProviderStatus> ProbeAsync(CancellationToken ct = default)
    {
        var env = await EnvironmentAsync();
        if (await PrepareAsync(env) is not { } tool) return new ProviderStatus(false);
        // The user's own command can do more than start the tool, and that has to wait until they use it.
        if (instance?.Command is not null && !InstanceFinder.OnlyStarts(InstanceFinder.Tools.First(t => t.ProviderId == instance.ProviderId), tool.Text)) return new ProviderStatus(true, tool.File);
        // An override that no longer exists must not hide a working install, but the user should know.
        var file = tool.File;
        var warning = instance?.Command is null && Override is { } custom && ShellEnvironment.FindExecutable(custom, env) is null ? $"Nothing was found at {custom}, so the detected copy is used." : null;
        try
        {
            var version = await ProcessRunner.RunAsync(file, tool.With("--version"), baseEnv: env, timeout: TimeSpan.FromSeconds(15), ct: ct);
            var status = new ProviderStatus(true, file, version.Ok ? version.Output.Trim().Split('\n')[0] : null);
            return version.Ok ? await InspectAsync(status, tool, env, ct) with { Warning = warning } : status with { Problem = version.Message };
        }
        catch (Exception e) when (e is TimeoutException or AgentException or System.ComponentModel.Win32Exception)
        {
            return new ProviderStatus(true, file, Problem: e.Message);
        }
    }

    protected virtual Task<ProviderStatus> InspectAsync(ProviderStatus status, Tool tool, Dictionary<string, string> env, CancellationToken ct) => Task.FromResult(status);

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
