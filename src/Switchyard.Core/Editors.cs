using System.Diagnostics;

namespace Switchyard.Core;

public sealed record Editor(string Name, string Command, string? MacApp = null);

/// <summary>Opens files and folders in the user's own editor.</summary>
public static class Editors
{
    public static IReadOnlyList<Editor> Known { get; } =
    [
        new("VS Code", "code", "Visual Studio Code.app/Contents/Resources/app/bin/code"),
        new("Cursor", "cursor", "Cursor.app/Contents/Resources/app/bin/cursor"),
        new("Windsurf", "windsurf", "Windsurf.app/Contents/Resources/app/bin/windsurf"),
        new("Zed", "zed", "Zed.app/Contents/MacOS/cli"),
        new("Sublime Text", "subl", "Sublime Text.app/Contents/SharedSupport/bin/subl"),
        new("Rider", "rider"),
        new("IntelliJ IDEA", "idea"),
    ];

    static string? Locate(Editor editor, IReadOnlyDictionary<string, string> env)
    {
        if (ShellEnvironment.FindExecutable(editor.Command, env) is { } found) return found;
        if (!OperatingSystem.IsMacOS() || editor.MacApp is null) return null;
        string[] folders = ["/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")];
        return folders.Select(f => Path.Combine(f, editor.MacApp)).FirstOrDefault(File.Exists);
    }

    public static async Task<IReadOnlyList<Editor>> FindAsync()
    {
        var env = await ShellEnvironment.GetAsync();
        return await Task.Run(() => Known.Where(e => Locate(e, env) is not null).ToList());
    }

    /// <summary>The program and arguments that open a folder, or a file with its folder around it.</summary>
    public static (string Program, IReadOnlyList<string> Arguments) Plan(string? chosen, string folder, string? file, IReadOnlyDictionary<string, string> env, int? line = null)
    {
        var known = Known.FirstOrDefault(e => e.Command == chosen) ?? (chosen is null ? Known.FirstOrDefault(e => Locate(e, env) is not null) : null);
        if (known is not null)
            return (Locate(known, env) ?? throw new FileNotFoundException($"{known.Name} was not found. Pick another editor in the settings."), file is null ? [folder] : line is null ? [folder, file] : [folder, .. AtLine(known.Command, file, line.Value)]);
        if (chosen is null) throw new FileNotFoundException("No editor was found. Enter its command in the settings.");
        var words = CommandLine.Split(chosen);
        if (words is not { Count: > 0 }) throw new FileNotFoundException("The editor command in the settings cannot be read.");
        if (file is not null && words.Any(w => w.Contains("{file}")))
            words = [words[0], .. words.Skip(1).Select(w => w.Replace("{line}", $"{line ?? 1}").Replace("{file}", file))];
        else words = [.. words, file ?? folder];
        return (ShellEnvironment.FindExecutable(words[0], env) ?? throw new FileNotFoundException($"'{words[0]}' was not found. Check the editor command in the settings."), [.. words.Skip(1)]);
    }

    static string[] AtLine(string editor, string file, int line) => editor switch
    {
        "code" or "cursor" or "windsurf" => ["-g", $"{file}:{line}"],
        "rider" or "idea" => ["--line", $"{line}", file],
        _ => [$"{file}:{line}"],
    };

    /// <summary>Throws FileNotFoundException, with a message for the user, when it cannot be opened.</summary>
    public static async Task OpenAsync(string? chosen, string folder, string? file = null, int? line = null)
    {
        var env = await ShellEnvironment.GetAsync();
        var (program, arguments) = Plan(chosen, folder, file, env, line);
        // Windows runs these scripts through cmd, which would act on such characters in a file name.
        if (Path.GetExtension(program).ToLowerInvariant() is ".cmd" or ".bat" && arguments.Any(a => a.AsSpan().ContainsAny("&|<>^%\"!")))
            throw new FileNotFoundException("This path has characters that cannot be passed to the editor safely. Open it from the editor instead.");
        var info = new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder };
        info.Environment.Clear();
        foreach (var (key, value) in env) info.Environment[key] = value;
        try { Process.Start(info)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { throw new FileNotFoundException(e.Message); }
    }
}
