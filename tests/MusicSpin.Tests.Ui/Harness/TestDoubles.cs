using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Media.Imaging;
using MusicSpin.App.Services;
using MusicSpin.App.Theming;
using MusicSpin.App.ViewModels;
using MusicSpin.Core;
using MusicSpin.Core.Audio;
using MusicSpin.Core.Library;

namespace MusicSpin.Tests.Ui.Harness;

/// <summary>
/// UI work queued by background threads, run by the test (<see cref="Run"/>) on its own thread. Like Avalonia's UI thread
/// it has a <see cref="SynchronizationContext"/>: an <c>await</c> in work it runs comes back to it, not onto a thread-pool
/// thread, so the models' UI state is only ever touched from <see cref="Run"/>, one piece of work at a time, as in the app.
/// </summary>
internal sealed class QueueDispatcher : IUiDispatcher
{
    [ThreadStatic]
    private static QueueDispatcher? t_running;

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly Context _context;

    public QueueDispatcher() => _context = new Context(this);

    /// <summary>The current thread is running this dispatcher's work: it is the UI thread now.</summary>
    public bool IsCurrent => ReferenceEquals(t_running, this);

    public void Post(Action action) => _queue.Enqueue(action);

    /// <summary>How much work is queued (a timer that ticks queues some each time).</summary>
    public int Pending => _queue.Count;

    /// <summary>Runs what is queued, including what that queues (continuations of the awaits in it, too).</summary>
    public void Run()
    {
        var previous = (SynchronizationContext.Current, t_running);
        SynchronizationContext.SetSynchronizationContext(_context);
        t_running = this;
        try
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
        finally
        {
            t_running = previous.t_running;
            SynchronizationContext.SetSynchronizationContext(previous.Current);
        }
    }

    /// <summary>Posts to the queue: what awaits on the UI thread continues there.</summary>
    private sealed class Context(QueueDispatcher dispatcher) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => dispatcher.Post(() => d(state));

        public override void Send(SendOrPostCallback d, object? state)
            => throw new NotSupportedException("The test's UI thread runs queued work only; nothing waits on it synchronously.");

        public override SynchronizationContext CreateCopy() => this;
    }

    /// <summary>Runs queued work until <paramref name="condition"/> holds (the player answers in real time).</summary>
    public async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            Run();
            if (condition())
            {
                return;
            }

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>A library in memory; <see cref="RaiseChanged"/> stands in for a change on disk.</summary>
internal sealed class StubLibrary : ILibraryService
{
    public event EventHandler? Changed;

    public List<AlbumSummary> Albums { get; } = [];

    public List<TrackSummary> Tracks { get; } = [];

    public List<PlaylistSummaryItem> Playlists { get; } = [];

    public Dictionary<string, List<TrackSummary>> PlaylistEntries { get; } = new(StringComparer.Ordinal);

    public int AlbumReads { get; private set; }

    public static AlbumSummary Album(int i) => new($"album{i:D4}", $"Album {i}", $"Artist {i % 7}", 1990 + (i % 30), $"Genre {i % 5}", "FLAC", "16/44.1", 10, 2400, false);

    public static TrackSummary Track(int i, string? albumId = null)
        => new($"track{i:D4}", $"/music/{i:D4}.flac", $"Track {i}", $"Artist {i % 7}", $"Album {i / 10}", albumId ?? $"album{i / 10:D4}", (i % 10) + 1, $"Genre {i / 10 % 5}", 200 + i, "FLAC", false);

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Set: album reads wait for it (a slow library); a faulted one fails them with its exception.</summary>
    public TaskCompletionSource? AlbumsGate { get; set; }

    /// <summary>Set: album reads fail as a busy library's do.</summary>
    public string? AlbumsFailure { get; set; }

    /// <summary>How <see cref="AlbumsFailure"/> fails: busy by default; another code is a library that can't be read.</summary>
    public MusicSpinErrorCode AlbumsFailureCode { get; set; } = MusicSpinErrorCode.LibraryLocked;

    /// <summary>The most album and playlist reads under way at once (the library lets one reader in at a time).</summary>
    public int MostReadsAtOnce { get; private set; }

    private int _readsNow;

    public async Task<IReadOnlyList<AlbumSummary>> AlbumsAsync(CancellationToken cancellationToken = default)
    {
        AlbumReads++;
        MostReadsAtOnce = Math.Max(MostReadsAtOnce, ++_readsNow);
        try
        {
            if (AlbumsGate is { } gate)
            {
                await gate.Task;
            }

            return AlbumsFailure is { } failure ? throw new MusicSpinException(AlbumsFailureCode, failure) : [.. Albums];
        }
        finally
        {
            _readsNow--;
        }
    }

    /// <summary>
    /// Reads that fail, by method name (<c>nameof(TracksAsync)</c>, <c>nameof(AlbumTracksAsync)</c>,
    /// <c>nameof(PlaylistEntriesAsync)</c>): each read fails with the exception until it is removed. <see cref="Busy"/> is a
    /// busy library, <see cref="Corrupt"/> one that can't be read at all.
    /// </summary>
    public Dictionary<string, Exception> Failures { get; } = new(StringComparer.Ordinal);

    /// <summary>How many times each read was asked for, failed or not, by method name.</summary>
    public Dictionary<string, int> Reads { get; } = new(StringComparer.Ordinal);

    /// <summary>A library that can't be read (not busy: trying again soon won't help).</summary>
    public static MusicSpinException Corrupt() => new(MusicSpinErrorCode.LibraryCorrupt, "The library database is corrupt.");

    public int ReadsOf(string method) => Reads.GetValueOrDefault(method);

    private Task<T> Read<T>(string method, Func<T> read)
    {
        Reads[method] = ReadsOf(method) + 1;
        return Failures.TryGetValue(method, out var failure) ? Task.FromException<T>(failure) : Task.FromResult(read());
    }

    public Task<IReadOnlyList<TrackSummary>> TracksAsync(CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<TrackSummary>>(nameof(TracksAsync), () => [.. Tracks]);

    public Task<AlbumSummary?> AlbumAsync(string albumId, CancellationToken cancellationToken = default)
    {
        Reads[nameof(AlbumAsync)] = ReadsOf(nameof(AlbumAsync)) + 1;
        if (Failures.TryGetValue(nameof(AlbumAsync), out var failure))
        {
            return Task.FromException<AlbumSummary?>(failure);
        }

        if (AlbumsFailure is { } albumsFailure)
        {
            return Task.FromException<AlbumSummary?>(new MusicSpinException(AlbumsFailureCode, albumsFailure));
        }

        return Task.FromResult(Albums.FirstOrDefault(a => a.Id == albumId));
    }

    public Task<IReadOnlyList<TrackSummary>> AlbumTracksAsync(string albumId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<TrackSummary>>(nameof(AlbumTracksAsync), () => [.. Tracks.Where(t => t.AlbumId == albumId)]);

    /// <summary>How many times several albums' tracks were read (group Play reads them once).</summary>
    public int AlbumsTracksReads { get; private set; }

    /// <summary>Set: reading several albums' tracks fails as a busy library's does.</summary>
    public string? AlbumsTracksFailure { get; set; }

    public Task<IReadOnlyList<TrackSummary>> AlbumsTracksAsync(IReadOnlyList<string> albumIds, CancellationToken cancellationToken = default)
    {
        AlbumsTracksReads++;
        return AlbumsTracksFailure is { } failure
            ? Task.FromException<IReadOnlyList<TrackSummary>>(new MusicSpinException(MusicSpinErrorCode.LibraryLocked, failure))
            : Task.FromResult<IReadOnlyList<TrackSummary>>([.. albumIds.Distinct().SelectMany(id => Tracks.Where(t => t.AlbumId == id))]);
    }

    /// <summary>Set: playlist reads wait for it (a slow library).</summary>
    public TaskCompletionSource? PlaylistsGate { get; set; }

    /// <summary>Set: playlist reads fail as a busy library's do.</summary>
    public string? PlaylistsFailure { get; set; }

    public int PlaylistReads { get; private set; }

    /// <summary>The most playlist reads under way at once.</summary>
    public int MostPlaylistReadsAtOnce { get; private set; }

    private int _playlistReadsNow;

    public async Task<IReadOnlyList<PlaylistSummaryItem>> PlaylistsAsync(CancellationToken cancellationToken = default)
    {
        PlaylistReads++;
        MostPlaylistReadsAtOnce = Math.Max(MostPlaylistReadsAtOnce, ++_playlistReadsNow);
        MostReadsAtOnce = Math.Max(MostReadsAtOnce, ++_readsNow);
        try
        {
            if (PlaylistsGate is { } gate)
            {
                await gate.Task;
            }

            return PlaylistsFailure is { } failure ? throw new MusicSpinException(MusicSpinErrorCode.LibraryLocked, failure) : [.. Playlists];
        }
        finally
        {
            _playlistReadsNow--;
            _readsNow--;
        }
    }

    /// <summary>Playlist entries at these paths are missing files.</summary>
    public HashSet<string> MissingPaths { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<PlaylistEntryItem>> PlaylistEntriesAsync(string playlistId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<PlaylistEntryItem>>(nameof(PlaylistEntriesAsync), () => [.. (PlaylistEntries.GetValueOrDefault(playlistId) ?? [])
            .Select((t, i) => new PlaylistEntryItem(i + 1, t, !MissingPaths.Contains(t.Path)))]);

    /// <summary>Set: album lookups (a track's album) fail with it, a busy library's refusal say.</summary>
    public Exception? AlbumIdFailure { get; set; }

    public int AlbumIdReads { get; private set; }

    public Task<string?> AlbumIdOfTrackAsync(string trackId, CancellationToken cancellationToken = default)
    {
        AlbumIdReads++;
        return AlbumIdFailure is { } failure ? Task.FromException<string?>(failure) : Task.FromResult(Tracks.FirstOrDefault(t => t.Id == trackId)?.AlbumId);
    }

    /// <summary>The refusal of a library another process holds.</summary>
    public static MusicSpinException Busy() => new(MusicSpinErrorCode.LibraryLocked, LibraryService.BusyMessage);

    /// <summary>Adds the playlist with the tracks at <paramref name="paths"/>; a name taken (any case) fails as the library does.</summary>
    public Task<PlaylistSummaryItem> CreatePlaylistAsync(string name, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (Playlists.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromException<PlaylistSummaryItem>(new MusicSpinException(MusicSpinErrorCode.InvalidState, $"A playlist named '{name}' already exists."));
        }

        var playlist = new PlaylistSummaryItem($"playlist{Playlists.Count:D4}", name, paths.Count);
        Playlists.Add(playlist);
        PlaylistEntries[playlist.Id] = [.. paths.Select(p => Tracks.First(t => t.Path == p))];
        return Task.FromResult(playlist);
    }

    public Task AddToPlaylistAsync(string playlistId, IReadOnlyList<TrackSummary> tracks, CancellationToken cancellationToken = default)
    {
        PlaylistEntries[playlistId].AddRange(tracks);
        return Task.CompletedTask;
    }

    public Task<PlaylistSummaryItem> RenamePlaylistAsync(string playlistId, string name, CancellationToken cancellationToken = default)
    {
        var at = Playlists.FindIndex(p => p.Id == playlistId);
        Playlists[at] = Playlists[at] with { Name = name };
        return Task.FromResult(Playlists[at]);
    }

    public Task DeletePlaylistAsync(string playlistId, CancellationToken cancellationToken = default)
    {
        Playlists.RemoveAll(p => p.Id == playlistId);
        PlaylistEntries.Remove(playlistId);
        return Task.CompletedTask;
    }

    public Task RemoveFromPlaylistAsync(string playlistId, PlaylistEntryItem entry, CancellationToken cancellationToken = default)
    {
        PlaylistEntries[playlistId].RemoveAt(entry.Position - 1);
        return Task.CompletedTask;
    }

    public Task MoveInPlaylistAsync(string playlistId, PlaylistEntryItem entry, int to, CancellationToken cancellationToken = default)
    {
        var entries = PlaylistEntries[playlistId];
        var track = entries[entry.Position - 1];
        entries.RemoveAt(entry.Position - 1);
        entries.Insert(to - 1, track);
        return Task.CompletedTask;
    }

    public Task<RadioTagCounts> RadioTagsAsync(CancellationToken cancellationToken = default)
    {
        static List<RadioTagCount> By(IEnumerable<(string Value, string Name)> values)
            => [.. values.GroupBy(v => v.Value, StringComparer.OrdinalIgnoreCase).Select(g => new RadioTagCount(g.Key, g.First().Name, g.Count()))
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
        var albums = Albums.ToDictionary(a => a.Id, StringComparer.Ordinal);
        return Task.FromResult(new RadioTagCounts(
            By(Tracks.Where(t => t.Genre is not null).Select(t => (t.Genre!, t.Genre!))),
            By(Tracks.Where(t => albums.GetValueOrDefault(t.AlbumId)?.Year is not null)
                .Select(t => albums[t.AlbumId].Year!.Value / 10 * 10).Select(d => (string.Create(CultureInfo.InvariantCulture, $"{d}-{d + 9}"), $"{d}s"))),
            By(Tracks.Select(t => (t.Format.ToLowerInvariant(), t.Format.ToLowerInvariant()))),
            Tracks.Count(t => t.HiRes),
            [.. By(Tracks.Select(t => (t.Artist, t.Artist))).OrderByDescending(a => a.Tracks).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)],
            [.. By(Tracks.Select(t => (t.AlbumId, t.Album))).Select(a => a with { Detail = Albums.FirstOrDefault(x => x.Id == a.Value)?.Artist })]));
    }

    /// <summary>How many times a station's size was read.</summary>
    public int RadioPoolReads { get; private set; }

    /// <summary>The filters whose sizes were read, in order.</summary>
    public List<RadioFilter> RadioPoolFilters { get; } = [];

    /// <summary>A station's size, matched as the library matches (one row ORs, rows AND, a value left out wins).</summary>
    /// <summary>Set: a station's size fails as a busy library's does.</summary>
    public string? RadioPoolFailure { get; set; }

    /// <summary>Set: a station's size is read only once the task it returns for the filter completes (null: at once).</summary>
    public Func<RadioFilter, Task?>? RadioPoolHold { get; set; }

    public async Task<RadioPoolSize> RadioPoolAsync(RadioFilter filter, CancellationToken cancellationToken = default)
    {
        RadioPoolReads++;
        RadioPoolFilters.Add(filter);
        if (RadioPoolHold?.Invoke(filter) is { } hold)
        {
            await hold;
        }

        if (RadioPoolFailure is { } failure)
        {
            throw new MusicSpinException(MusicSpinErrorCode.LibraryLocked, failure);
        }

        var years = Albums.ToDictionary(a => a.Id, a => a.Year, StringComparer.Ordinal);
        static bool Is(string? a, string b) => string.Equals(a?.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        bool Words(TrackSummary t, string words) => words.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(w => new[] { t.Title, t.Artist, t.Album }.Any(f => f.Contains(w, StringComparison.OrdinalIgnoreCase)));
        bool Matches(TrackSummary t, IReadOnlyList<string>? genres, IReadOnlyList<YearRange>? ranges, IReadOnlyList<string>? formats,
            IReadOnlyList<string>? artists, IReadOnlyList<string>? albums, IReadOnlyList<string>? searches, bool any)
        {
            var tests = new List<bool?>
            {
                genres is { Count: > 0 } ? genres.Any(g => Is(t.Genre, g)) : null,
                ranges is { Count: > 0 } ? ranges.Any(r => r.Contains(years.GetValueOrDefault(t.AlbumId))) : null,
                formats is { Count: > 0 } ? formats.Any(f => Is(t.Format, f)) : null,
                artists is { Count: > 0 } ? artists.Any(a => Is(t.Artist, a)) : null,
                albums is { Count: > 0 } ? albums.Any(a => a == t.AlbumId || Is(t.Album, a)) : null,
                searches is { Count: > 0 } ? searches.Any(s => Words(t, s)) : null,
            };
            return any ? tests.Any(x => x == true) : tests.All(x => x != false);
        }

        var pool = Tracks.Where(t => Matches(t, filter.Genres, filter.Years, filter.Formats, filter.Artists, filter.Albums, filter.Searches, any: false)
                                     && (!filter.HiRes || t.HiRes) && (!filter.Favorites || Favorites.Contains(t.Id))
                                     && !Matches(t, filter.ExcludeGenres, filter.ExcludeYears, filter.ExcludeFormats, filter.ExcludeArtists,
                                         filter.ExcludeAlbums, filter.ExcludeSearches, any: true)).ToList();
        return new RadioPoolSize(pool.Count, pool.Select(t => t.Artist).Distinct().Count(), pool.Sum(t => t.DurationSeconds));
    }

    /// <summary>The library folders (Settings › Library).</summary>
    public List<FolderInfo> Folders { get; } = [];

    /// <summary>What the last scan couldn't use.</summary>
    public List<ScanIssue> Issues { get; } = [];

    /// <summary>Set: a scan reports these, then waits for it (or for its cancellation) before it ends.</summary>
    public TaskCompletionSource? ScanHold { get; set; }

    public IReadOnlyList<ScanProgress> ScanReports { get; set; } = [];

    public int Scans { get; private set; }

    public Task<IReadOnlyList<FolderInfo>> FoldersAsync(CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<FolderInfo>>(nameof(FoldersAsync), () => [.. Folders]);

    public Task<FolderAddResult> AddFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        Folders.Add(new FolderInfo(path, true, 0, DateTimeOffset.UnixEpoch, null));
        return Task.FromResult(new FolderAddResult("added", path, null, []));
    }

    public Task<FolderRemoveResult> RemoveFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        Folders.RemoveAll(f => f.Path == path);
        return Task.FromResult(new FolderRemoveResult(path, 0));
    }

    public async Task<ScanResult> ScanAsync(IProgress<ScanProgress>? progress, CancellationToken cancellationToken = default)
    {
        Scans++;
        foreach (var report in ScanReports)
        {
            progress?.Report(report);
        }

        if (ScanHold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        return new ScanResult();
    }

    public Task<IReadOnlyList<ScanIssue>> IssuesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ScanIssue>>([.. Issues]);

    /// <summary>Favorite track ids, newest first.</summary>
    public List<string> Favorites { get; } = [];

    /// <summary>Set: favorites fail as a busy library's do.</summary>
    public string? FavoritesFailure { get; set; }

    public Task<IReadOnlySet<string>> FavoriteIdsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(Favorites, StringComparer.Ordinal));

    public int FavoritesReads { get; private set; }

    public Task<FavoritesList> FavoritesAsync(CancellationToken cancellationToken = default)
    {
        FavoritesReads++;
        var tracks = Favorites.Select(id => Tracks.FirstOrDefault(t => t.Id == id)).ToList();
        return Task.FromResult(new FavoritesList([.. tracks.OfType<TrackSummary>()], tracks.Count(t => t is null)));
    }

    public Task SetFavoritesAsync(IReadOnlyList<string> trackIds, bool favorite, CancellationToken cancellationToken = default)
    {
        if (FavoritesFailure is { } failure)
        {
            return Task.FromException(new MusicSpinException(MusicSpinErrorCode.LibraryLocked, failure));
        }

        if (favorite)
        {
            // As the library: a track that already is a favorite keeps its place.
            Favorites.InsertRange(0, trackIds.Where(id => !Favorites.Contains(id)));
        }
        else
        {
            Favorites.RemoveAll(trackIds.Contains);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Covers from a function, counting requests per album and the leases not let go.</summary>
internal sealed class StubCovers(Func<string, Bitmap?>? cover = null, Func<string, Rgb?>? accent = null) : ICoverService
{
    private int _held;

    public ConcurrentDictionary<string, int> Requests { get; } = new(StringComparer.Ordinal);

    /// <summary>The pixels each request asked for, in order.</summary>
    public ConcurrentQueue<(string AlbumId, CoverSize Size, int Pixels)> Asked { get; } = new();

    /// <summary>Leases handed out and not let go yet.</summary>
    public int Held => Volatile.Read(ref _held);

    /// <summary>The leases not let go yet: whose cover, at which size.</summary>
    public ConcurrentDictionary<CoverLease, (string AlbumId, CoverSize Size)> Leases { get; } = new();

    /// <summary>The requested pixel width of each active lease.</summary>
    public ConcurrentDictionary<CoverLease, int> LeasePixels { get; } = new();

    /// <summary>An album's covers wait for its gate (a cover service waiting out a busy library).</summary>
    public ConcurrentDictionary<string, TaskCompletionSource<Bitmap?>> Gates { get; } = new(StringComparer.Ordinal);

    /// <summary>One size of an album's cover fails with this (a file that can't be read).</summary>
    public ConcurrentDictionary<(string AlbumId, CoverSize Size), Exception> Failures { get; } = new();

    /// <summary>One size of an album's cover waits for its gate (the other sizes don't).</summary>
    public ConcurrentDictionary<(string AlbumId, CoverSize Size), TaskCompletionSource<Bitmap?>> SizeGates { get; } = new();

    public Task<CoverLease?> CoverAsync(string albumId, CoverSize size, int pixels = 0)
    {
        Requests.AddOrUpdate(albumId, 1, (_, n) => n + 1);
        Asked.Enqueue((albumId, size, pixels));
        if (Failures.TryGetValue((albumId, size), out var failure))
        {
            return Task.FromException<CoverLease?>(failure);
        }

        if (SizeGates.TryGetValue((albumId, size), out var sizeGate))
        {
            return LeaseAsync(albumId, size, pixels, sizeGate.Task);
        }

        return LeaseAsync(albumId, size, pixels, Gates.TryGetValue(albumId, out var gate) ? gate.Task : Task.FromResult(cover?.Invoke(albumId)));
    }

    private async Task<CoverLease?> LeaseAsync(string albumId, CoverSize size, int pixels, Task<Bitmap?> read)
    {
        // On the caller's thread, so a gate opened on the UI thread leases before Gui.Settle() returns. The real service
        // may lease off the UI thread, which is safe (CoverLease.Dispose is atomic, Release locks, bitmaps are disposed
        // on the UI thread); the tests don't cover that.
        if (await read.ConfigureAwait(true) is not { } bitmap)
        {
            return null;
        }

        Interlocked.Increment(ref _held);
        CoverLease? lease = null;
        lease = new CoverLease(bitmap, () =>
        {
            Interlocked.Decrement(ref _held);
            Leases.TryRemove(lease!, out _);
            LeasePixels.TryRemove(lease!, out _);
        });
        Leases[lease] = (albumId, size);
        LeasePixels[lease] = pixels;
        return lease;
    }

    /// <summary>Set: accent extraction fails with this.</summary>
    public Exception? AccentFailure { get; set; }

    public Task<Rgb?> AccentAsync(string albumId)
        => AccentFailure is { } failure ? Task.FromException<Rgb?>(failure) : Task.FromResult(accent?.Invoke(albumId));

    public void Observe(string albumId, ICoverObserver observer)
    {
    }
}

/// <summary>Records what the view models ask of the appearance (no Application needed).</summary>
internal sealed class StubAppearance : IAppearance
{
    public AppTheme Theme { get; private set; }

    public MotionMode Motion { get; private set; }

    public Rgb? Accent { get; private set; }

    public void SetTheme(AppTheme theme) => Theme = theme;

    public void SetMotion(MotionMode motion) => Motion = motion;

    public void SetAccent(Rgb? color) => Accent = color;
}

/// <summary>A layer that only opens and closes (where a test needs Now Playing's or the queue's place).</summary>
internal sealed class StubLayerViewModel : LayerViewModel
{
    public override int Order => LayerOrder.NowPlaying;
}

/// <summary>The OS's folder picker, answering what the test says (null: the user cancelled).</summary>
internal sealed class StubFolderPicker : IFolderPicker
{
    public string? Answer { get; set; }

    public int Opened { get; private set; }

    public Task<string?> PickFolderAsync(string title)
    {
        Opened++;
        return Task.FromResult(Answer);
    }
}

/// <summary>The audio devices, as the test says; <see cref="Error"/> set: listing them fails with it.</summary>
internal sealed class StubAudioDevices : IAudioDevices
{
    public IReadOnlyList<string> Names { get; set; } = [];

    public MusicSpinException? Error { get; set; }

    public int Lists { get; private set; }

    public Task<IReadOnlyList<AudioDeviceInfo>> ListAsync()
    {
        Lists++;
        return Error is { } error ? Task.FromException<IReadOnlyList<AudioDeviceInfo>>(error)
            : Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(
                [.. Names.Select((name, i) => new AudioDeviceInfo(i.ToString(CultureInfo.InvariantCulture), name, i == 0, "stub", [], [], []))]);
    }
}
