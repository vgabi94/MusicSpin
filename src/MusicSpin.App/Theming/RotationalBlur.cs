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
/// 60+ fps playback runs at zero extra per-frame CPU cost.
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
    /// Precomputes and caches the blurred bitmap for <paramref name="source"/> at <paramref name="rpm"/> off the UI
    /// thread so the first spinning frame is an O(1) cache hit with zero UI-thread stall.
    /// </summary>
    public static async Task WarmAsync(IImage? source, double rpm)
    {
        if (source is null || RpmBucket(rpm) is not { } bucket)
        {
            return;
        }

        var entry = Cache.GetOrCreateValue(source);
        lock (entry)
        {
            if (entry.Bucket == bucket && (entry.Image is not null || entry.WarmingBucket == bucket))
            {
                return;
            }

            entry.WarmingBucket = bucket;
        }

        if (!TryExtractSquare(source, out var raw, out var side, out var format, out var alpha))
        {
            lock (entry)
            {
                if (entry.WarmingBucket == bucket)
                {
                    entry.WarmingBucket = 0;
                }
            }

            return;
        }

        var (blurred, outW, outH) = await Task.Run(() =>
        {
            var pixels = BuildPixels(raw, side, side, bucket, out var w, out var h);
            return (pixels, w, h);
        }).ConfigureAwait(false);
        if (blurred is null)
        {
            lock (entry)
            {
                if (entry.WarmingBucket == bucket)
                {
                    entry.WarmingBucket = 0;
                }
            }

            return;
        }

        var bitmap = CreateWriteableBitmap(blurred, outW, outH, format, alpha);
        lock (entry)
        {
            if (entry.Bucket != bucket || entry.Image is null)
            {
                entry.Bucket = bucket;
                entry.Image = bitmap;
            }
            else
            {
                bitmap.Dispose();
            }

            if (entry.WarmingBucket == bucket)
            {
                entry.WarmingBucket = 0;
            }
        }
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
            entry.WarmingBucket = 0;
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

    private static bool TryExtractSquare(IImage source, out byte[] raw, out int side, out PixelFormat format, out AlphaFormat alpha)
    {
        raw = [];
        side = 0;
        format = PixelFormat.Bgra8888;
        alpha = AlphaFormat.Premul;
        var size = source.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return false;
        }

        if (source is Bitmap bmp && bmp.Format is { } bmpFormat && (bmpFormat == PixelFormat.Bgra8888 || bmpFormat == PixelFormat.Rgba8888))
        {
            var px = bmp.PixelSize;
            var cropSide = Math.Min(px.Width, px.Height);
            if (cropSide <= 0)
            {
                return false;
            }

            // Copy the centered square directly from CPU bitmap memory without allocating a RenderTargetBitmap.
            format = bmpFormat;
            alpha = bmp.AlphaFormat ?? AlphaFormat.Premul;
            side = cropSide;
            var cropX = (px.Width - cropSide) / 2;
            var cropY = (px.Height - cropSide) / 2;
            var stride = cropSide * 4;
            raw = new byte[stride * cropSide];
            var handle = GCHandle.Alloc(raw, GCHandleType.Pinned);
            try
            {
                bmp.CopyPixels(new PixelRect(cropX, cropY, cropSide, cropSide), handle.AddrOfPinnedObject(), raw.Length, stride);
            }
            finally
            {
                handle.Free();
            }

            return true;
        }

        var pixelSide = source is Bitmap otherBmp
            ? Math.Min(otherBmp.PixelSize.Width, otherBmp.PixelSize.Height)
            : (int)Math.Ceiling(Math.Min(size.Width, size.Height));
        if (pixelSide <= 0)
        {
            return false;
        }

        side = Math.Clamp(pixelSide, 2, BlurSize);
        var pixelSize = new PixelSize(side, side);
        raw = new byte[side * side * 4];
        using var rtb = new RenderTargetBitmap(pixelSize);
        format = rtb.Format ?? PixelFormat.Bgra8888;
        alpha = rtb.AlphaFormat ?? AlphaFormat.Premul;
        using (var drawing = rtb.CreateDrawingContext())
        {
            var crop = Math.Min(size.Width, size.Height);
            var rect = new Rect((size.Width - crop) / 2, (size.Height - crop) / 2, crop, crop);
            drawing.DrawImage(source, rect, new Rect(0, 0, side, side));
        }

        var rtbHandle = GCHandle.Alloc(raw, GCHandleType.Pinned);
        try
        {
            rtb.CopyPixels(new PixelRect(pixelSize), rtbHandle.AddrOfPinnedObject(), raw.Length, side * 4);
        }
        finally
        {
            rtbHandle.Free();
        }

        return true;
    }

    private static WriteableBitmap? BuildBitmap(IImage source, double rpm)
    {
        if (!TryExtractSquare(source, out var raw, out var side, out var format, out var alpha))
        {
            return null;
        }

        var blurred = BuildPixels(raw, side, side, rpm, out var outW, out var outH);
        return blurred is null ? null : CreateWriteableBitmap(blurred, outW, outH, format, alpha);
    }

    private static WriteableBitmap CreateWriteableBitmap(byte[] pixels, int width, int height, PixelFormat format, AlphaFormat alpha)
    {
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), format, alpha);
        using var fb = bitmap.Lock();
        var srcStride = width * 4;
        if (fb.RowBytes == srcStride)
        {
            Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        }
        else
        {
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(pixels, y * srcStride, fb.Address + (y * fb.RowBytes), srcStride);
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
            var sy0 = (int)sy;
            var sy1 = sy0 < maxY ? sy0 + 1 : maxY;
            var fy = sy - sy0;

            for (var x = 0; x < target; x++)
            {
                var sx = Math.Clamp(x0 + ((x + 0.5f) * scale) - 0.5f, 0f, maxX);
                var sx0 = (int)sx;
                var sx1 = sx0 < maxX ? sx0 + 1 : maxX;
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
                    dst[outI + c] = (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
                }
            }
        }

        return dst;
    }

    private static unsafe byte[] BlurPass(byte[] src, int size, float[] angles)
    {
        var n = angles.Length;
        Span<float> cos = stackalloc float[n];
        Span<float> sin = stackalloc float[n];
        for (var i = 0; i < n; i++)
        {
            (sin[i], cos[i]) = MathF.SinCos(angles[i]);
        }

        var maxIdx = size - 1;
        var half = maxIdx * 0.5f;
        var maxCoord = (float)maxIdx;
        var maxR2 = (half + 1.5f) * (half + 1.5f);
        var invN = 1.0f / n;
        var rowBytes = size * 4;

        var dst = (byte[])src.Clone();
        fixed (byte* srcPtr = src)
        fixed (byte* dstPtr = dst)
        {
            for (var y = 0; y < size; y++)
            {
                var dy = y - half;
                var dy2 = dy * dy;
                var dstRow = dstPtr + (y * rowBytes);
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
                        var sx = half + (dx * c) - (dy * s);
                        if (sx < 0f)
                        {
                            sx = 0f;
                        }
                        else if (sx > maxCoord)
                        {
                            sx = maxCoord;
                        }

                        var sy = half + (dx * s) + (dy * c);
                        if (sy < 0f)
                        {
                            sy = 0f;
                        }
                        else if (sy > maxCoord)
                        {
                            sy = maxCoord;
                        }

                        var x0 = (int)sx;
                        var y0 = (int)sy;
                        var x1 = x0 < maxIdx ? x0 + 1 : maxIdx;
                        var y1 = y0 < maxIdx ? y0 + 1 : maxIdx;
                        var fx = sx - x0;
                        var fy = sy - y0;
                        var omfx = 1f - fx;
                        var omfy = 1f - fy;

                        var w00 = omfx * omfy;
                        var w10 = fx * omfy;
                        var w01 = omfx * fy;
                        var w11 = fx * fy;

                        var row0 = srcPtr + (y0 * rowBytes);
                        var row1 = srcPtr + (y1 * rowBytes);
                        var p00 = row0 + (x0 * 4);
                        var p10 = row0 + (x1 * 4);
                        var p01 = row1 + (x0 * 4);
                        var p11 = row1 + (x1 * 4);

                        a0 += (p00[0] * w00) + (p10[0] * w10) + (p01[0] * w01) + (p11[0] * w11);
                        a1 += (p00[1] * w00) + (p10[1] * w10) + (p01[1] * w01) + (p11[1] * w11);
                        a2 += (p00[2] * w00) + (p10[2] * w10) + (p01[2] * w01) + (p11[2] * w11);
                        a3 += (p00[3] * w00) + (p10[3] * w10) + (p01[3] * w01) + (p11[3] * w11);
                    }

                    var outP = dstRow + (x * 4);
                    outP[0] = (byte)Math.Clamp((int)((a0 * invN) + 0.5f), 0, 255);
                    outP[1] = (byte)Math.Clamp((int)((a1 * invN) + 0.5f), 0, 255);
                    outP[2] = (byte)Math.Clamp((int)((a2 * invN) + 0.5f), 0, 255);
                    outP[3] = (byte)Math.Clamp((int)((a3 * invN) + 0.5f), 0, 255);
                }
            }
        }

        return dst;
    }

    private sealed class CacheEntry
    {
        public int Bucket;
        public int WarmingBucket;
        public Bitmap? Image;
    }
}
