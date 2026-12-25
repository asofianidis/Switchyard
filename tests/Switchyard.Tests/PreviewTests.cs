using Switchyard.App.ViewModels;
using Switchyard.Core;

namespace Switchyard.Tests;

public class PreviewTests
{
    [Theory]
    [InlineData("3000", "http://localhost:3000/")]
    [InlineData(":8080", "http://localhost:8080/")]
    [InlineData(" localhost:5173/a?b=1 ", "http://localhost:5173/a?b=1")]
    [InlineData("app.test/x", "http://app.test/x")]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("http://example.com/", "http://example.com/")]
    [InlineData("file:///etc/passwd", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("99999", null)]
    [InlineData("two words", null)]
    [InlineData("", null)]
    public void Addresses_are_read_as_meant(string text, string? expected) => Assert.Equal(expected, WebAddress.Read(text)?.ToString());

    [Fact]
    public void Servers_are_found_in_output() => Assert.Equal(["http://localhost:4000", "http://localhost:5173/app/"],
        WebAddress.FindLocal("  Local:   http://localhost:5173/app/\n see https://example.com:3000/ and [docs](http://localhost:5173/app/)\nListening on http://0.0.0.0:4000."));

    [Fact]
    public async Task Every_thread_keeps_its_page()
    {
        await using var host = new TestHost();
        var (a, b) = (new ThreadViewModel(host.Workspace, host.Thread("acp")), new ThreadViewModel(host.Workspace, host.Thread("acp")));
        var preview = new PreviewViewModel("", _ => ["ready on http://localhost:3000"]);
        preview.Show(a);
        Assert.Equal(["http://localhost:3000"], preview.Found);
        preview.OpenCommand.Execute(preview.Found[0]);
        Assert.Equal("http://localhost:3000/", preview.Page!.ToString());
        preview.Arrived(new Uri("http://localhost:3000/login"), true);
        preview.Show(b);
        Assert.Null(preview.Page);
        preview.Address = "not one";
        preview.GoCommand.Execute(null);
        Assert.NotNull(preview.Problem);
        preview.Show(a);
        Assert.Equal(("http://localhost:3000/login", null), (preview.Address, preview.Problem));
        preview.Arrived(new Uri("http://localhost:3000/login"), false);
        Assert.Contains("localhost:3000 did not answer", preview.Problem);
    }
}
