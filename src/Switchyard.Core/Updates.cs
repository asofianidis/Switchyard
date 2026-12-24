using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Switchyard.Core;

public sealed record NewVersion(string Name, string Url);

/// <summary>Asks GitHub for the latest release. Nothing about the user is sent, and nothing is downloaded.</summary>
public sealed class Updates(HttpMessageHandler? handler = null)
{
    const string Repository = "asofianidis/Switchyard";

    public static Version Current { get; } = typeof(Updates).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);

    /// <summary>Null when this is the latest version, or when nothing was published yet.</summary>
    /// <exception cref="HttpRequestException">GitHub could not be reached or gave no useful answer.</exception>
    public async Task<NewVersion?> FindAsync(Version current)
    {
        using var client = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Switchyard", current.ToString()));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            using var response = await client.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest");
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            var release = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            var tag = release?["tag_name"]?.GetValue<string>() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out var latest) || latest <= current) return null;
            // Built here, so that the answer cannot lead anywhere else.
            return new NewVersion(latest.ToString(), $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}");
        }
        catch (Exception e) when (e is TaskCanceledException or JsonException or InvalidOperationException) { throw new HttpRequestException(e.Message, e); }
    }
}
