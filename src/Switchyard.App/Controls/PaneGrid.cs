using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Switchyard.App.ViewModels;

namespace Switchyard.App.Controls;

/// <summary>Lays panes out side by side, each as wide as its share.</summary>
public sealed class PaneGrid : Panel
{
    public const double MinWidthOfPane = 320;

    static PaneViewModel? PaneOf(Control child) => (child as ContentPresenter)?.Content as PaneViewModel;
    double[] WidthsFor(double total) => Widths(total, [.. Children.Select(c => PaneOf(c)?.Weight ?? 1)], MinWidthOfPane);

    /// <summary>Shares the width by weight, with at least the minimum for each while there is room for that.</summary>
    public static double[] Widths(double total, IReadOnlyList<double> weights, double min)
    {
        if (weights.Count * min >= total) return [.. weights.Select(_ => total / weights.Count)];
        var narrow = new HashSet<int>();
        while (true)
        {
            var (room, sum) = (total - narrow.Count * min, weights.Where((_, i) => !narrow.Contains(i)).Sum());
            var next = Enumerable.Range(0, weights.Count).Where(i => !narrow.Contains(i) && room * weights[i] / sum < min).ToList();
            if (next.Count == 0) return [.. weights.Select((w, i) => narrow.Contains(i) ? min : room * w / sum)];
            narrow.UnionWith(next);
        }
    }

    /// <summary>Moves the right edge of a pane. Only it and the next one change.</summary>
    public void MoveEdge(PaneViewModel pane, double x)
    {
        var at = Children.ToList().FindIndex(c => PaneOf(c) == pane);
        if (at < 0 || at + 1 >= Children.Count || PaneOf(Children[at + 1]) is not { } next) return;
        var widths = WidthsFor(Bounds.Width);
        var (left, both) = (widths.Take(at).Sum(), widths[at] + widths[at + 1]);
        if (both <= 2 * MinWidthOfPane) return;
        widths[at] = Math.Clamp(x - left, MinWidthOfPane, both - MinWidthOfPane);
        widths[at + 1] = both - widths[at];
        foreach (var (child, width) in Children.Zip(widths)) if (PaneOf(child) is { } p) p.Weight = width / Bounds.Width;
        InvalidateMeasure();
    }

    public void Even()
    {
        foreach (var child in Children) if (PaneOf(child) is { } pane) pane.Weight = 1;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!double.IsFinite(availableSize.Width)) return default;
        foreach (var (child, width) in Children.Zip(WidthsFor(availableSize.Width))) child.Measure(availableSize.WithWidth(width));
        return new Size(availableSize.Width, Children.Count == 0 ? 0 : Children.Max(c => c.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        foreach (var (child, width) in Children.Zip(WidthsFor(finalSize.Width)))
        {
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}
