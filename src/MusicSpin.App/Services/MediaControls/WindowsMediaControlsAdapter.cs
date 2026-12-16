using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;

namespace MusicSpin.App.Services.MediaControls;

/// <summary>
/// The Windows media controls (#34): the System Media Transport Controls (the volume flyout, the lock screen, the media
/// keys, Bluetooth headsets). The SMTC comes from a <c>Windows.Media.Playback.MediaPlayer</c> that never plays (its
/// own command handling off), the documented way for a desktop app to get one without handing over a window. Values
/// come from <see cref="WindowsSmtc"/>; this class executes all out-of-proc WinRT calls on a dedicated MTA worker
/// thread and coalesces bursts of updates so the UI thread never blocks on Shell/WinRT IPC or cover file I/O (#236).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMediaControlsAdapter : IMediaControlsAdapter
{
    private static readonly Guid IMediaPlayer2 = new("3c841218-2123-4fc5-9082-2f883f77bdf5");
    private static readonly Guid IMediaPlayer3 = new("ee0660da-031b-4feb-bd9b-92e0a0a8d299");
    private static readonly Guid IClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid ISmtc2 = new("ea98d2f6-7f3c-4af2-a586-72889808efb1");
    private static readonly Guid IMusicDisplayProperties2 = new("00368462-97d3-44b9-b00f-008afcefaf18");
    private static readonly Guid ITimelineProperties = new("5125316a-c3a2-475b-8507-93534dc88f15");
    private static readonly Guid IButtonPressedEventArgs = new("b7f47116-a56f-4dc8-9e11-92031f4a87c2");
    private static readonly Guid IPositionChangeRequestedEventArgs = new("b4493f88-eb28-4961-9c14-335e44f3e125");
    private static readonly Guid IRandomAccessStreamReferenceStatics = new("857309dc-3fbf-4e7d-986f-ef3b1a07a964");
    private static readonly Guid IRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");

    private static readonly TimeSpan DisposeJoinTimeout = TimeSpan.FromSeconds(2);

    /// <summary>TypedEventHandler&lt;SystemMediaTransportControls, SystemMediaTransportControlsButtonPressedEventArgs&gt;.</summary>
    internal static readonly Guid ButtonPressedHandler = new("0557e996-7b23-5bae-aa81-ea0d671143a4");

    /// <summary>TypedEventHandler&lt;SystemMediaTransportControls, PlaybackPositionChangeRequestedEventArgs&gt;.</summary>
    internal static readonly Guid PositionRequestedHandler = new("44e34f15-bdc0-50a7-ace4-39e91fb753f1");

    private readonly object _gate = new();
    private readonly AppLog _log;
    private readonly Thread _worker;

    // Accessed only on _worker after initialization (and safely published before initReady).
    private IntPtr _player;
    private IntPtr _smtc;
    private IntPtr _smtc2;
    private IntPtr _display;
    private IntPtr _music;
    private IntPtr _music2;
    private IntPtr _timeline;
    private IntPtr _buttonHandler;
    private IntPtr _positionHandler;
    private long _buttonToken;
    private long _positionToken;
    private WindowsSmtc.Fields? _applied;
    private string? _coverFile = "";
    private bool _enabled;

    // Guarded by _gate: coalesced pending work and immediate metadata for incoming WinRT callbacks.
    private string? _trackId;
    private long _endTicks;
    private MediaInfo? _pendingUpdate;
    private bool _pendingClear;
    private bool _hasPending;
    private TaskCompletionSource<(WindowsSmtc.Status Status, bool Enabled, string Title, string Album)>? _readBackRequest;
    private bool _disposed;
    private int _appliedCount;

    private WindowsMediaControlsAdapter(AppLog log)
    {
        _log = log;
        Exception? initError = null;
        using var initReady = new ManualResetEventSlim();
        _worker = new Thread(() => WorkerLoop(initReady, error => initError = error))
        {
            Name = "MusicSpin SMTC",
            IsBackground = true,
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
        initReady.Wait();
        if (initError is not null)
        {
            _worker.Join(DisposeJoinTimeout);
            ExceptionDispatchInfo.Capture(initError).Throw();
        }
    }

    public string Name => "Windows SMTC";

    public event EventHandler<MediaCommand>? CommandReceived;

    /// <summary>The handler objects registered with the SMTC (for the smoke test, which invokes them as Windows would).</summary>
    internal (IntPtr Button, IntPtr Position) Handlers => (_buttonHandler, _positionHandler);

    /// <summary>For tests: how many WinRT update batches actually reached the SMTC.</summary>
    internal int AppliedCount => Volatile.Read(ref _appliedCount);

    /// <summary>For tests: the managed thread id of the background WinRT worker.</summary>
    internal int WorkerThreadId => _worker.ManagedThreadId;

    /// <summary>Gets the SMTC. Throws (a COMException) where Windows has none, e.g. a Server edition without Media Foundation.</summary>
    public static WindowsMediaControlsAdapter Create(AppLog? log = null) => new(log ?? AppLog.None);

    public void Update(MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _trackId = info.TrackId;
            _endTicks = Math.Max(0, info.Duration.Ticks);
            _pendingUpdate = WindowsSmtc.Coalesce(_pendingUpdate, info);
            _pendingClear = false;
            _hasPending = true;
            Monitor.PulseAll(_gate);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _trackId = null;
            _endTicks = 0;
            _pendingUpdate = null;
            _pendingClear = true;
            _hasPending = true;
            Monitor.PulseAll(_gate);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingUpdate = null;
            _pendingClear = false;
            _hasPending = false;
            _readBackRequest?.TrySetCanceled();
            _readBackRequest = null;
            Monitor.PulseAll(_gate);
        }

        if (Environment.CurrentManagedThreadId != _worker.ManagedThreadId)
        {
            _worker.Join(DisposeJoinTimeout);
        }
    }

    /// <summary>What the SMTC shows now (for the smoke test): drains pending updates on the worker, then reads back status, enabled, title and album.</summary>
    internal (WindowsSmtc.Status Status, bool Enabled, string Title, string Album) ReadBack()
    {
        var request = new TaskCompletionSource<(WindowsSmtc.Status, bool, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _readBackRequest = request;
            Monitor.PulseAll(_gate);
        }

        return request.Task.GetAwaiter().GetResult();
    }

    private void WorkerLoop(ManualResetEventSlim initReady, Action<Exception> setInitError)
    {
        var initialized = false;
        try
        {
            initialized = WinRT.InitializeMta();
            InitializeWinRt();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReleaseWinRt(removeHandlers: false);
            if (initialized)
            {
                WinRT.UninitializeThread();
            }

            setInitError(ex);
            initReady.Set();
            return;
        }

        initReady.Set();
        try
        {
            while (true)
            {
                MediaInfo? update = null;
                var clear = false;
                TaskCompletionSource<(WindowsSmtc.Status, bool, string, string)>? readBack = null;

                lock (_gate)
                {
                    while (!_hasPending && !_disposed && _readBackRequest is null)
                    {
                        Monitor.Wait(_gate);
                    }

                    if (_disposed)
                    {
                        break;
                    }

                    if (_hasPending)
                    {
                        update = _pendingUpdate;
                        clear = _pendingClear;
                        _pendingUpdate = null;
                        _pendingClear = false;
                        _hasPending = false;
                    }
                    else if (_readBackRequest is not null)
                    {
                        readBack = _readBackRequest;
                        _readBackRequest = null;
                    }
                }

                if (clear)
                {
                    RunSafe(ClearCore, "clear");
                }
                else if (update is not null)
                {
                    RunSafe(() => ApplyUpdate(update), "update");
                }
                else if (readBack is not null)
                {
                    try
                    {
                        readBack.TrySetResult(ReadBackCore());
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        readBack.TrySetException(ex);
                    }
                }
            }
        }
        finally
        {
            ReleaseWinRt(removeHandlers: true);
            if (initialized)
            {
                WinRT.UninitializeThread();
            }
        }
    }

    private void InitializeWinRt()
    {
        _player = WinRT.Activate("Windows.Media.Playback.MediaPlayer");
        var player3 = WinRT.As(_player, IMediaPlayer3);
        var commands = WinRT.GetObject(player3, 17); // CommandManager
        WinRT.SetBool(commands, 7, false); // IsEnabled: we handle the buttons, the MediaPlayer doesn't
        WinRT.Release(ref commands);
        WinRT.Release(ref player3);

        var player2 = WinRT.As(_player, IMediaPlayer2);
        _smtc = WinRT.GetObject(player2, 6);
        WinRT.Release(ref player2);
        _smtc2 = WinRT.As(_smtc, ISmtc2);
        _display = WinRT.GetObject(_smtc, 8);
        WinRT.SetInt32(_display, 7, 1); // Type = Music
        _music = WinRT.GetObject(_display, 12);
        _music2 = WinRT.As(_music, IMusicDisplayProperties2);
        _timeline = WinRT.Activate("Windows.Media.SystemMediaTransportControlsTimelineProperties");
        var timeline = WinRT.As(_timeline, ITimelineProperties);
        WinRT.Release(ref _timeline);
        _timeline = timeline;

        _buttonHandler = WinRTHandler.Create(ButtonPressedHandler, OnButton);
        _positionHandler = WinRTHandler.Create(PositionRequestedHandler, OnPositionRequested);
        _buttonToken = WinRT.AddHandler(_smtc, 32, _buttonHandler);
        _positionToken = WinRT.AddHandler(_smtc2, 13, _positionHandler);
    }

    private void ReleaseWinRt(bool removeHandlers)
    {
        try
        {
            if (removeHandlers)
            {
                if (_smtc != IntPtr.Zero && _buttonToken != 0)
                {
                    WinRT.RemoveHandler(_smtc, 33, _buttonToken);
                    _buttonToken = 0;
                }

                if (_smtc2 != IntPtr.Zero && _positionToken != 0)
                {
                    WinRT.RemoveHandler(_smtc2, 14, _positionToken);
                    _positionToken = 0;
                }

                if (_smtc != IntPtr.Zero && _display != IntPtr.Zero)
                {
                    ClearCore();
                }
            }

            if (_player != IntPtr.Zero)
            {
                var closable = WinRT.As(_player, IClosable);
                WinRT.Call(closable, 6);
                WinRT.Release(ref closable);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write($"Windows SMTC cleanup failed ({ex.Message}).", ex);
        }
        finally
        {
            WinRT.Release(ref _buttonHandler);
            WinRT.Release(ref _positionHandler);
            WinRT.Release(ref _timeline);
            WinRT.Release(ref _music2);
            WinRT.Release(ref _music);
            WinRT.Release(ref _display);
            WinRT.Release(ref _smtc2);
            WinRT.Release(ref _smtc);
            WinRT.Release(ref _player);
        }
    }

    private void ApplyUpdate(MediaInfo info)
    {
        var fields = WindowsSmtc.Describe(info);
        var parts = WindowsSmtc.Diff(_applied, fields, info.Seeked);
        if (_enabled && parts == WindowsSmtc.UpdateParts.None)
        {
            return;
        }

        if (!_enabled)
        {
            WinRT.SetBool(_smtc, 11, true); // IsEnabled
            foreach (var slot in new[] { 13, 15, 17, 25, 27 }) // IsPlay/Stop/Pause/Previous/NextEnabled
            {
                WinRT.SetBool(_smtc, slot, true);
            }

            _enabled = true;
            parts = WindowsSmtc.UpdateParts.All;
        }

        if ((parts & WindowsSmtc.UpdateParts.Status) != 0)
        {
            WinRT.SetInt32(_smtc, 7, (int)fields.Status);
        }

        if ((parts & WindowsSmtc.UpdateParts.Display) != 0)
        {
            WinRT.SetInt32(_display, 7, 1);
            WinRT.SetString(_music, 7, fields.Title);
            WinRT.SetString(_music, 11, fields.Artist);
            WinRT.SetString(_music2, 7, fields.Album);
            if ((parts & WindowsSmtc.UpdateParts.Thumbnail) != 0 || fields.CoverFile != _coverFile)
            {
                SetThumbnail(fields.CoverFile);
            }

            WinRT.Call(_display, 17); // Update
        }

        if ((parts & WindowsSmtc.UpdateParts.Timeline) != 0)
        {
            WinRT.SetInt64(_timeline, 7, 0); // StartTime
            WinRT.SetInt64(_timeline, 9, fields.EndTicks); // EndTime
            WinRT.SetInt64(_timeline, 11, 0); // MinSeekTime
            WinRT.SetInt64(_timeline, 13, fields.EndTicks); // MaxSeekTime
            WinRT.SetInt64(_timeline, 15, fields.PositionTicks); // Position
            WinRT.SetObject(_smtc2, 12, _timeline); // UpdateTimelineProperties
        }

        _applied = fields;
        Interlocked.Increment(ref _appliedCount);
    }

    private (WindowsSmtc.Status Status, bool Enabled, string Title, string Album) ReadBackCore()
        => ((WindowsSmtc.Status)WinRT.GetInt32(_smtc, 6), WinRT.GetBool(_smtc, 10), WinRT.GetString(_music, 6), WinRT.GetString(_music2, 6));

    private void RunSafe(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write($"Windows SMTC {what} failed ({ex.Message}).", ex);
        }
    }

    private void ClearCore()
    {
        _applied = null;
        WinRT.SetInt32(_smtc, 7, (int)WindowsSmtc.Status.Closed);
        WinRT.Call(_display, 16); // ClearAll
        WinRT.Call(_display, 17); // Update
        _coverFile = "";
        WinRT.SetBool(_smtc, 11, false); // IsEnabled: gone from the flyout
        _enabled = false;
    }

    private void SetThumbnail(string? coverFile)
    {
        _coverFile = coverFile;
        if (coverFile is null)
        {
            WinRT.SetObject(_display, 11, IntPtr.Zero);
            return;
        }

        IntPtr stream = IntPtr.Zero, statics = IntPtr.Zero, reference = IntPtr.Zero;
        try
        {
            stream = WinRT.FileStream(coverFile, IRandomAccessStream);
            statics = WinRT.Factory("Windows.Storage.Streams.RandomAccessStreamReference", IRandomAccessStreamReferenceStatics);
            reference = WinRT.Create(statics, 8, stream); // CreateFromStream
            WinRT.SetObject(_display, 11, reference); // Thumbnail
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            WinRT.SetObject(_display, 11, IntPtr.Zero); // an unreadable cover: no thumbnail, the rest still shows
        }
        finally
        {
            WinRT.Release(ref reference);
            WinRT.Release(ref statics);
            WinRT.Release(ref stream);
        }
    }

    private void OnButton(IntPtr args)
    {
        var buttonArgs = WinRT.As(args, IButtonPressedEventArgs);
        int button;
        try
        {
            button = WinRT.GetInt32(buttonArgs, 6);
        }
        finally
        {
            WinRT.Release(ref buttonArgs);
        }

        if (WindowsSmtc.CommandFor(button) is { } command)
        {
            CommandReceived?.Invoke(this, command);
        }
    }

    private void OnPositionRequested(IntPtr args)
    {
        var positionArgs = WinRT.As(args, IPositionChangeRequestedEventArgs);
        long ticks;
        try
        {
            ticks = WinRT.GetInt64(positionArgs, 6);
        }
        finally
        {
            WinRT.Release(ref positionArgs);
        }

        string? trackId;
        long end;
        lock (_gate)
        {
            (trackId, end) = (_trackId, _endTicks);
        }

        if (WindowsSmtc.PositionRequest(ticks, trackId, end) is { } command)
        {
            CommandReceived?.Invoke(this, command);
        }
    }
}
