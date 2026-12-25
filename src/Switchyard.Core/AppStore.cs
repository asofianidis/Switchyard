using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Switchyard.Core;

/// <summary>Plain JSON files, one per thread. Writes are atomic, and unreadable files are kept aside.</summary>
public sealed class AppStore : IDisposable
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public AppStore(string? home = null)
    {
        // In full and in the system's own spelling, because paths inside it are saved and compared.
        Home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home ?? (Environment.GetEnvironmentVariable("SWITCHYARD_HOME") is { Length: > 0 } chosen ? chosen
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Switchyard"))));
        Directory.CreateDirectory(Path.Combine(Home, "threads"));
    }

    public string Home { get; }
    FileStream? _lock;

    /// <summary>Claims the data folder until this process ends. False when another copy of the app has it.</summary>
    public bool TryLock()
    {
        try
        {
            _lock ??= new FileStream(Path.Combine(Home, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }

    string CallPath => Path.Combine(Home, "show");
    string CallThreadPath => Path.Combine(Home, "show-thread");
    FileSystemWatcher? _calls;

    /// <summary>Asks the copy of the app that is running to show itself, and a thread if one is given. False when it does not answer.</summary>
    public bool CallRunning(string? threadId = null)
    {
        try
        {
            // Written first, because the other file is what the running copy waits for.
            if (threadId is null) File.Delete(CallThreadPath); else File.WriteAllText(CallThreadPath, threadId);
            File.WriteAllText(CallPath, "");
            for (var i = 0; i < 40; i++) { if (!File.Exists(CallPath)) return true; Thread.Sleep(50); }
            File.Delete(CallPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not call the running app", e); }
        return false;
    }

    /// <summary>Answers such calls. Raised from any thread.</summary>
    public void OnCalled(Action<string?> show)
    {
        try
        {
            File.Delete(CallPath);
            _calls = new FileSystemWatcher(Home, "show");
            _calls.Created += (_, _) =>
            {
                string? thread = null;
                for (var i = 0; ; i++)
                {
                    if (!File.Exists(CallPath)) return; // Word of an earlier call, or the caller gave up.
                    try
                    {
                        if (File.Exists(CallThreadPath)) { thread = File.ReadAllText(CallThreadPath); File.Delete(CallThreadPath); }
                        File.Delete(CallPath);
                        break;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Windows does not delete a file that the caller, or a virus scanner, still has open.
                        if (i == 40) { Log.Write("Could not answer a second start", e); return; }
                        Thread.Sleep(25);
                    }
                }
                show(thread);
            };
            _calls.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not listen for a second start", e); }
    }

    public void Dispose() { _calls?.Dispose(); _lock?.Dispose(); }

    string ThreadPath(string id) => Path.Combine(Home, "threads", id + ".json");

    public AppSettings LoadSettings() => Load<AppSettings>(Path.Combine(Home, "settings.json")) ?? new();
    public void SaveSettings(AppSettings settings) { lock (settings.Gate) Save(Path.Combine(Home, "settings.json"), settings); }
    public List<Project> LoadProjects() => Load<List<Project>>(Path.Combine(Home, "projects.json")) ?? [];
    public void SaveProjects(List<Project> projects) => Save(Path.Combine(Home, "projects.json"), projects);
    public List<UsageDay> LoadUsage() => Load<List<UsageDay>>(Path.Combine(Home, "usage.json")) ?? [];
    public void SaveUsage(List<UsageDay> usage) => Save(Path.Combine(Home, "usage.json"), usage);
    public IEnumerable<ThreadRecord> LoadThreads() => Directory.GetFiles(Path.Combine(Home, "threads"), "*.json").Select(path =>
    {
        try { return Load<ThreadRecord>(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not read a thread", e); Unreadable.Add(path); return null; }
    }).OfType<ThreadRecord>();

    /// <summary>Files that were left out when loading. They stay on disk.</summary>
    public List<string> Unreadable { get; } = [];

    string ImageFolder(string threadId) => Path.Combine(Home, "images", threadId);

    /// <summary>Where to save an image that has no file yet, such as a pasted one. It is deleted with the thread.</summary>
    public string NewImagePath(string threadId, string extension = ".png")
    {
        Directory.CreateDirectory(ImageFolder(threadId));
        return Path.Combine(ImageFolder(threadId), $"pasted-{Guid.NewGuid().ToString("n")[..8]}{extension}");
    }

    const int MostImageText = 30_000_000;

    /// <summary>Saves an image that a tool returned, once even when the agent repeats it. Null when it is not one, or too big.</summary>
    public string? SaveToolImage(string threadId, string data, string? type)
    {
        var extension = type switch { "image/png" => ".png", "image/jpeg" or "image/jpg" => ".jpg", "image/gif" => ".gif", "image/webp" => ".webp", _ => null };
        if (extension is null || data.Length > MostImageText) return null;
        try
        {
            var bytes = Convert.FromBase64String(data);
            var path = Path.Combine(ImageFolder(threadId), $"tool-{Convert.ToHexStringLower(SHA256.HashData(bytes))[..16]}{extension}");
            if (File.Exists(path)) return path;
            Directory.CreateDirectory(ImageFolder(threadId));
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { Log.Write("Could not keep an image of a tool", e); return null; }
    }

    public void DeleteThread(string id)
    {
        File.Delete(ThreadPath(id));
        try { if (Directory.Exists(ImageFolder(id))) Directory.Delete(ImageFolder(id), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Another app may be showing one.
    }

    public static string SerializeThread(ThreadRecord thread) => JsonSerializer.Serialize(thread, Json);
    public void SaveThread(string id, string json) => Write(ThreadPath(id), json);

    T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (JsonException)
        {
            File.Move(path, $"{path}.unreadable", overwrite: true);
            Unreadable.Add($"{path}.unreadable");
            Log.Write($"Set an unreadable file aside: {Path.GetFileName(path)}");
            return null;
        }
    }

    static void Save<T>(string path, T value) => Write(path, JsonSerializer.Serialize(value, Json));

    static void Write(string path, string json)
    {
        var temporary = $"{path}.{Guid.NewGuid():n}.tmp";
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
