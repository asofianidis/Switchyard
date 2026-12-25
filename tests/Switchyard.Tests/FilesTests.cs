using Switchyard.App.Controls;
using Switchyard.App.ViewModels;
using Switchyard.Core;

namespace Switchyard.Tests;

public class FilesTests
{
    [Fact]
    public void A_tree_shows_open_folders_with_folders_first()
    {
        var tree = new FileTree(["b.txt", "src/x/deep.cs", "src/a.cs", "A.txt", "docs/read.md", "src/B.cs"]);
        Assert.Equal(["docs", "src", "A.txt", "b.txt"], tree.Rows(new HashSet<string>()).Select(r => r.Path));
        var rows = tree.Rows(new HashSet<string> { "src", "src/x", "gone" });
        Assert.Equal(["docs", "src", "src/x", "src/x/deep.cs", "src/a.cs", "src/B.cs", "A.txt", "b.txt"], rows.Select(r => r.Path));
        Assert.Equal([0, 0, 1, 2, 1, 1, 0, 0], rows.Select(r => r.Depth));
        Assert.Equal(["src/x/deep.cs"], tree.Find("DEEP").Select(r => r.Path));
        Assert.Equal(["A.txt", "b.txt"], tree.Find("txt").Select(r => r.Path));
    }

    [Fact]
    public void Saving_keeps_the_mark_and_the_line_endings()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. "one\r\ntwo\n"u8]);
            var file = TextFile.Read(path);
            Assert.Equal("one\r\ntwo\n", file.Text);
            file.Save(file.Text + "é");
            Assert.Equal([0xEF, 0xBB, 0xBF, .. "one\r\ntwo\né"u8], File.ReadAllBytes(path));
            Assert.False(file.ChangedOnDisk());
            File.WriteAllText(path, "other");
            Assert.True(file.ChangedOnDisk());

            File.WriteAllBytes(path, [0x50, 0x4B, 0, 1]);
            Assert.Contains("not a text file", Assert.Throws<IOException>(() => TextFile.Read(path)).Message);
            File.WriteAllBytes(path, [0x63, 0x61, 0x66, 0xE9]); // Latin-1, which would be damaged by saving it.
            Assert.Contains("not a text file", Assert.Throws<IOException>(() => TextFile.Read(path)).Message);
            File.WriteAllBytes(path, new byte[2_000_001]);
            Assert.Contains("too big", Assert.Throws<IOException>(() => TextFile.Read(path)).Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("a\n\tb\n", false, 4)]
    [InlineData("a\n  b\n    c\n", true, 2)]
    [InlineData("/*\n * a\n */\n    b\n", true, 4)]
    [InlineData("", true, 4)]
    public void Indentation_follows_the_file(string text, bool spaces, int size) => Assert.Equal((spaces, size), CodeEditor.IndentOf(text));

    static async Task<(FilesViewModel Files, List<string> Said, List<(string Text, Func<Task> Yes)> Asked)> OpenAsync(TestHost host, ThreadViewModel thread)
    {
        List<string> said = [];
        List<(string, Func<Task>)> asked = [];
        var files = new FilesViewModel(host.Workspace, said.Add, (text, _, yes) => asked.Add((text, yes)));
        files.Show(thread);
        await files.RefreshAsync();
        return (files, said, asked);
    }

    static void Open(FilesViewModel files, string name) => files.OpenCommand.Execute(files.Rows.Single(r => r.Name == name));

    /// <summary>Runs all of a test on one thread, as a window does, because an open file belongs to the thread that opened it.</summary>
    static Task OnOneThread(Func<Task> test)
    {
        var done = new TaskCompletionSource();
        var context = new Queued();
        new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var running = test();
            running.ContinueWith(_ => context.Work.CompleteAdding(), TaskScheduler.Default);
            foreach (var work in context.Work.GetConsumingEnumerable()) work();
            if (running.Exception is { } failed) done.SetException(failed.InnerExceptions); else done.SetResult();
        }) { IsBackground = true }.Start();
        return done.Task;
    }

    sealed class Queued : SynchronizationContext
    {
        public System.Collections.Concurrent.BlockingCollection<Action> Work { get; } = [];
        public override void Post(SendOrPostCallback d, object? state) { try { Work.Add(() => d(state)); } catch (InvalidOperationException) { } } // The test is over.
    }

    [Fact]
    public Task What_an_agent_writes_shows_and_is_not_overwritten_unasked() => OnOneThread(async () =>
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        var (files, said, asked) = await OpenAsync(host, new ThreadViewModel(host.Workspace, host.Thread("acp")));
        var path = Path.Combine(host.Project.Path, "a.txt");
        Open(files, "a.txt");
        var file = files.Current!;
        File.WriteAllText(path, "by the agent\n");
        await files.RefreshAsync();
        Assert.Equal(("by the agent\n", false), (file.Document.Text, file.Unsaved));

        file.Document.Insert(0, "mine ");
        File.WriteAllText(path, "by the agent again\n");
        await files.RefreshAsync();
        Assert.Equal(("mine by the agent\n", true, true), (file.Document.Text, file.Unsaved, file.Conflicts));
        files.SaveCommand.Execute(null);
        Assert.Contains("was changed on disk", Assert.Single(asked).Text);
        Assert.Equal("by the agent again\n", File.ReadAllText(path));
        await asked[0].Yes();
        Assert.Equal("mine by the agent\n", File.ReadAllText(path));
        Assert.Equal((false, false), (file.Unsaved, file.Conflicts));

        file.Document.Insert(0, "not ");
        files.DiscardCommand.Execute(null);
        await asked[1].Yes();
        Assert.Equal(("mine by the agent\n", false), (file.Document.Text, file.Unsaved));

        file.Document.Insert(0, "x");
        File.Delete(path);
        files.SaveCommand.Execute(null);
        Assert.Contains("was deleted", asked[2].Text);
        files.DiscardCommand.Execute(null);
        await asked[3].Yes();
        Assert.Null(files.Current);
        Assert.Empty(files.Unsaved);
        Assert.Empty(said);
    });

    [Fact]
    public Task Unsaved_changes_stay_while_looking_elsewhere() => OnOneThread(async () =>
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        File.WriteAllText(Path.Combine(host.Project.Path, "b.txt"), "b\n");
        var (here, loose) = (new ThreadViewModel(host.Workspace, host.Thread("acp")), new ThreadViewModel(host.Workspace, host.Workspace.CreateThread(host.Workspace.Loose.Id, "acp", null, null, PermissionMode.Ask, false)));
        var (files, _, _) = await OpenAsync(host, here);
        Open(files, "a.txt");
        files.Current!.Document.Insert(0, "mine ");
        files.CloseCommand.Execute(null);
        Assert.Equal([true, false], files.Rows.Select(r => r.Unsaved));
        Assert.Equal(["a.txt"], files.Unsaved);
        Open(files, "b.txt");
        Assert.Equal("b\n", files.Current!.Document.Text);

        files.Show(loose);
        await files.RefreshAsync();
        Assert.Null(files.Current);
        Assert.Empty(files.Rows);
        Assert.Equal(["a.txt"], files.Unsaved);

        files.Show(here);
        Assert.Equal("b.txt", files.Current!.Name); // Where the user was.
        files.CloseCommand.Execute(null);
        await files.RefreshAsync();
        Open(files, "a.txt");
        Assert.Equal("mine one\ntwo\n", files.Current!.Document.Text);
        files.SaveCommand.Execute(null);
        files.CloseCommand.Execute(null);
        Assert.Empty(files.Unsaved);
        Assert.DoesNotContain(files.Rows, r => r.Unsaved);
        Assert.Equal("mine one\ntwo\n", File.ReadAllText(Path.Combine(host.Project.Path, "a.txt")));
    });

    [Fact]
    public async Task Ignored_and_deleted_files_are_not_listed_and_others_say_why_they_do_not_open()
    {
        await using var host = new TestHost();
        await host.InitRepoAsync();
        File.WriteAllText(Path.Combine(host.Project.Path, ".gitignore"), "secret.txt\n");
        File.WriteAllText(Path.Combine(host.Project.Path, "secret.txt"), "x");
        File.WriteAllBytes(Path.Combine(host.Project.Path, "picture.bin"), [0, 1, 2]);
        File.Delete(Path.Combine(host.Project.Path, "a.txt"));
        var (files, said, _) = await OpenAsync(host, new ThreadViewModel(host.Workspace, host.Thread("acp")));
        Assert.Equal([".gitignore", "picture.bin"], files.Rows.Select(r => r.Name));
        Open(files, "picture.bin");
        Assert.True(files.IsBrowsing);
        Assert.Contains("not a text file", Assert.Single(said));
    }
}
