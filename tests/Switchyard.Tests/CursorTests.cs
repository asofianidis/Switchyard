using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>Cursor's agent became Grok Build. What was kept under the old name goes on under the new one.</summary>
public class CursorTests
{
    [Fact]
    public async Task What_belonged_to_cursor_goes_on_with_grok()
    {
        await using var host = new TestHost();
        var store = new AppStore(Path.Combine(host.Root, "old"));
        var project = new Project { Name = "repo", Path = host.Project.Path };
        store.SaveProjects([project]);
        var settings = new AppSettings { LastProviderId = "cursor", TextProviderId = "cursor", TextModel = "auto" };
        settings.Schedule.Add(new ScheduledTask { ProjectId = project.Id, Text = "tidy", ProviderId = "cursor", Model = "auto" });
        settings.For("grok").ExecutablePath = FakeAgent;
        store.SaveSettings(settings);
        store.SaveUsage([new UsageDay { ProviderId = "cursor", ProjectId = project.Id, Turns = 2 }]);
        var record = new ThreadRecord { ProjectId = project.Id, ProviderId = "cursor", Model = "auto", NativeProviderId = "cursor", NativeSessionId = "old", UsedProviderId = "cursor", UsedModel = "auto" };
        record.Entries.Add(new ThreadEntry { Id = "1", Kind = EntryKind.User, Text = "the first question" });
        record.Entries.Add(new ThreadEntry { Id = "2", Kind = EntryKind.Assistant, Text = "the first answer" });
        store.SaveThread(record.Id, AppStore.SerializeThread(record));

        await using var workspace = new Workspace(store);
        Assert.Equal(("grok", "grok", null), (workspace.Settings.LastProviderId, workspace.Settings.TextProviderId, workspace.Settings.TextModel));
        Assert.Equal(("grok", null), (workspace.Settings.Schedule[0].ProviderId, workspace.Settings.Schedule[0].Model));
        Assert.Equal("grok", Assert.Single(workspace.GetUsage()).ProviderId);

        var thread = Assert.Single(workspace.Threads);
        thread.Send(new Prompt("go on", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind is EntryKind.Error or EntryKind.Notice);
        var said = thread.Snapshot().Entries[^1].Text;
        Assert.Contains("the first answer", said); // It was told the conversation.
        Assert.EndsWith("go on", said);
    }
}
