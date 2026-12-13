using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MusicSpin.App.Controls;
using MusicSpin.App.Services;
using MusicSpin.App.Theming;
using MusicSpin.App.ViewModels;
using MusicSpin.Core.Library;
using MusicSpin.Core.Playback;
using MusicSpin.Core.Remote;
using MusicSpin.Tests.Ui.Harness;
using SkiaSharp;

namespace MusicSpin.Tests.Ui;

/// <summary>Now Playing and the turntable deck (#14), in the window.</summary>
public sealed class NowPlayingTests
{
    /// <summary>Night Transit: the mockup's album in Now Playing.</summary>
    private const int Album = 6;

    /// <summary>The slowest of Now Playing's transitions: the arm swinging over (0.85 s).</summary>
    private const int Settled = 900;

    private static async Task<AppHarness> OpenAsync(AppTheme theme = AppTheme.Dark)
    {
        var app = await AppHarness.OpenAsync(new AppOptions
        {
            Scripted = true, Library = SampleLibrary.Create(), Covers = SampleLibrary.Covers(accents: true), Theme = theme,
        });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "the albums");
        return app;
    }

    private static async Task LoadAsync(AppHarness app, int album = Album, int track = 1, PlayerState state = PlayerState.Playing)
    {
        var a = SampleLibrary.Albums[album - 1];
        app.Scripted!.Status = ScriptedPlayer.Playing(a.Tracks[track - 1], trackId: SampleLibrary.TrackId(album, track), state: state);
        await app.Scripted.PushAsync("stateChanged");
        await Gui.UntilAsync(() => app.ViewModel.PlayingAlbumId == SampleLibrary.AlbumId(album) && app.ViewModel.Player.State == state
                                   && app.ViewModel.NowPlaying.Tracks.Count == a.Tracks.Length, "the album loaded");
    }

    private static T Find<T>(AppHarness app, string name)
        where T : Control
        => Gui.Find<T>(app.Window, name);

    [AvaloniaTheory]
    [InlineData(AppTheme.Dark, PlayerState.Playing)]
    [InlineData(AppTheme.Light, PlayerState.Playing)]
    [InlineData(AppTheme.Dark, PlayerState.Paused)]
    [InlineData(AppTheme.Light, PlayerState.Paused)]
    public async Task Snapshot_of_Now_Playing(AppTheme theme, PlayerState state)
    {
        await using var app = await OpenAsync(theme);
        await LoadAsync(app, state: state);
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations(Settled);

        var name = state == PlayerState.Playing ? "playing" : "parked";
        Snapshots.Match(app.Window, $"now-playing-{name}-{theme.ToString().ToLowerInvariant()}");
    }

    /// <summary>
    /// #194: a dark grey cover (Sir Charles Mackerras Conducts Mozart, roughly) gets the default accent; a dark navy one is
    /// lightened on the dark theme. Either way the playing row reads on both themes.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("dark-grey", AppTheme.Dark)]
    [InlineData("dark-grey", AppTheme.Light)]
    [InlineData("navy", AppTheme.Dark)]
    [InlineData("navy", AppTheme.Light)]
    public async Task Snapshot_of_Now_Playing_with_a_dark_cover(string cover, AppTheme theme)
    {
        var (main, shade) = cover == "navy"
            ? (new SKColor(0x10, 0x18, 0x60), new SKColor(0x08, 0x0C, 0x30))
            : (new SKColor(0x2C, 0x2E, 0x33), new SKColor(0x12, 0x13, 0x16));
        var art = TestImages.Bitmap(TestImages.Png(64, 64, (x, y) => x + y < 80 ? main : shade));
        var albumId = SampleLibrary.AlbumId(Album);
        var colour = new Rgb(main.Red, main.Green, main.Blue);
        await using var app = await AppHarness.OpenAsync(new AppOptions
        {
            Scripted = true, Library = SampleLibrary.Create(), Theme = theme,
            Covers = new StubCovers(id => id == albumId ? art : null, id => id == albumId ? colour : null),
        });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "the albums");
        await LoadAsync(app);
        var (accent, ink) = new Appearance(Application.Current!).ColorsFor(colour, theme);
        await Gui.UntilAsync(() => app.Window.FindResource("AccentInkBrush") is ISolidColorBrush brush && brush.Color == Color.FromRgb(ink.R, ink.G, ink.B),
            "the album's accent");
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations(Settled);

        var row = Gui.All<Button>(Find<Control>(app, "NowPlayingLayer")).Single(b => b.Classes.Contains("npTrack") && b.Classes.Contains("current"));
        var text = Assert.IsAssignableFrom<ISolidColorBrush>(row.Foreground).Color;
        Assert.Equal(Color.FromRgb(ink.R, ink.G, ink.B), text);
        Assert.Equal(cover == "dark-grey", accent == Appearance.DefaultAccent);
        Snapshots.Match(app.Window, $"now-playing-{cover}-cover-{theme.ToString().ToLowerInvariant()}");
    }

    [AvaloniaFact]
    public async Task The_mini_cover_opens_and_closes_Now_Playing_and_the_close_button_and_Esc_close_it()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app);
        var layer = Find<SlidePanel>(app, "NowPlayingLayer");
        Assert.False(layer.IsVisible);

        Gui.Click(app.Window, Find<Button>(app, "MiniButton"));
        Gui.FinishAnimations();
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.True(layer.IsVisible);
        Gui.Click(app.Window, Find<Button>(app, "MiniButton"));
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(layer.IsVisible);

        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations();
        Gui.Click(app.Window, Find<Button>(app, "CloseNowPlaying"));
        Gui.FinishAnimations();
        Assert.False(layer.IsVisible);

        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations();
        Gui.Press(app.Window, Key.Escape, PhysicalKey.Escape);
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(layer.IsVisible);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Clicking_the_mini_cover_while_its_tooltip_is_open_still_opens_Now_Playing_on_the_first_click()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app);
        var mini = Find<Button>(app, "MiniButton");
        var layer = Find<SlidePanel>(app, "NowPlayingLayer");
        var point = mini.TranslatePoint(new Point(mini.Bounds.Width / 2, mini.Bounds.Height * 0.7), app.Window)!.Value;

        // Player bar tooltips open above the button so they never flip over the pointer at the bottom of the screen (#218).
        Assert.Equal(PlacementMode.Top, ToolTip.GetPlacement(mini));

        // Hover over the lower-left album cover long enough for its tooltip to open, then click without moving away.
        app.Window.MouseMove(point);
        Gui.Settle();
        ToolTip.SetIsOpen(mini, true);
        Gui.Settle();

        var hit = app.Window.InputHitTest(point) as Visual;
        Assert.True(hit == mini || mini.IsVisualAncestorOf(hit), $"Expected hit on MiniButton, got {hit}.");

        app.Window.MouseDown(point, MouseButton.Left);
        app.Window.MouseUp(point, MouseButton.Left);
        Gui.Settle();

        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.True(layer.IsVisible);
        Assert.True(layer.IsMoving);
        Gui.FinishAnimations();
        Assert.Equal(1, layer.Shown);

        // Close and force Pointer placement right near the bottom edge so ManagedPopupPositioner flips the tooltip
        // directly onto the pointer: the tooltip popup must still be click-through so one click opens Now Playing.
        app.ViewModel.NowPlaying.Close();
        Gui.FinishAnimations();
        ToolTip.SetPlacement(mini, PlacementMode.Pointer);
        ToolTip.SetVerticalOffset(mini, 20);
        app.Window.MouseMove(point);
        Gui.Settle();
        ToolTip.SetIsOpen(mini, true);
        Gui.Settle();

        var tooltipHost = Gui.All<OverlayPopupHost>(app.Window).Single(h => h.Content is ToolTip);
        Assert.False(tooltipHost.IsHitTestVisible);
        var hitUnderPointerTip = app.Window.InputHitTest(point) as Visual;
        Assert.True(hitUnderPointerTip == mini || mini.IsVisualAncestorOf(hitUnderPointerTip), $"Expected hit on MiniButton under pointer tooltip, got {hitUnderPointerTip}.");

        app.Window.MouseDown(point, MouseButton.Left);
        app.Window.MouseUp(point, MouseButton.Left);
        Gui.Settle();
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.True(layer.IsMoving);
        Gui.FinishAnimations();
        Assert.Equal(1, layer.Shown);
    }

    [AvaloniaFact]
    public async Task Repeated_entry_and_exit_via_mini_cover_always_starts_the_transition_on_one_click()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app);
        var mini = Find<Button>(app, "MiniButton");
        var layer = Find<SlidePanel>(app, "NowPlayingLayer");

        // Click across the cover and the exposed spinning vinyl while SpinClock is turning: every single click toggles reliably.
        double[] xShares = [0.15, 0.5, 0.88];
        foreach (var share in xShares)
        {
            app.Advance(TimeSpan.FromMilliseconds(80));
            var point = mini.TranslatePoint(new Point(mini.Bounds.Width * share, mini.Bounds.Height / 2), app.Window)!.Value;
            app.Window.MouseMove(point);
            app.Window.MouseDown(point, MouseButton.Left);
            app.Window.MouseUp(point, MouseButton.Left);
            Gui.Settle();
            Assert.True(app.ViewModel.NowPlaying.IsOpen);
            Assert.True(layer.IsMoving);
            Gui.FinishAnimations();
            Assert.Equal(1, layer.Shown);

            Gui.Click(app.Window, Find<Button>(app, "CloseNowPlaying"));
            Gui.FinishAnimations();
            Assert.False(app.ViewModel.NowPlaying.IsOpen);
            Assert.False(layer.IsVisible);
        }

        // Clicking the mini cover mid-close reverses the slide immediately on one click.
        Gui.Click(app.Window, mini);
        Gui.FinishAnimations();
        Gui.Click(app.Window, Find<Button>(app, "CloseNowPlaying"));
        Gui.FinishAnimations(200);
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.InRange(layer.Shown, 0.01, 0.99);

        Gui.Click(app.Window, mini);
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.True(layer.IsMoving);
        Gui.FinishAnimations();
        Assert.Equal(1, layer.Shown);

        // Esc closes Now Playing; focusing the search box or opening a dropdown menu still lets one click on the mini cover open it.
        Gui.Press(app.Window, Key.Escape, PhysicalKey.Escape);
        Gui.FinishAnimations();
        var search = Find<TextBox>(app, "SearchBox");
        search.Focus();
        Gui.Settle();
        Gui.Click(app.Window, mini);
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Gui.FinishAnimations();

        Gui.Click(app.Window, mini);
        Gui.FinishAnimations();
        Gui.Click(app.Window, Find<Button>(app, "SortButton"));
        Assert.True(app.ViewModel.Menu.IsOpen);
        Gui.Click(app.Window, mini);
        Assert.False(app.ViewModel.Menu.IsOpen);
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Gui.FinishAnimations();

        // After cancelling a turntable scene mid-flight, one click on the mini cover still slides Now Playing in cleanly.
        Gui.Click(app.Window, Find<Button>(app, "CloseNowPlaying"));
        Gui.FinishAnimations();
        var otherCard = Gui.All<Control>(app.Window)
            .First(c => SceneSource.GetAlbumId(c) == SampleLibrary.AlbumId(4))
            .GetVisualAncestors().OfType<Button>().First();
        Gui.Click(app.Window, otherCard);
        await Gui.UntilAsync(() => app.ViewModel.Scene.IsRunning, "scene started");
        app.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Gui.Click(app.Window, Find<Button>(app, "CloseNowPlaying"));
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(layer.IsFading);

        Gui.Click(app.Window, mini);
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.True(layer.IsVisible);
        Assert.True(layer.IsMoving);
        Gui.FinishAnimations();
        Assert.Equal(1, layer.Shown);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Clicking_the_mini_cover_with_no_track_loaded_keeps_Now_Playing_closed_and_still_closes_when_already_open()
    {
        await using var app = await OpenAsync();
        var mini = Find<Button>(app, "MiniButton");
        var layer = Find<SlidePanel>(app, "NowPlayingLayer");

        Assert.False(app.ViewModel.Player.HasTrack);
        Gui.Click(app.Window, mini);
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(layer.IsVisible);

        await LoadAsync(app);
        Gui.Click(app.Window, mini);
        Gui.FinishAnimations();
        Assert.True(app.ViewModel.NowPlaying.IsOpen);

        await SetStatusAsync(app, ScriptedPlayer.Idle);
        Assert.False(app.ViewModel.Player.HasTrack);
        Gui.Click(app.Window, mini);
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(layer.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(MotionMode.Smooth, 550)]
    [InlineData(MotionMode.Fast, 275)]
    [InlineData(MotionMode.None, 0)]
    public async Task Now_Playing_slides_in_and_out_in_its_time_at_each_Motion(MotionMode motion, int ms)
    {
        await using var app = await OpenAsync();
        try
        {
            app.ViewModel.Settings.SetMotion(motion);
            await LoadAsync(app);
            var layer = Find<SlidePanel>(app, "NowPlayingLayer");
            app.ViewModel.NowPlaying.Open();
            Gui.Settle();
            if (ms > 0)
            {
                Gui.FinishAnimations(ms - 50);
                Assert.InRange(layer.Shown, 0.01, 0.9999);
                Assert.True(((TranslateTransform)layer.RenderTransform!).Y > 0, "still below its place");
            }

            Gui.FinishAnimations(100);
            Assert.Equal(1, layer.Shown);
            Assert.Equal(0, ((TranslateTransform)layer.RenderTransform!).Y);

            // Closing slides it back down, then hides it.
            app.ViewModel.NowPlaying.Close();
            Gui.Settle();
            if (ms > 0)
            {
                Gui.FinishAnimations(ms - 50);
                Assert.True(layer.IsVisible);
                Assert.InRange(layer.Shown, 0.0001, 0.99);
            }

            Gui.FinishAnimations(100);
            Assert.Equal(0, layer.Shown);
            Assert.False(layer.IsVisible);
        }
        finally
        {
            app.ViewModel.Settings.SetMotion(MotionMode.Smooth);
        }
    }

    [AvaloniaFact]
    public async Task Play_and_pause_move_the_arm_and_the_LED_is_lit_only_while_the_platter_spins()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app, state: PlayerState.Paused);
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations(Settled);
        var deck = Assert.IsType<ClassicDeckView>(Find<DeckHost>(app, "Deck").Deck);
        var led = Gui.All<Ellipse>(deck).Single(e => e.Name == "PART_Led");
        var accent = Assert.IsAssignableFrom<ISolidColorBrush>(app.Window.FindResource("AccentBrush"));

        // Loaded paused: the arm rests, the platter is still.
        Assert.Equal((ArmState.Parked, 0.0, 0.0, false), (deck.Arm, deck.Swing, deck.Drop, deck.IsSpinning));
        Assert.Same(deck.LedOffBrush, led.Fill);
        Assert.Null(led.Effect);

        // Play: the arm swings over and lowers; the LED lights in the accent, glowing.
        await SetStateAsync(app, PlayerState.Playing);
        Gui.FinishAnimations(400);
        Assert.InRange(deck.Swing, 0.01, 0.99);
        Gui.FinishAnimations(Settled);
        Assert.Equal((ArmState.Lowered, 1.0, 1.0, true), (deck.Arm, deck.Swing, deck.Drop, deck.IsSpinning));
        Assert.Equal(accent.Color, Assert.IsAssignableFrom<ISolidColorBrush>(led.Fill).Color);
        Assert.IsType<DropShadowEffect>(led.Effect);
        Assert.True(app.ViewModel.SpinClock.IsSpinning);

        // Pause: the arm lifts where it is; the platter stops and the LED goes out.
        await SetStateAsync(app, PlayerState.Paused);
        Gui.FinishAnimations(Settled);
        Assert.Equal((ArmState.OverLeadIn, 1.0, 0.0, false), (deck.Arm, deck.Swing, deck.Drop, deck.IsSpinning));
        Assert.Same(deck.LedOffBrush, led.Fill);
        Assert.Null(led.Effect);
        Assert.False(app.ViewModel.SpinClock.IsSpinning);

        // Stop: back on its rest.
        await SetStateAsync(app, PlayerState.Stopped);
        Gui.FinishAnimations(Settled);
        Assert.Equal((ArmState.Parked, 0.0, 0.0), (deck.Arm, deck.Swing, deck.Drop));
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Ending_the_last_track_stops_the_record_and_retreats_the_arm_without_waiting_for_a_slow_status_poll()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app, track: 3, state: PlayerState.Playing);
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations(Settled);
        var deck = Assert.IsType<ClassicDeckView>(Find<DeckHost>(app, "Deck").Deck);
        var led = Gui.All<Ellipse>(deck).Single(e => e.Name == "PART_Led");

        // Spin up the platter to playing speed.
        app.Advance(TimeSpan.FromSeconds(2));
        Gui.Settle();
        var playingVelocity = app.ViewModel.SpinClock.Velocity;
        Assert.True(playingVelocity > 0, "platter spinning");
        Assert.Equal((ArmState.Lowered, 1.0, 1.0, true), (deck.Arm, deck.Swing, deck.Drop, deck.IsSpinning));

        // Hold the next status poll so it captures the stale Playing snapshot and stalls the command connection.
        var pollsBefore = app.Scripted!.Count("status");
        var statusHold = app.Scripted.Hold("status");
        app.Advance(PlayerViewModel.PollInterval);
        await Gui.UntilAsync(() => app.Scripted.Count("status") > pollsBefore, "status poll in flight");

        // The last track of the album finishes: queueEnded arrives on the event stream while the status poll is held.
        app.Scripted.Status = app.Scripted.Status with { State = PlayerState.Stopped, Ended = true };
        await app.Scripted.PushAsync("queueEnded");

        await Gui.UntilAsync(
            () => deck.Arm == ArmState.Parked && !deck.IsSpinning && !app.ViewModel.SpinClock.IsSpinning,
            "turntable stopped promptly on queueEnded");
        Assert.Same(deck.LedOffBrush, led.Fill);
        Assert.Null(led.Effect);

        // Intended animations are preserved: the platter coasts down smoothly and the arm retreats over its transition.
        app.Advance(TimeSpan.FromMilliseconds(200));
        Gui.Settle();
        Assert.InRange(app.ViewModel.SpinClock.Velocity, 0.1, playingVelocity - 0.1);
        Gui.FinishAnimations(250);
        Assert.InRange(deck.Swing, 0.01, 0.99);

        app.Advance(TimeSpan.FromSeconds(5));
        Gui.FinishAnimations(Settled);
        Assert.Equal(0, app.ViewModel.SpinClock.Velocity);
        Assert.False(app.ViewModel.SpinClock.IsRunning);
        Assert.Equal((ArmState.Parked, 0.0, 0.0), (deck.Arm, deck.Swing, deck.Drop));

        // Releasing the stale in-flight poll must not re-start the record or move the arm back onto the vinyl.
        statusHold.SetResult();
        await Gui.UntilAsync(() => app.ViewModel.Player.Status?.Ended == true, "reconciled ended status");
        Gui.FinishAnimations(Settled);
        Assert.Equal((ArmState.Parked, 0.0, 0.0, false), (deck.Arm, deck.Swing, deck.Drop, deck.IsSpinning));
        Assert.False(app.ViewModel.SpinClock.IsSpinning);
    }

    [AvaloniaFact]
    public async Task The_kicker_shows_the_station_while_radio_is_on_air()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app);
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations();
        var kicker = Find<StackPanel>(app, "Kicker");
        Assert.False(kicker.IsVisible);

        // The app's own words for the station, not the player's ("genre Jazz").
        await SetStatusAsync(app, app.Scripted!.Status with { Radio = new RadioInfo(new RadioFilter { Genres = ["Jazz"] }, "genre Jazz", 40) });
        Assert.True(kicker.IsVisible);
        Assert.Equal("RADIO · JAZZ", Gui.All<TextBlock>(kicker).Single().Text);

        await SetStatusAsync(app, app.Scripted.Status with { Radio = null });
        Assert.False(kicker.IsVisible);
    }

    [AvaloniaFact]
    public async Task The_current_track_is_marked_and_a_click_on_another_plays_the_album_from_it()
    {
        await using var app = await OpenAsync();
        await LoadAsync(app, track: 2);
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations();
        var rows = Gui.All<Button>(Find<ItemsControl>(app, "Tracks")).Where(b => b.Classes.Contains("npTrack")).ToArray();
        var tracks = SampleLibrary.Albums[Album - 1].Tracks;
        Assert.Equal(tracks, rows.Select(AutomationProperties.GetName));
        Assert.Equal([false, true, false], rows.Select(r => r.Classes.Contains("current")));
        Assert.Equal(["1", "2", "3"], rows.Select(r => Number(r).Text));
        Assert.Equal([false, true, false], rows.Select(r => Mark(r).IsVisible));

        // The note left of the playing track's number, both whole (#138); the numbers and the rows stay where they were.
        var (mark, number) = (Gui.BoundsIn(app.Window, Mark(rows[1])), Gui.BoundsIn(app.Window, Number(rows[1])));
        Assert.True(mark.Right <= number.X, $"♪ {mark} left of the number {number}");
        Assert.True(mark.X >= Gui.BoundsIn(app.Window, rows[1]).X, "♪ inside the highlighted row");
        Assert.Single(rows.Select(r => Gui.BoundsIn(app.Window, Number(r)).Right).Distinct());
        Assert.Single(rows.Select(r => (Gui.BoundsIn(app.Window, r).X, r.Bounds.Width, r.Bounds.Height)).Distinct()); // the highlight too

        // Paused, the current track keeps its number and loses the note.
        await SetStateAsync(app, PlayerState.Paused);
        Assert.Equal("2", Number(rows[1]).Text);
        Assert.False(Mark(rows[1]).IsVisible);
        Assert.Contains("current", rows[1].Classes);

        Gui.Click(app.Window, rows[2]);
        // The album's own list, not a replacement queue: the player keeps what the user queued up next (#140).
        await Gui.UntilAsync(() => app.Scripted!.Count("queue.play") == 1, "queue.play sent");
        Assert.Equal(0, app.Scripted!.Count("queue.set"));
        var sent = app.Scripted!.Sent("queue.play")[0];
        Assert.Equal(2, sent.GetProperty("start").GetInt32());
        Assert.Equal(
            Enumerable.Range(1, tracks.Length).Select(t => SampleLibrary.TrackId(Album, t)),
            sent.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("trackId").GetString()));

        static TextBlock Number(Button row) => Gui.All<TextBlock>(row).First(t => t.Classes.Contains("number"));
        static Icon Mark(Button row) => Gui.All<Icon>(row).First(t => t.Classes.Contains("playingMark"));
    }

    [AvaloniaFact]
    public async Task The_deck_host_gives_the_chosen_design_the_record_the_arm_the_accent_and_the_theme_and_swaps_it_at_once()
    {
        await using var app = await OpenAsync(AppTheme.Light);
        app.Window.DataTemplates.Add(new FuncDataTemplate<StubDeck>((_, _) => new StubDeckView()));
        await LoadAsync(app);
        app.ViewModel.NowPlaying.Open();
        Gui.FinishAnimations();
        var host = Find<DeckHost>(app, "Deck");
        Assert.IsType<ClassicDeckView>(host.Deck);

        app.ViewModel.Settings.Design = new StubDeck();
        Gui.Settle();
        var deck = Assert.IsType<StubDeckView>(host.Deck);
        Assert.Same(app.Window, TopLevel.GetTopLevel(deck));
        Assert.NotNull(deck.Label);
        Assert.Same(app.ViewModel.NowPlaying.Cover, deck.Label);
        Assert.Equal((ArmState.Lowered, true, false), (deck.Arm, deck.IsSpinning, deck.IsEmpty));
        Assert.Same(app.Window.FindResource("AccentBrush"), deck.Accent);
        Assert.Equal(ThemeVariant.Light, deck.ActualThemeVariant);
        Assert.Equal(app.ViewModel.SpinClock.Angle, deck.Angle);

        await SetStateAsync(app, PlayerState.Paused);
        Assert.Equal((ArmState.OverLeadIn, false), (deck.Arm, deck.IsSpinning));

        app.ViewModel.Settings.Design = DeckDesigns.Default;
        Gui.Settle();
        Assert.IsType<ClassicDeckView>(host.Deck);
        Assert.Null(TopLevel.GetTopLevel(deck));
    }

    /// <summary>The player's state changes (the transport, Space or the CLI); waits until the app shows it.</summary>
    private static Task SetStateAsync(AppHarness app, PlayerState state)
        => SetStatusAsync(app, app.Scripted!.Status with { State = state });

    private static async Task SetStatusAsync(AppHarness app, PlayerStatus status)
    {
        app.Scripted!.Status = status;
        await app.Scripted.PushAsync("stateChanged");
        var json = ProtocolJson.Serialize(status);
        await Gui.UntilAsync(() => app.ViewModel.Player.Status is { } s && ProtocolJson.Serialize(s) == json, "the new status");
        Gui.Settle();
    }

    /// <summary>A design of the tests' own.</summary>
    private sealed record StubDeck() : DeckDesign("stub", "Stub");

    /// <summary>Its deck: draws nothing, only takes what the host gives.</summary>
    private sealed class StubDeckView : DeckView;
}
