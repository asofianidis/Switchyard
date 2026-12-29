namespace Switchyard.Tests;

/// <summary>A repository that git makes once and every test gets a copy of. Starting git a dozen times for each test is slow, most of all on Windows.</summary>
sealed class RepoTemplate(Func<string, Task> create)
{
    readonly Lazy<Task<(string[] Folders, (string Path, byte[] Content)[] Files)>> _made = new(() => MakeAsync(create));

    static async Task<(string[], (string, byte[])[])> MakeAsync(Func<string, Task> create)
    {
        var root = Directory.CreateTempSubdirectory("switchyard-template-");
        try
        {
            await create(root.FullName);
            string Relative(FileSystemInfo entry) => Path.GetRelativePath(root.FullName, entry.FullName);
            var files = root.GetFiles("*", SearchOption.AllDirectories);
            foreach (var file in files) file.IsReadOnly = false; // Windows does not delete the object files otherwise.
            return (root.GetDirectories("*", SearchOption.AllDirectories).Select(Relative).ToArray(),
                files.Where(f => f.Extension != ".sample").Select(f => (Relative(f), File.ReadAllBytes(f.FullName))).ToArray()); // Not git's example hooks.
        }
        finally { root.Delete(true); }
    }

    public async Task CopyToAsync(string path)
    {
        var (folders, files) = await _made.Value;
        foreach (var folder in folders) Directory.CreateDirectory(Path.Combine(path, folder));
        foreach (var (name, content) in files) File.WriteAllBytes(Path.Combine(path, name), content);
    }
}
