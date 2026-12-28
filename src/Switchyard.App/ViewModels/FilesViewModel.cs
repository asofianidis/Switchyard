using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Switchyard.App.Controls;
using Switchyard.Core;
using Switchyard.Core.Git;
using Switchyard.Core.Threads;

namespace Switchyard.App.ViewModels;

public sealed record FileRowViewModel(FileRow Row, bool Unsaved)
{
    public string Name => Row.Name;
    public Avalonia.Thickness Indent => new(Row.Depth * 14, 0, 0, 0);
    public IconKind Icon => Row.IsFolder ? Row.IsOpen ? IconKind.ChevronDown : IconKind.ChevronRight : IconKind.File;
}

/// <summary>A file that is open for editing.</summary>
public sealed partial class OpenFile : ObservableObject
{
    readonly TextFile _file;

    public OpenFile(string folder, string name, TextFile file)
    {
        (Folder, Name, _file) = (folder, name, file);
        Document = new TextDocument(file.Text);
        Document.UndoStack.MarkAsOriginalFile();
        Document.UndoStack.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(UndoStack.IsOriginalFile)) Unsaved = !Document.UndoStack.IsOriginalFile; };
    }

    public string Folder { get; }

    /// <summary>Its path in the folder.</summary>
    public string Name { get; }
    public string Path => _file.Path;
    public TextDocument Document { get; }
    [ObservableProperty] public partial bool Unsaved { get; set; }

    /// <summary>It is another one on disk now, while the user has changes of their own.</summary>
    [ObservableProperty] public partial bool Conflicts { get; set; }

    /// <summary>Takes over what an agent or another program wrote, unless the user has changes of their own.</summary>
    public void Look()
    {
        Conflicts = _file.ChangedOnDisk();
        if (Conflicts && !Unsaved && File.Exists(Path)) Reload();
    }

    public void Reload()
    {
        var now = TextFile.Read(Path);
        Document.Text = now.Text;
        _file.Take(now);
        Document.UndoStack.ClearAll(); // Undo would otherwise bring back what is not on disk any more.
        Document.UndoStack.MarkAsOriginalFile();
        (Unsaved, Conflicts) = (false, false);
    }

    public void Save()
    {
        _file.Save(Document.Text);
        Document.UndoStack.MarkAsOriginalFile();
        (Unsaved, Conflicts) = (false, false);
    }
}

/// <summary>The files of the folder that a thread works in: a tree to browse, and one of them to edit.</summary>
public sealed partial class FilesViewModel(Workspace workspace, Action<string> report, Action<string, string, Func<Task>> confirm) : ObservableObject
{
    /// <summary>What to come back to in a folder.</summary>
    sealed class Place
    {
        public HashSet<string> Open { get; } = [];
        public OpenFile? File { get; set; }
    }

    readonly Dictionary<string, Place> _places = [];
    /// <summary>Changes that are not saved stay here while the user looks at other files.</summary>
    readonly Dictionary<string, OpenFile> _unsaved = [];
    ThreadViewModel? _thread;
    string? _folder;
    string? _refreshing;
    FileTree _tree = new([]);

    [ObservableProperty] public partial IReadOnlyList<FileRowViewModel> Rows { get; set; } = [];
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string? Problem { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBrowsing))] public partial OpenFile? Current { get; set; }
    public bool IsBrowsing => Current is null;
    partial void OnFilterChanged(string value) => Arrange();

    /// <summary>Names of files with changes that would be lost now. A worktree that was deleted took its files along.</summary>
    public IReadOnlyList<string> Unsaved => [.. UnsavedFiles.Select(f => f.Name)];
    public IReadOnlyList<string> UnsavedIn(IReadOnlyCollection<string> folders) => [.. UnsavedFiles.Where(f => folders.Contains(f.Folder)).Select(f => f.Name)];
    IEnumerable<OpenFile> UnsavedFiles => _unsaved.Values.Append(Current).OfType<OpenFile>().Distinct().Where(f => f.Unsaved && Directory.Exists(f.Folder));

    Place Here => _places.TryGetValue(_folder ?? "", out var place) ? place : _places[_folder ?? ""] = new();

    public void Show(ThreadViewModel? thread)
    {
        _thread = thread;
        Follow();
    }

    /// <summary>The folder of a thread changes once its worktree is made.</summary>
    void Follow()
    {
        var folder = _thread?.Controller.WorkingDirectory;
        if (folder == _folder) return;
        Leave();
        _folder = folder;
        _tree = new([]);
        (Filter, Problem, Current) = ("", null, Here.File);
        Arrange();
    }

    /// <summary>Reads the folder again, and the open file.</summary>
    public async Task RefreshAsync()
    {
        Follow();
        if (_folder is not { } folder || _refreshing == folder) return;
        _refreshing = folder;
        try
        {
            if (Current is { } open) Try(open.Look);
            var files = await workspace.Git.GetFilesAsync(folder);
            // Git also lists files that were just deleted, and the folders of submodules.
            var tree = await Task.Run(() => new FileTree([.. files.Where(f => File.Exists(Path.Combine(folder, f)))]));
            if (folder != _folder) return;
            Problem = tree.Files.Count == 0 ? "There are no files here yet." : null;
            if (tree.Files.SequenceEqual(_tree.Files)) return;
            _tree = tree;
            Arrange();
        }
        catch (Exception e) when (e is GitException or IOException or UnauthorizedAccessException or TimeoutException) { if (folder == _folder) Problem = e.Message; }
        finally { if (_refreshing == folder) _refreshing = null; }
    }

    static string FullPath(string folder, string name) => Path.GetFullPath(Path.Combine(folder, name));

    void Arrange()
    {
        var rows = Filter.Trim() is { Length: > 0 } text ? _tree.Find(text) : _tree.Rows(Here.Open);
        Rows = [.. rows.Select(r => new FileRowViewModel(r, !r.IsFolder && _folder is { } folder && _unsaved.ContainsKey(FullPath(folder, r.Path))))];
    }

    [RelayCommand]
    void Open(FileRowViewModel row)
    {
        if (_folder is not { } folder) return;
        if (row.Row.IsFolder)
        {
            if (!Here.Open.Remove(row.Row.Path)) Here.Open.Add(row.Row.Path);
            Arrange();
            return;
        }
        var path = FullPath(folder, row.Row.Path);
        Try(() =>
        {
            Current = Here.File = _unsaved.TryGetValue(path, out var kept) ? kept : new OpenFile(folder, row.Row.Path, TextFile.Read(path));
            Current.Look();
        });
    }

    /// <summary>Keeps the open file if it has changes that are not saved.</summary>
    void Leave()
    {
        if (Current is not { } file) return;
        if (file.Unsaved) _unsaved[file.Path] = file;
        else _unsaved.Remove(file.Path);
    }

    [RelayCommand]
    void Close()
    {
        Leave();
        Current = Here.File = null;
        Arrange();
    }

    [RelayCommand]
    void Save()
    {
        if (Current is not { Unsaved: true } file) return;
        Try(file.Look);
        if (!file.Conflicts) { Write(); return; }
        confirm(File.Exists(file.Path) ? $"{file.Name} was changed on disk since you opened it, perhaps by an agent. Save yours over it?" : $"{file.Name} was deleted since you opened it. Save it again?",
            "Save", () => { Write(); return Task.CompletedTask; });

        void Write() => Try(() => { file.Save(); _unsaved.Remove(file.Path); });
    }

    [RelayCommand]
    void Discard()
    {
        if (Current is not { Unsaved: true } file) return;
        confirm($"Discard your changes to {file.Name}? It goes back to what is on disk.", "Discard", () =>
        {
            _unsaved.Remove(file.Path);
            if (File.Exists(file.Path)) Try(file.Reload);
            else if (Current == file) { Current = Here.File = null; Arrange(); }
            return Task.CompletedTask;
        });
    }

    /// <summary>Names the file in the message, as typing @ does.</summary>
    [RelayCommand]
    void Mention()
    {
        if (Current is not { } file || _thread is not { } thread) return;
        var name = file.Name.Any(char.IsWhiteSpace) ? $"@\"{file.Name}\"" : "@" + file.Name;
        thread.Draft = string.IsNullOrWhiteSpace(thread.Draft) ? name + " " : $"{thread.Draft.TrimEnd()} {name} ";
    }

    [RelayCommand]
    async Task OpenInEditor()
    {
        if (Current is not { } file) return;
        try { await Editors.OpenAsync(workspace.Settings.Editor, file.Folder, file.Path); }
        catch (FileNotFoundException e) { report(e.Message); }
    }

    void Try(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { report(e.Message); }
    }
}
