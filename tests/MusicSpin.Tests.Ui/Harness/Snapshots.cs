using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace MusicSpin.Tests.Ui.Harness;

/// <summary>The result of comparing an image with its baseline.</summary>
internal sealed record SnapshotComparison(bool Matches, int DifferentPixels, int TotalPixels, string? Problem)
{
    public double DifferentShare => TotalPixels == 0 ? 0 : (double)DifferentPixels / TotalPixels;
}

/// <summary>
/// Compares rendered frames with approved baselines in <c>tests/MusicSpin.Tests.Ui/Snapshots</c>.
/// <list type="bullet">
/// <item>macOS has its own baselines, and Linux where it needs them (<see cref="PlatformVariant"/>).</item>
/// <item>A pixel differs when a channel is off by more than <see cref="ChannelTolerance"/>; a snapshot matches while at
/// most <see cref="PixelTolerance"/> of its pixels differ (text antialiasing varies a little between OSes).</item>
/// <item>On a mismatch, the actual image and a diff (differing pixels in red over a faded baseline) are written to
/// <see cref="FailureDirectory"/>; CI uploads that folder.</item>
/// <item><c>MUSICSPIN_UPDATE_SNAPSHOTS=1</c> rewrites the baselines instead. Baselines are approved by hand against the
/// mockup before they're committed.</item>
/// </list>
/// </summary>
internal static class Snapshots
{
    public const int ChannelTolerance = 24;

    public const double PixelTolerance = 0.002;

    public static string BaselineDirectory { get; } = Path.Combine(ProjectDirectory(), "Snapshots");

    public static string FailureDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "SnapshotFailures");

    public static bool Updating => Environment.GetEnvironmentVariable("MUSICSPIN_UPDATE_SNAPSHOTS") == "1";

    /// <summary>
    /// Text renders a little differently on macOS (its font smoothing), beyond any useful tolerance, so macOS has its own
    /// baselines, <c>name.macos.png</c>, approved from the CI artifacts. Linux smooths light text on dark a little
    /// differently too, which shows in small text-dense snapshots (the player bar): those have <c>name.linux.png</c>.
    /// Otherwise Windows and Linux share <c>name.png</c>.
    /// </summary>
    public static string? PlatformVariant => OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : null;

    /// <summary>The baseline for <paramref name="name"/> on this OS: the platform variant when there is one (or when updating it).</summary>
    public static string Baseline(string name)
    {
        var shared = Path.Combine(BaselineDirectory, name + ".png");
        if (PlatformVariant is not { } variant)
        {
            return shared;
        }

        var own = Path.Combine(BaselineDirectory, $"{name}.{variant}.png");
        return Updating || File.Exists(own) ? own : shared;
    }

    /// <summary>
    /// Captures <paramref name="top"/> and compares it with the baseline <paramref name="name"/>.png; first the animations
    /// running finish, unless <paramref name="asItIs"/> (a frame mid-animation, at a time the test set).
    /// </summary>
    public static void Match(TopLevel top, string name, bool asItIs = false)
    {
        ArgumentNullException.ThrowIfNull(top);
        if (!asItIs)
        {
            Gui.FinishAnimations();
        }

        using var actual = CaptureFrame(top);
        Match(actual, name);
    }

    /// <summary>Captures <paramref name="top"/> and compares the part <paramref name="region"/> covers with the baseline.</summary>
    public static void Match(TopLevel top, Control region, string name)
    {
        ArgumentNullException.ThrowIfNull(top);
        ArgumentNullException.ThrowIfNull(region);
        Gui.FinishAnimations();
        using var whole = CaptureFrame(top);
        var origin = region.TranslatePoint(default, top) ?? throw new InvalidOperationException($"{region} is not in the window.");
        var scale = whole.Width / top.Bounds.Width;
        var area = SKRectI.Round(new SKRect((float)(origin.X * scale), (float)(origin.Y * scale),
            (float)((origin.X + region.Bounds.Width) * scale), (float)((origin.Y + region.Bounds.Height) * scale)));
        using var part = new SKBitmap();
        if (!whole.ExtractSubset(part, area))
        {
            throw new InvalidOperationException($"{area} is outside the captured frame.");
        }

        using var copy = part.Copy();
        Match(copy, name);
    }

    public static void Match(SKBitmap actual, string name)
    {
        var baseline = Baseline(name);
        if (Updating)
        {
            Directory.CreateDirectory(BaselineDirectory);
            Save(actual, baseline);
            return;
        }

        var result = Compare(actual, baseline, Path.Combine(FailureDirectory, name));
        Assert.True(result.Matches, $"Snapshot '{name}': {result.Problem} Actual and diff images are in {FailureDirectory}. "
                                    + "If the change is intended, rerun with MUSICSPIN_UPDATE_SNAPSHOTS=1 and review the new baseline.");
    }

    /// <summary>
    /// Compares <paramref name="actual"/> with the PNG at <paramref name="baselinePath"/>. On a mismatch, writes
    /// <paramref name="failurePrefix"/>.actual.png and .diff.png.
    /// </summary>
    public static SnapshotComparison Compare(SKBitmap actual, string baselinePath, string failurePrefix,
        int channelTolerance = ChannelTolerance, double pixelTolerance = PixelTolerance)
    {
        ArgumentNullException.ThrowIfNull(actual);
        var total = actual.Width * actual.Height;
        if (!File.Exists(baselinePath))
        {
            WriteFailure(actual, null, failurePrefix);
            return new SnapshotComparison(false, total, total, $"there is no baseline at {baselinePath}.");
        }

        using var expected = SKBitmap.Decode(baselinePath);
        if (expected.Width != actual.Width || expected.Height != actual.Height)
        {
            WriteFailure(actual, null, failurePrefix);
            return new SnapshotComparison(false, total, total,
                $"the size is {actual.Width}×{actual.Height}, the baseline's {expected.Width}×{expected.Height}.");
        }

        SKBitmap? ownedActual = null;
        SKBitmap? ownedExpected = null;
        try
        {
            var actualBgra = ToBgra8888(actual, out ownedActual);
            var expectedBgra = ToBgra8888(expected, out ownedExpected);
            var aSpan = actualBgra.GetPixelSpan();
            var eSpan = expectedBgra.GetPixelSpan();
            var different = 0;
            for (var i = 0; i < aSpan.Length; i += 4)
            {
                var d0 = Math.Abs(aSpan[i] - eSpan[i]);
                var d1 = Math.Abs(aSpan[i + 1] - eSpan[i + 1]);
                var d2 = Math.Abs(aSpan[i + 2] - eSpan[i + 2]);
                var d3 = Math.Abs(aSpan[i + 3] - eSpan[i + 3]);
                if (d0 > channelTolerance || d1 > channelTolerance || d2 > channelTolerance || d3 > channelTolerance)
                {
                    different++;
                }
            }

            var result = new SnapshotComparison(different <= total * pixelTolerance, different, total, null);
            if (result.Matches)
            {
                return result;
            }

            using var diff = new SKBitmap(actual.Width, actual.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var dSpan = diff.GetPixelSpan();
            for (var i = 0; i < aSpan.Length; i += 4)
            {
                var d0 = Math.Abs(aSpan[i] - eSpan[i]);
                var d1 = Math.Abs(aSpan[i + 1] - eSpan[i + 1]);
                var d2 = Math.Abs(aSpan[i + 2] - eSpan[i + 2]);
                var d3 = Math.Abs(aSpan[i + 3] - eSpan[i + 3]);
                if (d0 > channelTolerance || d1 > channelTolerance || d2 > channelTolerance || d3 > channelTolerance)
                {
                    dSpan[i] = 0;
                    dSpan[i + 1] = 0;
                    dSpan[i + 2] = 255;
                    dSpan[i + 3] = 255;
                }
                else
                {
                    // Premultiplied BGRA with alpha = 60 over transparent (matches SKColor(r, g, b, 60)).
                    dSpan[i] = (byte)((eSpan[i] * 60 + 127) / 255);
                    dSpan[i + 1] = (byte)((eSpan[i + 1] * 60 + 127) / 255);
                    dSpan[i + 2] = (byte)((eSpan[i + 2] * 60 + 127) / 255);
                    dSpan[i + 3] = 60;
                }
            }

            WriteFailure(actual, diff, failurePrefix);
            return result with { Problem = $"{different} of {total} pixels ({result.DifferentShare:P2}) differ; at most {pixelTolerance:P2} may." };
        }
        finally
        {
            ownedActual?.Dispose();
            ownedExpected?.Dispose();
        }
    }

    private static SKBitmap ToBgra8888(SKBitmap bitmap, out SKBitmap? owned)
    {
        if (bitmap.ColorType == SKColorType.Bgra8888)
        {
            owned = null;
            return bitmap;
        }

        var copy = new SKBitmap(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, bitmap.AlphaType);
        if (!bitmap.CopyTo(copy, SKColorType.Bgra8888))
        {
            copy.Dispose();
            throw new InvalidOperationException($"Could not convert {bitmap.ColorType} to Bgra8888.");
        }

        owned = copy;
        return copy;
    }

    private static unsafe SKBitmap CaptureFrame(TopLevel top)
    {
        using var frame = top.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        using var fb = frame.Lock();
        var colorType = fb.Format == PixelFormats.Bgra8888 ? SKColorType.Bgra8888
            : fb.Format == PixelFormats.Rgba8888 ? SKColorType.Rgba8888
            : SKColorType.Unknown;
        if (colorType == SKColorType.Unknown)
        {
            using var png = new MemoryStream();
            frame.Save(png, new PngBitmapEncoderOptions());
            return SKBitmap.Decode(png.ToArray());
        }

        var alphaType = fb.AlphaFormat switch
        {
            AlphaFormat.Opaque => SKAlphaType.Opaque,
            AlphaFormat.Unpremul => SKAlphaType.Unpremul,
            _ => SKAlphaType.Premul,
        };
        var bitmap = new SKBitmap(fb.Size.Width, fb.Size.Height, colorType, alphaType);
        var src = (byte*)fb.Address;
        var dst = (byte*)bitmap.GetPixels();
        var copyBytes = Math.Min(fb.RowBytes, bitmap.RowBytes);
        for (var y = 0; y < fb.Size.Height; y++)
        {
            Buffer.MemoryCopy(src + (y * fb.RowBytes), dst + (y * bitmap.RowBytes), bitmap.RowBytes, copyBytes);
        }

        return bitmap;
    }

    private static void WriteFailure(SKBitmap actual, SKBitmap? diff, string prefix)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(prefix)!);
        Save(actual, prefix + ".actual.png");
        if (diff is not null)
        {
            Save(diff, prefix + ".diff.png");
        }
    }

    /// <summary>The rendered frame of <paramref name="top"/>, or the part of it under <paramref name="region"/>.</summary>
    public static SKBitmap Capture(TopLevel top, Control? region = null)
    {
        var whole = CaptureFrame(top);
        if (region is null)
        {
            return whole;
        }

        using (whole)
        {
            var (origin, scaling) = (region.TranslatePoint(default, top)!.Value, (float)top.RenderScaling);
            var area = SKRectI.Round(new SKRect((float)origin.X * scaling, (float)origin.Y * scaling,
                (float)(origin.X + region.Bounds.Width) * scaling, (float)(origin.Y + region.Bounds.Height) * scaling));
            using var part = new SKBitmap();
            if (!whole.ExtractSubset(part, area))
            {
                throw new InvalidOperationException($"{area} is outside the captured frame.");
            }

            return part.Copy();
        }
    }

    public static void Save(SKBitmap bitmap, string path)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }

    /// <summary>The test project's folder: the build output is under it (CallerFilePath is remapped in CI builds).</summary>
    private static string ProjectDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MusicSpin.Tests.Ui.csproj")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"MusicSpin.Tests.Ui.csproj is not above {AppContext.BaseDirectory}.");
    }
}
