using System.Globalization;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicSpin.App.Services;
using MusicSpin.App.Theming;
using MusicSpin.Core;
using MusicSpin.Core.Settings;

namespace MusicSpin.App.ViewModels;

/// <summary>One option of a segmented control: what it shows.</summary>
public abstract record Choice(string Label);

/// <summary>One option of a segmented control and its value.</summary>
public sealed record Choice<T>(string Label, T Value) : Choice(Label);

/// <summary>
/// The Settings dialog (the sidebar's Settings button). Every setting applies at once and is saved to <c>settings.json</c>; there
/// is no Save button. The theme and Motion go to <see cref="IAppearance"/>, the speed and Motion to the spin clock; the
/// design, tilt and depth are read by Now Playing and the shelf.
/// </summary>
public sealed partial class SettingsViewModel : LayerViewModel
{
    public const double MinTilt = 20;
    public const double MaxTilt = 80;
    public const double MinDepth = 0;
    public const double MaxDepth = 100;
    public const double MinRecordSpeed = AppSettings.MinRecordSpeedRpm;
    public const double MaxRecordSpeed = AppSettings.MaxRecordSpeedRpm;

    /// <summary>The sliders' arrow-key step, and the wheel's.</summary>
    public const double SliderStep = 1;

    /// <summary>The sliders' Page Up/Down step, and the wheel's with Shift.</summary>
    public const double LargeSliderStep = 10;

    private readonly ISettingsService _settings;
    private readonly IAppearance _appearance;
    private readonly SpinClock _spinClock;
    private readonly Notices _notices;
    private readonly bool _ready;
    private Choice<double>? _speedChoice;
    private bool _tiltPending;
    private bool _depthPending;
    private bool _speedPending;

    /// <param name="library">Settings › Library (#31); none in tests of the other sections.</param>
    /// <param name="audio">Settings › Audio (#32); none in tests of the other sections.</param>
    /// <param name="updates">Settings › Updates; none in tests of the other sections.</param>
    public SettingsViewModel(ISettingsService settings, IAppearance appearance, SpinClock spinClock, Notices notices,
        LibrarySettingsViewModel? library = null, AudioSettingsViewModel? audio = null, UpdatesViewModel? updates = null)
    {
        Library = library;
        Audio = audio;
        Updates = updates;
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(appearance);
        ArgumentNullException.ThrowIfNull(spinClock);
        ArgumentNullException.ThrowIfNull(notices);
        _settings = settings;
        _appearance = appearance;
        _spinClock = spinClock;
        _notices = notices;

        // Setting each property applies it; nothing is saved until the user changes something.
        var current = settings.Current;
        var defaults = new AppSettings();
        ThemeChoice = Pick(Themes, Appearance.ParseTheme(current.Theme));
        MotionChoice = Pick(Motions, MotionModes.Parse(current.Motion));
        VinylTransition = current.VinylTransition;
        RecordSpeed = ClampSpeed(current.RecordSpeedRpm, defaults.RecordSpeedRpm);
        Design = DeckDesigns.Parse(current.TurntableDesign);
        ShelfTilt = Whole(current.ShelfTilt, MinTilt, MaxTilt, defaults.ShelfTilt);
        ShelfDepth = Whole(current.ShelfDepth, MinDepth, MaxDepth, defaults.ShelfDepth);
        Pages =
        [
            new AppearancePage(this, notices),
            new TurntablePage(this, notices),
            new ShelfPage(this, notices),
            .. library is null ? [] : new SettingsPage[] { new LibraryPage(library, notices) },
            .. audio is null ? [] : new SettingsPage[] { new AudioPage(audio, notices), new EqualizerPage(audio.Equalizer, notices) },
            .. updates is null ? [] : new SettingsPage[] { new UpdatesPage(updates, notices) },
        ];
        SelectedPage = Pages[0];
        _ready = true;
    }

    public override int Order => LayerOrder.Settings;

    /// <summary>The music folders and scanning (null: there is no Library page).</summary>
    public LibrarySettingsViewModel? Library { get; }

    /// <summary>The output device and exclusive mode (null: there are no Audio and Equalizer pages).</summary>
    public AudioSettingsViewModel? Audio { get; }

    /// <summary>Update checking and installation (null: there is no Updates page).</summary>
    public UpdatesViewModel? Updates { get; }

    /// <summary>The sidebar's entries, in order (#188). A section without its view model has no page.</summary>
    public IReadOnlyList<SettingsPage> Pages { get; }

    /// <summary>
    /// The page shown. It stays chosen while the app runs, so Settings reopens where it was left; it isn't saved. Null is
    /// ignored: the sidebar's list box clears its selection when it goes away, and that is not the user choosing.
    /// </summary>
    public SettingsPage SelectedPage
    {
        get;
        set => Change(ref field, value);
    } = null!;

    /// <summary>
    /// Opening reads every page afresh (a scan or the CLI may have changed the folders; a device may have been plugged
    /// in). Closing saves a slider a drag left unsaved.
    /// </summary>
    protected override void OnOpenChanged(bool isOpen)
    {
        if (!isOpen)
        {
            SavePending();
            return;
        }

        foreach (var page in Pages)
        {
            _ = page.LoadAsync();
        }
    }

    public IReadOnlyList<Choice<AppTheme>> Themes { get; } = [new("Dark", AppTheme.Dark), new("Light", AppTheme.Light)];

    public IReadOnlyList<Choice<MotionMode>> Motions { get; } =
        [new("Smooth", MotionMode.Smooth), new("Fast", MotionMode.Fast), new("None", MotionMode.None)];

    /// <summary>Classic vinyl speed presets: 16⅔, 33⅓ (the default), 45 and 78 rpm.</summary>
    public IReadOnlyList<Choice<double>> Speeds { get; } =
        [new("16⅔", 16.667), new("33⅓", 33.333), new("45", 45), new("78", 78)];

    public IReadOnlyList<DeckDesign> Designs { get; } = DeckDesigns.All;

    /// <summary>
    /// The theme's segment. The four selections ignore null: a list box clears its selection when it goes away, and that
    /// is not the user picking nothing.
    /// </summary>
    public Choice<AppTheme> ThemeChoice
    {
        get;
        set
        {
            if (Change(ref field, value))
            {
                _appearance.SetTheme(value.Value);
                OnPropertyChanged(nameof(Theme));
                Save(s => s with { Theme = value.Value == AppTheme.Light ? "light" : "dark" });
            }
        }
    } = null!;

    public Choice<MotionMode> MotionChoice
    {
        get;
        set
        {
            if (Change(ref field, value))
            {
                _appearance.SetMotion(value.Value);
                _spinClock.MotionMultiplier = MotionModes.Multiplier(value.Value);
                OnPropertyChanged(nameof(Motion));
                Save(s => s with { Motion = MotionModes.ToSetting(value.Value) });
            }
        }
    } = null!;

    /// <summary>The vinyl preset matching <see cref="RecordSpeed"/>, or null at a custom speed.</summary>
    public Choice<double>? SpeedChoice
    {
        get => _speedChoice;
        set
        {
            // A list box clears its selection when its page goes away; ignore null from the UI.
            if (value is not null && !Equals(_speedChoice, value))
            {
                SetRecordSpeed(value.Value);
            }
        }
    }

    /// <summary>The turntable in Now Playing.</summary>
    public DeckDesign Design
    {
        get;
        set
        {
            if (Change(ref field, value))
            {
                Save(s => s with { TurntableDesign = value.Id });
            }
        }
    } = DeckDesigns.Default;

    /// <summary>The shelf's tilt in degrees, 20..80.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShelfTiltText))]
    public partial double ShelfTilt { get; private set; }

    /// <summary>The shelf's perspective depth, 0 (flat) .. 100.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShelfDepthText))]
    public partial double ShelfDepth { get; private set; }

    /// <summary>How fast the records turn, in rpm: 1..78 (33⅓ by default).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordSpeedText))]
    public partial double RecordSpeed { get; private set; }

    public AppTheme Theme => ThemeChoice.Value;

    public MotionMode Motion => MotionChoice.Value;

    public const string VinylTransitionNote = "The record travels onto the deck when you choose an album";

    /// <summary>
    /// The vinyl transition (#197): on, choosing an album runs the turntable scene; off, it plays at once. A scene already
    /// running finishes. Applies at once.
    /// </summary>
    [ObservableProperty]
    public partial bool VinylTransition { get; set; }

    partial void OnVinylTransitionChanged(bool value) => Save(s => s with { VinylTransition = value });

    /// <summary>"33.3 rpm", "45 rpm".</summary>
    public string RecordSpeedText => string.Create(CultureInfo.InvariantCulture, $"{RecordSpeed:0.#} rpm");

    /// <summary>"58°".</summary>
    public string ShelfTiltText => string.Create(CultureInfo.InvariantCulture, $"{ShelfTilt:0}°");

    /// <summary>"40".</summary>
    public string ShelfDepthText => ShelfDepth.ToString("0", CultureInfo.InvariantCulture);

    [RelayCommand]
    public void SetTheme(AppTheme theme) => ThemeChoice = Pick(Themes, theme);

    [RelayCommand]
    public void SetMotion(MotionMode motion) => MotionChoice = Pick(Motions, motion);

    /// <summary>Sets the record speed in rpm (1..78); non-finite values keep the current speed.</summary>
    [RelayCommand]
    public void SetRecordSpeed(double rpm) => RecordSpeed = ClampSpeed(rpm, RecordSpeed);

    /// <summary>The tilt slider: whole degrees, 20..80.</summary>
    [RelayCommand]
    public void SetShelfTilt(double degrees) => ShelfTilt = Whole(degrees, MinTilt, MaxTilt, ShelfTilt);

    /// <summary>The depth slider: whole numbers, 0..100.</summary>
    [RelayCommand]
    public void SetShelfDepth(double depth) => ShelfDepth = Whole(depth, MinDepth, MaxDepth, ShelfDepth);

    /// <summary>
    /// The tilt bar's value while it is dragged, null otherwise (the bar sets it). A drag applies every step at once but
    /// saves only its last value, when it ends: a drag is dozens of steps, and each save re-reads and rewrites the file.
    /// </summary>
    [ObservableProperty]
    public partial double? TiltScrub { get; set; }

    /// <summary>The depth bar's value while it is dragged (see <see cref="TiltScrub"/>).</summary>
    [ObservableProperty]
    public partial double? DepthScrub { get; set; }

    /// <summary>The speed bar's value while it is dragged (see <see cref="TiltScrub"/>).</summary>
    [ObservableProperty]
    public partial double? SpeedScrub { get; set; }

    /// <summary>
    /// Saves a slider value a drag left unsaved (the dialog or the window closing mid-drag): the shelf's, the speed's or
    /// the equalizer's. Nothing else is ever pending.
    /// </summary>
    public void SavePending()
    {
        Audio?.Equalizer.SavePending();
        if (_tiltPending || _depthPending || _speedPending)
        {
            var (tilt, depth, speed) = (ShelfTilt, ShelfDepth, RecordSpeed);
            var (saveTilt, saveDepth, saveSpeed) = (_tiltPending, _depthPending, _speedPending);
            _tiltPending = _depthPending = _speedPending = false;
            Save(s => s with
            {
                ShelfTilt = saveTilt ? tilt : s.ShelfTilt,
                ShelfDepth = saveDepth ? depth : s.ShelfDepth,
                RecordSpeedRpm = saveSpeed ? speed : s.RecordSpeedRpm,
            });
        }
    }

    partial void OnTiltScrubChanged(double? value) => SaveUnlessDragging();

    partial void OnDepthScrubChanged(double? value) => SaveUnlessDragging();

    partial void OnSpeedScrubChanged(double? value) => SaveUnlessDragging();

    partial void OnRecordSpeedChanged(double value)
    {
        _spinClock.Rpm = value;
        var matched = MatchPreset(value);
        if (!Equals(_speedChoice, matched))
        {
            _speedChoice = matched;
            OnPropertyChanged(nameof(SpeedChoice));
        }

        _speedPending = _ready;
        SaveUnlessDragging();
    }

    partial void OnShelfTiltChanged(double value)
    {
        _tiltPending = _ready;
        SaveUnlessDragging();
    }

    partial void OnShelfDepthChanged(double value)
    {
        _depthPending = _ready;
        SaveUnlessDragging();
    }

    /// <summary>A key, the wheel or a click is one step: saved at once. A drag's steps wait for it to end (latest wins).</summary>
    private void SaveUnlessDragging()
    {
        if (TiltScrub is null && DepthScrub is null && SpeedScrub is null)
        {
            SavePending();
        }
    }

    private Choice<double>? MatchPreset(double rpm)
        => Speeds.FirstOrDefault(c => Math.Abs(c.Value - rpm) < 0.05);

    private double ClampSpeed(double rpm, double fallback)
    {
        if (!double.IsFinite(rpm))
        {
            return fallback;
        }

        var clamped = Math.Clamp(rpm, MinRecordSpeed, MaxRecordSpeed);
        if (MatchPreset(clamped) is { } preset)
        {
            return preset.Value;
        }

        return Math.Round(clamped, 1);
    }

    private static Choice<T> Pick<T>(IReadOnlyList<Choice<T>> choices, T value)
        => choices.FirstOrDefault(c => EqualityComparer<T>.Default.Equals(c.Value, value)) ?? choices[0];

    private static double Whole(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Round(Math.Clamp(value, min, max)) : fallback;

    private bool Change<T>(ref T field, T? value, [CallerMemberName] string? name = null)
        where T : class
        => value is not null && SetProperty(ref field, value, name);

    private void Save(Func<AppSettings, AppSettings> change)
    {
        if (!_ready)
        {
            return;
        }

        try
        {
            _settings.Update(change);
        }
        catch (MusicSpinException ex)
        {
            _notices.Post($"The setting applies now but wasn't saved: {ex.Message}");
        }
    }
}
