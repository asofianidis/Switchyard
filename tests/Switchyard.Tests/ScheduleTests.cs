using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class ScheduleTests
{
    static ScheduledTask Task(ScheduleDays days, string since) => new() { ProjectId = "p", ProviderId = "claude", Text = "t", Days = days, Time = new TimeOnly(9, 0), Since = DateTime.Parse(since, System.Globalization.CultureInfo.InvariantCulture) };

    [Theory] // 2026-01-02 is a Friday.
    [InlineData(ScheduleDays.EveryDay, "2026-01-02 08:00", "2026-01-02 09:00")]
    [InlineData(ScheduleDays.EveryDay, "2026-01-02 09:00", "2026-01-03 09:00")]
    [InlineData(ScheduleDays.Weekdays, "2026-01-02 10:00", "2026-01-05 09:00")]
    [InlineData(ScheduleDays.Monday, "2026-01-02 10:00", "2026-01-05 09:00")]
    [InlineData(ScheduleDays.Sunday, "2026-01-02 10:00", "2026-01-04 09:00")]
    [InlineData(ScheduleDays.Friday, "2026-01-02 10:00", "2026-01-09 09:00")]
    public void The_next_time_is_found(ScheduleDays days, string after, string expected) =>
        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Task(days, after).Next(DateTime.Parse(after, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("2026-01-02 08:59", false)]
    [InlineData("2026-01-02 09:00", true)]
    [InlineData("2026-01-02 23:00", true)] // The computer was asleep.
    [InlineData("2026-01-03 08:00", false)] // Too late for yesterday's.
    [InlineData("2026-01-05 09:01", true)]
    [InlineData("2026-01-04 09:01", false)] // A Sunday.
    public void It_is_due_on_its_day_only(string now, bool due) => Assert.Equal(due, Task(ScheduleDays.Weekdays, "2026-01-01 12:00").IsDue(DateTime.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public async Task Due_tasks_start_once_and_wait_for_their_last_thread()
    {
        await using var host = new TestHost();
        var day = DateTime.Today.AddDays(1);
        var task = new ScheduledTask { ProjectId = host.Project.Id, ProviderId = "claude", Text = "run", Time = new TimeOnly(9, 0), Since = DateTime.Now };
        host.Workspace.Settings.Schedule.Add(task);
        Assert.Empty(host.Workspace.StartDueTasks(day.AddHours(8)));
        var thread = Assert.Single(host.Workspace.StartDueTasks(day.AddHours(9)));
        Assert.StartsWith("run, ", thread.Record.Title);
        Assert.Empty(host.Workspace.StartDueTasks(day.AddHours(10)));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        Assert.Empty(host.Workspace.StartDueTasks(day.AddDays(1).AddHours(9))); // Still waiting for an answer.
        await thread.AnswerAsync(thread.Snapshot().Requests[0].Id, new InputAnswer("deny"));
        await thread.StopAsync();
        await WaitAsync(() => !thread.IsBusy);
        var next = Assert.Single(host.Workspace.StartDueTasks(day.AddDays(1).AddHours(10)));
        await WaitAsync(() => next.Status == ThreadStatus.NeedsInput); // Else its agent is still starting in the folder that goes away.
    }

    [Fact]
    public async Task Tasks_are_added_paused_and_go_with_their_project()
    {
        await using var host = new TestHost();
        var model = new MainViewModel(host.Workspace);
        string? problem = null;
        var schedule = new ScheduleViewModel(host.Workspace, model.Projects, model.Loose, p => problem = p, _ => { });
        schedule.AddCommand.Execute(null);
        (schedule.Text, schedule.Time) = ("Look at the dependencies", "late");
        schedule.SaveCommand.Execute(null);
        Assert.Contains("is not a time", problem);
        schedule.Time = "23:59";
        schedule.SaveCommand.Execute(null);
        var task = Assert.Single(schedule.Tasks);
        Assert.Contains("Next", task.Detail);
        schedule.TogglePauseCommand.Execute(task);
        Assert.Contains("Paused", Assert.Single(schedule.Tasks).Detail);
        Assert.Single(host.Workspace.Store.LoadSettings().Schedule);
        await host.Workspace.RemoveProjectAsync(host.Project.Id);
        Assert.Empty(host.Workspace.Store.LoadSettings().Schedule);
    }

    [Fact]
    public async Task A_task_keeps_its_own_model_and_can_be_edited()
    {
        await using var host = new TestHost();
        var model = new MainViewModel(host.Workspace);
        var schedule = new ScheduleViewModel(host.Workspace, model.Projects, model.Loose, _ => { }, _ => { });
        schedule.AddCommand.Execute(null);
        schedule.Agent = schedule.Agents.First(a => a.Id == "claude");
        schedule.Model = schedule.Models.First(m => m.Id == "opus");
        schedule.Effort = schedule.Efforts.First(e => e.Id == "high");
        (schedule.Text, schedule.Time) = ("run", "23:59");
        schedule.SaveCommand.Execute(null);
        (host.Workspace.Settings.For("claude").LastModel, host.Workspace.Settings.For("claude").LastEffort) = ("haiku", "low"); // Picked in a thread later on.

        var task = Assert.Single(host.Workspace.Settings.Schedule);
        var thread = host.Workspace.Start(task, DateTime.Now);
        Assert.Equal(("opus", "high"), (thread.Record.Model, thread.Record.Effort));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);

        schedule.Sync();
        var since = task.Since;
        schedule.EditCommand.Execute(Assert.Single(schedule.Tasks));
        Assert.Equal(("run", "opus", "high"), (schedule.Text, schedule.Model?.Id, schedule.Effort?.Id));
        schedule.Text = "run again";
        schedule.SaveCommand.Execute(null);
        Assert.Equal(since, task.Since); // Same time, so nothing starts twice.
        schedule.EditCommand.Execute(Assert.Single(schedule.Tasks));
        schedule.Model = schedule.Models.First(m => m.Id == "default");
        schedule.Time = "00:00";
        schedule.SaveCommand.Execute(null);
        Assert.False(task.IsDue(DateTime.Now)); // Midnight has passed today.
        var saved = Assert.Single(host.Workspace.Store.LoadSettings().Schedule);
        Assert.Equal((task.Id, "run again", null, null), (saved.Id, saved.Text, saved.Model, saved.Effort));
    }

    [Fact]
    public async Task Long_messages_get_a_title_from_the_agent_unless_the_user_has_one()
    {
        await using var host = new TestHost();
        var text = "hello " + new string('x', 60);
        var thread = host.Thread("claude");
        thread.Send(new Prompt(text, []));
        await WaitAsync(() => !thread.IsBusy && thread.Record.Title == "About 66");
        var named = host.Thread("claude");
        named.Rename("Mine");
        named.Send(new Prompt(text, []));
        await WaitAsync(() => !named.IsBusy);
        await System.Threading.Tasks.Task.Delay(200);
        Assert.Equal("Mine", named.Record.Title);
    }

    [Fact]
    public async Task Projects_can_be_put_in_order()
    {
        await using var host = new TestHost();
        var model = new MainViewModel(host.Workspace);
        model.AddProject(Directory.CreateDirectory(Path.Combine(host.Root, "second")).FullName);
        model.MoveProjectUpCommand.Execute(model.Projects[1]);
        model.MoveProjectUpCommand.Execute(model.Projects[0]); // Already first.
        Assert.Equal("second", model.Projects[0].Project.Name);
        Assert.Equal("second", host.Workspace.Store.LoadProjects()[0].Name);
    }

    [Fact]
    public async Task A_second_start_calls_the_first()
    {
        await using var host = new TestHost();
        var shown = 0;
        using var second = new AppStore(host.Workspace.Store.Home);
        Assert.False(second.CallRunning());
        var threads = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        host.Workspace.Store.OnCalled(thread => { threads.Enqueue(thread); Interlocked.Increment(ref shown); });
        Assert.True(second.CallRunning());
        await WaitAsync(() => shown == 1);
        Assert.True(second.CallRunning("abc"));
        await WaitAsync(() => shown == 2);
        Assert.True(second.CallRunning());
        await WaitAsync(() => shown == 3);
        Assert.Equal([null, "abc", null], threads);
    }

    [Fact]
    public async Task A_call_is_answered_although_its_file_is_still_open()
    {
        await using var host = new TestHost();
        var threads = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        host.Workspace.Store.OnCalled(threads.Enqueue);
        await File.WriteAllTextAsync(Path.Combine(host.Workspace.Store.Home, "show-thread"), "abc");
        await using (new FileStream(Path.Combine(host.Workspace.Store.Home, "show"), FileMode.Create, FileAccess.Write, FileShare.Read)) await System.Threading.Tasks.Task.Delay(300);
        await WaitAsync(() => !threads.IsEmpty);
        Assert.Equal(["abc"], threads);
    }

    [Theory]
    [InlineData("switchyard:0f3a", "0f3a")]
    [InlineData("SWITCHYARD://0f3a/", "0f3a")]
    [InlineData("switchyard:../x", null)]
    [InlineData("switchyard:", null)]
    [InlineData("--flag", null)]
    public void A_link_names_a_thread(string argument, string? thread) => Assert.Equal(thread, ThreadLink.Find(["first", argument]));
}
