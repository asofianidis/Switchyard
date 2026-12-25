using Switchyard.Core;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Screenshots and other images that tools return are kept next to the thread.</summary>
public class ToolImageTests
{
    [Theory, InlineData("claude"), InlineData("codex"), InlineData("acp")]
    public async Task Images_are_kept_with_the_thread(string agent)
    {
        await using var host = new TestHost();
        var thread = host.Thread(agent);
        thread.Send(new Prompt("picture", []));
        await WaitAsync(() => !thread.IsBusy);
        var tool = Assert.Single(thread.Snapshot().Entries, e => e.Kind == EntryKind.Tool).Tool!;
        Assert.Equal("a picture", tool.Output);
        var image = Assert.Single(tool.Images!);
        Assert.Equal("PNG", System.Text.Encoding.ASCII.GetString((await File.ReadAllBytesAsync(image))[1..4]));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(image)!));

        // A fork has its own copy, as the first thread takes its images along when it goes.
        thread.Send(new Prompt("hello", []));
        await WaitAsync(() => !thread.IsBusy);
        var fork = host.Workspace.Fork(thread, thread.Snapshot().Entries.Last(e => e.Kind == EntryKind.User));
        await host.Workspace.DeleteThreadAsync(thread);
        Assert.False(File.Exists(image));
        Assert.True(File.Exists(Assert.Single(fork.Snapshot().Entries.Single(e => e.Kind == EntryKind.Tool).Tool!.Images!)));
    }

    [Theory, InlineData("AAAA", "image/svg+xml"), InlineData("AAAA", null), InlineData("not base64!", "image/png")]
    public void What_is_no_image_is_left_out(string data, string? type)
    {
        var folder = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try { Assert.Null(new AppStore(folder).SaveToolImage("t", data, type)); }
        finally { Directory.Delete(folder, true); }
    }
}
