using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using MusicSpin.Core.Settings;

namespace MusicSpin.App.Controls;

/// <summary>
/// A turntable drawn on the design studies' shared bench (docs/design/mockup/decks/kit.css): the deck is 1320 × 1080 deck
/// units, the platter 1000 wide at (40, 40), the record 980 wide at (50, 50), and the arm's drawing spans -300 -300 600 1200
/// arm units around its pivot, the stylus at (0, 740). Each design is a control theme (Styles/Decks.axaml) that draws its
/// plinth, platter and arm in those units, scaled to <see cref="DeckView.BaseSize"/>.
/// </summary>
/// <remarks>
/// <para>
/// The arm swings about its pivot from <see cref="RestAngle"/> (parked) to <see cref="PlayAngle"/> (over the lead-in), or,
/// with a <see cref="CarriageTravel"/>, slides that far in along its rails instead (Linear Tracking). Lifted, it is a
/// little larger (nearer the eye) and its shadow falls further off. <see cref="Swing"/> and <see cref="Drop"/> are set
/// from <see cref="DeckView.Arm"/> and animated by the theme's transitions, as the Classic deck's are.
/// </para>
/// <para>
/// The lights are the theme's: it styles <c>:spinning</c> (the platter turns), <c>:armOn</c> (the arm is over the record)
/// and <c>:armDown</c> (the stylus is in the groove), as the studies style <c>.spinning</c>, <c>.arm-on</c> and
/// <c>.arm-down</c>.
/// </para>
/// </remarks>
[TemplatePart("PART_Arm", typeof(Control))]
[TemplatePart("PART_ArmShadow", typeof(Control))]
[TemplatePart("PART_ArmShadowBlur", typeof(Control))]
[TemplatePart("PART_ArmDrawing", typeof(Control))]
[TemplatePart("PART_Stylus", typeof(Control))]
[PseudoClasses(":spinning", ":armOn", ":armDown", ":armDropping")]
public sealed class KitDeckView : DeckView
{
    /// <summary>A lifted arm's scale (kit: .arm scale 1.035).</summary>
    public const double LiftedScale = 1.035;

    /// <summary>The arm's shadow, lifted and lowered, in arm units (kit: .arm > svg drop-shadow).</summary>
    public static readonly Vector LiftedShadowOffset = new(24, 30);
    public static readonly Vector LoweredShadowOffset = new(6, 8);
    public const double LiftedShadowBlur = 7;
    public const double LoweredShadowBlur = 3;
    public const double LiftedShadowOpacity = 0.55;
    public const double LoweredShadowOpacity = 0.72;

    public static readonly StyledProperty<double> RestAngleProperty = AvaloniaProperty.Register<KitDeckView, double>(nameof(RestAngle));

    public static readonly StyledProperty<double> PlayAngleProperty = AvaloniaProperty.Register<KitDeckView, double>(nameof(PlayAngle));

    public static readonly StyledProperty<double> CarriageTravelProperty = AvaloniaProperty.Register<KitDeckView, double>(nameof(CarriageTravel));

    public static readonly StyledProperty<double> SwingProperty = AvaloniaProperty.Register<KitDeckView, double>(nameof(Swing));

    public static readonly StyledProperty<double> DropProperty = AvaloniaProperty.Register<KitDeckView, double>(nameof(Drop));

    public static readonly DirectProperty<KitDeckView, string> SpeedTextProperty =
        AvaloniaProperty.RegisterDirect<KitDeckView, string>(nameof(SpeedText), d => d.SpeedText);

    private readonly MatrixTransform _armTransform = new();
    private readonly TranslateTransform _shadowTransform = new();
    private readonly BlurEffect _armShadowBlur = new();
    private Control? _arm;
    private Control? _shadow;
    private Control? _shadowBlur;
    private double _shadowDrop = double.NaN;
    private double? _pendingDropTarget;

    /// <summary>The arm's angle on its rest, in degrees clockwise.</summary>
    public double RestAngle
    {
        get => GetValue(RestAngleProperty);
        set => SetValue(RestAngleProperty, value);
    }

    /// <summary>The arm's angle over the lead-in.</summary>
    public double PlayAngle
    {
        get => GetValue(PlayAngleProperty);
        set => SetValue(PlayAngleProperty, value);
    }

    /// <summary>How far a carriage slides in along its rails, in deck units (0: the arm swings instead).</summary>
    public double CarriageTravel
    {
        get => GetValue(CarriageTravelProperty);
        set => SetValue(CarriageTravelProperty, value);
    }

    /// <summary>0: the arm on its rest; 1: over the lead-in.</summary>
    public double Swing
    {
        get => GetValue(SwingProperty);
        set => SetValue(SwingProperty, value);
    }

    /// <summary>0: lifted; 1: lowered onto the record.</summary>
    public double Drop
    {
        get => GetValue(DropProperty);
        set => SetValue(DropProperty, value);
    }

    /// <summary>The speed as a readout shows it: 16.7, 33.3 or 45.</summary>
    public string SpeedText
    {
        get;
        private set => SetAndRaise(SpeedTextProperty, ref field, value);
    } = Format(AppSettings.DefaultRecordSpeedRpm);

    /// <summary>The arm (or the carriage), turned or moved about its pivot.</summary>
    public Control? ArmPart => _arm;

    /// <summary>A point at the stylus tip, carried with the arm (tests follow it onto the record).</summary>
    public Control? Stylus { get; private set; }

    /// <summary>The arm's transform for <paramref name="swing"/> and <paramref name="drop"/>, about its pivot.</summary>
    public Matrix ArmTransform(double swing, double drop)
    {
        var scale = LiftedScale + (drop * (1 - LiftedScale));
        var move = CarriageTravel != 0
            ? Matrix.CreateTranslation(-CarriageTravel * swing, 0)
            : Matrix.CreateRotation((RestAngle + (swing * (PlayAngle - RestAngle))) * Math.PI / 180);
        return Matrix.CreateScale(scale, scale) * move;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnApplyTemplate(e);
        _arm = e.NameScope.Find<Control>("PART_Arm");
        _shadow = e.NameScope.Find<Control>("PART_ArmShadow");
        _shadowBlur = e.NameScope.Find<Control>("PART_ArmShadowBlur");
        Stylus = e.NameScope.Find<Control>("PART_Stylus");
        _arm?.RenderTransform = _armTransform;
        _shadow?.RenderTransform = _shadowTransform;
        _shadowBlur?.Effect = _armShadowBlur;
        _shadowDrop = double.NaN;
        Place();
        Mark();
        UpdateDropping();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        if (change.Property == ArmProperty)
        {
            Swing = Arm == ArmState.Parked ? 0 : 1;
            var target = Arm == ArmState.Lowered ? 1.0 : 0.0;
            _pendingDropTarget = target;
            Drop = target;
            if (Drop == target)
            {
                _pendingDropTarget = null;
            }

            Mark();
            UpdateDropping();
        }
        else if (change.Property == DropProperty)
        {
            if (_pendingDropTarget is { } target && Drop == target)
            {
                _pendingDropTarget = null;
            }

            Place();
            UpdateDropping();
        }
        else if (change.Property == SwingProperty || change.Property == RestAngleProperty
                 || change.Property == PlayAngleProperty || change.Property == CarriageTravelProperty)
        {
            Place();
        }
        else if (change.Property == IsSpinningProperty)
        {
            Mark();
        }
        else if (change.Property == SpeedProperty)
        {
            SpeedText = Format(Speed);
        }
        else if (change.Property == TransitionsProperty)
        {
            UpdateDropping();
        }
    }

    private static string Format(double rpm) => rpm.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private void Mark()
    {
        PseudoClasses.Set(":spinning", IsSpinning);
        PseudoClasses.Set(":armOn", Arm != ArmState.Parked);
        PseudoClasses.Set(":armDown", Arm == ArmState.Lowered);
    }

    private void UpdateDropping()
    {
        var dropping = Drop is > 0 and < 1
                       || (_pendingDropTarget is { } target && Drop != target && HasDropTransition());
        PseudoClasses.Set(":armDropping", dropping);
    }

    private bool HasDropTransition()
    {
        if (Transitions is not { Count: > 0 } transitions)
        {
            return false;
        }

        foreach (var transition in transitions)
        {
            if (transition is TransitionBase t && t.Property == DropProperty && t.Duration > TimeSpan.Zero)
            {
                return true;
            }
        }

        return false;
    }

    private void Place()
    {
        _armTransform.Matrix = ArmTransform(Swing, Drop);
        if (Drop != _shadowDrop)
        {
            _shadowDrop = Drop;
            var offset = LiftedShadowOffset + ((LoweredShadowOffset - LiftedShadowOffset) * Drop);
            (_shadowTransform.X, _shadowTransform.Y) = (offset.X, offset.Y);
            if (_shadow is not null)
            {
                _shadow.Opacity = LiftedShadowOpacity + (Drop * (LoweredShadowOpacity - LiftedShadowOpacity));
            }

            if (_shadowBlur is not null)
            {
                _armShadowBlur.Radius = LiftedShadowBlur + (Drop * (LoweredShadowBlur - LiftedShadowBlur));
                _shadowBlur.InvalidateVisual();
            }
        }
    }
}
