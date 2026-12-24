using Switchyard.App.ViewModels;
using Switchyard.Core;
using Switchyard.Core.Providers;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class SearchTests
{
    [Fact]
    public async Task Search_covers_titles_and_messages_of_archived_threads_too()
    {
        await using var host = new TestHost();
        var said = host.Thread("acp");
        said.Send(new Prompt($"first\n{new string('x', 60)} the Needle is here {new string('y', 200)}", []));
        await WaitAsync(() => !said.IsBusy);
        said.SetArchived(true);
        var titled = host.Thread("acp");
        titled.Rename("Find the needle");
        titled.Record.UpdatedAt = DateTimeOffset.Now.AddDays(-5);
        host.Thread("acp").Rename("Something else");

        var found = host.Workspace.Search("needle");
        Assert.Equal([titled, said], found.Select(f => f.Thread));
        Assert.Null(found[0].Snippet);
        Assert.Matches("^….*the Needle is here.*…$", found[1].Snippet);
        Assert.Empty(host.Workspace.Search("haystack"));
    }

    [Fact]
    public async Task Find_steps_through_matches_and_loads_older_messages()
    {
        await using var host = new TestHost();
        var thread = host.Thread("acp");
        for (var i = 0; i < 400; i++) thread.Record.Entries.Add(new ThreadEntry { Id = $"{i}", Kind = EntryKind.User, Text = i is 5 or 200 or 399 ? "a Match" : "other" });
        var view = new ThreadViewModel(host.Workspace, thread);
        view.Sync(true);
        var shown = new List<string?>();
        view.Reveal += e => shown.Add(e?.Entry.Id);
        view.IsFinding = true;
        view.FindText = "match";
        Assert.Equal("3 of 3", view.FindLabel);
        view.FindOlderCommand.Execute(null);
        view.FindOlderCommand.Execute(null);
        Assert.Equal("1 of 3", view.FindLabel);
        view.FindOlderCommand.Execute(null);
        view.FindNewerCommand.Execute(null);
        view.FindText = "absent";
        Assert.Equal("No matches", view.FindLabel);
        Assert.Equal(["399", "200", "5", "399", "5", null], shown);
    }

    [Fact]
    public void Editors_get_the_folder_and_custom_commands_their_arguments()
    {
        var folder = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try
        {
            var (code, mine) = OperatingSystem.IsWindows() ? ("code.exe", "mine.exe") : ("code", "mine");
            foreach (var name in (string[])[code, mine])
            {
                File.WriteAllText(Path.Combine(folder, name), "");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(folder, name), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            var env = new Dictionary<string, string> { ["PATH"] = folder };
            var (program, arguments) = Editors.Plan(null, "/p", "/p/a b.cs", env);
            Assert.Equal(Path.Combine(folder, code), program);
            Assert.Equal(["/p", "/p/a b.cs"], arguments);
            Assert.Equal(["/p"], Editors.Plan("code", "/p", null, env).Arguments);
            (program, arguments) = Editors.Plan("mine --wait \"x y\"", "/p", "/p/a b.cs", env);
            Assert.Equal(Path.Combine(folder, mine), program);
            Assert.Equal(["--wait", "x y", "/p/a b.cs"], arguments);
            if (!OperatingSystem.IsWindows())
            {
                // An uninstalled app leaves a dead link, which must not hide the editors after it.
                var links = Directory.CreateDirectory(Path.Combine(folder, "links")).FullName;
                File.CreateSymbolicLink(Path.Combine(links, "code"), Path.Combine(folder, "gone"));
                env["PATH"] = links + Path.PathSeparator + folder;
                Assert.Equal(Path.Combine(folder, code), Editors.Plan("code", "/p", null, env).Program);
            }
            Assert.Equal(["/p", "-g", "/p/a b.cs:7"], Editors.Plan("code", "/p", "/p/a b.cs", env, 7).Arguments);
            Assert.Equal(["+7", "/p/a b.cs"], Editors.Plan("mine +{line} {file}", "/p", "/p/a b.cs", env, 7).Arguments);
            Assert.Throws<FileNotFoundException>(() => Editors.Plan("absent", "/p", null, env));
        }
        finally { Directory.Delete(folder, true); }
    }
}
