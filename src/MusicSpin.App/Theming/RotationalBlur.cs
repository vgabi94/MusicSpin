using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MusicSpin.Core.Settings;

namespace MusicSpin.App.Theming;

/// <summary>
/// Precomputes a rotationally motion-blurred label image for a spinning vinyl disc (ported from MusicSpinNano's
/// rotational comb+box filter). Blurred images are cached per source <see cref="IImage"/> and quantized RPM bucket so
/// 60 fps playback runs at zero extra per-frame CPU cost.
/// </summary>
public static class RotationalBlur
{
    /// <summary>Maximum square pixel dimension of a precomputed blurred disc label.</summary>
    public const int BlurSize = 160;

    /// <summary>RPM at or below which the label stays completely crisp (keeps the 16⅔ rpm preset razor sharp).</summary>
    public const double MinBlurRpm = 17.0;

    /// <summary>Upper RPM of the vinyl blur ramp (78 rpm).</summary>
    public const double MaxBlurRpm = AppSettings.MaxRecordSpeedRpm;

    /// <summary>Maximum rotational shutter arc in degrees at <see cref="MaxBlurRpm"/> (~26° at 78 rpm, ~7° at 33⅓ rpm, ~12° at 45 rpm).</summary>
    public const double MaxArcDeg = 26.0;

    private static readonly ConditionalWeakTable<IImage, CacheEntry> Cache = new();

    /// <summary>
    /// Returns the angular shutter arc in degrees perceived by the human eye at <paramref name="rpm"/>.
    /// Returns <c>0</c> at or below <see cref="MinBlurRpm"/> so slow speeds remain razor sharp, then ramps smoothly up
    /// to <see cref="MaxArcDeg"/> at <see cref="MaxBlurRpm"/>.
    /// </summary>
    public static double ArcDegrees(double rpm)
    {
        if (!double.IsFinite(rpm) || rpm <= MinBlurRpm)
        {
            return 0;
        }

        var t = Math.Clamp((rpm - MinBlurRpm) / (MaxBlurRpm - MinBlurRpm), 0, 1);
        return t * MaxArcDeg;
    }

    /// <summary>Quantizes <paramref name="rpm"/> into 1 RPM cache buckets for rotational blur, or <c>null</c> when no blur applies.</summary>
    public static int? RpmBucket(double rpm)
    {
        if (ArcDegrees(rpm) <= 0)
        {
            return null;
        }

        return Math.Clamp((int)Math.Round(rpm), (int)MinBlurRpm + 1, (int)MaxBlurRpm);
    }

    /// <summary>
    /// Computes the blurred layer's opacity (0..1) for a platter currently spinning at <paramref name="liveRpm"/>
    /// toward <paramref name="targetRpm"/>, ramping smoothly during spin-up and coast-down.
    /// </summary>
    public static double Opacity(double liveRpm, double targetRpm)
    {
        if (!double.IsFinite(liveRpm) || !double.IsFinite(targetRpm) || RpmBucket(targetRpm) is null || liveRpm <= MinBlurRpm)
        {
            return 0;
        }

        var span = Math.Max(1.0, Math.Min(targetRpm, MaxBlurRpm) - MinBlurRpm);
        return Math.Clamp((liveRpm - MinBlurRpm) / span, 0, 1);
    }

    /// <summary>
    /// Returns a cached rotationally blurred bitmap for <paramref name="source"/> at <paramref name="rpm"/>, or
    /// <c>null</c> when no blur applies at that speed.
    /// </summary>
    public static Bitmap? GetOrCreate(IImage? source, double rpm)
    {
        if (source is null || RpmBucket(rpm) is not { } bucket)
        {
            return null;
        }

        var entry = Cache.GetOrCreateValue(source);
        lock (entry)
        {
            if (entry.Bucket == bucket && entry.Image is not null)
            {
                return entry.Image;
            }

            var built = BuildBitmap(source, bucket);
            if (built is null)
            {
                return null;
            }

            entry.Bucket = bucket;
            entry.Image = built;
            return built;
        }
    }

    /// <summary>
    /// Precomputes a rotationally motion-blurred circular RGBA/BGRA buffer for <paramref name="rpm"/>.
    /// Uses a 1-pass 13-tap bilinear rotational filter for arcs ≤ 24° and a 2-pass comb+box filter (15 × 11 = 165
    /// effective uniform angular samples in 26 taps/pixel) for wider arcs.
    /// </summary>
    public static byte[]? BuildPixels(ReadOnlySpan<byte> srcPixels, int srcW, int srcH, double rpm, out int outW, out int outH)
    {
        outW = 0;
        outH = 0;
        var arcDeg = ArcDegrees(rpm);
        if (arcDeg <= 0 || srcW <= 0 || srcH <= 0)
        {
            return null;
        }

        long expectedLong = (long)srcW * srcH * 4;
        if (expectedLong != srcPixels.Length)
        {
            return null;
        }

        var target = Math.Max(2, Math.Min(Math.Min(srcW, srcH), BlurSize));
        var square = srcW == target && srcH == target
            ? srcPixels.ToArray()
            : CenterCropAndResize(srcPixels, srcW, srcH, target);

        var arcRad = (float)(arcDeg * Math.PI / 180.0);
        byte[] result;
        if (arcDeg <= 24.0)
        {
            const int k = 13;
            var delta = arcRad / k;
            var angles = new float[k];
            for (var i = 0; i < k; i++)
            {
                angles[i] = (i - ((k - 1) * 0.5f)) * delta;
            }

            result = BlurPass(square, target, angles);
        }
        else
        {
            const int k1 = 15;
            const int k2 = 11;
            var delta = arcRad / k1;
            var subDelta = delta / k2;
            var angles1 = new float[k1];
            for (var i = 0; i < k1; i++)
            {
                angles1[i] = (i - ((k1 - 1) * 0.5f)) * delta;
            }

            var angles2 = new float[k2];
            for (var j = 0; j < k2; j++)
            {
                angles2[j] = (j - ((k2 - 1) * 0.5f)) * subDelta;
            }

            var pass1 = BlurPass(square, target, angles1);
            result = BlurPass(pass1, target, angles2);
        }

        outW = target;
        outH = target;
        return result;
    }

    private static WriteableBitmap? BuildBitmap(IImage source, double rpm)
    {
        var size = source.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return null;
        }

        var pixelSide = source is Bitmap bmp
            ? Math.Min(bmp.PixelSize.Width, bmp.PixelSize.Height)
            : (int)Math.Ceiling(Math.Min(size.Width, size.Height));
        if (pixelSide <= 0)
        {
            return null;
        }

        var target = Math.Clamp(pixelSide, 2, BlurSize);
        var pixelSize = new PixelSize(target, target);
        var raw = new byte[target * target * 4];
        using (var rtb = new RenderTargetBitmap(pixelSize))
        {
            using (var drawing = rtb.CreateDrawingContext())
            {
                var side = Math.Min(size.Width, size.Height);
                var crop = new Rect((size.Width - side) / 2, (size.Height - side) / 2, side, side);
                drawing.DrawImage(source, crop, new Rect(0, 0, target, target));
            }

            var handle = GCHandle.Alloc(raw, GCHandleType.Pinned);
            try
            {
                rtb.CopyPixels(new PixelRect(pixelSize), handle.AddrOfPinnedObject(), raw.Length, target * 4);
            }
            finally
            {
                handle.Free();
            }
        }

        var blurred = BuildPixels(raw, target, target, rpm, out var outW, out var outH);
        if (blurred is null)
        {
            return null;
        }

        var bitmap = new WriteableBitmap(new PixelSize(outW, outH), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = bitmap.Lock();
        var srcStride = outW * 4;
        if (fb.RowBytes == srcStride)
        {
            Marshal.Copy(blurred, 0, fb.Address, blurred.Length);
        }
        else
        {
            for (var y = 0; y < outH; y++)
            {
                Marshal.Copy(blurred, y * srcStride, fb.Address + (y * fb.RowBytes), srcStride);
            }
        }

        return bitmap;
    }

    private static byte[] CenterCropAndResize(ReadOnlySpan<byte> src, int srcW, int srcH, int target)
    {
        var side = Math.Min(srcW, srcH);
        var x0 = (srcW - side) / 2.0f;
        var y0 = (srcH - side) / 2.0f;
        var dst = new byte[target * target * 4];
        var scale = side / (float)target;
        var maxX = srcW - 1;
        var maxY = srcH - 1;

        for (var y = 0; y < target; y++)
        {
            var sy = Math.Clamp(y0 + ((y + 0.5f) * scale) - 0.5f, 0f, maxY);
            var sy0 = (int)MathF.Floor(sy);
            var sy1 = Math.Min(sy0 + 1, maxY);
            var fy = sy - sy0;

            for (var x = 0; x < target; x++)
            {
                var sx = Math.Clamp(x0 + ((x + 0.5f) * scale) - 0.5f, 0f, maxX);
                var sx0 = (int)MathF.Floor(sx);
                var sx1 = Math.Min(sx0 + 1, maxX);
                var fx = sx - sx0;

                var w00 = (1f - fx) * (1f - fy);
                var w10 = fx * (1f - fy);
                var w01 = (1f - fx) * fy;
                var w11 = fx * fy;

                var i00 = ((sy0 * srcW) + sx0) * 4;
                var i10 = ((sy0 * srcW) + sx1) * 4;
                var i01 = ((sy1 * srcW) + sx0) * 4;
                var i11 = ((sy1 * srcW) + sx1) * 4;
                var outI = ((y * target) + x) * 4;

                for (var c = 0; c < 4; c++)
                {
                    var v = (src[i00 + c] * w00) + (src[i10 + c] * w10) + (src[i01 + c] * w01) + (src[i11 + c] * w11);
                    dst[outI + c] = (byte)Math.Clamp(MathF.Round(v), 0f, 255f);
                }
            }
        }

        return dst;
    }

    private static byte[] BlurPass(byte[] src, int size, float[] angles)
    {
        var n = angles.Length;
        var cos = new float[n];
        var sin = new float[n];
        for (var i = 0; i < n; i++)
        {
            cos[i] = MathF.Cos(angles[i]);
            sin[i] = MathF.Sin(angles[i]);
        }

        var half = (size - 1) * 0.5f;
        var maxCoord = (float)(size - 1);
        var maxR2 = (half + 1.5f) * (half + 1.5f);
        var invN = 1.0f / n;

        var dst = (byte[])src.Clone();
        for (var y = 0; y < size; y++)
        {
            var dy = y - half;
            var dy2 = dy * dy;
            var rowOff = y * size * 4;
            for (var x = 0; x < size; x++)
            {
                var dx = x - half;
                if ((dx * dx) + dy2 > maxR2)
                {
                    continue;
                }

                float a0 = 0, a1 = 0, a2 = 0, a3 = 0;
                for (var t = 0; t < n; t++)
                {
                    var c = cos[t];
                    var s = sin[t];
                    var sx = Math.Clamp(half + (dx * c) - (dy * s), 0f, maxCoord);
                    var sy = Math.Clamp(half + (dx * s) + (dy * c), 0f, maxCoord);
                    var x0 = (int)MathF.Floor(sx);
                    var y0 = (int)MathF.Floor(sy);
                    var x1 = Math.Min(x0 + 1, size - 1);
                    var y1 = Math.Min(y0 + 1, size - 1);
                    var fx = sx - x0;
                    var fy = sy - y0;

                    var w00 = (1f - fx) * (1f - fy);
                    var w10 = fx * (1f - fy);
                    var w01 = (1f - fx) * fy;
                    var w11 = fx * fy;

                    var i00 = ((y0 * size) + x0) * 4;
                    var i10 = ((y0 * size) + x1) * 4;
                    var i01 = ((y1 * size) + x0) * 4;
                    var i11 = ((y1 * size) + x1) * 4;

                    a0 += (src[i00] * w00) + (src[i10] * w10) + (src[i01] * w01) + (src[i11] * w11);
                    a1 += (src[i00 + 1] * w00) + (src[i10 + 1] * w10) + (src[i01 + 1] * w01) + (src[i11 + 1] * w11);
                    a2 += (src[i00 + 2] * w00) + (src[i10 + 2] * w10) + (src[i01 + 2] * w01) + (src[i11 + 2] * w11);
                    a3 += (src[i00 + 3] * w00) + (src[i10 + 3] * w10) + (src[i01 + 3] * w01) + (src[i11 + 3] * w11);
                }

                var outI = rowOff + (x * 4);
                dst[outI] = (byte)Math.Clamp(MathF.Round(a0 * invN), 0f, 255f);
                dst[outI + 1] = (byte)Math.Clamp(MathF.Round(a1 * invN), 0f, 255f);
                dst[outI + 2] = (byte)Math.Clamp(MathF.Round(a2 * invN), 0f, 255f);
                dst[outI + 3] = (byte)Math.Clamp(MathF.Round(a3 * invN), 0f, 255f);
            }
        }

        return dst;
    }

    private sealed class CacheEntry
    {
        public int Bucket;
        public Bitmap? Image;
    }
}
