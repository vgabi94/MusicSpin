using System.ComponentModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicSpin.App.Services;
using MusicSpin.Core;
using MusicSpin.Core.Library;
using MusicSpin.Core.Playback;
#if PERF_MARKERS
using MusicSpin.Core.Diagnostics;
#endif

namespace MusicSpin.App.ViewModels;

/// <summary>
/// An album's cover at one size, and its colour, each read on first use (only shown items ask). The cover is held
/// (<see cref="CoverLease"/>) while something watches the art, a binding of a shown item: when the last one lets go, so
/// does the art, and <see cref="ICoverService"/> keeps the cover a while for scrolling back; it is asked for again when
/// next shown. A view model holding thousands of albums so pins none of their pixels. When the service finds the album's
/// cover changed (a rescan), both are read again; the old ones show until the new ones arrive.
/// </summary>
public sealed class AlbumArt(string albumId, CoverSize size, ICoverService covers) : INotifyPropertyChanged, ICoverObserver
{
    private PropertyChangedEventHandler? _changed;
    private int _watchers;
    private CoverLease? _lease;
    private bool _requested;
    private bool _accentRequested;
    private bool _observing;
    private int _coverReads; // the latest read wins: an older one finishing later doesn't overwrite it
    private int _accentReads;

    /// <summary>
    /// Raised as the cover or colour arrives. Its handlers are the art's watchers: the cover is let go when the last one
    /// is removed.
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged
    {
        add
        {
            _changed += value;
            if (value is not null)
            {
                _watchers++;
            }
        }

        remove
        {
            var before = _changed;
            _changed -= value;
            if (!ReferenceEquals(before, _changed) && --_watchers == 0)
            {
                LetGo();
            }
        }
    }

    public Bitmap? Cover
    {
        get
        {
            if (!_requested)
            {
                _requested = true;
                Observe();
                _ = LoadAsync();
            }

            return _lease?.Bitmap;
        }
    }

    /// <summary>
    /// The pixels across the cover shows at, at most (0: as cached): it is decoded no larger. One that needs another
    /// decoding reads it again, when asked for already.
    /// </summary>
    public int Pixels
    {
        get;
        set
        {
            var redecode = CoverService.Width(size, value) != CoverService.Width(size, field);
            field = value;
            if (redecode && _requested)
            {
                _ = LoadAsync();
            }
        }
    }

    /// <summary>The album's colour (a shelf sleeve's spine); null without a cover.</summary>
    public Color? Accent
    {
        get
        {
            if (!_accentRequested)
            {
                _accentRequested = true;
                Observe();
                _ = LoadAccentAsync();
            }

            return field;
        }

        private set
        {
            if (field != value)
            {
                field = value;
                _changed?.Invoke(this, new PropertyChangedEventArgs(nameof(Accent)));
            }
        }
    }

    /// <summary>
    /// The cover held now, without asking for it: for code, not bindings (a drag's ghost copies what its item shows). A
    /// read of <see cref="Cover"/> asks for it, and only a watcher letting go lets go of it.
    /// </summary>
    public Bitmap? Loaded => _lease?.Bitmap;

    /// <summary>Holding its cover now (tests: only while watched).</summary>
    internal bool IsHolding => _lease is not null;

    void ICoverObserver.CoverChanged()
    {
        if (_requested)
        {
            _ = LoadAsync();
        }

        if (_accentRequested)
        {
            _ = LoadAccentAsync();
        }
    }

    private void Observe()
    {
        if (!_observing && albumId.Length > 0)
        {
            _observing = true;
            covers.Observe(albumId, this);
        }
    }

    private async Task LoadAsync()
    {
        if (albumId.Length == 0)
        {
            return; // a plain file: no album, the placeholder stays
        }

        var read = ++_coverReads;
        CoverLease? lease;
        try
        {
            lease = await covers.CoverAsync(albumId, size, Pixels).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is MusicSpinException or IOException or UnauthorizedAccessException)
        {
            return; // no cover: the placeholder (or the one before) stays
        }

        if (read != _coverReads)
        {
            lease?.Dispose(); // a later read's, or let go meanwhile
            return;
        }

        var old = _lease;
        _lease = lease;
        if (!ReferenceEquals(lease?.Bitmap, old?.Bitmap))
        {
            _changed?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
        }

        old?.Dispose(); // after the new one shows
    }

    /// <summary>Nothing watches any more: the cover is let go, and read again when next asked for.</summary>
    private void LetGo()
    {
        _requested = false;
        _coverReads++; // one on its way is let go as it comes
        var old = _lease;
        _lease = null;
        old?.Dispose();
    }

    private async Task LoadAccentAsync()
    {
        var read = ++_accentReads;
        try
        {
            var accent = await covers.AccentAsync(albumId).ConfigureAwait(true);
            if (read == _accentReads)
            {
                Accent = accent is { } c ? Color.FromRgb(c.R, c.G, c.B) : null;
            }
        }
        catch (Exception ex) when (ex is MusicSpinException or IOException or UnauthorizedAccessException)
        {
            // no colour: the plain spine stays
        }
    }
}

/// <summary>One album: its text, its cover and whether it is the album playing.</summary>
public sealed partial class AlbumItemViewModel(AlbumSummary album, AlbumArt art) : ObservableObject
{
    public AlbumSummary Album { get; } = album;

    public AlbumArt Art { get; } = art;

    public string Title => Album.Title;

    public string Artist => Album.Artist;

    public string Genre => LibraryOrder.GenreOf(Album.Genre);

    /// <summary>"Halvard Eik · 2024" (mockup: .card .a).</summary>
    public string ArtistAndYear => Join(Album.Artist, Year);

    /// <summary>"Ana Cruz Quintet · 2017 · FLAC 24/96" (mockup: .talbum .sub).</summary>
    public string Details => Join(Album.Artist, Year, Join(Album.Format, Album.Resolution, separator: " "));

    public bool HiRes => Album.HiRes;

    /// <summary>"Copper Sun — Delta Ruth": a shelf sleeve's name for screen readers (its title isn't readable sideways).</summary>
    public string Name => $"{Album.Title} — {Album.Artist}";

    /// <summary>The album loaded in the player, playing or paused (mockup: .card.playing): its record is out.</summary>
    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    /// <summary>The loaded album is playing, so its Play button shows pause.</summary>
    [ObservableProperty]
    public partial bool ShowsPause { get; set; }

    /// <summary>
    /// The angle of this album's record: the shared spin clock's while it is loaded and the shelf shows it, otherwise 0.
    /// A card's record stays still (#149): the player bar and Now Playing already turn one, and a record turning under a
    /// card's cover had its cover and the cards around it drawn again every frame.
    /// </summary>
    [ObservableProperty]
    public partial double DiscAngle { get; set; }

    [ObservableProperty]
    public partial double DiscSpinRpm { get; set; }

    [ObservableProperty]
    public partial double DiscTargetRpm { get; set; }

    private string? Year => Album.Year?.ToString(CultureInfo.InvariantCulture);

    private static string Join(string? a, string? b, string? c = null, string separator = " · ")
        => string.Join(separator, new[] { a, b, c }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>
/// A group's header (mockup: .group-h): "AMBIENT · 2", or "JAZZ · 12 tracks", and for an artist or a genre its Play and
/// Radio (<see cref="Actions"/>).
/// </summary>
public sealed class GroupHeaderViewModel(string key, int count, string unit, bool isFirst, GroupActionsViewModel? actions = null)
{
    public string Key { get; } = key;

    public string Text { get; } = string.Create(CultureInfo.CurrentCulture, $"{key} · {count:N0}{unit}");

    /// <summary>The first group has no space above it (mockup: .group + .group).</summary>
    public bool IsFirst { get; } = isFirst;

    /// <summary>Play and Radio after the name (an artist's or a genre's group); null for others.</summary>
    public GroupActionsViewModel? Actions { get; } = actions;
}

/// <summary>One row of cards: the grid is a list of rows, so it can be virtualized.</summary>
public sealed class AlbumCardRowViewModel(IReadOnlyList<AlbumItemViewModel> albums, int columns, bool isFirst)
{
    public IReadOnlyList<AlbumItemViewModel> Albums { get; } = albums;

    public int Columns { get; } = columns;

    /// <summary>The group's first row sits right under its header (mockup: .grid gap).</summary>
    public bool IsFirst { get; } = isFirst;
}

/// <summary>One board of the shelf and the sleeves standing on it (mockup: .shelf-row + .board).</summary>
public sealed class ShelfBoardViewModel(IReadOnlyList<AlbumItemViewModel> albums, bool isFirst, bool isLast)
{
    public IReadOnlyList<AlbumItemViewModel> Albums { get; } = albums;

    /// <summary>The group's first board sits right under its header; later ones stand a little below the board above.</summary>
    public bool IsFirst { get; } = isFirst;

    /// <summary>The group's last board: the next group starts further down (mockup: .shelf margin-bottom).</summary>
    public bool IsLast { get; } = isLast;
}

/// <summary>
/// Albums: the library's albums, sorted, grouped and filtered by the search box, as Cards or a Shelf. A card or a
/// sleeve plays its album; the playing album's opens Now Playing; a card's Play button plays or pauses that album.
/// </summary>
public sealed partial class AlbumsPageViewModel : PageViewModel
{
    private readonly ILibraryService _library;
    private readonly ICoverService _covers;
    private readonly PlayerViewModel _player;
    private readonly RadioViewModel _radio;
    private readonly SpinClock _clock;
    private readonly LayerViewModel _nowPlaying;
    private readonly TurntableSceneViewModel _scene;
    private readonly MenuViewModel _menu;
    private readonly Notices _notices;
    private readonly TimeProvider _time;
    private List<AlbumItemViewModel> _all = [];
    private IReadOnlyList<GroupActionsViewModel> _groupActions = [];
    private bool _loaded;
    private AlbumItemViewModel? _playing;

    /// <summary>The app's clock: a shelf sleeve's hover intent (#147) is timed on it.</summary>
    public TimeProvider Time => _time;

    public AlbumsPageViewModel(ILibraryService library, ICoverService covers, PlayerViewModel player, RadioViewModel radio, SpinClock clock,
        LayerViewModel nowPlaying, TurntableSceneViewModel scene, MenuViewModel menu, Notices notices,
        SettingsViewModel settings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(radio);
        ArgumentNullException.ThrowIfNull(clock);
        _library = library;
        _covers = covers;
        _player = player;
        _radio = radio;
        _clock = clock;
        _nowPlaying = nowPlaying;
        _scene = scene;
        _menu = menu;
        _notices = notices;
        _time = time;
        Settings = settings;
        ViewChoice = Views[0];
        _clock.PropertyChanged += (_, e) =>
        {
            if (_playing is not { } playing)
            {
                return;
            }

            if (e.PropertyName == nameof(SpinClock.Angle))
            {
                playing.DiscAngle = ShownDiscAngle(); // unchanged at 0 off the shelf: nothing raised
            }
            else if (e.PropertyName == nameof(SpinClock.CurrentRpm))
            {
                playing.DiscSpinRpm = ShownDiscSpinRpm();
            }
            else if (e.PropertyName == nameof(SpinClock.Rpm))
            {
                playing.DiscTargetRpm = ShownDiscTargetRpm();
            }
        };
        _player.PropertyChanged += OnPlayerChanged;
        _radio.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RadioViewModel.OnAir) or nameof(RadioViewModel.IsOnAir))
            {
                foreach (var actions in _groupActions)
                {
                    actions.Refresh();
                }
            }
        };
    }

    public override string Title => "Albums";

    /// <summary>Settings › Shelf: the sleeves' tilt and depth.</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>The view switch: Cards and Shelf (mockup: #viewSeg).</summary>
    public IReadOnlyList<Choice<AlbumsView>> Views { get; } = [new("Cards", AlbumsView.Cards), new("Shelf", AlbumsView.Shelf)];

    /// <summary>The choice that shows <paramref name="view"/>.</summary>
    internal Choice<AlbumsView> ChoiceOf(AlbumsView view) => Views.Single(v => v.Value == view);

    public Choice<AlbumsView> ViewChoice
    {
        get;
        set
        {
            if (value is not null && SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(IsShelf));
                OnViewChoiceChanged();
            }
        }
    }

    public bool IsShelf => ViewChoice.Value == AlbumsView.Shelf;

    [ObservableProperty]
    public partial LibrarySort Sort { get; set; } = LibrarySort.Artist;

    [ObservableProperty]
    public partial AlbumGrouping Grouping { get; set; } = AlbumGrouping.Genre;

    /// <summary>How many cards fit across (the view reports it from its width); the rows follow it.</summary>
    [ObservableProperty]
    public partial int Columns { get; set; } = 1;

    /// <summary>How many sleeves a shelf board holds (the view reports it from its width and the tilt); the boards follow it.</summary>
    [ObservableProperty]
    public partial int PerBoard { get; set; } = 1;

    /// <summary>
    /// The most pixels across the page has shown a cover at (the view reports it from its layout and the screen's
    /// scaling): covers are decoded no larger. It only grows, so a smaller window doesn't decode them all again.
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

            field = value;
            foreach (var album in _all)
            {
                album.Art.Pixels = value;
            }
        }
    }

    /// <summary>The albums shown, in order.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AlbumItemViewModel> Albums { get; private set; } = [];

    /// <summary>
    /// What Cards and Shelf show: <see cref="GroupHeaderViewModel"/>s, and <see cref="AlbumCardRowViewModel"/>s or
    /// <see cref="ShelfBoardViewModel"/>s.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<object> Rows { get; private set; } = [];

    /// <summary>The groups shown (empty when ungrouped).</summary>
    public IReadOnlyList<string> GroupNames { get; private set; } = [];

    /// <summary>
    /// Reads the albums again. A read that brings back the albums shown (the library changed elsewhere: a playlist, a
    /// favorite) leaves the page as it is: laying it out again would replace every card under the pointer, and a click
    /// pressed on the old card and released on the new one would be lost (a right-click would open no menu).
    /// </summary>
    public override async Task LoadAsync()
    {
#if PERF_MARKERS
        using var span = Perf.Begin(Perf.PageLoad);
        span.Tag("page", Perf.PageAlbums);
#endif
        var albums = await _library.AlbumsAsync().ConfigureAwait(true);
        var all = AlbumItems.Reuse(albums, _all, a => new AlbumItemViewModel(a, new AlbumArt(a.Id, CoverSize.Medium, _covers) { Pixels = CoverPixels }));
        var same = _loaded && all.SequenceEqual(_all);
        _all = all;
        _loaded = true;
        MarkPlaying();
        if (!same)
        {
            Filter();
        }
#if PERF_MARKERS
        span.Tag("albums", _all.Count);
        span.Tag("rebuilt", same ? 0 : 1);
#endif
    }

    [RelayCommand]
    private void OpenSortMenu() => _menu.Show(Enum.GetValues<LibrarySort>().Select(s => MenuEntryViewModel.Of(s.ToString(), () => Sort = s, s == Sort)));

    [RelayCommand]
    private void OpenGroupMenu()
        => _menu.Show(Enum.GetValues<AlbumGrouping>().Select(g => MenuEntryViewModel.Of(g.ToString(), () => Grouping = g, g == Grouping)));

    /// <summary>A click on a card or a sleeve: plays the album from its first track; the album playing opens Now Playing instead.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenAlbum(AlbumItemViewModel album)
    {
        ArgumentNullException.ThrowIfNull(album);
        if (album.IsPlaying && _player.IsPlaying)
        {
            _nowPlaying.Open();
            return Task.CompletedTask;
        }

        return PlayAsync(album);
    }

    /// <summary>The card's Play button: plays or pauses the loaded album; another album starts from its first track.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task TogglePlayAlbum(AlbumItemViewModel album)
    {
        ArgumentNullException.ThrowIfNull(album);
        return album.IsPlaying ? _player.TogglePlayCommand.ExecuteAsync(null) : PlayAsync(album);
    }

    /// <summary>The album from its first track, its record carried onto the turntable (the scene).</summary>
    private Task PlayAsync(AlbumItemViewModel album) => _scene.PlayAlbumAsync(album.Album.Id);

    private void OnViewChoiceChanged()
    {
        if (_playing is { } playing)
        {
            SyncPlayingDisc(playing);
        }

        LayOut();
    }

    partial void OnSortChanged(LibrarySort value) => Filter();

    partial void OnGroupingChanged(AlbumGrouping value) => Filter();

    partial void OnColumnsChanged(int value)
    {
        if (ViewChoice.Value == AlbumsView.Cards)
        {
            LayOut();
        }
    }

    partial void OnPerBoardChanged(int value)
    {
        if (IsShelf)
        {
            LayOut();
        }
    }

    protected override void Filter()
    {
#if PERF_MARKERS
        using var span = Perf.Begin(Perf.PageLayout);
        span.Tag("page", Perf.PageAlbums);
#endif
        Albums = [.. _all.Where(a => Matches(a.Title, a.Artist, a.Album.Genre, a.Album.Year?.ToString(CultureInfo.InvariantCulture)))
            .OrderBy(a => a.Album, LibraryOrder.Albums(Sort))];
        CountText = Count(Albums.Count);
        IsLibraryEmpty = _all.Count == 0;
        EmptyText = _all.Count == 0 ? NoMusic
            : Albums.Count == 0 ? $"Nothing matches “{SearchText.Trim()}”." : null;
        LayOut();
#if PERF_MARKERS
        span.Tag("shown", Albums.Count);
        span.Tag("rows", Rows.Count);
#endif
    }

    private void LayOut()
    {
        var groups = Grouping switch
        {
            AlbumGrouping.Artist => LibraryOrder.GroupBy(Albums, a => a.Artist),
            AlbumGrouping.Genre => LibraryOrder.GroupBy(Albums, a => a.Genre),
            _ => [new Group<AlbumItemViewModel>(string.Empty, Albums)],
        };
        GroupNames = Grouping == AlbumGrouping.None ? [] : [.. groups.Select(g => g.Key)];
        var actions = groups.ToDictionary(g => g, ActionsFor);
        _groupActions = [.. actions.Values.OfType<GroupActionsViewModel>()];
        var rows = new List<object>();
        foreach (var group in groups)
        {
            if (Grouping != AlbumGrouping.None)
            {
                rows.Add(new GroupHeaderViewModel(group.Key, group.Items.Count, string.Empty, rows.Count == 0, actions[group]));
            }

            if (IsShelf)
            {
                var boards = group.Items.Chunk(Math.Max(1, PerBoard)).ToList();
                rows.AddRange(boards.Select((sleeves, i) => new ShelfBoardViewModel(sleeves, i == 0, i == boards.Count - 1)));
            }
            else
            {
                var columns = Math.Max(1, Columns);
                rows.AddRange(group.Items.Chunk(columns).Select((cards, i) => new AlbumCardRowViewModel(cards, columns, i == 0)));
            }
        }

        Rows = rows;
    }

    /// <summary>
    /// An artist's or a genre's Play and Radio: Play queues the group's albums as shown, each whole, in one read.
    /// </summary>
    private GroupActionsViewModel? ActionsFor(Group<AlbumItemViewModel> group)
    {
        if (Grouping == AlbumGrouping.None)
        {
            return null;
        }

        IReadOnlyList<string> albumIds = [.. group.Items.Select(a => a.Album.Id)];
        return new GroupActionsViewModel(Grouping == AlbumGrouping.Artist ? RadioTagKind.Artist : RadioTagKind.Genre, group.Key,
            () => _library.AlbumsTracksAsync(albumIds), _player, _radio, _notices);
    }

    protected override void MarkPlaying()
    {
        if (_playing is { } old)
        {
            old.IsPlaying = old.ShowsPause = false;
            old.DiscAngle = 0;
            old.DiscSpinRpm = 0;
            old.DiscTargetRpm = 0;
        }

        _playing = PlayingAlbumId is { } id ? _all.FirstOrDefault(a => a.Album.Id == id) : null;
        if (_playing is { } now)
        {
            now.IsPlaying = true;
            now.ShowsPause = _player.IsPlaying;
            SyncPlayingDisc(now);
        }
    }

    private void SyncPlayingDisc(AlbumItemViewModel playing)
    {
        playing.DiscAngle = ShownDiscAngle();
        playing.DiscSpinRpm = ShownDiscSpinRpm();
        playing.DiscTargetRpm = ShownDiscTargetRpm();
    }

    /// <summary>The loaded album's record angle: turning with the clock on the shelf only (<see cref="AlbumItemViewModel.DiscAngle"/>).</summary>
    private double ShownDiscAngle() => IsShelf ? _clock.Angle : 0;

    private double ShownDiscSpinRpm() => IsShelf ? _clock.CurrentRpm : 0;

    private double ShownDiscTargetRpm() => IsShelf ? _clock.Rpm : 0;

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsPlaying) && _playing is { } playing)
        {
            playing.ShowsPause = _player.IsPlaying;
        }
    }
}
