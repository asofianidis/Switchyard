using Switchyard.Core;
using Switchyard.Core.Git;

namespace Switchyard.Tests;

public class ProjectIconTests
{
    [Fact]
    public void The_likeliest_icon_comes_first() => Assert.Equal(
        ["public/favicon.svg", "public/favicon.ico", "apps/web/public/favicon-32x32.png", "public/apple-touch-icon.png", "app-icon.svg", "src-tauri/icons/icon.png", "logo.png"],
        ProjectIcon.Rank(["logo.png", "src-tauri/icons/icon.png", "app-icon.svg", "public/apple-touch-icon.png", "public/favicon.ico", "public/favicon.svg", "apps/web/public/favicon-32x32.png",
            "node_modules/x/favicon.ico", "tests/site/favicon.ico", "src/components/icon.svg", "src/favicon.ts", "public/icons/arrow.svg", "docs/partners/logo.png"]));

    [Fact]
    public void A_bigger_icon_goes_before_a_smaller_one() => Assert.Equal(
        ["public/favicon-96x96.png", "public/favicon-32x32.png", "public/favicon.png", "public/favicon.ico", "public/apple-touch-icon.png", "public/favicon-16x16.png"],
        ProjectIcon.Rank(["public/favicon-16x16.png", "public/favicon-32x32.png", "public/favicon-96x96.png", "public/favicon.ico", "public/favicon.png", "public/apple-touch-icon.png"]));

    [Fact]
    public async Task A_folder_that_git_leaves_out_or_cannot_read_still_has_its_icon()
    {
        await using var host = new TestHost();
        var git = new GitService();
        var root = Directory.CreateDirectory(Path.Combine(host.Root, "outer")).FullName;
        await git.InitializeAsync(root);
        File.WriteAllText(Path.Combine(root, ".gitignore"), "inner/\n");
        var inner = Path.Combine(root, "inner");
        foreach (var file in (string[])["public/favicon.svg", "deep/er/favicon.svg"])
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(inner, file))!);
            File.WriteAllText(Path.Combine(inner, file), "");
        }
        async Task CheckAsync() => Assert.Equal(["public/favicon.svg"], (await ProjectIcon.FindAsync(git, inner)).Select(f => Path.GetRelativePath(inner, f).Replace('\\', '/')));
        await CheckAsync();
        File.WriteAllText(Path.Combine(root, ".git", "config"), "[broken");
        Assert.Null(await git.ListFilesAsync(inner));
        await CheckAsync();
    }

    [Theory]
    [InlineData("Switchyard", "SW")]
    [InlineData("dbms-tool", "DT")]
    [InlineData("discord-wordle-solver", "DW")]
    [InlineData("ApexQCSoftware", "AQ")]
    [InlineData("myApp", "MA")]
    [InlineData("API", "AP")]
    [InlineData("x", "X")]
    [InlineData("web2", "W2")]
    [InlineData("élan vital", "ÉV")]
    [InlineData("--", "#")]
    public void Letters_come_from_the_words_of_the_name(string name, string letters) => Assert.Equal(letters, ProjectIcon.Letters(name));

    [Fact]
    public async Task Only_the_usual_places_count_without_git()
    {
        var root = Directory.CreateTempSubdirectory("switchyard-icon-").FullName;
        try
        {
            foreach (var file in (string[])["public/favicon.ico", "deep/er/favicon.svg", "icon.png"])
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, file))!);
                File.WriteAllText(Path.Combine(root, file), "");
            }
            Assert.Equal(["public/favicon.ico", "icon.png"], (await ProjectIcon.FindAsync(new GitService(), root)).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));
            Assert.Empty(await ProjectIcon.FindAsync(new GitService(), Path.Combine(root, "gone")));
        }
        finally { Directory.Delete(root, true); }
    }
}
