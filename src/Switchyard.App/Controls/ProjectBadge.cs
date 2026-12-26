using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;
using Switchyard.Core;

namespace Switchyard.App.Controls;

/// <summary>The icon of a project, and whether it is so dark or light that it needs something behind it to be seen.</summary>
public sealed record ProjectPicture(Bitmap Image, bool IsDark, bool IsLight)
{
    const int Pixels = 64, MostBytes = 4_000_000;

    /// <summary>The first of the files that can be shown. The files come from the project, so nothing in them is trusted.</summary>
    public static ProjectPicture? ReadFirst(IEnumerable<string> paths) => paths.Take(8).Select(Read).FirstOrDefault(p => p is not null);

    public static ProjectPicture? Read(string path)
    {
        try
        {
            if (!File.Exists(path) || ReadFile(path) is not { } file) return null;
            using var surface = new SKBitmap(new SKImageInfo(Pixels, Pixels, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(surface))
            {
                canvas.Clear(SKColors.Transparent);
                if (!(path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? DrawSvg(canvas, file) : DrawImage(canvas, file))) return null;
            }
            double light = 0, solid = 0;
            foreach (var c in surface.Pixels)
            {
                solid += c.Alpha / 255.0;
                light += c.Alpha / 255.0 * (0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue) / 255;
            }
            if (solid < 1) return null; // Nothing to see.
            var mean = light / solid;
            using var data = surface.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = data.AsStream();
            return new(new Bitmap(stream), mean < 0.25, mean > 0.85);
        }
        catch (Exception) { return null; } // Decoders throw many kinds; there are letters instead.
    }

    static SKRect Fit(float width, float height)
    {
        var scale = Pixels / Math.Max(width, height);
        return SKRect.Create((Pixels - width * scale) / 2, (Pixels - height * scale) / 2, width * scale, height * scale);
    }

    static bool DrawImage(SKCanvas canvas, byte[] file)
    {
        using var data = SKData.CreateCopy(file);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width > 4096 || codec.Info.Height > 4096) return false;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null) return false;
        using var image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, Fit(image.Width, image.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return true;
    }

    static bool DrawSvg(SKCanvas canvas, byte[] file)
    {
        using var svg = SafeSvg.Load(file);
        if (svg?.Picture is not { CullRect: { Width: > 0, Height: > 0 } size } picture) return false;
        var fit = Fit(size.Width, size.Height);
        canvas.Translate(fit.Left, fit.Top);
        canvas.Scale(fit.Width / size.Width);
        canvas.Translate(-size.Left, -size.Top);
        canvas.DrawPicture(picture);
        return true;
    }

    /// <summary>The file, unless it is empty or too big. A link can lead to one without an end, so its size is not asked for.</summary>
    static byte[]? ReadFile(string path)
    {
        using var file = File.OpenRead(path);
        var bytes = new byte[MostBytes + 1];
        var length = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return length is 0 or > MostBytes ? null : bytes[..length];
    }
}

/// <summary>Shows a project by its own icon, or by letters of its name on a colour that stays the same.</summary>
public sealed class ProjectBadge : Control
{
    /// <summary>All dark enough for white letters.</summary>
    static readonly IBrush[] Tints = [.. new[] { "#3B6FB6", "#7A4FCB", "#B0437F", "#B84A3A", "#96640F", "#3F7D3A", "#1E7F78", "#5C6675" }.Select(c => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse(c)))];

    public static readonly StyledProperty<ProjectPicture?> PictureProperty = AvaloniaProperty.Register<ProjectBadge, ProjectPicture?>(nameof(Picture));
    public static readonly StyledProperty<string?> ProjectNameProperty = AvaloniaProperty.Register<ProjectBadge, string?>(nameof(ProjectName));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<ProjectBadge, double>(nameof(Size), 20);

    static ProjectBadge()
    {
        AffectsRender<ProjectBadge>(PictureProperty, ProjectNameProperty);
        AffectsMeasure<ProjectBadge>(SizeProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<ProjectBadge>(false);
    }

    public ProjectBadge()
    {
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public ProjectPicture? Picture { get => GetValue(PictureProperty); set => SetValue(PictureProperty, value); }
    public string? ProjectName { get => GetValue(ProjectNameProperty); set => SetValue(ProjectNameProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        var box = new Rect((Bounds.Width - Size) / 2, (Bounds.Height - Size) / 2, Size, Size);
        var shape = new RoundedRect(box, Size * 0.24);
        if (Picture is { } picture)
        {
            var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            var plate = dark && picture.IsDark ? Brushes.White : !dark && picture.IsLight ? Brushes.Black : null;
            if (plate is not null) context.DrawRectangle(plate, null, shape);
            using (context.PushClip(shape)) context.DrawImage(picture.Image, plate is null ? box : box.Deflate(Size * 0.12));
        }
        else if (ProjectName is { Length: > 0 } name)
        {
            context.DrawRectangle(Tints[ProjectIcon.Tint(name, Tints.Length)], null, shape);
            var text = new FormattedText(ProjectIcon.Letters(name), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(GetValue(TextBlock.FontFamilyProperty), weight: FontWeight.SemiBold), Size * 0.48, Brushes.White);
            context.DrawText(text, new Point(box.Center.X - text.Width / 2, box.Center.Y - text.Height / 2));
        }
    }
}
