using System.Net;
using Switchyard.Core;

namespace Switchyard.Tests;

public class UpdateTests
{
    sealed class Answer(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Contains(request.RequestUri!.ToString(), (string[])["https://api.github.com/repos/asofianidis/Switchyard/releases/latest", $"https://github.com/asofianidis/Switchyard/releases/download/v1.3.0/{Updates.FileFor("1.3.0")}"]);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData("""{"tag_name":"v1.3.0","html_url":"https://elsewhere.example"}""", "1.3.0")]
    [InlineData("""{"tag_name":"v1.10.0"}""", "1.10.0")]
    [InlineData("""{"tag_name":"v1.2.0"}""", null)]
    [InlineData("""{"tag_name":"v1.1.9"}""", null)]
    [InlineData("""{"tag_name":"nightly"}""", null)]
    public async Task Only_a_later_version_counts(string body, string? expected)
    {
        var found = await new Updates(new Answer(HttpStatusCode.OK, body)).FindAsync(new Version(1, 2, 0));
        Assert.Equal(expected, found?.Name);
        if (found is not null) Assert.Equal($"https://github.com/asofianidis/Switchyard/releases/tag/v{expected}", found.Url);
    }

    [Fact]
    public async Task The_file_for_this_computer_is_downloaded_and_checked()
    {
        var name = Updates.FileFor("1.3.0");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("new"u8));
        string Release(string digest) => $$"""{"tag_name":"v1.3.0","assets":[{"name":"other"},{"name":"{{name}}","digest":{{digest}},"browser_download_url":"https://elsewhere.example"}]}""";
        async Task<ReleaseFile?> Find(string digest) => (await new Updates(new Answer(HttpStatusCode.OK, Release(digest))).FindAsync(new Version(1, 2, 0)))!.File;
        Assert.Null(await Find("null")); // Nothing to check it with.
        var file = await Find($"\"sha256:{hash}\"");
        Assert.Equal($"https://github.com/asofianidis/Switchyard/releases/download/v1.3.0/{name}", file!.Url);

        var folder = Directory.CreateTempSubdirectory("switchyard-").FullName;
        try
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => new Updates(new Answer(HttpStatusCode.OK, "changed")).DownloadAsync(file, folder));
            Assert.Empty(Directory.GetFiles(folder));
            Assert.Equal("new", await File.ReadAllTextAsync(await new Updates(new Answer(HttpStatusCode.OK, "new")).DownloadAsync(file, folder)));
            Assert.Equal(name, Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task No_release_is_no_news_and_other_answers_are_errors()
    {
        Assert.Null(await new Updates(new Answer(HttpStatusCode.NotFound, "")).FindAsync(new Version(1, 0, 0)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new Updates(new Answer(HttpStatusCode.Forbidden, "")).FindAsync(new Version(1, 0, 0)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new Updates(new Answer(HttpStatusCode.OK, "<html>")).FindAsync(new Version(1, 0, 0)));
        Assert.True(Updates.Current > new Version(0, 0, 0));
    }
}
