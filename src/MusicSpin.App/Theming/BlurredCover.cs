using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace MusicSpin.App.Theming;

/// <summary>
/// Makes a cover into a small blurred image, once, for a background stretched behind everything (Now Playing's): drawn
/// large, it looks the same as the cover blurred live, at the cost of one plain image per frame instead of a full-window
/// blur. <see cref="Pixels"/> and <see cref="Blur"/> come from Styles/Metrics.axaml.
/// </summary>
public sealed class BlurredCover : IValueConverter
{
    /// <summary>Default image side in pixels when metrics have not overridden it.</summary>
    public const int DefaultPixels = 64;

    /// <summary>Default blur standard deviation in the image's pixels.</summary>
    public const double DefaultBlur = 1.5;

    /// <summary>The image's side, in pixels (it is stretched: a blurred image needs few).</summary>
    public int Pixels { get; set; } = DefaultPixels;

    /// <summary>The blur's standard deviation, in the image's pixels.</summary>
    public double Blur { get; set; } = DefaultBlur;

    /// <summary>How many images it made (tests check it's once per cover).</summary>
    public int Made { get; private set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Bitmap cover)
        {
            return null;
        }

        Made++;
        return Make(cover, Pixels, Blur);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    /// <summary>
    /// Builds the blurred middle square of <paramref name="cover"/> off the UI thread with zero PNG round-trips.
    /// The caller must keep <paramref name="cover"/> alive (e.g. via its <c>CoverLease</c>) until this task finishes.
    /// </summary>
    public static Task<Bitmap?> MakeAsync(Bitmap cover, int pixels, double blur)
    {
        ArgumentNullException.ThrowIfNull(cover);
        var size = cover.Size;
        if (pixels <= 0 || size.Width <= 0 || size.Height <= 0 || cover.PixelSize.Width <= 0 || cover.PixelSize.Height <= 0)
        {
            return Task.FromResult<Bitmap?>(null);
        }

        if (IsDirectFormat(cover.Format))
        {
            return Task.Run<Bitmap?>(() => MakeFromDirectPixels(cover, pixels, blur));
        }

        var (raw, format, alpha) = ExtractScaledSquareViaRtb(cover, pixels);
        return Task.Run<Bitmap?>(() => BlurScaledSquare(raw, pixels, blur, format, alpha));
    }

    /// <summary>
    /// The middle square of <paramref name="cover"/>, <paramref name="pixels"/> across, blurred by <paramref name="blur"/>.
    /// Draws directly through raw pixels and <see cref="WriteableBitmap"/> with zero PNG round-trips.
    /// </summary>
    public static Bitmap? Make(Bitmap cover, int pixels, double blur)
    {
        ArgumentNullException.ThrowIfNull(cover);
        var size = cover.Size;
        if (pixels <= 0 || size.Width <= 0 || size.Height <= 0 || cover.PixelSize.Width <= 0 || cover.PixelSize.Height <= 0)
        {
            return null;
        }

        if (IsDirectFormat(cover.Format))
        {
            return MakeFromDirectPixels(cover, pixels, blur);
        }

        var (raw, format, alpha) = ExtractScaledSquareViaRtb(cover, pixels);
        return BlurScaledSquare(raw, pixels, blur, format, alpha);
    }

    private static bool IsDirectFormat(PixelFormat? format)
        => format is { } f && (f == PixelFormat.Bgra8888 || f == PixelFormat.Rgba8888);

    private static WriteableBitmap? MakeFromDirectPixels(Bitmap cover, int pixels, double blur)
    {
        var pixelSize = cover.PixelSize;
        var side = Math.Min(pixelSize.Width, pixelSize.Height);
        if (side <= 0)
        {
            return null;
        }

        var format = cover.Format ?? PixelFormat.Bgra8888;
        var alpha = cover.AlphaFormat ?? AlphaFormat.Premul;
        var cropX = (pixelSize.Width - side) / 2;
        var cropY = (pixelSize.Height - side) / 2;
        var srcStride = side * 4;
        var raw = new byte[srcStride * side];
        var handle = GCHandle.Alloc(raw, GCHandleType.Pinned);
        try
        {
            cover.CopyPixels(new PixelRect(cropX, cropY, side, side), handle.AddrOfPinnedObject(), raw.Length, srcStride);
        }
        finally
        {
            handle.Free();
        }

        var colorType = format == PixelFormat.Rgba8888 ? SKColorType.Rgba8888 : SKColorType.Bgra8888;
        var alphaType = alpha == AlphaFormat.Unpremul ? SKAlphaType.Unpremul : SKAlphaType.Premul;
        var srcInfo = new SKImageInfo(side, side, colorType, alphaType);
        using var src = new SKBitmap(srcInfo);
        Marshal.Copy(raw, 0, src.GetPixels(), raw.Length);

        var dstInfo = new SKImageInfo(pixels, pixels, colorType, alphaType);
        using var resized = side == pixels ? null : src.Resize(dstInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        var small = resized ?? src;
        return BlurBitmap(small, pixels, blur, format, alpha, dstInfo);
    }

    private static (byte[] Raw, PixelFormat Format, AlphaFormat Alpha) ExtractScaledSquareViaRtb(Bitmap cover, int pixels)
    {
        var size = cover.Size;
        var pixelSize = new PixelSize(pixels, pixels);
        var stride = pixels * 4;
        var raw = new byte[stride * pixels];
        PixelFormat format;
        AlphaFormat alpha;
        using var rtb = new RenderTargetBitmap(pixelSize);
        format = rtb.Format ?? PixelFormat.Bgra8888;
        alpha = rtb.AlphaFormat ?? AlphaFormat.Premul;
        using (var drawing = rtb.CreateDrawingContext())
        {
            var side = Math.Min(size.Width, size.Height);
            var crop = new Rect((size.Width - side) / 2, (size.Height - side) / 2, side, side);
            drawing.DrawImage(cover, crop, new Rect(0, 0, pixels, pixels));
        }

        var handle = GCHandle.Alloc(raw, GCHandleType.Pinned);
        try
        {
            rtb.CopyPixels(new PixelRect(pixelSize), handle.AddrOfPinnedObject(), raw.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        return (raw, format, alpha);
    }

    private static WriteableBitmap? BlurScaledSquare(byte[] raw, int pixels, double blur, PixelFormat format, AlphaFormat alpha)
    {
        var colorType = format == PixelFormat.Rgba8888 ? SKColorType.Rgba8888 : SKColorType.Bgra8888;
        var alphaType = alpha == AlphaFormat.Unpremul ? SKAlphaType.Unpremul : SKAlphaType.Premul;
        var info = new SKImageInfo(pixels, pixels, colorType, alphaType);
        using var small = new SKBitmap(info);
        Marshal.Copy(raw, 0, small.GetPixels(), raw.Length);
        return BlurBitmap(small, pixels, blur, format, alpha, info);
    }

    private static WriteableBitmap? BlurBitmap(SKBitmap small, int pixels, double blur, PixelFormat format, AlphaFormat alpha, SKImageInfo info)
    {
        var output = new WriteableBitmap(new PixelSize(pixels, pixels), new Vector(96, 96), format, alpha);
        using var fb = output.Lock();
        using var surface = SKSurface.Create(info, fb.Address, fb.RowBytes);
        if (surface is null)
        {
            output.Dispose();
            return null;
        }

        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur((float)blur, (float)blur, SKShaderTileMode.Clamp) };
        surface.Canvas.DrawBitmap(small, 0, 0, paint);
        surface.Canvas.Flush();
        return output;
    }
}
