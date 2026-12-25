using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Switchyard.App.ViewModels;
using Switchyard.Core;
using Inline = Avalonia.Controls.Documents.Inline;
using MdInline = Markdig.Syntax.Inlines.Inline;

namespace Switchyard.App.Controls;

/// <summary>
/// Renders markdown as native, selectable text. While a message streams, only the blocks whose
/// source changed are rebuilt, so long answers stay smooth.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists().UseAutoLinks().UseEmphasisExtras().Build();
    static readonly FontFamily Mono = new("Menlo, Cascadia Mono, Consolas, DejaVu Sans Mono, monospace");

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));

    /// <summary>Where files are looked for. Set on anything around the text; without it, files are not links.</summary>
    public static readonly AttachedProperty<string?> FolderProperty = AvaloniaProperty.RegisterAttached<MarkdownView, Control, string?>("Folder", inherits: true);
    public static string? GetFolder(Control control) => control.GetValue(FolderProperty);
    public static void SetFolder(Control control, string? value) => control.SetValue(FolderProperty, value);
    string? Folder => GetFolder(this);

    public static readonly RoutedEvent<FileOpenedEventArgs> FileOpenedEvent = RoutedEvent.Register<MarkdownView, FileOpenedEventArgs>("FileOpened", RoutingStrategies.Bubble);
    readonly List<string> _sources = [];

    static MarkdownView()
    {
        TextProperty.Changed.AddClassHandler<MarkdownView>((view, _) => view.Update());
        FolderProperty.Changed.AddClassHandler<MarkdownView>((view, _) => { view._sources.Clear(); view.Children.Clear(); view.Update(); });
    }

    public MarkdownView() => Spacing = 10;

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    void Update()
    {
        var text = Text ?? "";
        var blocks = Markdown.Parse(text, Pipeline).Where(b => b is not LinkReferenceDefinitionGroup).ToList();
        for (var i = 0; i < blocks.Count; i++)
        {
            var span = blocks[i].Span;
            var source = span.IsEmpty || span.End >= text.Length ? text : text.Substring(span.Start, span.Length);
            if (i < _sources.Count && _sources[i] == source) continue;
            var control = Build(blocks[i]);
            if (i < _sources.Count) { Children[i] = control; _sources[i] = source; }
            else { Children.Add(control); _sources.Add(source); }
        }
        while (_sources.Count > blocks.Count) { _sources.RemoveAt(_sources.Count - 1); Children.RemoveAt(Children.Count - 1); }
    }

    Control Build(Block block)
    {
        switch (block)
        {
            case HeadingBlock h:
                var heading = Paragraph(h.Inline);
                heading.FontSize = h.Level switch { 1 => 20, 2 => 17, 3 => 15, _ => 14 };
                heading.FontWeight = FontWeight.SemiBold;
                heading.LineHeight = double.NaN;
                heading.Margin = new Thickness(0, 6, 0, 0);
                return heading;
            case ParagraphBlock p: return WithImages(p.Inline);
            case CodeBlock c: return Code(c.Lines.ToString(), (c as FencedCodeBlock)?.Info);
            case ListBlock list: return List(list);
            case QuoteBlock quote:
                var quoted = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 2, 0, 2), Child = Stack(quote, 8) };
                quoted[!Border.BorderBrushProperty] = quoted.GetResourceObservable("LineStrong").ToBinding();
                return quoted;
            case ThematicBreakBlock:
                var rule = new Border { Height = 1, Margin = new Thickness(0, 4) };
                rule[!Border.BackgroundProperty] = rule.GetResourceObservable("Line").ToBinding();
                return rule;
            case Table table: return TableOf(table);
            case ContainerBlock container: return Stack(container, 8);
            case LeafBlock { Inline: { } inline }: return Paragraph(inline);
            case LeafBlock leaf: return new SelectableTextBlock { Text = leaf.Lines.ToString(), TextWrapping = TextWrapping.Wrap };
            default: return new Panel();
        }
    }

    StackPanel Stack(ContainerBlock blocks, double spacing)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var block in blocks) panel.Children.Add(Build(block));
        return panel;
    }

    /// <summary>
    /// Shows the images below the text that mentions them. Only files on this computer: loading one from the web would tell
    /// its server that the answer was read, and an agent can put anything into an address.
    /// </summary>
    Control WithImages(ContainerInline? inline)
    {
        var text = Paragraph(inline);
        if (inline is null || Folder is not { } folder) return text;
        var files = inline.Descendants<LinkInline>().Where(l => l is { IsImage: true, Url: not null }).Select(l => FileLink.FindTarget(l.Url!, folder)?.Path)
            .OfType<string>().Where(Switchyard.Core.Providers.Prompt.IsImage).Distinct().ToList();
        if (files.Count == 0) return text;
        var panel = new StackPanel { Spacing = 8, Children = { text } };
        foreach (var file in files) panel.Children.Add(Picture(file));
        return panel;
    }

    /// <summary>Takes no room until the image is read, or when it cannot be. The link in the text is there either way.</summary>
    static Control Picture(string path)
    {
        var image = new Image { MaxHeight = 360, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        var button = new Button { Content = image, Classes = { "quiet" }, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };
        ToolTip.SetTip(button, $"Open {path}");
        AutomationProperties.SetName(button, Path.GetFileName(path));
        button.Click += (_, _) => Platform.OpenImage(path);
        _ = LoadAsync();
        return button;

        async Task LoadAsync()
        {
            image.Source = await Task.Run(() => ImageViewModel.Read(path, 1080));
            button.IsVisible = image.Source is not null;
        }
    }

    SelectableTextBlock Paragraph(ContainerInline? inline)
    {
        var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
        if (inline is not null) { Fill(text.Inlines!, inline); FollowLinks(text); }
        return text;
    }

    Control List(ListBlock list)
    {
        var panel = new StackPanel { Spacing = 5 };
        var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*") };
            var task = (item.FirstOrDefault() as LeafBlock)?.Inline?.FirstChild as TaskList;
            var marker = new TextBlock
            {
                Text = task is not null ? task.Checked ? "☑" : "☐" : list.IsOrdered ? $"{number++}." : "•",
                LineHeight = 22, Opacity = 0.65, HorizontalAlignment = HorizontalAlignment.Left,
            };
            var body = Stack(item, 5);
            Grid.SetColumn(body, 1);
            row.Children.Add(marker);
            row.Children.Add(body);
            panel.Children.Add(row);
        }
        return panel;
    }

    static Control Code(string code, string? language)
    {
        var copy = new Button { Content = "Copy", Classes = { "quiet", "small" }, HorizontalAlignment = HorizontalAlignment.Right };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(copy)?.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(code);
            copy.Content = "Copied";
            await Task.Delay(1500);
            copy.Content = "Copy";
        };
        var header = new DockPanel { Margin = new Thickness(12, 4, 4, 0) };
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        header.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(language) ? "text" : language, FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new SelectableTextBlock { FontFamily = Mono, FontSize = 12.5, LineHeight = 19, Margin = new Thickness(12, 2, 12, 12) },
        };
        Colour((SelectableTextBlock)body.Content, code, Highlighter.For(language));
        var border = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = new StackPanel { Children = { header, body } } };
        border[!Border.BackgroundProperty] = border.GetResourceObservable("Sunken").ToBinding();
        border[!Border.BorderBrushProperty] = border.GetResourceObservable("Line").ToBinding();
        return border;
    }

    static void Colour(SelectableTextBlock block, string code, Highlighter? highlighter)
    {
        if (highlighter is null || code.Length > 40_000) { block.Text = code; return; }
        var (inBlock, plain) = (false, new System.Text.StringBuilder());
        void Flush() { if (plain.Length > 0) block.Inlines!.Add(new Run(plain.ToString())); plain.Clear(); }
        foreach (var (line, index) in code.ReplaceLineEndings("\n").Split('\n').Select((l, i) => (l, i)))
        {
            if (index > 0) plain.Append('\n');
            var at = 0;
            foreach (var token in highlighter.Scan(line, ref inBlock))
            {
                plain.Append(line, at, token.Start - at);
                Flush();
                var run = new Run(line.Substring(token.Start, token.Length));
                run[!TextElement.ForegroundProperty] = block.GetResourceObservable($"Code{token.Kind}").ToBinding();
                block.Inlines!.Add(run);
                at = token.Start + token.Length;
            }
            plain.Append(line, at, line.Length - at);
        }
        Flush();
    }

    Control TableOf(Table table)
    {
        var rows = table.OfType<TableRow>().ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var grid = new Grid();
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < rows[r].Count; c++)
            {
                var content = Stack((ContainerBlock)rows[r][c], 4);
                if (rows[r].IsHeader) TextElement.SetFontWeight(content, FontWeight.SemiBold);
                content.MaxWidth = 340;
                var cell = new Border { Padding = new Thickness(10, 5), BorderThickness = new Thickness(0, 0, 0, 1), Child = content };
                cell[!Border.BorderBrushProperty] = cell.GetResourceObservable("Line").ToBinding();
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = grid };
    }

    void Fill(InlineCollection target, ContainerInline source)
    {
        foreach (var inline in source)
            if (Convert(inline) is { } converted) target.Add(converted);
    }

    Inline? Convert(MdInline inline)
    {
        switch (inline)
        {
            case LiteralInline literal: return new Run(literal.Content.ToString());
            case LineBreakInline line: return line.IsHard ? new LineBreak() : new Run(" ");
            case CodeInline code:
                var run = new Run(code.Content) { FontFamily = Mono, FontSize = 12.5 };
                run[!TextElement.BackgroundProperty] = Application.Current!.GetResourceObservable("CodeInline").ToBinding();
                return Folder is { } folder && FileLink.Find(code.Content, folder) is { } file ? ToFile(file, run) : run;
            case HtmlInline html: return new Run(html.Tag);
            case HtmlEntityInline entity: return new Run(entity.Transcoded.ToString());
            case AutolinkInline auto: return Link(auto.Url, new Run(auto.Url));
            case LinkInline { IsImage: true } image: return Link(image.Url, new Run($"[image: {string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content.ToString()))}]"));
            case LinkInline link:
                var label = new Span();
                Fill(label.Inlines, link);
                return Link(link.Url, label);
            case TaskList: return null;
            case EmphasisInline emphasis:
                var span = new Span();
                Fill(span.Inlines, emphasis);
                if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                else if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeight.SemiBold;
                else span.FontStyle = FontStyle.Italic;
                return span;
            case ContainerInline container:
                var group = new Span();
                Fill(group.Inlines, container);
                return group;
            default: return null;
        }
    }

    /// <summary>A link stays part of the text, so it can be selected and copied with the rest.</summary>
    sealed class LinkSpan(string tip, Action<Control> open) : Span
    {
        protected override Type StyleKeyOverride => typeof(Span);
        public string Tip { get; } = tip;
        public Action<Control> Open { get; } = open;
    }

    static Inline LinkTo(string tip, Inline label, Action<Control> open)
    {
        var link = new LinkSpan(tip, open) { TextDecorations = TextDecorations.Underline };
        link.Inlines.Add(label);
        link[!TextElement.ForegroundProperty] = Application.Current!.GetResourceObservable("Link").ToBinding();
        return link;
    }

    Inline Link(string? url, Inline label)
    {
        if (url is null) return label;
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return LinkTo(url, label, _ => Platform.OpenLink(url));
        return Folder is { } folder && FileLink.FindTarget(url, folder) is { } file ? ToFile(file, label) : label;
    }

    static Inline ToFile(FileLink file, Inline label) =>
        LinkTo($"Open {file.Path}{(file.Line is { } line ? $", line {line}" : "")}", label, source => source.RaiseEvent(new FileOpenedEventArgs(file)));

    static void FollowLinks(SelectableTextBlock text)
    {
        var links = new List<(int Start, int End, LinkSpan Link)>();
        int Measure(IEnumerable<Inline> inlines, int at)
        {
            foreach (var inline in inlines)
            {
                var start = at;
                at = inline switch { Run run => at + (run.Text?.Length ?? 0), Span span => Measure(span.Inlines, at), _ => at + 1 };
                if (inline is LinkSpan link) links.Add((start, at, link));
            }
            return at;
        }
        Measure(text.Inlines!, 0);
        if (links.Count == 0) return;

        LinkSpan? At(PointerEventArgs e)
        {
            var hit = text.TextLayout.HitTestPoint(e.GetPosition(text) - new Point(text.Padding.Left, text.Padding.Top));
            return hit.IsInside ? links.FirstOrDefault(l => hit.TextPosition >= l.Start && hit.TextPosition < l.End).Link : null;
        }
        LinkSpan? pressed = null;
        text.PointerMoved += (_, e) =>
        {
            var link = At(e);
            text.Cursor = link is null ? null : new Cursor(StandardCursorType.Hand);
            if (ToolTip.GetTip(text) as string != link?.Tip) ToolTip.SetTip(text, link?.Tip);
        };
        text.AddHandler(PointerPressedEvent, (_, e) => pressed = e.GetCurrentPoint(text).Properties.IsLeftButtonPressed ? At(e) : null, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        text.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            // Not at the end of selecting some of the text.
            if (pressed is { } link && At(e) == link && text.SelectionStart == text.SelectionEnd) link.Open(text);
            pressed = null;
        }, RoutingStrategies.Bubble, true);
    }
}

/// <summary>The user clicked a file in an answer.</summary>
public sealed class FileOpenedEventArgs(FileLink file) : RoutedEventArgs(MarkdownView.FileOpenedEvent)
{
    public FileLink File { get; } = file;
}
