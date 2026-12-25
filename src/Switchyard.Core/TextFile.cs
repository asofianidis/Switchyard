using System.Text;

namespace Switchyard.Core;

/// <summary>A text file that the user looks at or changes, while agents may change it too.</summary>
public sealed class TextFile
{
    const int MostBytes = 2_000_000;
    static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    byte[] _known;
    bool _marked;

    TextFile(string path, byte[] bytes, bool marked) => (Path, _known, _marked) = (path, bytes, marked);

    public string Path { get; }

    /// <summary>As it was when last read or saved, with the line endings it has.</summary>
    public string Text => Strict.GetString(_known.AsSpan(_marked ? 3 : 0));

    /// <exception cref="IOException">It cannot be shown as text. The message says why.</exception>
    /// <exception cref="UnauthorizedAccessException">It may not be read.</exception>
    public static TextFile Read(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("This file is not in the folder any more.");
        if (info.Length > MostBytes) throw new IOException("This file is too big to edit here. Open it in your editor instead.");
        var bytes = File.ReadAllBytes(path);
        var file = new TextFile(path, bytes, bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        try { if (!bytes.Contains((byte)0) && file.Text is not null) return file; }
        catch (DecoderFallbackException) { }
        throw new IOException("This is not a text file in UTF-8, so it cannot be edited here.");
    }

    /// <summary>Whether someone else changed or deleted it since.</summary>
    public bool ChangedOnDisk()
    {
        try { return !File.Exists(Path) || new FileInfo(Path).Length != _known.Length || !File.ReadAllBytes(Path).AsSpan().SequenceEqual(_known); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // Being written right now. The next look tells.
    }

    /// <summary>What was read again counts as known.</summary>
    public void Take(TextFile now) => (_known, _marked) = (now._known, now._marked);

    /// <summary>Writes into the file as it is, which keeps its permissions, and links to it.</summary>
    public void Save(string text)
    {
        byte[] bytes = [.. _marked ? Encoding.UTF8.Preamble : [], .. Strict.GetBytes(text)];
        File.WriteAllBytes(Path, bytes);
        _known = bytes;
    }
}
