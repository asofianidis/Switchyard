using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Switchyard.App.Controls;

/// <summary>A lamp that dims and lights up again in a few steps a second. An animation wakes the app for every frame of the display, even one with steps.</summary>
public sealed class PulsingLamp : Ellipse
{
    static readonly double[] Steps = [1, 0.84, 0.68, 0.51, 0.35, 0.51, 0.68, 0.84];
    readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    List<Visual> _path = []; // From the lamp up to the window: any of them can hide it, and Avalonia does not tell when one does.
    int _step;

    public PulsingLamp() => _timer.Tick += (_, _) => Opacity = Steps[_step = (_step + 1) % Steps.Length];

    protected override Type StyleKeyOverride => typeof(Ellipse);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _path = [.. this.GetSelfAndVisualAncestors()];
        foreach (var visual in _path) visual.PropertyChanged += OnPathChanged;
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var visual in _path) visual.PropertyChanged -= OnPathChanged;
        _path = [];
        Follow();
    }

    void OnPathChanged(object? sender, AvaloniaPropertyChangedEventArgs e) { if (e.Property == IsVisibleProperty) Follow(); }

    /// <summary>A running timer costs time and keeps the lamp in memory, so it runs only while the lamp can be seen.</summary>
    void Follow() => _timer.IsEnabled = _path.Count > 0 && _path.All(v => v.IsVisible);
}
