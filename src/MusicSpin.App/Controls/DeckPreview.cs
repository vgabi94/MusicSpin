using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace MusicSpin.App.Controls;

/// <summary>
/// A lightweight thumbnail of a turntable design from the deck studies for Settings › Turntable › Design (#234): draws
/// a pre-rendered HiDPI PNG asset (<c>Assets/Decks/Previews/&lt;id&gt;-&lt;theme&gt;.png</c>) cached once per design and
/// theme instead of instantiating a full 1320 × 1080 <see cref="KitDeckView"/> with live SVGs, vinyl RTBs and blurs.
/// </summary>
public sealed class DeckPreview : Control
{
    public const string AssetPrefix = "avares://MusicSpin/Assets/Decks/Previews/";

    public static readonly StyledProperty<string?> DesignProperty = AvaloniaProperty.Register<DeckPreview, string?>(nameof(Design));

    private static readonly ConcurrentDictionary<(string Design, string Theme), Bitmap> Cache = new();

    static DeckPreview()
    {
        AffectsRender<DeckPreview>(DesignProperty);
    }

    public DeckPreview()
    {
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public string? Design
    {
        get => GetValue(DesignProperty);
        set => SetValue(DesignProperty, value);
    }

    /// <summary>The cached bitmap currently selected for this preview's design and theme (null when missing or unknown).</summary>
    internal Bitmap? CurrentBitmap => Resolve(Design, ThemeKey);

    private string ThemeKey => ActualThemeVariant == ThemeVariant.Light ? "light" : "dark";

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0 || CurrentBitmap is not { } bitmap)
        {
            return;
        }

        context.DrawImage(bitmap, new Rect(Bounds.Size));
    }

    private static Bitmap? Resolve(string? design, string theme)
    {
        if (string.IsNullOrWhiteSpace(design))
        {
            return null;
        }

        var key = (design.Trim().ToLowerInvariant(), theme);
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (!Uri.TryCreate($"{AssetPrefix}{key.Item1}-{key.Item2}.png", UriKind.Absolute, out var uri) || !AssetLoader.Exists(uri))
        {
            return null;
        }

        return Cache.GetOrAdd(key, static (_, u) =>
        {
            using var stream = AssetLoader.Open(u);
            return new Bitmap(stream);
        }, uri);
    }
}
