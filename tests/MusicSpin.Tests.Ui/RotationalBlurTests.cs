using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using MusicSpin.App.Controls;
using MusicSpin.App.Theming;
using MusicSpin.Core.Hosting;
using MusicSpin.Core.Settings;
using MusicSpin.Tests.Shared;
using MusicSpin.Tests.Ui.Harness;
using SkiaSharp;

namespace MusicSpin.Tests.Ui;

/// <summary>Rotational motion blur for spinning vinyl labels (precomputed comb+box filter + zero-redraw fade).</summary>
public sealed class RotationalBlurTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(16.667)]
    [InlineData(17)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Slow_and_non_finite_speeds_produce_no_blur(double rpm)
    {
        Assert.Equal(0, RotationalBlur.ArcDegrees(rpm));
        Assert.Null(RotationalBlur.RpmBucket(rpm));
    }

    [Fact]
    public void Blur_arc_grows_monotonically_across_vinyl_speeds_and_caps_at_78_rpm()
    {
        var arc33 = RotationalBlur.ArcDegrees(33.333);
        var arc45 = RotationalBlur.ArcDegrees(45);
        var arc78 = RotationalBlur.ArcDegrees(78);

        Assert.True(arc33 > 0);
        Assert.True(arc45 > arc33);
        Assert.Equal(RotationalBlur.MaxArcDeg, arc78, 6);
        Assert.Equal(RotationalBlur.MaxArcDeg, RotationalBlur.ArcDegrees(200), 6);
        Assert.Equal(33, RotationalBlur.RpmBucket(33.333));
        Assert.Equal(45, RotationalBlur.RpmBucket(45));
        Assert.Equal(78, RotationalBlur.RpmBucket(78));
    }

    [Fact]
    public void Opacity_ramps_from_zero_below_threshold_to_one_at_target_speed()
    {
        Assert.Equal(0, RotationalBlur.Opacity(0, 33.333));
        Assert.Equal(0, RotationalBlur.Opacity(16.667, 33.333));
        Assert.Equal(0, RotationalBlur.Opacity(33.333, 16.667));
        Assert.Equal(0, RotationalBlur.Opacity(double.NaN, 33.333));
        Assert.InRange(RotationalBlur.Opacity(25, 33.333), 0.3, 0.7);
        Assert.Equal(1, RotationalBlur.Opacity(33.333, 33.333), 6);
        Assert.Equal(1, RotationalBlur.Opacity(60, 45), 6);
    }

    [Fact]
    public void BuildPixels_preserves_solid_color_and_smooths_high_contrast_seams_in_both_filter_modes()
    {
        const int sz = 64;
        var solid = new byte[sz * sz * 4];
        for (var i = 0; i < solid.Length; i += 4)
        {
            solid[i] = 180;
            solid[i + 1] = 90;
            solid[i + 2] = 40;
            solid[i + 3] = 255;
        }

        Assert.Null(RotationalBlur.BuildPixels(solid, sz, sz, 16.667, out _, out _));

        // 1-pass (33⅓ rpm) and 2-pass comb+box (78 rpm) both preserve a uniform disc colour.
        foreach (var rpm in new[] { 33.333, 78.0 })
        {
            var blurred = RotationalBlur.BuildPixels(solid, sz, sz, rpm, out var bw, out var bh);
            Assert.NotNull(blurred);
            Assert.Equal((sz, sz), (bw, bh));
            var mid = ((sz / 2) * sz + (sz / 2)) * 4;
            Assert.InRange(blurred[mid], 179, 181);
            Assert.InRange(blurred[mid + 1], 89, 91);
            Assert.InRange(blurred[mid + 2], 39, 41);
            Assert.Equal(255, blurred[mid + 3]);
        }

        // High-contrast top/bottom split smears smoothly along the seam, stronger at 78 rpm than at 33⅓ rpm.
        var split = new byte[sz * sz * 4];
        for (var y = 0; y < sz; y++)
        {
            var v = y < sz / 2 ? (byte)255 : (byte)0;
            for (var x = 0; x < sz; x++)
            {
                var i = ((y * sz) + x) * 4;
                split[i] = split[i + 1] = split[i + 2] = v;
                split[i + 3] = 255;
            }
        }

        var blur33 = RotationalBlur.BuildPixels(split, sz, sz, 33.333, out _, out _)!;
        var blur78 = RotationalBlur.BuildPixels(split, sz, sz, 78.0, out _, out _)!;
        var seam = ((sz / 2 - 1) * sz + (sz - 6)) * 4; // near right edge, just above the horizontal split
        Assert.InRange(blur33[seam], 40, 235);
        Assert.InRange(blur78[seam], 40, 220);
        // Further off the seam, 78 rpm smears deeper into the white half than 33⅓ rpm.
        var deeper = ((sz / 2 - 4) * sz + (sz - 6)) * 4;
        Assert.True(blur78[deeper] < blur33[deeper], $"expected 78 rpm ({blur78[deeper]}) to blur deeper than 33⅓ rpm ({blur33[deeper]})");
    }

    [Fact]
    public void BuildPixels_center_crops_and_downscales_oversized_non_square_inputs()
    {
        var big = new byte[300 * 240 * 4];
        for (var i = 0; i < big.Length; i += 4)
        {
            big[i] = 100;
            big[i + 1] = 150;
            big[i + 2] = 200;
            big[i + 3] = 255;
        }

        var blurred = RotationalBlur.BuildPixels(big, 300, 240, 45, out var w, out var h);
        Assert.NotNull(blurred);
        Assert.Equal((RotationalBlur.BlurSize, RotationalBlur.BlurSize), (w, h));
        Assert.Equal(RotationalBlur.BlurSize * RotationalBlur.BlurSize * 4, blurred.Length);
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void BuildPixels_rejects_mismatched_buffer_and_empty_dimensions()
    {
        Assert.Null(RotationalBlur.BuildPixels(new byte[10], 4, 4, 45, out _, out _));
        Assert.Null(RotationalBlur.BuildPixels([], 0, 16, 45, out _, out _));
        Assert.Null(RotationalBlur.BuildPixels([], 16, 0, 45, out _, out _));
    }

    [AvaloniaFact]
    public void GetOrCreate_caches_by_source_and_rpm_bucket_and_returns_null_when_no_blur_applies()
    {
        var cover = SplitBitmap(128);
        Assert.Null(RotationalBlur.GetOrCreate(null, 45));
        Assert.Null(RotationalBlur.GetOrCreate(cover, 16.667));

        var first = RotationalBlur.GetOrCreate(cover, 33.333);
        var same = RotationalBlur.GetOrCreate(cover, 33.4);
        var faster = RotationalBlur.GetOrCreate(cover, 45);

        Assert.NotNull(first);
        Assert.Same(first, same);
        Assert.NotNull(faster);
        Assert.NotSame(first, faster);
    }

    [AvaloniaFact]
    public async Task WarmAsync_precomputes_and_populates_the_cache_for_GetOrCreate()
    {
        var cover = SplitBitmap(128);
        await RotationalBlur.WarmAsync(cover, 45);

        var cached = RotationalBlur.GetOrCreate(cover, 45);
        var again = RotationalBlur.GetOrCreate(cover, 45);
        Assert.NotNull(cached);
        Assert.Same(cached, again);
    }

    [AvaloniaFact]
    public void BlurredCover_and_RotationalBlur_preserve_red_and_blue_channels_across_platforms()
    {
        var blue = TestImages.Bitmap(TestImages.Png(64, 64, (_, _) => new SKColor(20, 40, 220)));

        var backdrop = Assert.IsAssignableFrom<Bitmap>(BlurredCover.Make(blue, 32, 1.5));
        var blurredLabel = Assert.IsAssignableFrom<Bitmap>(RotationalBlur.GetOrCreate(blue, 45));

        foreach (var img in new[] { backdrop, blurredLabel })
        {
            using var png = new MemoryStream();
            img.Save(png, new PngBitmapEncoderOptions());
            using var decoded = SKBitmap.Decode(png.ToArray());
            var c = decoded.GetPixel(decoded.Width / 2, decoded.Height / 2);
            Assert.True(c.Blue > 200 && c.Red < 40, $"expected blue pixel without R/B channel swap, got {c}");
        }
    }

    [AvaloniaFact]
    public void DiscShadow_does_not_rebuild_its_gradient_when_only_strength_changes_and_reuses_cached_blur_steps()
    {
        var shadow = new DiscShadow { Width = 200, Height = 200, Blur = 12, Strength = 0.4 };
        var window = new Window { Width = 240, Height = 240, Content = shadow };
        window.Show();
        try
        {
            Gui.Settle();
            using (window.CaptureRenderedFrame())
            {
            }

            Assert.Equal(1, shadow.Made);

            // Strength changes apply via PushOpacity — never rebuilding the gradient brush.
            shadow.Strength = 0.8;
            Gui.Settle();
            using (window.CaptureRenderedFrame())
            {
            }

            Assert.Equal(1, shadow.Made);

            // Moving to another blur step and returning reuses the cached brush for 12.
            shadow.Blur = 24;
            Gui.Settle();
            using (window.CaptureRenderedFrame())
            {
            }

            Assert.Equal(2, shadow.Made);

            shadow.Blur = 12;
            Gui.Settle();
            using (window.CaptureRenderedFrame())
            {
            }

            Assert.Equal(2, shadow.Made);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void VinylView_fades_rotational_blur_in_without_redrawing_per_frame_and_respects_spin_hold()
    {
        var record = new VinylView
        {
            Width = 200,
            Height = 200,
            Label = SplitBitmap(128),
            TargetRpm = 78,
            SpinRpm = 0,
        };
        var window = new Window { Width = 240, Height = 240, Content = record };
        window.Show();
        Gui.Settle();

        using var crispFrame = Capture(window);
        Assert.Equal(0, record.RenderedBlurOpacity);
        Assert.Equal(1, record.BlurImages);
        var renders = record.DiscRenders;

        // Ramping up and spinning dozens of frames only updates compositor opacity and angle — zero redraws.
        for (var i = 1; i <= 25; i++)
        {
            record.SpinRpm = Math.Min(78, i * 4);
            record.Angle = (i * 15) % 360;
            Gui.Settle();
            using var frame = window.CaptureRenderedFrame();
        }

        Assert.Equal(1, record.RenderedBlurOpacity, 4);
        Assert.Equal(1, record.BlurImages);
        Assert.Equal(renders, record.DiscRenders);

        // At angle 0 and full 78 rpm, the rendered label differs measurably from the crisp frame (blurred seam).
        record.Angle = 0;
        Gui.Settle();
        using var blurredFrame = Capture(window);
        Assert.True(DiffPixels(crispFrame, blurredFrame) > 50, "expected visible rotational blur on the label at 78 rpm");

        // While spin is held (cached panel motion), both angle and blur opacity freeze until released.
        VinylView.SetIsSpinHeld(record, true);
        record.Angle = 90;
        record.SpinRpm = 0;
        Assert.Equal((0.0, 1.0), (record.RenderedAngle, record.RenderedBlurOpacity));

        VinylView.SetIsSpinHeld(record, false);
        Assert.Equal((90.0, 0.0), (record.RenderedAngle, record.RenderedBlurOpacity));
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void Legacy_settings_file_with_removed_spinScale_field_loads_cleanly()
    {
        var root = TempDir.Create("legacy-spinscale");
        try
        {
            var data = new DataDirectory(Path.Combine(root, "data"), DataDirectorySource.Override);
            Directory.CreateDirectory(data.Path);
            File.WriteAllText(data.SettingsFile, """{"schemaVersion":1,"recordSpeedRpm":45,"spinScale":40,"volume":0.8}""");

            var store = new SettingsStore(data);
            var loaded = store.Load();

            Assert.Null(store.LoadWarning);
            Assert.Equal((45.0, 0.8), (loaded.RecordSpeedRpm, loaded.Volume));
        }
        finally
        {
            TempDir.TryDelete(root);
        }
    }

    private static Bitmap SplitBitmap(int size)
    {
        using var sk = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < size; y++)
        {
            var color = y < size / 2 ? SKColors.White : SKColors.Black;
            for (var x = 0; x < size; x++)
            {
                sk.SetPixel(x, y, color);
            }
        }

        using var data = sk.Encode(SKEncodedImageFormat.Png, 100);
        return TestImages.Bitmap(data.ToArray());
    }

    private static SKBitmap Capture(Window window)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using var png = new MemoryStream();
        frame.Save(png, new PngBitmapEncoderOptions());
        return SKBitmap.Decode(png.ToArray());
    }

    private static int DiffPixels(SKBitmap a, SKBitmap b)
    {
        var count = 0;
        for (var y = 0; y < a.Height; y++)
        {
            for (var x = 0; x < a.Width; x++)
            {
                var ca = a.GetPixel(x, y);
                var cb = b.GetPixel(x, y);
                if (Math.Abs(ca.Red - cb.Red) > 10 || Math.Abs(ca.Green - cb.Green) > 10 || Math.Abs(ca.Blue - cb.Blue) > 10)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
