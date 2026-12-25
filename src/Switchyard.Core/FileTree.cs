namespace Switchyard.Core;

/// <summary>A line of a file tree: a folder, or a file in one that is open.</summary>
public sealed record FileRow(string Path, string Name, int Depth, bool IsFolder, bool IsOpen);

/// <summary>Turns the paths of files, with forward slashes, into the lines of a tree.</summary>
public sealed class FileTree
{
    sealed class Folder
    {
        public SortedDictionary<string, Folder> Folders { get; } = new(Order);
        public SortedSet<string> Files { get; } = new(Order);
    }

    /// <summary>Without regard to case, though names that differ only in that are still two.</summary>
    static readonly Comparer<string> Order = Comparer<string>.Create((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a, b) is not 0 and var order ? order : StringComparer.Ordinal.Compare(a, b));

    readonly Folder _root = new();

    public FileTree(IReadOnlyList<string> files)
    {
        Files = files;
        foreach (var file in files)
        {
            var parts = file.Split('/');
            var folder = _root;
            foreach (var part in parts[..^1])
            {
                if (!folder.Folders.TryGetValue(part, out var next)) folder.Folders[part] = next = new();
                folder = next;
            }
            folder.Files.Add(parts[^1]);
        }
    }

    public IReadOnlyList<string> Files { get; }

    /// <summary>What shows when these folders are open. Folders come before files.</summary>
    public IReadOnlyList<FileRow> Rows(IReadOnlySet<string> open)
    {
        var rows = new List<FileRow>();
        Add(_root, "", 0);
        return rows;

        void Add(Folder folder, string prefix, int depth)
        {
            foreach (var (name, inner) in folder.Folders)
            {
                var path = prefix + name;
                rows.Add(new(path, name, depth, true, open.Contains(path)));
                if (open.Contains(path)) Add(inner, path + "/", depth + 1);
            }
            foreach (var name in folder.Files) rows.Add(new(prefix + name, name, depth, false, false));
        }
    }

    /// <summary>Files whose path has the text, those with it in their name first.</summary>
    public IReadOnlyList<FileRow> Find(string text, int limit = 200) =>
        [.. Files.Where(f => f.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f[(f.LastIndexOf('/') + 1)..].Contains(text, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(f => f.Length).ThenBy(f => f, StringComparer.Ordinal)
            .Take(limit).Select(f => new FileRow(f, f, 0, false, false))];
}
