using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Search;

namespace Switchyard.App.Controls;

/// <summary>Edits a text file, in the colours that diffs and answers have.</summary>
public sealed class CodeEditor : TextEditor
{
    public static readonly StyledProperty<string?> FilePathProperty = AvaloniaProperty.Register<CodeEditor, string?>(nameof(FilePath));

    readonly Colours? _colours; // Not there yet while the base class sets itself up.

    protected override Type StyleKeyOverride => typeof(TextEditor);

    public CodeEditor()
    {
        ShowLineNumbers = true;
        Options.EnableHyperlinks = Options.EnableEmailHyperlinks = false; // Agents write these files, and a link could lead anywhere.
        Options.AllowScrollBelowDocument = false;
        TextArea.TextView.LineTransformers.Add(_colours = new Colours(this));
        _colours.Follow(null, Document);
        TextArea.TextView.Margin = new(8, 0, 0, 0); // Away from the line numbers.
        SearchPanel.Install(this);
        ActualThemeVariantChanged += (_, _) => TextArea.TextView.Redraw();
    }

    public string? FilePath { get => GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilePathProperty) _colours?.Use(Highlighter.For(FilePath));
        if (change.Property != DocumentProperty || _colours is null) return;
        _colours.Follow(change.OldValue as TextDocument, Document);
        if (Document is not null) (Options.ConvertTabsToSpaces, Options.IndentationSize) = IndentOf(Document.Text);
        ScrollToHome();
    }

    /// <summary>What the file indents with, going by its first line that is.</summary>
    public static (bool Spaces, int Size) IndentOf(string text)
    {
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.Length == 0 || line[0] is not (' ' or '\t') || line.Trim().Length == 0) continue;
            if (line[0] == '\t') return (false, 4);
            var size = line.Length - line.TrimStart(' ').Length;
            if (size is 2 or 4 or 8) return (true, size); // Others are more often the middle of a comment.
        }
        return (true, 4);
    }

    sealed class Colours(CodeEditor editor) : DocumentColorizingTransformer
    {
        Highlighter? _highlighter;
        /// <summary>Whether a comment is still open where each line begins, as far as that is known.</summary>
        readonly List<bool> _open = [false];

        public void Use(Highlighter? highlighter) { _highlighter = highlighter; Forget(1); editor.TextArea.TextView.Redraw(); }

        public void Follow(TextDocument? before, TextDocument? now)
        {
            if (before is not null) before.Changed -= OnChanged;
            if (now is not null) now.Changed += OnChanged;
            Forget(1);
        }

        void OnChanged(object? sender, DocumentChangeEventArgs e)
        {
            if (sender is not TextDocument document) return;
            var line = document.GetLineByOffset(Math.Min(e.Offset, document.TextLength)).LineNumber;
            Forget(line);
            // A comment that was opened or closed colours everything after it.
            if (_highlighter is not null && (Marks(e.InsertedText.Text) || Marks(e.RemovedText.Text))) editor.TextArea.TextView.Redraw();
        }

        static bool Marks(string text) => text.AsSpan().IndexOfAny("/*<>-[]") >= 0;

        void Forget(int line) { if (_open.Count > line) _open.RemoveRange(line, _open.Count - line); }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (_highlighter is null || CurrentContext.Document is not { } document) return;
            bool open;
            while (_open.Count < line.LineNumber)
            {
                open = _open[^1];
                _highlighter.Scan(document.GetText(document.GetLineByNumber(_open.Count)), ref open);
                _open.Add(open);
            }
            open = _open[line.LineNumber - 1];
            foreach (var token in _highlighter.Scan(document.GetText(line), ref open))
                if (editor.TryFindResource($"Code{token.Kind}", editor.ActualThemeVariant, out var found) && found is IBrush brush)
                    ChangeLinePart(line.Offset + token.Start, line.Offset + token.Start + token.Length, part => part.TextRunProperties.SetForegroundBrush(brush));
        }
    }
}
