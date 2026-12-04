using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Svg;

namespace MusicSpin.App.Controls;

/// <summary>
/// Draws an SVG asset's alpha silhouette in a flat colour (<see cref="Color"/>, black by default), so its soft shadow
/// can live on its own <c>.soft</c> layer behind the crisp vector <see cref="Avalonia.Svg.Svg"/> instead of a live
/// <see cref="DropShadowEffect"/> on the SVG itself. The silhouette is rasterized once into a bitmap at the scale shown.
/// </summary>
#pragma warning disable CA1001 // controls aren't disposed: the bitmap is released when detached from the visual tree or redrawn
public sealed class SvgShadow : Control
#pragma warning restore CA1001
{
    private const double Drift = 0.15;
    private const int MaxPixels = 2048;

    public static readonly StyledProperty<string?> PathProperty = AvaloniaProperty.Register<SvgShadow, string?>(nameof(Path));

    public static readonly StyledProperty<Color> ColorProperty = AvaloniaProperty.Register<SvgShadow, Color>(nameof(Color), Colors.Black);

    private WriteableBitmap? _silhouette;
    private double _imageScale;

    static SvgShadow()
    {
        AffectsRender<SvgShadow>(PathProperty, ColorProperty);
    }

    public SvgShadow()
    {
        LayoutUpdated += (_, _) =>
        {
            if (_silhouette is not null && Math.Abs(Scale() - _imageScale) > _imageScale * Drift)
            {
                Redraw();
            }
        };
    }

    public string? Path
    {
        get => GetValue(PathProperty);
        set => SetValue(PathProperty, value);
    }

    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    /// <summary>How often the silhouette bitmap was built (tests check it is built once and reused).</summary>
    internal int Builds { get; private set; }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _silhouette?.Dispose();
        _silhouette = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        if (change.Property == PathProperty || change.Property == ColorProperty
            || (change.Property == BoundsProperty && change.GetOldValue<Rect>().Size != change.GetNewValue<Rect>().Size))
        {
            Redraw();
        }
    }

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0 || string.IsNullOrEmpty(Path))
        {
            return;
        }

        _silhouette ??= Build(Path, Bounds.Size, Color);
        if (_silhouette is not null)
        {
            context.DrawImage(_silhouette, new Rect(Bounds.Size));
        }
    }

    private void Redraw()
    {
        _silhouette?.Dispose();
        _silhouette = null;
        InvalidateVisual();
    }

    private WriteableBitmap? Build(string path, Size size, Color color)
    {
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !AssetLoader.Exists(uri))
        {
            return null;
        }

        var rawScale = Scale();
        var maxSide = Math.Max(size.Width, size.Height);
        var scale = Math.Min(rawScale, MaxPixels / maxSide);
        var width = Math.Max(1, (int)Math.Ceiling(size.Width * scale));
        var height = Math.Max(1, (int)Math.Ceiling(size.Height * scale));
        _imageScale = rawScale;

        var svg = new Avalonia.Svg.Svg(new Uri("avares://MusicSpin/"))
        {
            Path = path,
            Width = size.Width,
            Height = size.Height,
        };
        svg.Measure(size);
        svg.Arrange(new Rect(size));

        var pixelSize = new PixelSize(width, height);
        using var rtb = new RenderTargetBitmap(pixelSize);
        using (var drawing = rtb.CreateDrawingContext())
        using (drawing.PushTransform(Matrix.CreateScale(width / size.Width, height / size.Height)))
        {
            svg.Render(drawing);
        }

        var bitmap = new WriteableBitmap(pixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bitmap.Lock())
        {
            rtb.CopyPixels(new PixelRect(pixelSize), fb.Address, fb.RowBytes * height, fb.RowBytes);
            TintSilhouette(fb, width, height, color);
        }

        Builds++;
        return bitmap;
    }

    private static unsafe void TintSilhouette(ILockedFramebuffer fb, int width, int height, Color color)
    {
        var basePtr = (byte*)fb.Address;
        var isOpaqueBlack = color == Colors.Black;
        for (var y = 0; y < height; y++)
        {
            var row = basePtr + (y * fb.RowBytes);
            for (var x = 0; x < width; x++)
            {
                var p = row + (x * 4);
                var alpha = p[3];
                if (alpha == 0)
                {
                    p[0] = p[1] = p[2] = 0;
                    continue;
                }

                if (isOpaqueBlack)
                {
                    p[0] = p[1] = p[2] = 0;
                }
                else
                {
                    var a = (alpha * color.A + 127) / 255;
                    p[0] = (byte)((color.B * a + 127) / 255);
                    p[1] = (byte)((color.G * a + 127) / 255);
                    p[2] = (byte)((color.R * a + 127) / 255);
                    p[3] = (byte)a;
                }
            }
        }
    }

    private double Scale()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || this.TransformToVisual(top) is not { } m)
        {
            return 1;
        }

        var scale = Math.Sqrt(Math.Abs((m.M11 * m.M22) - (m.M12 * m.M21))) * top.RenderScaling;
        return scale > 0 ? scale : 1;
    }
}
