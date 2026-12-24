using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Switchyard.App.ViewModels;
using Switchyard.App.Views;
using Switchyard.Core;
using Switchyard.Core.Threads;

// Drives the real window without a display and saves pictures of it.
// Usage: UiCheck <output folder> <project folder>
// Needs an installed, signed-in Claude Code, which the app must find without help.
var (output, projectPath) = (args[0], args[1]);
Directory.CreateDirectory(output);
var failures = 0;
var session = HeadlessUnitTestSession.StartNew(typeof(Entry));
// Returning a value selects the overload that waits for the whole run.
await session.Dispatch<int>(async () =>
{
    var store = new AppStore(Path.Combine(output, "home"));
    var workspace = new Workspace(store);
    var model = new MainViewModel(workspace);
    var window = new MainWindow { DataContext = model, Width = 1360, Height = 860 };
    window.Show();
    Shot("1-empty");

    model.AddProject(projectPath);
    var thread = model.Selected!;
    await Until(() => model.Providers.All(p => p.Summary != "Checking…"), 40, "provider scan");
    Check(thread.Provider?.Id == "claude" && thread.Providers.All(p => model.Found.Any(f => f.Info.Id == p.Id)), "only installed providers are offered: " + string.Join(", ", thread.Providers.Select(p => p.Name)));
    thread.Model = thread.Models.First(m => m.Id == "haiku");
    await Until(() => model.Repository.PullRequest is not null || model.Repository.GitHubProblem is not null, 40, "pull request");
    Shot("2-new-thread");

    var input = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Input");
    input.Focus();
    window.KeyTextInput("Append a line saying hello from switchyard to README.md using the Edit tool. Then reply with a short markdown summary: a heading, two bullets, one `inline code`, and a tiny fenced go code block.");
    window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    Check(input.Text is null or "", "Enter sends and clears the composer");
    await Until(() => thread.Requests.Count > 0 || !thread.Controller.IsBusy, 90, "approval");
    Check(thread.Requests.Count == 1, "an approval card appears");
    model.Repository.Tab = 1;
    Shot("3-approval");

    // A second agent works while the first one waits.
    model.NewThreadCommand.Execute(null);
    var second = model.Selected!;
    Check(second != thread, "a second thread opens");
    second.Provider = second.Providers.First(p => p.Id == "claude");
    second.Model = second.Models.First(m => m.Id == "haiku");
    second.Mode = ThreadViewModel.Modes.First(m => m.Mode == PermissionMode.Plan);
    second.Draft = "In two sentences, what does this repository do? Read only README.md.";
    second.SendCommand.Execute(null);
    await Until(() => second.Status == ThreadStatus.Running && second.Entries.Count > 1, 60, "second agent running");
    Check(thread.Status == ThreadStatus.NeedsInput, "the first thread still waits");
    Shot("4-parallel");

    model.SelectCommand.Execute(thread);
    await Pump(300);
    var allow = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Allow");
    Click(allow);
    for (var i = 0; i < 6 && thread.Controller.IsBusy; i++)
    {
        await Until(() => !thread.Controller.IsBusy || thread.Requests.Count > 0, 90, "first agent");
        foreach (var r in thread.Requests.ToList()) await r.ChooseCommand.ExecuteAsync(r.Choices[0]);
        await Pump(200);
    }
    Check(File.ReadAllText(Path.Combine(projectPath, "README.md")).Contains("hello from switchyard", StringComparison.OrdinalIgnoreCase), "the edit is on disk");
    await Until(() => model.Repository.HasChanges, 20, "changes panel");
    model.Repository.Tab = 0;
    model.Repository.SelectedFile = model.Repository.Files.First();
    foreach (var tool in thread.Entries.OfType<ToolEntry>().Where(t => t.Diff is not null).Take(1)) tool.Expanded = true;
    await Pump(600);
    Shot("5-changes");
    await Until(() => !second.Controller.IsBusy, 90, "second agent");

    model.ToggleSettingsCommand.Execute(null);
    await Until(() => model.Providers.All(p => p.Summary != "Checking…"), 40, "provider checks");
    Shot("6-providers");
    model.Found.First().ShowAdvanced = true;
    await Pump(200);
    Shot("6b-advanced");
    model.ToggleSettingsCommand.Execute(null);
    Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
    await Pump(300);
    Shot("7-light");
    window.Width = 820; window.Height = 600;
    await Pump(300);
    Shot("8-narrow");
    window.Width = 1360; window.Height = 860;
    Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
    await Pump(300);
    Shot("9-dark");
    window.Close();
    Console.WriteLine("closing");
    var clock = System.Diagnostics.Stopwatch.StartNew();
    await workspace.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
    Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"agents closed in {clock.Elapsed.TotalSeconds:0.0}s");
    return 0;

    void Click(Control control)
    {
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
    }
    void Shot(string name)
    {
        model.Flush();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.CaptureRenderedFrame()!.Save(Path.Combine(output, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
    async Task Pump(int ms) { for (var t = 0; t < ms; t += 25) { await Task.Delay(25); model.Flush(); Dispatcher.UIThread.RunJobs(); } }
    async Task Until(Func<bool> condition, int seconds, string what)
    {
        for (var i = 0; i < seconds * 20 && !condition(); i++) { await Task.Delay(50); model.Flush(); }
        Check(condition(), $"reached: {what}");
    }
}, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(6));
Console.WriteLine("done");
Environment.Exit(failures); // The headless session's own thread can outlive the run.

void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) failures++; }

public static class Entry
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Switchyard.App.App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
