using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

/// <summary>The mode on screen has to be the mode in force.</summary>
public class ModeTests
{
    static string LastSaid(ThreadController t) => t.Snapshot().Entries.Last(e => e.Kind == EntryKind.Assistant).Text;
    static IEnumerable<string> Notices(ThreadController t) => t.Snapshot().Entries.Where(e => e.Kind == EntryKind.Notice).Select(e => e.Text);

    static async Task<string> AskMode(ThreadController thread)
    {
        thread.Send(new Prompt("which mode", []));
        await WaitAsync(() => !thread.IsBusy);
        return LastSaid(thread);
    }

    [Fact]
    public async Task Claude_leaves_full_access_during_the_turn()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.FullAccess);
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        thread.Configure("claude", null, null, PermissionMode.Ask);
        await WaitAsync(() => LastSaid(thread) == "now default");
        Assert.True(thread.IsBusy);
        Assert.Empty(Notices(thread));
        await thread.StopAsync();
        Assert.Equal("default", await AskMode(thread));
        Assert.Equal(PermissionMode.Ask, thread.Record.Mode);
    }

    [Theory, InlineData("codex", PermissionMode.FullAccess, PermissionMode.Ask), InlineData("claude", PermissionMode.Ask, PermissionMode.FullAccess)]
    public async Task A_change_that_has_to_wait_says_so(string provider, PermissionMode from, PermissionMode to)
    {
        await using var host = new TestHost();
        var thread = host.Thread(provider, from);
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        thread.Configure(provider, null, null, to);
        await WaitAsync(() => Notices(thread).Any());
        Assert.Contains("starts with your next message", Assert.Single(Notices(thread)));
        thread.Configure(provider, null, null, from);
        await WaitAsync(() => Notices(thread).Single().StartsWith("This turn stays in"));
        await thread.StopAsync();
    }

    [Fact]
    public async Task Acp_answers_by_the_new_mode_at_once()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp", PermissionMode.FullAccess);
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        thread.Configure("acp", null, null, PermissionMode.Plan);
        await WaitAsync(() => File.Exists(Path.Combine(host.Project.Path, ".fake-mode")));
        Assert.Empty(Notices(thread));
        await thread.StopAsync();
        Assert.Equal("plan", await AskMode(thread));
    }

    [Fact]
    public async Task Acp_leaves_plan_mode_when_the_session_resumes()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp", PermissionMode.Plan);
        Assert.Equal("plan", await AskMode(thread));
        await thread.CloseSessionAsync();
        thread.Configure("acp", null, null, PermissionMode.Ask);
        Assert.Equal("agent", await AskMode(thread)); // Not "yolo", which this agent lists first.
        Assert.Empty(Notices(thread));
    }

    [Fact]
    public async Task A_mode_picked_while_the_agent_starts_is_used()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.FullAccess);
        thread.Send(new Prompt("which mode", []));
        thread.Configure("claude", null, null, PermissionMode.Ask);
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("default", LastSaid(thread));
        Assert.Empty(Notices(thread));
    }

    [Fact]
    public async Task Approving_a_plan_keeps_it_and_leaves_plan_mode()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.Plan);
        var view = new ThreadViewModel(host.Workspace, thread);
        thread.Send(new Prompt("plan", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        await thread.AnswerAsync(thread.Snapshot().Requests[0].Id, new InputAnswer("allow"));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("**Approved plan**\n\n1. Do the thing", Said(thread));
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind == EntryKind.Tool);
        Assert.Equal(PermissionMode.Ask, thread.Record.Mode);
        view.Sync(true);
        Assert.Equal(PermissionMode.Ask, view.Mode.Mode);
        Assert.Equal("default", await AskMode(thread));
        await thread.CloseSessionAsync();
        Assert.Equal("default", await AskMode(thread));
    }

    [Fact]
    public async Task Declining_a_plan_keeps_it_and_stays_in_plan_mode()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.Plan);
        thread.Send(new Prompt("plan", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        await thread.AnswerAsync(thread.Snapshot().Requests[0].Id, new InputAnswer("deny"));
        await WaitAsync(() => !thread.IsBusy);
        Assert.StartsWith("**Plan, not approved**", Said(thread));
        Assert.Equal(PermissionMode.Plan, thread.Record.Mode);
    }

    [Fact]
    public async Task Codex_plans_and_carries_out_an_approved_plan()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex", PermissionMode.Plan);
        thread.Send(new Prompt("plan", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        var request = Assert.Single(thread.Snapshot().Requests);
        Assert.Equal((true, "1. Do the thing"), (request.IsPlan, request.Detail));
        await thread.AnswerAsync(request.Id, new InputAnswer("deny"));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("plan", await AskMode(thread)); // Keeps planning.

        thread.Send(new Prompt("plan", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        await thread.AnswerAsync(thread.Snapshot().Requests[0].Id, new InputAnswer("allow"));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("default on-request readOnly", LastSaid(thread));
        Assert.Equal(PermissionMode.Ask, thread.Record.Mode);
        Assert.Equal("", await SettingsAsync(thread)); // Nothing left to change.
        Assert.Contains("**Approved plan**\n\n1. Do the thing", Said(thread));

        // The thread may have been in plan mode when it was closed.
        await thread.CloseSessionAsync();
        Assert.Equal("default", await AskMode(thread));
    }

    static async Task<string> SettingsAsync(ThreadController thread)
    {
        var before = thread.Snapshot().Entries.Count(e => e.Kind == EntryKind.Assistant);
        thread.Send(new Prompt("which mode", []));
        await WaitAsync(() => !thread.IsBusy);
        return thread.Snapshot().Entries.Where(e => e.Kind == EntryKind.Assistant).Skip(before).LastOrDefault()?.Text ?? "";
    }

    [Fact]
    public async Task Codex_is_told_to_ask_on_top_of_the_users_own_instructions()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        thread.Send(new Prompt("which instructions", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.StartsWith("Be brief.\n\nChanges are reviewed", LastSaid(thread));
    }

    [Fact]
    public async Task Stopping_at_a_codex_plan_ends_the_turn_at_once()
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex", PermissionMode.Plan);
        thread.Send(new Prompt("plan", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        await thread.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((false, ThreadStatus.Idle), (thread.IsBusy, thread.Status));
        Assert.StartsWith("**Plan, not approved**", Said(thread));
    }

    [Theory]
    [InlineData("accept", """{"permissions":{"network":{"enabled":true},"fileSystem":{""", "\"scope\":\"turn\"")]
    [InlineData("acceptForSession", """{"permissions":{"network":{"enabled":true},"fileSystem":{""", "\"scope\":\"session\"")]
    [InlineData("decline", """{"permissions":{},""", "\"scope\":\"turn\"")]
    public async Task Codex_can_ask_for_more_access(string choice, string granted, string scope)
    {
        await using var host = new TestHost();
        var thread = host.Thread("codex");
        thread.Send(new Prompt("more access", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        var request = Assert.Single(thread.Snapshot().Requests);
        Assert.Equal(("Codex asks for more access", "Use the network\nChange /data\nRead the folder for temporary files"), (request.Title, request.Detail));
        await thread.AnswerAsync(request.Id, new InputAnswer(choice));
        await WaitAsync(() => !thread.IsBusy);
        Assert.StartsWith(granted, Said(thread));
        Assert.Contains(scope, Said(thread));
    }

    [Fact]
    public async Task Claude_reviews_for_itself_where_the_model_can()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.Auto);
        Assert.Equal("auto", await AskMode(thread));
        Assert.Empty(Notices(thread));

        var older = host.Workspace.CreateThread(host.Project.Id, "claude", "claude-opus-4-6", null, PermissionMode.Auto, false);
        Assert.Equal("default", await AskMode(older));
        Assert.Contains("cannot use Auto", Assert.Single(Notices(older)));
        Assert.Equal(PermissionMode.Ask, older.Record.Mode); // What the user sees is what is in force.
    }

    [Fact]
    public async Task Leaving_auto_during_the_turn_is_not_a_failure()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.Auto);
        thread.Send(new Prompt("slow", []));
        await WaitAsync(() => Said(thread) == "working");
        thread.Configure("claude", null, null, PermissionMode.Ask);
        await WaitAsync(() => LastSaid(thread) == "now default");
        await thread.StopAsync();
        Assert.Equal("default", await AskMode(thread));
        Assert.DoesNotContain(Notices(thread), n => n.Contains("Auto"));
    }

    [Fact]
    public async Task Codex_names_its_reviewer_and_what_that_did_not_allow()
    {
        await using var host = new TestHost();
        async Task<ThreadController> Run(PermissionMode mode)
        {
            var thread = host.Thread("codex", mode);
            thread.Send(new Prompt("which reviewer", []));
            await WaitAsync(() => !thread.IsBusy);
            return thread;
        }
        var asks = await Run(PermissionMode.AutoEdit);
        Assert.Equal(("user", 0), (LastSaid(asks), Notices(asks).Count()));
        var auto = await Run(PermissionMode.Auto);
        Assert.Equal("auto_review", LastSaid(auto));
        Assert.Equal("Codex's reviewer did not allow rm -r x: It deletes files.", Assert.Single(Notices(auto)));
    }

    [Fact]
    public async Task Only_agents_with_a_reviewer_offer_auto()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude", PermissionMode.Auto);
        var view = new ThreadViewModel(host.Workspace, thread);
        Assert.Contains(view.ModeChoices, m => m.Mode == PermissionMode.Auto);
        view.Choose("acp", "default");
        view.Sync(true);
        Assert.Equal((PermissionMode.Ask, PermissionMode.Ask), (thread.Record.Mode, view.Mode.Mode));
        Assert.DoesNotContain(view.ModeChoices, m => m.Mode == PermissionMode.Auto);
        Assert.Equal(PermissionMode.Ask, host.Thread("acp", PermissionMode.Auto).Record.Mode);
    }

    [Fact]
    public async Task New_threads_start_with_the_mode_from_the_settings()
    {
        await using var host = new TestHost();
        host.Workspace.Settings.LastProviderId = "claude";
        var model = new MainViewModel(host.Workspace);
        void Default(PermissionMode? mode) => model.DefaultMode = MainViewModel.DefaultModes.Single(m => m.Mode == mode);
        async Task<ThreadViewModel> NewAsync()
        {
            model.NewThread(model.Projects[0]);
            var view = model.Selected!;
            view.Controller.Send(new Prompt("hello", []));
            await WaitAsync(() => !view.Controller.IsBusy);
            view.Sync(true);
            return view;
        }

        var first = await NewAsync();
        Assert.Equal(PermissionMode.Ask, first.Controller.Record.Mode);
        first.Mode = ThreadViewModel.Modes.Single(m => m.Mode == PermissionMode.Plan);
        Assert.Equal(PermissionMode.Plan, (await NewAsync()).Controller.Record.Mode); // The last one, as long as none is set.

        model.NewThread(model.Projects[0]);
        var unused = model.Selected!;
        Default(PermissionMode.FullAccess);
        Assert.Equal((PermissionMode.FullAccess, PermissionMode.Plan), (unused.Controller.Record.Mode, first.Controller.Record.Mode)); // Only the unused one follows.
        unused.Sync(true);
        unused.Mode = ThreadViewModel.Modes.Single(m => m.Mode == PermissionMode.AutoEdit);
        Default(PermissionMode.Auto);
        Assert.Equal(PermissionMode.AutoEdit, unused.Controller.Record.Mode); // It was chosen there.
        await NewAsync();
        Assert.Equal(PermissionMode.Auto, (await NewAsync()).Controller.Record.Mode); // Not what was chosen last.

        Default(null);
        Assert.Equal(PermissionMode.AutoEdit, (await NewAsync()).Controller.Record.Mode);

        Default(PermissionMode.Plan);
        await host.ReopenAsync();
        Assert.Equal(PermissionMode.Plan, host.Workspace.Settings.DefaultMode);
    }

    [Fact]
    public async Task Claude_tasks_become_a_checklist_and_answers_keep_a_named_row()
    {
        await using var host = new TestHost();
        var thread = host.Thread("claude");
        thread.Send(new Prompt("tasks", []));
        await WaitAsync(() => !thread.IsBusy);
        Assert.DoesNotContain(thread.Snapshot().Entries, e => e.Kind == EntryKind.Tool);
        Assert.Equal([new PlanStep("step 1", StepStatus.Completed), new PlanStep("step 2", StepStatus.Pending)], Assert.Single(thread.Snapshot().Entries, e => e.Kind == EntryKind.Plan).Plan!);

        thread.Send(new Prompt("question", []));
        await WaitAsync(() => thread.Status == ThreadStatus.NeedsInput);
        await thread.AnswerAsync(thread.Snapshot().Requests[0].Id, new InputAnswer(Answers: new Dictionary<string, string> { ["Which?"] = "A" }));
        await WaitAsync(() => !thread.IsBusy);
        Assert.Equal("Question answered", Assert.Single(thread.Snapshot().Entries, e => e.Kind == EntryKind.Tool).Tool!.Title);
    }

    [Fact]
    public void Claude_settings_from_the_shell_stay_unless_another_agent_set_them()
    {
        var own = new Dictionary<string, string> { ["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = "1" };
        ShellEnvironment.RemoveParentAgent(own);
        Assert.Single(own);
        var nested = new Dictionary<string, string> { ["CLAUDECODE"] = "1", ["CLAUDE_CODE_SESSION_ID"] = "x", ["HOME"] = "h" };
        ShellEnvironment.RemoveParentAgent(nested);
        Assert.Equal(["HOME"], nested.Keys);
    }
}
