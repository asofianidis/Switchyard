using System.Globalization;

namespace Switchyard.Core;

/// <summary>A small file for finding out what went wrong. Messages, prompts and output of agents never go in here.</summary>
public static class Log
{
    const long Limit = 1_000_000;
    static readonly object Gate = new();
    static string? _file;

    /// <summary>Until this is called, nothing is written.</summary>
    public static string Start(string home)
    {
        var folder = Path.Combine(home, "logs");
        lock (Gate) _file = Path.Combine(folder, "switchyard.log");
        return folder;
    }

    public static void Write(string text, Exception? error = null)
    {
        lock (Gate)
        {
            if (_file is null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                if (new FileInfo(_file) is { Exists: true, Length: > Limit }) File.Move(_file, _file + ".old", overwrite: true);
                File.AppendAllText(_file, $"{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)}  {text}{(error is null ? "" : $"\n{error}")}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Logging must never be what fails.
        }
    }
}
