using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class QueueTests
{
    [Fact]
    public async Task Queued_messages_can_be_edited_and_removed()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        var view = new ThreadViewModel(host.Workspace, thread) { Draft = "typing" };
        foreach (var text in (string[])["slow", "same", "same", "last"]) thread.Send(new Prompt(text, text == "last" ? ["/tmp/a.png"] : []));
        view.Sync(true);
        Assert.Equal(["same", "same", "last  (1 image)"], view.Queue.Select(q => q.Text));

        view.Queue[1].RemoveCommand.Execute(null);
        view.Sync(true);
        Assert.Equal(["same", "last  (1 image)"], view.Queue.Select(q => q.Text));

        view.Queue[1].EditCommand.Execute(null);
        view.Sync(true);
        Assert.Equal("typing\n\nlast", view.Draft);
        Assert.Single(view.Attachments);

        var stale = view.Queue[0];
        stale.RemoveCommand.Execute(null);
        stale.EditCommand.Execute(null); // Already gone, so it must not come back as a draft.
        view.Sync(true);
        Assert.Equal("typing\n\nlast", view.Draft);
        Assert.Empty(view.Queue);
        await WaitAsync(() => Said(thread) == "working");
        await thread.StopAsync();
    }

    [Theory, InlineData("acp"), InlineData("claude"), InlineData("codex")]
    public async Task A_request_is_announced_once(string provider)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider);
        var asked = 0;
        thread.InputNeeded += (_, _) => Interlocked.Increment(ref asked);
        thread.Send(new Prompt(provider == "claude" ? "question" : "write", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        await WaitAsync(() => asked == 1);
        await thread.AnswerAsync(thread.Snapshot().Requests[0].Id, new InputAnswer());
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal(1, asked);
    }
}
