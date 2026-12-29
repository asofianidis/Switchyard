using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Switchyard.App.ViewModels;
using Switchyard.App.Views;
using Switchyard.Core;
using Switchyard.Core.Providers;
using Switchyard.Core.Threads;
using Switchyard.Tests;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)] // There is one screen and one keyboard.

namespace Switchyard.WindowTests;

/// <summary>The real window without a display, on a small repository, driven by mouse and keyboard, with the fake agent as Claude.</summary>
sealed class WindowHost
{
    static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(Entry)));

    static class Entry
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Switchyard.App.App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    public string Repo { get; private init; } = "";
    public Workspace Workspace { get; private init; } = null!;
    public MainViewModel Model { get; private init; } = null!;
    public MainWindow Window { get; private init; } = null!;
    public ThreadViewModel Thread => Model.Selected!;

    static readonly RepoTemplate Template = new(async path =>
    {
        File.WriteAllText(Path.Combine(path, "a.txt"), "one\ntwo\n");
        File.WriteAllText(Path.Combine(path, "b.txt"), "b\n");
        foreach (string[] args in new[] { new[] { "init", "-b", "main" }, ["config", "user.name", "Test"], ["config", "user.email", "test@example.com"], ["config", "commit.gpgsign", "false"], ["config", "core.autocrlf", "false"], ["add", "."], ["commit", "-m", "first"], ["branch", "other"] })
            Assert.True((await ProcessRunner.RunAsync("git", args, path)).Ok);
    });

    public static async Task RunAsync(Func<WindowHost, Task> test, IReadOnlyList<ProviderInstance>? instances = null)
    {
        var root = Directory.CreateTempSubdirectory("switchyard-window-").FullName;
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        await Template.CopyToAsync(repo);
        try
        {
            await Session.Value.Dispatch<int>(async () =>
            {
                var store = new AppStore(Path.Combine(root, "home"));
                var settings = store.LoadSettings();
                settings.For("claude").ExecutablePath = Path.Combine(AppContext.BaseDirectory, "Switchyard.FakeAgent" + (OperatingSystem.IsWindows() ? ".exe" : ""));
                settings.LastProviderId = "claude";
                store.SaveSettings(settings);
                var workspace = new Workspace(store) { LookForInstances = () => Task.FromResult(instances ?? []) }; // Not what this computer has.
                var model = new MainViewModel(workspace) { Notify = (_, _, _, _) => { }, BlockSleep = _ => { } };
                var window = new MainWindow { DataContext = model, Width = 1500, Height = 860 };
                window.Show();
                model.AddProject(repo);
                var host = new WindowHost { Repo = repo, Workspace = workspace, Model = model, Window = window };
                try
                {
                    // Lists fill again when an agent is found, which can take the button away that a test is about to click.
                    await host.UntilAsync(() => workspace.Catalog.Drivers.All(d => workspace.GetStatus(d.Info.Id) is not null), "the search for agents");
                    await host.PumpAsync();
                    await test(host);
                }
                catch when (Environment.GetEnvironmentVariable("SWITCHYARD_SHOTS") is { Length: > 0 }) { host.Shot("failed"); throw; }
                finally { model.CloseTerminals(); window.Close(); await workspace.DisposeAsync(); }
                return 0;
            }, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2));
        }
        finally
        {
            for (var tries = 0; tries < 50; tries++)
            {
                try
                {
                    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
                    Directory.Delete(root, true);
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
            }
        }
    }

    public async Task PumpAsync(int ms = 200)
    {
        // By the clock, because a delay of 20 ms takes over 30 on Windows.
        var clock = Stopwatch.StartNew();
        do { await Task.Delay(20); Model.Flush(); Dispatcher.UIThread.RunJobs(); } while (clock.ElapsedMilliseconds < ms);
    }

    public async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 1000 && !condition(); i++) await PumpAsync(20);
        Assert.True(condition(), $"Never happened: {what}. Message: {Model.Message}");
        await PumpAsync(60);
    }

    public IEnumerable<T> All<T>() where T : Control => Window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
    public T Named<T>(string name) where T : Control => All<T>().First(c => c.Name == name);
    /// <summary>By what it says, or by the name that a screen reader gives an icon.</summary>
    public Button Button(string text) => All<Button>().LastOrDefault(b => b.Content as string == text || AutomationProperties.GetName(b) == text) ?? throw new InvalidOperationException($"There is no button “{text}”.");
    public string? Focused => (Window.FocusManager!.GetFocusedElement() as Control)?.Name;

    public async Task ClickAsync(Control control)
    {
        await PumpAsync(60);
        var at = control.TranslatePoint(new Point(Math.Min(12, control.Bounds.Width / 2), Math.Min(10, control.Bounds.Height / 2)), Window) ?? throw new InvalidOperationException("The control is gone.");
        Window.MouseMove(at);
        Window.MouseDown(at, MouseButton.Left);
        Window.MouseUp(at, MouseButton.Left);
        await PumpAsync();
    }

    public async Task DragAsync(Control control, double by)
    {
        var from = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
        Window.MouseDown(from, MouseButton.Left);
        for (var step = 1; step <= 4; step++) { Window.MouseMove(from + new Point(by * step / 4, 0)); await PumpAsync(40); }
        Window.MouseUp(from + new Point(by, 0), MouseButton.Left);
        await PumpAsync();
    }

    public async Task TypeAsync(string text) { Window.KeyTextInput(text); await PumpAsync(); }

    public async Task PressAsync(PhysicalKey key, bool command = false)
    {
        Window.KeyPressQwerty(key, !command ? RawInputModifiers.None : OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        await PumpAsync();
    }

    public async Task SendAsync(string text)
    {
        Named<TextBox>("Input").Focus();
        await TypeAsync(text);
        await PressAsync(PhysicalKey.Enter);
    }

    /// <summary>Saves a picture when SWITCHYARD_SHOTS names a folder.</summary>
    public void Shot(string name)
    {
        if (Environment.GetEnvironmentVariable("SWITCHYARD_SHOTS") is not { Length: > 0 } folder) return;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name + ".png"), new PngBitmapEncoderOptions());
    }
}
