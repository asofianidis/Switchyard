using Switchyard.Core;
using Switchyard.Core.Providers;

namespace Switchyard.Tests;

public sealed class DiscoveryTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("switchyard-find-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    string Add(params string[] parts)
    {
        var file = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        return file;
    }

    [Fact]
    public void Versioned_folders_resolve_newest_first()
    {
        var old = Add("2.1.99", "aa", "tool");
        var current = Add("2.1.100", "bb", "tool");
        Directory.CreateDirectory(Path.Combine(_root, "3.0.0")); // A half-finished download has no tool in it.
        Assert.Equal([current, old], ExecutableFinder.Expand(Path.Combine(_root, "*", "*", "tool")));
    }

    [Fact]
    public void Prefixes_match_only_their_own_extension()
    {
        Add("other.tool-9.0.0", "bin", "codex");
        var wanted = Add("openai.chatgpt-1.2.3-darwin-arm64", "bin", "codex");
        Assert.Equal([wanted], ExecutableFinder.Expand(Path.Combine(_root, "openai.chatgpt-*", "bin", "codex")));
        Assert.Empty(ExecutableFinder.Expand(Path.Combine(_root, "missing", "*", "codex")));
    }

    [Fact]
    public async Task Missing_providers_are_not_offered()
    {
        await using var host = new TestHost();
        host.Workspace.Settings.For("acp").Enabled = true;
        await host.Workspace.ProbeAllAsync();
        Assert.Equal(["acp", "codex", "claude"], host.Workspace.AvailableProviders().Select(p => p.Id));

        var settings = new AppSettings();
        await using var other = new Core.Threads.Workspace(new AppStore(Path.Combine(_root, "home")), new ProviderCatalog(
        [
            new AcpDriver(new DriverInfo("absent", "Absent", "", ""), new AcpLaunch(["switchyard-no-such-tool"], [], null, []), settings),
            new AcpDriver(new DriverInfo("present", "Present", "", ""), new AcpLaunch([TestHost.FakeAgent], ["acp"], null, []), settings),
        ]));
        await other.ProbeAllAsync();
        Assert.Equal(["present"], other.AvailableProviders().Select(p => p.Id));
    }

    [Fact]
    public async Task A_broken_override_falls_back_with_a_warning()
    {
        var settings = new AppSettings();
        settings.For("x").ExecutablePath = Path.Combine(_root, "gone");
        var status = await new AcpDriver(new DriverInfo("x", "X", "", ""), new AcpLaunch([TestHost.FakeAgent], ["acp"], null, []), settings).ProbeAsync();
        Assert.True(status.Installed);
        Assert.Contains("gone", status.Warning);
    }
}
