using System.ComponentModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicSpin.App.Controls;
using MusicSpin.App.Services;
using MusicSpin.App.Theming;
using MusicSpin.Core;
using MusicSpin.Core.Library;
using MusicSpin.Core.Playback;
#if PERF_MARKERS
using MusicSpin.Core.Diagnostics;
#endif

namespace MusicSpin.App.ViewModels;

/// <summary>A track in Now Playing's list (mockup: .tracklist li).</summary>
public sealed partial class NowPlayingTrackViewModel(TrackSummary track, int index) : ObservableObject
{
    public TrackSummary Track { get; } = track;

    /// <summary>The track's place in the album's list.</summary>
    public int Index { get; } = index;

    public string Title => Track.Title;

    public string Duration => Formats.Time(Track.DurationSeconds);

    /// <summary>The track the player has loaded (highlighted).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPlayingMark))]
    public partial bool IsCurrent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPlayingMark))]
    public partial bool IsPlaying { get; set; }

    /// <summary>A favorite: its heart is filled and always shows (#48).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoriteLabel))]
    public partial bool IsFavorite { get; set; }

    /// <summary>The heart's tooltip: Add to favorites, or Remove from favorites.</summary>
    public string FavoriteLabel => FavoritesViewModel.Label(IsFavorite);

    /// <summary>The track number (its place in the list when the file has none).</summary>
    public string Number => (Track.TrackNumber ?? Index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>A note shows left of the number while this track plays (#138).</summary>
    public bool ShowsPlayingMark => IsCurrent && IsPlaying;
}

/// <summary>
/// The Now Playing overlay (mockup: #np): the playing album on the turntable, its title, "artist · year" and tracks (each
/// with a heart, #48), over its cover blurred. The player bar's cover opens and closes it; ✕ and Esc close it. It also
/// holds the deck's state: the arm and whether the platter spins follow play/pause from anywhere (the transport, Space,
/// the CLI).
/// </summary>
public sealed partial class NowPlayingViewModel : LayerViewModel, IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly ILibraryService _library;
    private readonly ICoverService _covers;
    private readonly Notices _notices;
    private readonly FavoritesViewModel _favorites;
    private readonly RadioViewModel _radio;
    private readonly IUiDispatcher _ui;
    private string? _albumId;
    private readonly OwedReads _owed;
    private bool _shown;
    private bool _deckHeld;
    private CoverLease? _cover;
    private Bitmap? _blurredBackdrop;
    private int _coverReads; // the latest read of the large cover wins: an older one finishing later is let go
    private int _backdropReads;
    private int _albumReads;
    private bool _albumLoading;
    private bool _albumLoaded;
    private Task? _albumTask;

    public NowPlayingViewModel(PlayerViewModel player, RadioViewModel radio, ILibraryService library, ICoverService covers, FavoritesViewModel favorites,
        Notices notices, TimeProvider time, IUiDispatcher ui)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(radio);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(covers);
        ArgumentNullException.ThrowIfNull(favorites);
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(ui);
        _player = player;
        _library = library;
        _covers = covers;
        _ui = ui;
        _owed = new OwedReads(time, ui);
        _notices = notices;
        _favorites = favorites;
        _radio = radio;
        _player.PropertyChanged += OnPlayerChanged;
        _favorites.Changed += (_, _) => MarkFavorites();
        _radio.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RadioViewModel.Kicker))
            {
                OnPropertyChanged(nameof(Kicker));
            }
        };
        FollowPlayer();
    }

    public override int Order => LayerOrder.NowPlaying;

    /// <summary>The album's title (or the track's, for a file outside the library).</summary>
    [ObservableProperty]
    public partial string? Title { get; private set; }

    /// <summary>"Artist · Year · total running time" (the album's tracks added up; "1:02:03" from an hour).</summary>
    [ObservableProperty]
    public partial string? ArtistLine { get; private set; }

    /// <summary>The album's artist alone (the player's, for a file outside the library): a dragged track's ghost names it.</summary>
    public string? AlbumArtist { get; private set; }

    /// <summary>The vinyl centre label's diameter as a share of the platter's (Styles/Metrics.axaml: VinylLabelScale).</summary>
    public const double LabelScale = 0.35;

    /// <summary>The cover, sized for the vinyl centre label. Held while shown.</summary>
    [ObservableProperty]
    public partial Bitmap? Cover { get; private set; }

    /// <summary>
    /// The most pixels across the deck's platter has shown at (reported from the window and deck): the turntable scene's
    /// flying sleeve decodes at this width, while the deck's centre label decodes at <see cref="LabelPixels"/>. It only
    /// grows, so a smaller window doesn't decode again.
    /// </summary>
    public int CoverPixels
    {
        get;
        set
        {
            if (value <= field)
            {
                return;
            }

            var oldLabel = LabelPixelsFor(field);
            var newLabel = LabelPixelsFor(value);
            var oldSize = CoverService.SizeForDeck(oldLabel);
            var newSize = CoverService.SizeForDeck(newLabel);
            var redecode = oldSize != newSize || CoverService.Width(newSize, newLabel) != CoverService.Width(oldSize, oldLabel);
            field = value;
            if (redecode && _cover is not null && _albumId is { } albumId)
            {
                _ = ReadCoverAgainAsync(albumId);
            }
        }
    }

    /// <summary>The pixels across the deck's vinyl centre label (~35% of <see cref="CoverPixels"/>).</summary>
    public int LabelPixels => LabelPixelsFor(CoverPixels);

    private static int LabelPixelsFor(int platterPixels) => platterPixels > 0 ? (int)Math.Ceiling(platterPixels * LabelScale) : 0;

    /// <summary>The blurred backdrop image (built off the UI thread once per album, disposed when replaced).</summary>
    [ObservableProperty]
    public partial Bitmap? BackdropCover { get; private set; }

    /// <summary>Side length in pixels of the blurred backdrop (Styles/Metrics.axaml: NowPlayingBackgroundPixels).</summary>
    public int BackdropPixels { get; set; } = BlurredCover.DefaultPixels;

    /// <summary>Gaussian blur sigma in backdrop pixels (Styles/Metrics.axaml: NowPlayingBackgroundBlur).</summary>
    public double BackdropBlur { get; set; } = BlurredCover.DefaultBlur;

    /// <summary>How many blurred backdrops were built (tests verify once per album).</summary>
    internal int BackdropsMade { get; private set; }

    /// <summary>How many replaced or stale blurred backdrops were disposed (tests verify no leaks).</summary>
    internal int BackdropsDisposed { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<NowPlayingTrackViewModel> Tracks { get; private set; } = [];

    /// <summary>"Radio · Jazz" while a station is on air; null hides the line.</summary>
    public string? Kicker => _radio.Kicker;

    /// <summary>The tonearm: parked, over the lead-in (lifted), or lowered onto the record.</summary>
    [ObservableProperty]
    public partial ArmState Arm { get; private set; }

    /// <summary>The platter turns (and the deck's LED is lit).</summary>
    [ObservableProperty]
    public partial bool IsSpinning { get; private set; }

    /// <summary>No record on the platter (while one travels onto it).</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    /// <summary>
    /// The turntable scene drives the deck (the arm, the spin, the empty platter) until <see cref="ReleaseDeck"/>;
    /// meanwhile the player's state doesn't move it.
    /// </summary>
    public void HoldDeck(ArmState arm, bool spinning, bool empty)
    {
        _deckHeld = true;
        (Arm, IsSpinning, IsEmpty) = (arm, spinning, empty);
    }

    /// <summary>The deck follows the player again (from its next change; the scene leaves it as playback starts).</summary>
    public void ReleaseDeck()
    {
        _deckHeld = false;
        IsEmpty = false;
    }

    /// <summary>
    /// Shows the playing track's library album (<paramref name="albumId"/>; null: a file outside the library, shown with
    /// the player's own title and artist). Duplicate requests for an album already loaded or in flight are coalesced, and
    /// prefetched metadata/tracks from the turntable scene skip redundant library reads.
    /// </summary>
    public Task ShowAlbumAsync(string? albumId, IReadOnlyList<TrackSummary>? prefetchedTracks = null, AlbumSummary? prefetchedAlbum = null)
    {
        if (albumId is not null && string.Equals(_albumId, albumId, StringComparison.Ordinal))
        {
            if (_albumLoaded)
            {
                return Task.CompletedTask;
            }

            if (_albumLoading && _albumTask is { } inFlight)
            {
                return inFlight;
            }
        }

        var task = ShowAlbumCoreAsync(albumId, prefetchedTracks, prefetchedAlbum);
        if (albumId is not null && _albumLoading)
        {
            _albumTask = task;
        }

        return task;
    }

    private async Task ShowAlbumCoreAsync(string? albumId, IReadOnlyList<TrackSummary>? prefetchedTracks, AlbumSummary? prefetchedAlbum)
    {
#if PERF_MARKERS
        using var span = Perf.Begin(Perf.NowPlayingShow);
        span.Tag("library", albumId is null ? 0 : 1);
#endif
        var albumRead = ++_albumReads;
        _albumId = albumId;
        _shown = albumId is not null;
        if (albumId is null)
        {
            _albumLoading = false;
            _albumLoaded = false;
            _albumTask = null;
            _backdropReads++;
            (Title, ArtistLine, AlbumArtist, Tracks) = (_player.Album ?? _player.Title, _player.Artist, _player.Artist, []);
            ShowCover(null, ++_coverReads);
            ShowBackdrop(null);
            return;
        }

        _albumLoading = true;
        _albumLoaded = false;

        // The cover is asked for now but awaited apart: it waits out a busy library on its own (see CoverService).
        var read = ++_coverReads;
        var labelPixels = LabelPixels;
        var cover = _covers.CoverAsync(albumId, CoverService.SizeForDeck(labelPixels), labelPixels);
        var taken = false;
        _ = ShowBackdropAsync(albumId, _covers.CoverAsync(albumId, CoverSize.Small));
        try
        {
            await _notices.GuardAsync(async () =>
            {
                AlbumSummary? album;
                IReadOnlyList<TrackSummary> tracks;
                try
                {
                    if (prefetchedAlbum is not null && prefetchedTracks is not null)
                    {
                        album = prefetchedAlbum;
                        tracks = prefetchedTracks;
                    }
                    else if (prefetchedTracks is not null)
                    {
                        album = await _library.AlbumAsync(albumId).ConfigureAwait(true);
                        tracks = prefetchedTracks;
                    }
                    else if (prefetchedAlbum is not null)
                    {
                        album = prefetchedAlbum;
                        tracks = await _library.AlbumTracksAsync(albumId).ConfigureAwait(true);
                    }
                    else
                    {
                        var albumReadTask = _library.AlbumAsync(albumId);
                        var tracksReadTask = _library.AlbumTracksAsync(albumId);
                        await Task.WhenAll(albumReadTask, tracksReadTask).ConfigureAwait(true);
                        (album, tracks) = (albumReadTask.Result, tracksReadTask.Result);
                    }
                }
                catch (Exception ex) when (OwedReads.IsBusy(ex))
                {
                    // Another process holds the library: nobody asked for anything, so no notice; the album is read at the
                    // next check, unless another one is shown by then.
                    ShowPlayerOwn(albumId);
                    _owed.Owe(() =>
                    {
                        if (_albumId == albumId)
                        {
                            _ = ShowAlbumAsync(albumId);
                        }
                    });
                    return;
                }
                catch
                {
                    ShowPlayerOwn(albumId); // not the last album's tracks under this one's playback; the notice says why
                    throw;
                }

                if (_albumId != albumId || albumRead != _albumReads)
                {
                    return;
                }

                Title = album?.Title ?? _player.Album;
                // "artist · year · total running time" (#193), each left out when unknown.
                var length = tracks.Sum(t => Math.Max(0, t.DurationSeconds));
                AlbumArtist = album?.Artist ?? _player.Artist;
                ArtistLine = string.Join(" · ", new[]
                    {
                        AlbumArtist, album?.Year?.ToString(CultureInfo.InvariantCulture), length >= 1 ? Formats.Time(length) : null,
                    }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                Tracks = [.. tracks.Select((t, i) => new NowPlayingTrackViewModel(t, i))];
                MarkTracks();
                MarkFavorites();
                if (!cover.IsCompleted && read == _coverReads)
                {
                    ShowCover(null, read); // not the last album's cover under this one's title meanwhile
                }

                var lease = await cover.ConfigureAwait(true);
                taken = true;
                ShowCover(lease, read);
                if (_albumId == albumId && albumRead == _albumReads)
                {
                    _albumLoaded = true;
                }
            }).ConfigureAwait(true);
        }
        finally
        {
            if (albumRead == _albumReads)
            {
                _albumLoading = false;
                _albumTask = null;
            }

            if (!taken)
            {
                _ = LetGoAsync(cover); // not shown (another album wanted, or the album not read): let go once it comes
            }
        }
    }

    /// <summary>The large cover again, at the pixels the deck now shows it at (the old one shows until it comes).</summary>
    private async Task ReadCoverAgainAsync(string albumId)
    {
        var read = ++_coverReads;
        CoverLease? lease;
        var labelPixels = LabelPixels;
        try
        {
            lease = await _covers.CoverAsync(albumId, CoverService.SizeForDeck(labelPixels), labelPixels).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is MusicSpinException or IOException or UnauthorizedAccessException)
        {
            return; // the smaller one stays
        }

        if (_albumId == albumId)
        {
            ShowCover(lease, read);
        }
        else
        {
            lease?.Dispose();
        }
    }

    /// <summary>
    /// Shows <paramref name="lease"/>'s cover if <paramref name="read"/> is the latest read, and lets go of the one it
    /// replaces once it shows; else lets go of it.
    /// </summary>
    private void ShowCover(CoverLease? lease, int read)
    {
        if (read != _coverReads)
        {
            lease?.Dispose();
            return;
        }

        var old = _cover;
        _cover = lease;
        Cover = lease?.Bitmap;
        if (!ReferenceEquals(old, lease))
        {
            old?.Dispose();
        }
    }

    /// <summary>Shows <paramref name="blurred"/> behind Now Playing, and disposes the one it replaces on the next UI turn.</summary>
    private void ShowBackdrop(Bitmap? blurred, bool disposeImmediately = false)
    {
        var old = _blurredBackdrop;
        _blurredBackdrop = blurred;
        BackdropCover = blurred;
        if (old is not null && !ReferenceEquals(old, blurred))
        {
            if (disposeImmediately)
            {
                old.Dispose();
                BackdropsDisposed++;
            }
            else
            {
                _ui.Post(() =>
                {
                    old.Dispose();
                    BackdropsDisposed++;
                });
            }
        }
    }

    /// <summary>
    /// Lets go of a cover nobody will show, once it comes (one that fails to come holds nothing): on the UI thread, as
    /// every other is let go.
    /// </summary>
    private static async Task LetGoAsync(Task<CoverLease?> read)
    {
        try
        {
            (await read.ConfigureAwait(true))?.Dispose();
        }
        catch (Exception ex) when (ex is MusicSpinException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // nothing to let go
        }
    }

    /// <summary>
    /// Builds the blurred backdrop off the UI thread from the small cover, on its own: a slow or failing one doesn't hold
    /// up the label cover, nor the other way round. The last album asked for wins; stale or replaced bitmaps are disposed.
    /// </summary>
    private async Task ShowBackdropAsync(string albumId, Task<CoverLease?> backdrop)
    {
        var read = ++_backdropReads;
        if (!backdrop.IsCompleted)
        {
            ShowBackdrop(null); // not the last album's background under this one meanwhile
        }

        CoverLease? small;
        try
        {
            small = await backdrop.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is MusicSpinException or IOException or InvalidOperationException or ArgumentException)
        {
            small = null;
        }

        Bitmap? blurred = null;
        try
        {
            if (small is not null && _albumId == albumId && read == _backdropReads)
            {
                blurred = await BlurredCover.MakeAsync(small.Bitmap, BackdropPixels, BackdropBlur).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            blurred = null;
        }
        finally
        {
            small?.Dispose();
        }

        if (_albumId == albumId && read == _backdropReads)
        {
            if (blurred is not null)
            {
                BackdropsMade++;
            }

            ShowBackdrop(blurred);
        }
        else if (blurred is not null)
        {
            blurred.Dispose();
            BackdropsDisposed++;
        }
    }

    /// <summary>
    /// The album couldn't be read: until it is, show what the player says is playing, as for a file outside the library,
    /// rather than the album shown before (unless another album is wanted by now).
    /// </summary>
    private void ShowPlayerOwn(string albumId)
    {
        if (_albumId == albumId)
        {
            _backdropReads++;
            (Title, ArtistLine, AlbumArtist, Tracks) = (_player.Album ?? _player.Title, _player.Artist, _player.Artist, []);
            ShowCover(null, ++_coverReads);
            ShowBackdrop(null);
        }
    }

    /// <summary>Stops the reads owed to a busy library (the window closes).</summary>
    public void Dispose()
    {
        _albumReads++;
        _backdropReads++;
        _albumId = null;
        _albumLoading = false;
        _albumLoaded = false;
        _albumTask = null;
        _owed.Dispose();
        ShowCover(null, ++_coverReads);
        ShowBackdrop(null, disposeImmediately: true);
    }

    /// <summary>
    /// A click on a track: the album plays from it. When this album is the queue, or one run of a longer one (play
    /// everything by the artist, play all of a genre), playback jumps to the track and the rest stays. Otherwise the
    /// album replaces the queue.
    /// </summary>
    [RelayCommand]
    private Task PlayTrack(NowPlayingTrackViewModel track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return _notices.GuardAsync(() => _player.PlayFromListAsync([.. Tracks.Select(t => t.Track)], track.Index));
    }

    /// <summary>A track's heart: it becomes a favorite, or stops being one.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task<bool> ToggleFavorite(NowPlayingTrackViewModel track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return _favorites.ToggleAsync(track.Track.Id);
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.State):
                FollowPlayer();
                MarkTracks();
                break;
            case nameof(PlayerViewModel.TrackId):
                MarkTracks();
                break;
            case nameof(PlayerViewModel.Title) or nameof(PlayerViewModel.Artist) or nameof(PlayerViewModel.Album) when !_shown:
                (Title, ArtistLine, AlbumArtist) = (_player.Album ?? _player.Title, _player.Artist, _player.Artist);
                break;
        }
    }

    /// <summary>
    /// The transport acts at once (mockup: syncPlaying): playing lowers the arm onto the record and turns the platter;
    /// a pause lifts the arm where it is and stops the platter; with nothing loaded the arm is parked.
    /// </summary>
    private void FollowPlayer()
    {
        if (_deckHeld)
        {
            return;
        }

        IsSpinning = _player.IsPlaying;
        Arm = _player.State switch
        {
            PlayerState.Playing => ArmState.Lowered,
            PlayerState.Paused when Arm != ArmState.Parked => ArmState.OverLeadIn,
            PlayerState.Paused => ArmState.Parked,
            _ => ArmState.Parked,
        };
    }

    private void MarkTracks()
    {
        foreach (var track in Tracks)
        {
            track.IsCurrent = track.Track.Id == _player.TrackId;
            track.IsPlaying = _player.IsPlaying;
        }
    }

    private void MarkFavorites()
    {
        foreach (var track in Tracks)
        {
            track.IsFavorite = _favorites.Contains(track.Track.Id);
        }
    }
}
