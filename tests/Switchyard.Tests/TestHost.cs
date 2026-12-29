using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;

namespace Switchyard.Tests;

/// <summary>A workspace with its own data folder, wired to the fake agent.</summary>
sealed class TestHost : IAsyncDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("switchyard-").FullName;
    public Workspace Workspace { get; private set; }
    public Project Project { get; }

    public static string FakeAgent => Path.Combine(AppContext.BaseDirectory, "Switchyard.FakeAgent" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    public TestHost()
    {
        Workspace = Open();
        Directory.CreateDirectory(Path.Combine(Root, "repo"));
        Project = Workspace.AddProject(Path.Combine(Root, "repo"));
    }

    Workspace Open()
    {
        var store = new AppStore(Path.Combine(Root, "home"));
        var settings = store.LoadSettings();
        settings.For("codex").ExecutablePath = settings.For("claude").ExecutablePath = FakeAgent;
        return new Workspace(store, new ProviderCatalog(
        [
            new AcpDriver(new DriverInfo("acp", "Fake", "", ""), new AcpLaunch([FakeAgent], ["acp"], null, []), settings),
            new CodexDriver(settings),
            new ClaudeDriver(settings),
        ]));
    }

    public async Task ReopenAsync()
    {
        await Workspace.DisposeAsync();
        Workspace = Open();
    }

    public ThreadController Thread(string provider, PermissionMode mode = PermissionMode.Ask, bool worktree = false) =>
        Workspace.CreateThread(Project.Id, provider, null, null, mode, worktree);

    static readonly RepoTemplate Repo = new(async path =>
    {
        var git = new GitService();
        await git.InitializeAsync(path);
        foreach (string[] args in new[] { new[] { "config", "user.name", "Test" }, ["config", "user.email", "test@example.com"], ["config", "commit.gpgsign", "false"], ["config", "core.autocrlf", "false"], ["checkout", "-B", "main"] })
            await ProcessRunner.RunAsync("git", args, path);
        await File.WriteAllTextAsync(Path.Combine(path, "a.txt"), "one\ntwo\n");
        await git.CommitAsync(path, (await git.GetStatusAsync(path)).Files, "first");
    });

    public Task InitRepoAsync() => Repo.CopyToAsync(Project.Path);

    public async Task CommitAllAsync(string message)
    {
        var git = Workspace.Git;
        await git.CommitAsync(Project.Path, (await git.GetStatusAsync(Project.Path)).Files, message);
    }

    public static async Task WaitAsync(Func<bool> condition, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for a condition.");
            await Task.Delay(20);
        }
    }

    public static string Said(ThreadController t) => string.Join("|", t.Snapshot().Entries.Where(e => e.Kind == EntryKind.Assistant).Select(e => e.Text));

    public async ValueTask DisposeAsync()
    {
        await Workspace.DisposeAsync();
        for (var tries = 0; ; tries++)
        {
            // The side panel's own git commands may still be running here. Windows keeps their folder in use, and they can add files.
            try
            {
                // Git marks its object files read-only, and Windows will not delete those.
                foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
                Directory.Delete(Root, true);
                return;
            }
            catch (Exception e) when (tries < 50 && e is (IOException or UnauthorizedAccessException)) { await Task.Delay(100); }
        }
    }
}
