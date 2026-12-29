using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Switchyard.App.Controls;

public enum IconKind
{
    None, Agent, ArrowDown, ArrowLeft, ArrowUp, Attach, Bookmark, Branch, Check, ChevronDown, ChevronRight, Clock, Close, Code, Columns, Compare, Copy, Dot, Edit, File, Filter, Folder, FolderPlus,
    Globe, Info, Issue, Minus, More, Panel, Pin, Plus, PullRequest, Refresh, Search, Settings, Shield, Switch, Terminal, Undo,
}

/// <summary>A line icon in the colour of the text around it.</summary>
public sealed class Icon : Control
{
    const double Grid = 24; // The size that the shapes are drawn for.
    const string Frame = "M6 4.5H18A2.5 2.5 0 0 1 20.5 7V17A2.5 2.5 0 0 1 18 19.5H6A2.5 2.5 0 0 1 3.5 17V7A2.5 2.5 0 0 1 6 4.5Z";
    const string Circle = "M12 3.5A8.5 8.5 0 0 1 12 20.5A8.5 8.5 0 0 1 12 3.5Z";
    const string FolderShape = "M3.5 7.5A2 2 0 0 1 5.5 5.5H9L11.5 8H18.5A2 2 0 0 1 20.5 10V16.5A2 2 0 0 1 18.5 18.5H5.5A2 2 0 0 1 3.5 16.5Z";

    static string PathOf(IconKind kind) => kind switch
    {
        IconKind.Agent => "M12 4L13.8 10.2L20 12L13.8 13.8L12 20L10.2 13.8L4 12L10.2 10.2Z",
        IconKind.ArrowDown => "M12 5V19M6 13L12 19L18 13",
        IconKind.ArrowLeft => "M19 12H5M11 6L5 12L11 18",
        IconKind.ArrowUp => "M12 19V5M6 11L12 5L18 11",
        IconKind.Attach => "M19.5 11.5L12 19A4.6 4.6 0 0 1 5.5 12.5L13 5A3.1 3.1 0 0 1 17.4 9.4L10.2 16.6A1.5 1.5 0 0 1 8 14.5L14.5 8",
        IconKind.Bookmark => "M7 4.5H17V19.5L12 15.5L7 19.5Z",
        IconKind.Branch => "M7 3.5A2.5 2.5 0 0 1 7 8.5A2.5 2.5 0 0 1 7 3.5ZM7 15.5A2.5 2.5 0 0 1 7 20.5A2.5 2.5 0 0 1 7 15.5ZM17 5.5A2.5 2.5 0 0 1 17 10.5A2.5 2.5 0 0 1 17 5.5ZM7 8.5V15.5M17 10.5C17 14.5 7 11.5 7 15.5",
        IconKind.Check => "M5 12.5L10 17.5L19 7",
        IconKind.ChevronDown => "M7 10L12 15L17 10",
        IconKind.ChevronRight => "M10 7L15 12L10 17",
        IconKind.Clock => Circle + "M12 7.5V12L15 14",
        IconKind.Close => "M6.5 6.5L17.5 17.5M17.5 6.5L6.5 17.5",
        IconKind.Code => "M8.5 7L3.5 12L8.5 17M15.5 7L20.5 12L15.5 17",
        IconKind.Columns => Frame + "M12 4.5V19.5",
        IconKind.Compare => "M4 6H10V18H4ZM14 6H20V18H14Z",
        IconKind.Copy => "M9 9H19.5V19.5H9ZM15 9V4.5H4.5V15H9",
        IconKind.Edit => "M4.5 19.5L5.5 15L16 4.5L19.5 8L9 18.5Z",
        IconKind.File => "M6.5 3.5H13.5L18.5 8.5V20.5H6.5ZM13.5 3.5V8.5H18.5",
        IconKind.Filter => "M4.5 7H19.5M7.5 12H16.5M10.5 17H13.5",
        IconKind.Folder => FolderShape,
        IconKind.FolderPlus => FolderShape + "M12 11V15.5M9.75 13.25H14.25",
        IconKind.Globe => Circle + "M3.5 12H20.5M12 3.5C15.5 7 15.5 17 12 20.5C8.5 17 8.5 7 12 3.5",
        IconKind.Info => Circle + "M12 11V16M12 8V8.01",
        IconKind.Issue => Circle + "M12 10.8A1.2 1.2 0 0 1 12 13.2A1.2 1.2 0 0 1 12 10.8Z",
        IconKind.Minus => "M5 12H19",
        IconKind.More => "M5.5 11.5A.5 .5 0 0 1 5.5 12.5A.5 .5 0 0 1 5.5 11.5ZM12 11.5A.5 .5 0 0 1 12 12.5A.5 .5 0 0 1 12 11.5ZM18.5 11.5A.5 .5 0 0 1 18.5 12.5A.5 .5 0 0 1 18.5 11.5Z",
        IconKind.Panel => Frame + "M14.5 4.5V19.5",
        IconKind.Pin => "M8.5 4.5H15.5L14.5 10.5L18 14.5H6L9.5 10.5ZM12 14.5V20",
        IconKind.Plus => "M12 5V19M5 12H19",
        IconKind.PullRequest => "M6.5 3.5A2.5 2.5 0 0 1 6.5 8.5A2.5 2.5 0 0 1 6.5 3.5ZM6.5 15.5A2.5 2.5 0 0 1 6.5 20.5A2.5 2.5 0 0 1 6.5 15.5ZM17.5 15.5A2.5 2.5 0 0 1 17.5 20.5A2.5 2.5 0 0 1 17.5 15.5ZM6.5 8.5V15.5M17.5 15.5V9A3 3 0 0 0 14.5 6H11.5M14 3.5L11.5 6L14 8.5",
        IconKind.Refresh => "M19.5 12A7.5 7.5 0 1 1 17 6.4L19.5 8.5M19.5 4V8.5H15",
        IconKind.Search => "M11 4A7 7 0 0 1 11 18A7 7 0 0 1 11 4ZM16.2 16.2L20.5 20.5",
        IconKind.Settings => "M4 8H13.5M18.5 8H20M4 16H5.5M10.5 16H20M16 5.5A2.5 2.5 0 0 1 16 10.5A2.5 2.5 0 0 1 16 5.5ZM8 13.5A2.5 2.5 0 0 1 8 18.5A2.5 2.5 0 0 1 8 13.5Z",
        IconKind.Shield => "M12 3.5L19 6V11.5C19 16 16 19 12 20.5C8 19 5 16 5 11.5V6Z",
        IconKind.Switch => "M4.5 9H19.5M15.5 5L19.5 9M19.5 15H4.5M8.5 19L4.5 15",
        IconKind.Terminal => Frame + "M7.5 9.5L10 12L7.5 14.5M12.5 14.5H16",
        IconKind.Undo => "M9 14L4.5 9.5L9 5M4.5 9.5H14A5 5 0 0 1 14 19.5H11",
        _ => "M12 10.5A1.5 1.5 0 0 1 12 13.5A1.5 1.5 0 0 1 12 10.5Z",
    };

    static readonly Dictionary<IconKind, Geometry> Shapes = [];

    public static readonly StyledProperty<IconKind> KindProperty = AvaloniaProperty.Register<Icon, IconKind>(nameof(Kind));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<Icon, double>(nameof(Size), 16);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<Icon>();

    static Icon()
    {
        AffectsRender<Icon>(KindProperty, ForegroundProperty);
        AffectsMeasure<Icon>(SizeProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<Icon>(false);
    }

    public IconKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        if (Kind == IconKind.None || Foreground is not { } brush) return;
        if (!Shapes.TryGetValue(Kind, out var shape)) Shapes[Kind] = shape = StreamGeometry.Parse(PathOf(Kind));
        var scale = Size / Grid;
        var pen = new Pen(brush, 1.5 / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round); // As thick at every size.
        var corner = new Point((Bounds.Width - Size) / 2, (Bounds.Height - Size) / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(corner.X, corner.Y))) context.DrawGeometry(null, pen, shape);
    }
}
