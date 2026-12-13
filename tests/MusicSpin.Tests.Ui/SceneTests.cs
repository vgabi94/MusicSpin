using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using MusicSpin.App.Controls;
using MusicSpin.App.Services;
using MusicSpin.App.Theming;
using MusicSpin.App.ViewModels;
using MusicSpin.Core.Playback;
using MusicSpin.Tests.Ui.Harness;

namespace MusicSpin.Tests.Ui;

/// <summary>The turntable scene (#15): an album chosen on the albums page travels onto the deck, then plays.</summary>
public sealed class SceneTests
{
    /// <summary>Partitas: on screen in every view (the mockup's <c>?scene=3</c>).</summary>
    private const int Album = 4;

    private static async Task<AppHarness> OpenAsync(AlbumsView view = AlbumsView.Cards, MotionMode motion = MotionMode.Smooth)
    {
        var app = await AppHarness.OpenAsync(new AppOptions
        {
            Scripted = true, Library = SampleLibrary.Create(), Covers = SampleLibrary.Covers(accents: true),
        });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "the albums");
        app.ViewModel.AlbumsPage.ViewChoice = app.ViewModel.AlbumsPage.ChoiceOf(view);
        app.ViewModel.Settings.SetMotion(motion);
        Gui.FinishAnimations();
        return app;
    }

    /// <summary>The album's sleeve on the page: a card's art, a shelf sleeve or a crate record.</summary>
    private static Control SourceOf(AppHarness app, int album)
        => Gui.All<Control>(app.Window).First(c => SceneSource.GetAlbumId(c) == SampleLibrary.AlbumId(album));

    /// <summary>What a click on the album's sleeve hits: the card, the sleeve, or the crate record's button.</summary>
    private static Control Clickable(AppHarness app, int album)
    {
        var source = SourceOf(app, album);
        return source as ShelfSleeve ?? (Control)source.GetVisualAncestors().OfType<Button>().First();
    }

    /// <summary>Chooses the album and waits for the scene to start (nothing on the app's clock has moved yet).</summary>
    private static async Task StartAsync(AppHarness app, int album = Album)
    {
        Gui.Click(app.Window, Clickable(app, album));
        await Gui.UntilAsync(() => app.ViewModel.Scene.IsRunning, "the scene started");
        await Gui.UntilAsync(() => app.Scripted!.Count("queue.set") == 1, "the album loaded");
        Gui.Settle();
    }

    private static SceneFlight Flight(AppHarness app)
        => Gui.All<SceneFlight>(OverlayLayer.GetOverlayLayer(app.Window)!).Single();

    private static Rect InWindow(AppHarness app, Visual visual)
        => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(app.Window)!.Value);

    private static void Near(Rect expected, Rect actual, double tolerance = 1)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tolerance && Math.Abs(expected.Y - actual.Y) <= tolerance
                    && Math.Abs(expected.Width - actual.Width) <= tolerance && Math.Abs(expected.Height - actual.Height) <= tolerance,
            $"expected {expected}, was {actual}");
    }

    /// <summary>Moves the app's clock to <paramref name="ms"/> into the scene (Smooth time, scaled by Motion).</summary>
    private sealed class SceneClock(AppHarness app)
    {
        private double _at;

        public void To(double ms)
        {
            var real = ms * MotionScale.Current.Multiplier;
            app.Advance(TimeSpan.FromMilliseconds(real - _at));
            _at = real;
        }
    }

    [AvaloniaTheory]
    [InlineData(MotionMode.Smooth)]
    [InlineData(MotionMode.Fast)]
    public async Task The_steps_follow_the_mockups_times_and_play_is_sent_as_the_arm_lands(MotionMode motion)
    {
        await using var app = await OpenAsync(motion: motion);
        try
        {
            var scene = app.ViewModel.Scene;
            var nowPlaying = app.ViewModel.NowPlaying;
            await StartAsync(app);

            // Loaded paused at the start; the platter empty, the arm parked.
            var load = app.Scripted!.Sent("queue.set")[0];
            Assert.False(load.GetProperty("play").GetBoolean());
            Assert.Equal(SampleLibrary.TrackId(Album, 1), load.GetProperty("items")[0].GetProperty("trackId").GetString());
            Assert.Equal((SceneStep.Flying, true, ArmState.Parked, false), (scene.Step, nowPlaying.IsEmpty, nowPlaying.Arm, nowPlaying.IsSpinning));
            Assert.False(nowPlaying.IsOpen);

            var clock = new SceneClock(app);
            (double Ms, SceneStep Step, bool Open, bool Empty, ArmState Arm, bool Spinning)[] script =
            [
                (150, SceneStep.Flying, false, true, ArmState.Parked, false),
                (300, SceneStep.Flying, true, true, ArmState.Parked, false),
                (1060, SceneStep.Flying, true, true, ArmState.Parked, false),
                (1200, SceneStep.SlidingOut, true, true, ArmState.Parked, false),
                (1900, SceneStep.SlidingOut, true, true, ArmState.Parked, false),
                (2050, SceneStep.Crossing, true, true, ArmState.Parked, false),
                (3420, SceneStep.Crossing, true, true, ArmState.Parked, false),
                (3500, SceneStep.SwingingOver, true, false, ArmState.Parked, true),
                (3600, SceneStep.SwingingOver, true, false, ArmState.OverLeadIn, true),
                (4400, SceneStep.SwingingOver, true, false, ArmState.OverLeadIn, true),
                (4560, SceneStep.Lowering, true, false, ArmState.Lowered, true),
                (4920, SceneStep.Lowering, true, false, ArmState.Lowered, true),
            ];
            foreach (var (ms, step, open, empty, arm, spinning) in script)
            {
                clock.To(ms);
                Assert.Equal((ms, step, open, empty, arm, spinning), (ms, scene.Step, nowPlaying.IsOpen, nowPlaying.IsEmpty, nowPlaying.Arm, nowPlaying.IsSpinning));
                Assert.Equal(0, app.Scripted.Count("resume"));
            }

            // The arm is down: play.
            clock.To(SceneTimeline.End + 40);
            await Gui.UntilAsync(() => app.Scripted.Count("resume") == 1, "play sent");
            await Gui.UntilAsync(() => !scene.IsRunning, "the scene ended");
            Assert.Equal(SceneStep.None, scene.Step);
            Assert.Equal(1, app.Scripted.Count("queue.set"));
        }
        finally
        {
            app.ViewModel.Settings.SetMotion(MotionMode.Smooth);
        }
    }

    [AvaloniaTheory]
    [InlineData(AlbumsView.Cards)]
    [InlineData(AlbumsView.Shelf)]
    [InlineData(AlbumsView.Crate)]
    public async Task The_sleeve_and_record_travel_in_the_overlay_layer_from_where_the_sleeve_sits(AlbumsView view)
    {
        await using var app = await OpenAsync(view);
        var album = view == AlbumsView.Crate ? app.ViewModel.AlbumsPage.ActiveCrate!.Front!.Index() : Album;
        var source = SourceOf(app, album);
        var from = InWindow(app, source);
        await StartAsync(app, album);

        // In the overlay layer, over everything; the sleeve starts where it sat, at its height, and that one is hidden.
        var flight = Flight(app);
        Assert.True(flight.IsEffectivelyVisible);
        Assert.Contains(flight.GetVisualAncestors(), a => a is OverlayLayer);
        var pack = InWindow(app, flight.Pack!);
        Near(new Rect(from.X, from.Y, from.Height, from.Height), pack);
        Assert.Equal(0, source.Opacity);

        // On the deck: the record in the sleeve is over the deck's record.
        var clock = new SceneClock(app);
        clock.To(SceneTimeline.FlightMs + 60);
        var deckRecord = InWindow(app, Gui.Find<DeckHost>(app.Window, "Deck").Deck!.Record!);
        Near(deckRecord, InWindow(app, flight.Record!));
        Assert.Equal(1, source.Opacity);

        // The record crosses back onto it, then the deck shows its own.
        clock.To(SceneTimeline.LandAt - 20);
        Near(deckRecord, InWindow(app, flight.Record!), tolerance: 2);
        clock.To(SceneTimeline.LandAt + 40);
        Assert.False(flight.IsEffectivelyVisible);
        Assert.True(Gui.Find<DeckHost>(app.Window, "Deck").Deck!.Record!.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task An_album_whose_read_fails_with_a_bug_is_a_notice_with_the_log_and_the_app_goes_on()
    {
        await using var app = await OpenAsync();
        var library = Assert.IsType<StubLibrary>(app.Services.Library);
        library.Failures[nameof(StubLibrary.AlbumTracksAsync)] = new NotImplementedException("The method or operation is not implemented.");

        Gui.Click(app.Window, Clickable(app, Album));
        await Gui.UntilAsync(() => app.ViewModel.Banner is not null, "the notice");

        // Before #185 this ended the app, with nothing in any log of ours.
        var log = Path.Combine(app.Data.Path, AppLog.FileName);
        Assert.Equal($"Something went wrong: The method or operation is not implemented. The details are in {log}.", app.ViewModel.Banner);
        Assert.Contains("System.NotImplementedException", File.ReadAllText(log), StringComparison.Ordinal);
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.Equal(0, app.Scripted!.Count("queue.set"));

        library.Failures.Clear();
        await StartAsync(app); // the next try plays
    }

    [AvaloniaFact]
    public async Task Playback_input_during_the_scene_waits_until_it_ends()
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        var clock = new SceneClock(app);
        clock.To(1500);

        Gui.Click(app.Window, Gui.Find<Button>(app.Window, "PlayPause"));
        Gui.Click(app.Window, Gui.Find<Button>(app.Window, "Next"));
        await app.ViewModel.Player.SetVolumeCommand.ExecuteAsync(0.5);
        await Gui.UntilAsync(() => app.Scripted!.Count("volume") == 1, "the volume (not held)");
        Assert.Equal((0, 0), (app.Scripted!.Count("toggle"), app.Scripted.Count("next")));

        clock.To(SceneTimeline.End + 40);
        await Gui.UntilAsync(() => app.Scripted.Count("next") == 1, "what waited, sent");
        var order = app.Scripted.Requests.Select(r => r.Cmd).Where(c => c is "queue.set" or "resume" or "toggle" or "next").ToArray();
        Assert.Equal(["queue.set", "resume", "toggle", "next"], order);
    }

    [AvaloniaFact]
    public async Task Another_album_chosen_during_the_scene_plays_after_it()
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        new SceneClock(app).To(600);
        await app.ViewModel.Scene.PlayAlbumAsync(SampleLibrary.AlbumId(2));
        await app.ViewModel.Scene.PlayAlbumAsync(SampleLibrary.AlbumId(Album));
        Assert.Equal(1, app.Scripted!.Count("queue.set"));

        // Choosing the album on its way again drops the one waiting; the last choice plays once the scene is over (at once:
        // Now Playing covers the page).
        await app.ViewModel.Scene.PlayAlbumAsync(SampleLibrary.AlbumId(3));
        new SceneClock(app).To(SceneTimeline.End);
        await Gui.UntilAsync(() => app.Scripted.Count("queue.set") == 2, "the next album");
        var next = app.Scripted.Sent("queue.set")[1];
        Assert.Equal(SampleLibrary.TrackId(3, 1), next.GetProperty("items")[0].GetProperty("trackId").GetString());
        Assert.True(next.GetProperty("play").GetBoolean());
    }

    [AvaloniaFact]
    public async Task Motion_None_plays_at_once()
    {
        await using var app = await OpenAsync(motion: MotionMode.None);
        try
        {
            Gui.Click(app.Window, Clickable(app, Album));
            await Gui.UntilAsync(() => app.Scripted!.Count("queue.set") == 1, "the album sent");
            Assert.True(app.Scripted!.Sent("queue.set")[0].GetProperty("play").GetBoolean());
            Assert.False(app.ViewModel.Scene.IsRunning);
            Assert.True(app.ViewModel.NowPlaying.IsOpen);
        }
        finally
        {
            app.ViewModel.Settings.SetMotion(MotionMode.Smooth);
        }
    }

    // ---- the vinyl transition switch (#197) ---------------------------------------------------------------------

    [AvaloniaFact]
    public async Task With_the_vinyl_transition_off_an_album_plays_at_once_and_everything_else_keeps_its_Motion()
    {
        await using var app = await OpenAsync();
        app.ViewModel.Settings.VinylTransition = false;

        Gui.Click(app.Window, Clickable(app, Album));
        await Gui.UntilAsync(() => app.Scripted!.Count("queue.set") == 1, "the album sent");

        Assert.True(app.Scripted!.Sent("queue.set")[0].GetProperty("play").GetBoolean());
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.False(app.ViewModel.Scene.IsFlying);
        Assert.False(Flight(app).IsVisible);
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.Equal(MotionMode.Smooth, app.ViewModel.Settings.Motion); // only the scene is off
        Assert.Equal(1, MotionScale.Current.Multiplier);
        Assert.False(new Core.Settings.SettingsStore(app.Data).Load().VinylTransition);
    }

    [AvaloniaFact]
    public async Task With_the_vinyl_transition_on_again_the_next_album_travels_onto_the_deck()
    {
        await using var app = await OpenAsync();
        Assert.True(app.ViewModel.Settings.VinylTransition); // on by default
        app.ViewModel.Settings.VinylTransition = false;
        app.ViewModel.Settings.VinylTransition = true;

        await StartAsync(app);

        Assert.True(app.ViewModel.Scene.IsRunning);
        Assert.True(new Core.Settings.SettingsStore(app.Data).Load().VinylTransition);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Turning_the_vinyl_transition_off_during_a_scene_lets_it_finish_and_the_next_album_plays_at_once()
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        var clock = new SceneClock(app);
        clock.To(600);

        app.ViewModel.Settings.VinylTransition = false;
        Assert.True(app.ViewModel.Scene.IsRunning); // the record already on its way lands

        clock.To(SceneTimeline.End + 40);
        await Gui.UntilAsync(() => !app.ViewModel.Scene.IsRunning, "the scene over");
        await Gui.UntilAsync(() => app.Scripted!.Count("resume") == 1, "the album playing");

        app.ViewModel.NowPlaying.Close();
        Gui.FinishAnimations();
        Gui.Click(app.Window, Clickable(app, 2));
        await Gui.UntilAsync(() => app.Scripted!.Count("queue.set") == 2, "the next album");
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.True(app.Scripted!.Sent("queue.set")[1].GetProperty("play").GetBoolean());
    }

    [AvaloniaFact]
    public async Task A_sleeve_scrolled_off_screen_plays_at_once()
    {
        await using var app = await OpenAsync();
        app.Window.Height = 520;
        Gui.Settle();
        var scroller = SourceOf(app, 1).GetVisualAncestors().OfType<ScrollViewer>().First();
        scroller.Offset = new Vector(0, scroller.Extent.Height);
        Gui.Settle();
        var card = Gui.All<Control>(app.Window).FirstOrDefault(c => SceneSource.GetAlbumId(c) == SampleLibrary.AlbumId(1));
        Assert.True(card is null || InWindow(app, card).Bottom <= InWindow(app, scroller).Top, "album 1 is above the view (or no longer made)");

        await app.ViewModel.Scene.PlayAlbumAsync(SampleLibrary.AlbumId(1));
        Assert.False(app.ViewModel.Scene.IsRunning);
        await Gui.UntilAsync(() => app.Scripted!.Count("queue.set") == 1, "the album sent");
        Assert.True(app.Scripted!.Sent("queue.set")[0].GetProperty("play").GetBoolean());
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
    }

    [AvaloniaFact]
    public async Task The_album_playing_just_opens_Now_Playing()
    {
        await using var app = await OpenAsync();
        app.Scripted!.Status = ScriptedPlayer.Playing("Gigue", trackId: SampleLibrary.TrackId(Album, 3));
        await app.Scripted.PushAsync("stateChanged");
        await Gui.UntilAsync(() => app.ViewModel.PlayingAlbumId == SampleLibrary.AlbumId(Album) && app.ViewModel.Player.IsPlaying, "the album playing");
        Gui.Settle();

        Gui.Click(app.Window, Clickable(app, Album));
        Gui.Settle();
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.Equal(0, app.Scripted.Count("queue.set"));
    }

    [AvaloniaFact]
    public async Task The_record_lands_where_the_deck_design_puts_it()
    {
        await using var app = await OpenAsync();
        app.Window.DataTemplates.Add(new FuncDataTemplate<OffsetDeck>((_, _) => new OffsetDeckView()));
        app.ViewModel.Settings.Design = new OffsetDeck();
        await StartAsync(app);

        var spot = InWindow(app, Gui.Find<DeckHost>(app.Window, "Deck").Deck!.Record!);
        Near(spot, app.ViewModel.Scene.Landing);
        new SceneClock(app).To(SceneTimeline.FlightMs + 60);
        Near(spot, InWindow(app, Flight(app).Record!));
    }

    [AvaloniaFact]
    public async Task The_flying_record_is_drawn_from_the_start_for_the_size_it_lands_at()
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        var clock = new SceneClock(app);
        clock.To(20); // the first frames: the record is still the sleeve's size
        using (app.Window.CaptureRenderedFrame())
        {
        }

        var record = Assert.IsType<VinylView>(Flight(app).Record);
        var first = record.GrooveImagePixels;
        Assert.True(first > 0, "drawn at the start");

        clock.To(SceneTimeline.FlightMs + 60); // landed on the deck, full size
        using (app.Window.CaptureRenderedFrame())
        {
        }

        Assert.True(record.GrooveImagePixels >= record.Bounds.Width * app.Window.RenderScaling,
            $"{record.GrooveImagePixels} px for a record {record.Bounds.Width} wide: it would be stretched");
        Assert.Equal(first, record.GrooveImagePixels); // that size from the start: not drawn small and stretched
    }

    [AvaloniaFact]
    public async Task With_Linear_Tracking_the_record_lands_on_its_shifted_platter_and_the_carriage_not_an_arm_moves_in()
    {
        await using var app = await OpenAsync();
        app.ViewModel.Settings.Design = new LinearDeck();
        await StartAsync(app);
        var deck = Assert.IsType<KitDeckView>(Gui.Find<DeckHost>(app.Window, "Deck").Deck);

        // The record lands where the deck puts it: on the platter shifted right, its centre at 560 of 1320.
        var spot = InWindow(app, deck.Record!);
        Near(spot, app.ViewModel.Scene.Landing);
        var plinth = InWindow(app, deck);
        Assert.Equal(560.0 / 1320, (spot.Center.X - plinth.X) / plinth.Width, 2);
        var clock = new SceneClock(app);
        clock.To(SceneTimeline.FlightMs + 60);
        Near(spot, InWindow(app, Flight(app).Record!));

        // Then the carriage slides in along its rails (no turn) and lowers onto the lead-in.
        clock.To(4400);
        Gui.Settle();
        Assert.Equal(ArmState.OverLeadIn, deck.Arm);
        var over = Assert.IsType<MatrixTransform>(deck.ArmPart!.RenderTransform).Matrix;
        Assert.Equal((0.0, 0.0, -105.0), (Math.Round(over.M12, 6), Math.Round(over.M21, 6), Math.Round(over.M31, 1)));

        clock.To(SceneTimeline.End + 40);
        await Gui.UntilAsync(() => !app.ViewModel.Scene.IsRunning, "the scene ended");
        Gui.FinishAnimations();
        Assert.Equal((ArmState.Lowered, 1.0), (deck.Arm, deck.Drop));
        var down = Assert.IsType<MatrixTransform>(deck.ArmPart.RenderTransform).Matrix;
        Assert.Equal((1.0, 0.0, -105.0), (Math.Round(down.M11, 6), Math.Round(down.M12, 6), Math.Round(down.M31, 1)));
    }

    [AvaloniaTheory]
    [InlineData(600, "flight")]
    [InlineData(2600, "crossing")]
    [InlineData(4200, "lead-in")]
    public async Task Snapshot_of_the_scene(double ms, string name)
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        new SceneClock(app).To(ms);

        Snapshots.Match(app.Window, $"scene-{name}-dark", asItIs: true);
    }

    [AvaloniaFact]
    public async Task Starting_the_scene_prefetches_Now_Playing_and_accent_once_with_no_mid_flight_reloads()
    {
        var library = SampleLibrary.Create();
        var covers = SampleLibrary.Covers(accents: true);
        await using var app = await AppHarness.OpenAsync(new AppOptions { Scripted = true, Library = library, Covers = covers });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "the albums");
        Gui.FinishAnimations();

        var albumReadsBefore = library.AlbumReads;
        var singleAlbumReadsBefore = library.ReadsOf(nameof(StubLibrary.AlbumAsync));
        var trackReadsBefore = library.ReadsOf(nameof(StubLibrary.AlbumTracksAsync));

        await StartAsync(app, Album);
        var tracksAtFlightStart = app.ViewModel.NowPlaying.Tracks;
        Assert.Equal(SampleLibrary.Albums[Album - 1].Tracks.Length, tracksAtFlightStart.Count);

        // The prefetched accent is already applied before flight begins.
        var albumId = SampleLibrary.AlbumId(Album);
        var (expectedAccent, _) = new Appearance(Application.Current!).ColorsFor(await covers.AccentAsync(albumId), AppTheme.Dark);
        Assert.Equal(Color.FromRgb(expectedAccent.R, expectedAccent.G, expectedAccent.B),
            Assert.IsAssignableFrom<ISolidColorBrush>(app.Window.FindResource("AccentBrush")).Color);

        // Simulate the player reporting the new track mid-flight (FindPlayingAlbumAsync).
        var first = SampleLibrary.Albums[Album - 1].Tracks[0];
        app.Scripted!.Status = ScriptedPlayer.Playing(first, trackId: SampleLibrary.TrackId(Album, 1), state: PlayerState.Paused);
        await app.Scripted.PushAsync("stateChanged");
        await Gui.UntilAsync(() => app.ViewModel.PlayingAlbumId == albumId, "playing album reported");
        Gui.Settle();

        // Zero full-catalogue scans, exactly one single-album + track read, and Now Playing's track list was not rebuilt mid-flight.
        Assert.Equal(albumReadsBefore, library.AlbumReads);
        Assert.Equal(singleAlbumReadsBefore + 1, library.ReadsOf(nameof(StubLibrary.AlbumAsync)));
        Assert.Equal(trackReadsBefore + 1, library.ReadsOf(nameof(StubLibrary.AlbumTracksAsync)));
        Assert.Same(tracksAtFlightStart, app.ViewModel.NowPlaying.Tracks);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task The_scene_still_runs_when_album_metadata_or_accent_prefetch_fails()
    {
        var library = SampleLibrary.Create();
        var covers = SampleLibrary.Covers(accents: true);
        await using var app = await AppHarness.OpenAsync(new AppOptions { Scripted = true, Library = library, Covers = covers });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "the albums");
        Gui.FinishAnimations();

        library.Failures[nameof(StubLibrary.AlbumAsync)] = StubLibrary.Busy();
        covers.AccentFailure = new IOException("cover unreadable");

        await StartAsync(app, Album);
        Assert.True(app.ViewModel.Scene.IsRunning);
        Assert.Null(app.ViewModel.Banner);

        // Once the library is free again, Now Playing recovers its metadata at the next poll.
        library.Failures.Remove(nameof(StubLibrary.AlbumAsync));
        covers.AccentFailure = null;
        app.Advance(LibraryService.PollInterval);
        await Gui.UntilAsync(() => app.ViewModel.NowPlaying.Tracks.Count == SampleLibrary.Albums[Album - 1].Tracks.Length, "Now Playing recovered");

        var clock = new SceneClock(app);
        clock.To(SceneTimeline.End + 40);
        await Gui.UntilAsync(() => !app.ViewModel.Scene.IsRunning, "the scene finished");
        Assert.Equal(1, app.Scripted!.Count("resume"));
    }

    [AvaloniaFact]
    public async Task Clicking_close_during_the_scene_cancels_the_animation_starts_playback_and_never_reopens_Now_Playing()
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        var source = SourceOf(app, Album);
        var clock = new SceneClock(app);
        clock.To(500); // Now Playing has faded in while the sleeve is still flying and hidden on the Albums page
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.True(app.ViewModel.Scene.IsFlying);
        Assert.Contains("inFlight", source.Classes);

        // Queue a held playback action before cancelling to verify held input is released cleanly.
        Gui.Click(app.Window, Gui.Find<Button>(app.Window, "Next"));
        Assert.Equal(0, app.Scripted!.Count("next"));

        // Click X on the top-left of Now Playing.
        Gui.Click(app.Window, Gui.Find<Button>(app.Window, "CloseNowPlaying"));
        Gui.Settle();

        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.False(app.ViewModel.Scene.IsFlying);
        Assert.Equal(SceneStep.None, app.ViewModel.Scene.Step);
        Assert.False(Flight(app).IsVisible);
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(app.ViewModel.NowPlaying.IsEmpty);
        Assert.DoesNotContain("inFlight", source.Classes);

        await Gui.UntilAsync(() => app.Scripted.Count("resume") == 1 && app.Scripted.Count("next") == 1, "resume and held input sent");
        var order = app.Scripted.Requests.Select(r => r.Cmd).Where(c => c is "queue.set" or "resume" or "next").ToArray();
        Assert.Equal(["queue.set", "resume", "next"], order);

        // Advancing past when the animation would have finished never reopens Now Playing or sends a second resume.
        clock.To(SceneTimeline.End + 100);
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.Equal(1, app.Scripted.Count("resume"));

        // Another album chosen afterwards still runs the scene cleanly.
        Gui.Click(app.Window, Clickable(app, 2));
        await Gui.UntilAsync(() => app.ViewModel.Scene.IsRunning, "the next scene started");
        await Gui.UntilAsync(() => app.Scripted.Count("queue.set") == 2, "the next album loaded");
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Closing_during_the_scene_drops_a_queued_album_and_cancels_later_steps()
    {
        await using var app = await OpenAsync();
        await StartAsync(app);
        var clock = new SceneClock(app);
        clock.To(4000); // after landing and source unhide, during arm swing
        Assert.True(app.ViewModel.NowPlaying.IsOpen);
        Assert.Equal(SceneStep.SwingingOver, app.ViewModel.Scene.Step);

        // Another album queued while running must be dropped when the user closes Now Playing.
        await app.ViewModel.Scene.PlayAlbumAsync(SampleLibrary.AlbumId(2));

        Gui.Click(app.Window, Gui.Find<Button>(app.Window, "CloseNowPlaying"));
        Gui.Settle();
        await Gui.UntilAsync(() => app.Scripted!.Count("resume") == 1, "album resumed on cancel");

        clock.To(SceneTimeline.End + 100);
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.Equal(1, app.Scripted!.Count("queue.set")); // queued album 2 was dropped and never reopened Now Playing
        Assert.Equal(1, app.Scripted.Count("resume"));
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Closing_while_queue_set_is_still_in_flight_waits_for_load_before_resuming_and_releases_input()
    {
        await using var app = await OpenAsync();
        var loadGate = app.Scripted!.Hold("queue.set");

        Gui.Click(app.Window, Clickable(app, Album));
        await Gui.UntilAsync(() => app.ViewModel.Scene.IsRunning && app.Scripted.Count("queue.set") == 1, "scene running with queue.set held");

        var clock = new SceneClock(app);
        clock.To(500);
        Assert.True(app.ViewModel.NowPlaying.IsOpen);

        Gui.Click(app.Window, Gui.Find<Button>(app.Window, "CloseNowPlaying"));
        Gui.Settle();

        // Animation stops immediately, but resume waits for the in-flight queue.set to finish.
        Assert.False(app.ViewModel.Scene.IsRunning);
        Assert.False(app.ViewModel.Scene.IsFlying);
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.Equal(0, app.Scripted.Count("resume"));

        loadGate.SetResult();
        await Gui.UntilAsync(() => app.Scripted.Count("resume") == 1 && !app.ViewModel.Player.IsInputHeld, "resumed and input released");
        clock.To(SceneTimeline.End + 100);
        Gui.FinishAnimations();
        Assert.False(app.ViewModel.NowPlaying.IsOpen);
        Assert.Equal(1, app.Scripted.Count("resume"));
    }

    [AvaloniaFact]
    public async Task Clicking_a_card_keeps_cards_enabled_and_opaque_while_prefetching_and_ignores_duplicate_clicks()
    {
        var covers = SampleLibrary.Covers(accents: true);
        var albumId = SampleLibrary.AlbumId(Album);
        var coverGate = covers.Gates[albumId] = new TaskCompletionSource<Avalonia.Media.Imaging.Bitmap?>();
        await using var app = await AppHarness.OpenAsync(new AppOptions { Scripted = true, Library = SampleLibrary.Create(), Covers = covers });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "the albums");
        Gui.FinishAnimations();

        var card = Assert.IsType<Button>(Clickable(app, Album));
        var other = Assert.IsType<Button>(Clickable(app, 2));

        // Clicking a card starts prefetching asynchronously; neither card may drop to :disabled (Opacity 0.45).
        Gui.Click(app.Window, card);
        Gui.Settle();
        Assert.True(card.IsEnabled);
        Assert.True(other.IsEnabled);
        Assert.Equal(1.0, card.Opacity);
        Assert.Equal(1.0, other.Opacity);

        // A second click on the same card during prefetch is ignored rather than queueing a duplicate flight.
        Gui.Click(app.Window, card);
        Gui.Settle();

        coverGate.SetResult(TestImages.Bitmap(TestImages.Cover(64)));
        await Gui.UntilAsync(() => app.ViewModel.Scene.IsRunning && app.Scripted!.Count("queue.set") == 1, "scene started");
        new SceneClock(app).To(SceneTimeline.End + 40);
        await Gui.UntilAsync(() => !app.ViewModel.Scene.IsRunning, "scene ended");
        Assert.Equal(1, app.Scripted!.Count("queue.set"));
    }

    /// <summary>A design whose record sits in its top left corner, smaller than the Classic's.</summary>
    private sealed record OffsetDeck() : DeckDesign("offset", "Offset");

    private sealed class OffsetDeckView : DeckView
    {
        public OffsetDeckView()
        {
            (Width, Height) = (BaseSize, BaseSize);
            Template = new FuncControlTemplate<OffsetDeckView>((_, scope) => new Panel
            {
                Children =
                {
                    new Border
                    {
                        Name = "PART_Record", Width = 120, Height = 120, Margin = new Thickness(10, 30, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    }.RegisterInNameScope(scope),
                },
            });
        }
    }
}

file static class AlbumIndex
{
    /// <summary>The sample album's number (1-based) from its view model.</summary>
    public static int Index(this AlbumItemViewModel album)
        => Enumerable.Range(1, SampleLibrary.Albums.Length).Single(i => SampleLibrary.AlbumId(i) == album.Album.Id);
}
