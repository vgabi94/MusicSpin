using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Data;
using Avalonia.Media;

namespace MusicSpin.App.Theming;

/// <summary>
/// Transitions for styles: <c>&lt;Setter Property="theming:Animate.Transitions" Value="Background HoverDuration" /&gt;</c>.
/// </summary>
/// <remarks>
/// A <see cref="Transitions"/> object set by a style setter is one instance shared by every control the style matches,
/// and a shared transition leaves later controls stuck mid-animation (seen with brushes once the first window closed).
/// This property takes a text spec instead and builds each control its own transitions. The spec is
/// <c>Property DurationKey [EasingKey [DelayKey]]</c>, several separated by <c>;</c>. Durations, easings and delays
/// are resources from Styles/Motion.axaml; durations and delays follow the Motion setting like <see cref="MotionExtension"/>.
/// </remarks>
public static class Animate
{
    public static readonly AttachedProperty<string?> TransitionsProperty =
        AvaloniaProperty.RegisterAttached<Animatable, string?>("Transitions", typeof(Animate));

    /// <summary>
    /// An animation from Styles/Motion.axaml to play on the control each time <see cref="TriggerProperty"/> changes:
    /// <c>theming:Animate.Play="ShakeAnimation" theming:Animate.Trigger="{Binding Number.Rejections}"</c>. Its duration
    /// follows the Motion setting; at None it doesn't play.
    /// </summary>
    public static readonly AttachedProperty<string?> PlayProperty =
        AvaloniaProperty.RegisterAttached<Animatable, string?>("Play", typeof(Animate));

    public static readonly AttachedProperty<object?> TriggerProperty =
        AvaloniaProperty.RegisterAttached<Animatable, object?>("Trigger", typeof(Animate));

    /// <summary>
    /// Plays <see cref="PlayProperty"/> each time this turns true, also when the control comes on screen with it true (a
    /// list row made for an item that is already marked): <c>theming:Animate.When="{Binding IsFresh}"</c>.
    /// </summary>
    public static readonly AttachedProperty<bool> WhenProperty =
        AvaloniaProperty.RegisterAttached<Animatable, bool>("When", typeof(Animate));

    /// <summary>
    /// Cache mode applied while <see cref="PlayProperty"/> runs and cleared once it settles (e.g. a dialog's opening
    /// fade/scale with a large soft shadow, rasterized once instead of re-blurred every frame, #234).
    /// </summary>
    public static readonly AttachedProperty<CacheMode?> CacheProperty =
        AvaloniaProperty.RegisterAttached<Visual, CacheMode?>("Cache", typeof(Animate));

    private static readonly ConditionalWeakTable<Visual, PlayState> Playing = new();

    static Animate()
    {
        TransitionsProperty.Changed.AddClassHandler<Animatable>((target, e) => Apply(target, e.NewValue as string));
        TriggerProperty.Changed.AddClassHandler<Animatable>((target, e) =>
        {
            if (e.OldValue is not null && target is Visual visual)
            {
                PlayTrigger(visual);
            }
        });
        WhenProperty.Changed.AddClassHandler<Animatable>((target, e) =>
        {
            if (e.NewValue is true && target is Visual visual)
            {
                PlayOnScreen(visual);
            }
        });
        CacheProperty.Changed.AddClassHandler<Visual>((target, e) =>
        {
            if (Playing.TryGetValue(target, out var state) && state.Cts is not null)
            {
                if (e.NewValue is CacheMode cache)
                {
                    target.CacheMode = cache;
                    state.Caching = true;
                }
                else if (state.Caching)
                {
                    state.Caching = false;
                    target.ClearValue(Visual.CacheModeProperty);
                }
            }
        });
    }

    private sealed class PlayState
    {
        public CancellationTokenSource? Cts;
        public EventHandler<VisualTreeAttachmentEventArgs>? PendingAttach;
        public int Generation;
        public bool Caching;
    }

    /// <summary>How many times <see cref="PlayProperty"/> played on the control (tests count it).</summary>
    public static readonly AttachedProperty<int> PlayedProperty =
        AvaloniaProperty.RegisterAttached<Animatable, int>("Played", typeof(Animate));

    public static int GetPlayed(Animatable target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(PlayedProperty);
    }

    public static CacheMode? GetCache(Visual target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(CacheProperty);
    }

    public static void SetCache(Visual target, CacheMode? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SetValue(CacheProperty, value);
    }

    public static string? GetPlay(Animatable target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(PlayProperty);
    }

    public static void SetPlay(Animatable target, string? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SetValue(PlayProperty, value);
    }

    public static object? GetTrigger(Animatable target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(TriggerProperty);
    }

    public static void SetTrigger(Animatable target, object? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SetValue(TriggerProperty, value);
    }

    public static bool GetWhen(Animatable target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(WhenProperty);
    }

    public static void SetWhen(Animatable target, bool value)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SetValue(WhenProperty, value);
    }

    private static void PlayTrigger(Visual target)
    {
        if (Avalonia.Controls.TopLevel.GetTopLevel(target) is not null)
        {
            _ = PlayAsync(target);
            return;
        }

        var state = Playing.GetOrCreateValue(target);
        if (state.PendingAttach is not null)
        {
            return;
        }

        void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            target.AttachedToVisualTree -= OnAttached;
            state.PendingAttach = null;
            _ = PlayAsync(target);
        }

        state.PendingAttach = OnAttached;
        target.AttachedToVisualTree += OnAttached;
    }

    private static void PlayOnScreen(Visual target)
    {
        if (Avalonia.Controls.TopLevel.GetTopLevel(target) is not null)
        {
            _ = PlayAsync(target);
            return;
        }

        void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            target.AttachedToVisualTree -= OnAttached;
            if (GetWhen(target))
            {
                _ = PlayAsync(target);
            }
        }

        target.AttachedToVisualTree += OnAttached;
    }

    private static async Task PlayAsync(Visual target)
    {
        var state = Playing.GetOrCreateValue(target);
        var previous = state.Cts;
        state.Cts = null;
        var generation = ++state.Generation;
        previous?.Cancel();

        if (GetPlay(target) is not { } key || MotionScale.Current.Multiplier <= 0)
        {
            if (state.Generation == generation && state.Caching)
            {
                state.Caching = false;
                target.ClearValue(Visual.CacheModeProperty);
            }

            return;
        }

        var animation = Resource<Animation>(key);
        var duration = Resource<TimeSpan>(key + ".Duration");
        animation.Duration = MotionScale.Current.Scale(duration);
        target.SetValue(PlayedProperty, target.GetValue(PlayedProperty) + 1);

        var cts = new CancellationTokenSource();
        state.Cts = cts;
        if (GetCache(target) is { } cache)
        {
            target.CacheMode = cache;
            state.Caching = true;
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            if (state.Generation == generation)
            {
                cts.Cancel();
            }
        }

        target.DetachedFromVisualTree += OnDetached;
        try
        {
            await animation.RunAsync(target, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            target.DetachedFromVisualTree -= OnDetached;
            if (state.Generation == generation)
            {
                state.Cts = null;
                if (state.Caching)
                {
                    state.Caching = false;
                    target.ClearValue(Visual.CacheModeProperty);
                }
            }

            cts.Dispose();
        }
    }

    public static string? GetTransitions(Animatable target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.GetValue(TransitionsProperty);
    }

    public static void SetTransitions(Animatable target, string? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SetValue(TransitionsProperty, value);
    }

    private static void Apply(Animatable target, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            target.Transitions = null;
            return;
        }

        var transitions = new Transitions();
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            transitions.Add(Create(target, part.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }

        target.Transitions = transitions;
    }

    private static TransitionBase Create(Animatable target, string[] words)
    {
        if (words.Length is < 2 or > 4)
        {
            throw new FormatException($"Animate.Transitions: '{string.Join(' ', words)}' is not 'Property DurationKey [EasingKey [DelayKey]]'.");
        }

        var property = AvaloniaPropertyRegistry.Instance.FindRegistered(target, words[0])
                       ?? throw new FormatException($"Animate.Transitions: {target.GetType().Name} has no property '{words[0]}'.");
        TransitionBase transition = property.PropertyType switch
        {
            var t when t == typeof(IBrush) => new BrushTransition(),
            var t when t == typeof(double) => new DoubleTransition(),
            var t when t == typeof(ITransform) => new TransformOperationsTransition(),
            var t when t == typeof(Thickness) => new ThicknessTransition(),
            var t => throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"Animate.Transitions: no transition for {t.Name}.")),
        };
        transition.Property = property;
        transition.Bind(TransitionBase.DurationProperty, (BindingBase)new MotionExtension(words[1]).ProvideValue(null!));
        if (words.Length >= 3)
        {
            transition.Easing = Resource<Easing>(words[2]);
        }

        if (words.Length == 4)
        {
            transition.Bind(TransitionBase.DelayProperty, (BindingBase)new MotionExtension(words[3]).ProvideValue(null!));
        }

        return transition;
    }

    private static T Resource<T>(string key)
        => Application.Current?.TryGetResource(key, Avalonia.Styling.ThemeVariant.Default, out var value) == true && value is T found
            ? found
            : throw new FormatException($"Animate.Transitions: no {typeof(T).Name} resource '{key}' (see Styles/Motion.axaml).");
}
