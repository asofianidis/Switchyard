using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Switchyard.Core;

/// <param name="File">What to download for this computer. Null when the release has nothing for it.</param>
public sealed record NewVersion(string Name, string Url, ReleaseFile? File = null);

/// <param name="Sha256">What GitHub says the file's hash is, in lowercase hex.</param>
public sealed record ReleaseFile(string Name, string Url, string Sha256);

/// <summary>Asks GitHub for the latest release. Nothing about the user is sent, and a file is only downloaded when they ask for it.</summary>
public sealed class Updates(HttpMessageHandler? handler = null)
{
    const string Repository = "asofianidis/Switchyard";

    public static Version Current { get; } = typeof(Updates).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);

    /// <summary>The name that packaging/package.sh gives to the download for this computer.</summary>
    public static string FileFor(string version)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        return $"Switchyard-{version}-" + (OperatingSystem.IsMacOS() ? $"osx-{(arm ? "arm64" : "x64")}.dmg"
            : OperatingSystem.IsWindows() ? "win-x64-setup.exe"
            : $"linux-{(arm ? "arm64" : "x64")}.{(File.Exists("/usr/bin/dpkg") ? "deb" : "tar.gz")}");
    }

    /// <summary>Saves the file in a folder, once its hash is right. Returns its path.</summary>
    /// <exception cref="HttpRequestException">It could not be downloaded, or it is not the file that was published.</exception>
    public async Task<string> DownloadAsync(ReleaseFile file, string folder, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        using var client = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Switchyard", Current.ToString()));
        Directory.CreateDirectory(folder);
        var (path, partial) = (Path.Combine(folder, file.Name), Path.Combine(folder, file.Name + ".part"));
        try
        {
            using var response = await client.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var from = await response.Content.ReadAsStreamAsync(ct))
            await using (var to = File.Create(partial))
            {
                var (buffer, done) = (new byte[128 * 1024], 0L);
                while (await from.ReadAsync(buffer, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(60), ct) is > 0 and var read)
                {
                    hash.AppendData(buffer, 0, read);
                    await to.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (response.Content.Headers.ContentLength is > 0 and var length) progress?.Report((double)done / length);
                }
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256) throw new HttpRequestException("The download is not the file that was published.");
            File.Move(partial, path, overwrite: true);
            await MarkAsDownloadedAsync(path);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or TaskCanceledException) { throw new HttpRequestException(e.Message, e); }
        finally { try { File.Delete(partial); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>As browsers do, so that the system checks who signed the file before it runs.</summary>
    static async Task MarkAsDownloadedAsync(string path)
    {
        if (OperatingSystem.IsWindows()) await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        else if (OperatingSystem.IsMacOS()) await ProcessRunner.RunAsync("xattr", ["-w", "com.apple.quarantine", $"0081;{DateTimeOffset.UtcNow.ToUnixTimeSeconds():x};Switchyard;", path]);
    }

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
            var wanted = FileFor(tag.TrimStart('v'));
            var digest = (release?["assets"] as JsonArray)?.FirstOrDefault(a => (string?)a?["name"] == wanted)?["digest"]?.GetValue<string>();
            return new NewVersion(latest.ToString(), $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}",
                digest?.StartsWith("sha256:", StringComparison.Ordinal) == true ? new ReleaseFile(wanted, $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{wanted}", digest[7..].ToLowerInvariant()) : null);
        }
        catch (Exception e) when (e is TaskCanceledException or JsonException or InvalidOperationException) { throw new HttpRequestException(e.Message, e); }
    }
}
