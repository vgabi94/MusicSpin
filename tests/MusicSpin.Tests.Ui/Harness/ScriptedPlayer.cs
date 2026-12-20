using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MusicSpin.App.Services;
using MusicSpin.Core;
using MusicSpin.Core.Equalization;
using MusicSpin.Core.Hosting;
using MusicSpin.Core.Library;
using MusicSpin.Core.Playback;
using MusicSpin.Core.Remote;

namespace MusicSpin.Tests.Ui.Harness;

/// <summary>
/// A fake background player on the real transport, scripted by the test: it answers <c>status</c> (and every command)
/// with <see cref="Status"/>, records every request, pushes events on demand and fails commands on request. It lets the
/// tests count polls, check what the app sends, and stop or restart the "player" at an exact moment.
/// </summary>
internal sealed class ScriptedPlayer(DataDirectory data) : IPlayerConnector, IAsyncDisposable
{
    private readonly Lock _stateGate = new();
    private readonly ConcurrentDictionary<Connection, byte> _connections = new();
    private readonly ConcurrentDictionary<string, (int ExitCode, string Message)> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _holds = new(StringComparer.Ordinal);
    private PlayerStatus _status = Idle;
    private IReadOnlyList<QueueEntry> _queue = [];
    private int _appStarts;
    private CancellationTokenSource? _stop;

    public static PlayerStatus Idle { get; } = new(PlayerState.Stopped, 0, 0, 1f, null, null, 0, null, null, false, null, null);

    public PlayerEndpoint Endpoint { get; } = PlayerEndpoint.For(data);

    /// <summary>What <c>status</c> and the commands answer.</summary>
    public PlayerStatus Status
    {
        get { lock (_stateGate) return _status; }
        set { lock (_stateGate) _status = value; }
    }

    /// <summary>What <c>queue</c> answers a page of (see <see cref="SetQueue"/>).</summary>
    public IReadOnlyList<QueueEntry> Queue
    {
        get { lock (_stateGate) return _queue; }
        set { lock (_stateGate) _queue = value; }
    }

    /// <summary>Every request received, in order: (command, the whole request).</summary>
    public ConcurrentQueue<(string Cmd, JsonElement Request)> Requests { get; } = new();

    public bool IsRunning => Volatile.Read(ref _stop) is not null;

    /// <summary>How many times the app started this player.</summary>
    public int AppStarts => Volatile.Read(ref _appStarts);

    public bool AllowStart { get; set; } = true;

    /// <summary>
    /// Seeks, volume changes, mutes and the equalizer update <see cref="Status"/> before the answer, as a real player's would, queue.add and
    /// queue.move edit <see cref="Queue"/>, queue.set and queue.play replace it (ending radio; queue.play's keep-the-queue jump is the player's, tested against the real one in PlayFromListTests), and radio puts the station on air.
    /// </summary>
    public bool FollowsCommands { get; set; }

    /// <summary>Open subscriptions (the app's event stream).</summary>
    public int Subscribers => _connections.Keys.Count(c => c.Subscribed);

    public int Count(string cmd) => Requests.Count(r => r.Cmd == cmd);

    public IReadOnlyList<JsonElement> Sent(string cmd) => [.. Requests.Where(r => r.Cmd == cmd).Select(r => r.Request)];

    /// <summary>Makes <paramref name="cmd"/> fail with the player's error for <paramref name="exitCode"/>.</summary>
    public void Fail(string cmd, int exitCode, string message) => _failures[cmd] = (exitCode, message);

    /// <summary>Undoes <see cref="Fail"/>: <paramref name="cmd"/> is answered again.</summary>
    public void Succeed(string cmd) => _failures.TryRemove(cmd, out _);

    /// <summary>
    /// Holds the answers to <paramref name="cmd"/> until the returned source is completed. Each answer is the status as
    /// it was when the request came in, as a real player's in-flight reply would be; a <see cref="Fail"/>ed command's
    /// error is held the same way.
    /// </summary>
    public TaskCompletionSource Hold(string cmd)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holds[cmd] = gate;
        return gate;
    }

    /// <summary>The equalizer's part of a status, as the player reports <paramref name="eq"/> (at 48 kHz).</summary>
    public static EqualizerStatus EqualizerOf(GraphicEqualizer eq)
    {
        var settings = eq.Settings;
        return new EqualizerStatus(
            settings.Enabled, settings.Preset, settings.PreampDb, Math.Round(eq.HeadroomDb(), 2), EqualizerSettings.Bands,
            [.. settings.BandGains], [.. eq.Presets.Select(p => p.Name)], eq.UserPresets.ToDictionary(p => p.Name, p => p.Gains));
    }

    /// <summary>A playing status for <paramref name="title"/> at <paramref name="position"/> seconds.</summary>
    public static PlayerStatus Playing(string title, double position = 0, double duration = 300, string? trackId = null, PlayerState state = PlayerState.Playing)
        => Idle with
        {
            State = state,
            PositionSeconds = position,
            DurationSeconds = duration,
            QueueIndex = 0,
            QueueLength = 1,
            Item = new QueueItem("/music/" + title + ".flac", title, "Artist", "Album", DurationSeconds: duration, TrackId: trackId),
        };

    /// <summary>
    /// A queue of <paramref name="titles"/> with <paramref name="current"/> playing and the <paramref name="upNext"/> entries
    /// after it up next; <see cref="Status"/> follows (playing, unless it was already paused). <paramref name="radio"/> puts
    /// that station on air.
    /// </summary>
    public void SetQueue(IReadOnlyList<string> titles, int current = 0, int upNext = 0, RadioFilter? radio = null)
        => SetQueue([.. titles.Select(title => Item(title))], current, upNext, radio);

    /// <summary>The same with <paramref name="items"/> (library tracks, say).</summary>
    public void SetQueue(IReadOnlyList<QueueItem> items, int current = 0, int upNext = 0, RadioFilter? radio = null)
    {
        lock (_stateGate)
        {
            SetQueueLocked(items, current, upNext, radio);
        }
    }

    private void SetQueueLocked(IReadOnlyList<QueueItem> items, int current, int upNext, RadioFilter? radio = null)
    {
        if (items.Count == 0)
        {
            _queue = [];
            _status = _status with
            {
                State = PlayerState.Stopped,
                QueueIndex = null,
                QueueLength = 0,
                Item = null,
                UpNext = 0,
                Radio = radio is null ? null : new RadioInfo(radio, radio.Describe(), 100),
            };
            return;
        }

        _queue = [.. items.Select((item, i) => new QueueEntry(i, i == current, item, i > current && i <= current + upNext))];
        var status = _status.State == PlayerState.Stopped ? Playing(items[current].Title ?? "?") : _status;
        _status = status with
        {
            QueueIndex = current,
            QueueLength = items.Count,
            Item = items[current],
            UpNext = upNext,
            Radio = radio is null ? null : new RadioInfo(radio, radio.Describe(), 100),
        };
    }

    /// <summary>The queue item <see cref="SetQueue"/> makes for <paramref name="title"/>: its track id is the title.</summary>
    public static QueueItem Item(string title, double duration = 300)
        => new("/music/" + title + ".flac", title, "Artist", "Album", DurationSeconds: duration, TrackId: title);

    public void Start() => _stop ??= new CancellationTokenSource();

    /// <summary>Stops listening and drops every connection (the player quit or crashed).</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stop, null) is not { } stop)
        {
            return;
        }

        await stop.CancelAsync();
        foreach (var connection in _connections.Keys)
        {
            _connections.TryRemove(connection, out _);
            await connection.DisposeAsync();
        }

        stop.Dispose();
    }

    /// <summary>Sends an event to every subscriber.</summary>
    public async Task PushAsync(string name, object? data = null)
    {
        var line = new ProtocolMessages.Event(name, data ?? new { }).ToJson();
        foreach (var connection in _connections.Keys.Where(c => c.Subscribed))
        {
            await connection.WriteAsync(line);
        }
    }

    /// <summary>The output each start by the app asked for (Settings › Audio), in order.</summary>
    public ConcurrentQueue<PlayerOutput> StartOutputs { get; } = new();

    public Task<(PlayerClient Client, bool Started)> ConnectOrStartAsync(CancellationToken cancellationToken)
        => ConnectOrStartAsync(PlayerOutput.Default, cancellationToken);

    /// <summary>A start plays through <paramref name="output"/>: <c>status.output</c> says so, as the real player's does.</summary>
    public async Task<(PlayerClient Client, bool Started)> ConnectOrStartAsync(PlayerOutput output, CancellationToken cancellationToken)
    {
        var started = false;
        if (!IsRunning)
        {
            if (!AllowStart)
            {
                throw new MusicSpinException(MusicSpinErrorCode.PlayerUnavailable, "The scripted player may not be started.");
            }

            Status = Status with { Output = new OutputInfo("scripted", output.Device, output.Exclusive) };
            Start();
            Interlocked.Increment(ref _appStarts);
            StartOutputs.Enqueue(output);
            started = true;
        }

        return (await ConnectAsync(cancellationToken), started);
    }

    /// <summary>Set: the player dies on this command, without answering it (it crashed, or couldn't open its output).</summary>
    public string? StopsOn { get; set; }

    /// <summary>Set: a quit holds here after ending the subscriptions, before the player stops (a slow teardown).</summary>
    public TaskCompletionSource? QuitGate { get; set; }

    /// <summary>Set: connecting waits for it (or for the caller's cancellation), as a slow connect would.</summary>
    public TaskCompletionSource? ConnectGate { get; set; }

    /// <summary>Connects waiting at <see cref="ConnectGate"/> now.</summary>
    public int ConnectsWaiting => Volatile.Read(ref _connectsWaiting);

    private int _connectsWaiting;

    public async Task<PlayerClient> ConnectAsync(CancellationToken cancellationToken)
    {
        if (ConnectGate is { } gate)
        {
            Interlocked.Increment(ref _connectsWaiting);
            try
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _connectsWaiting);
            }
        }

        if (_stop is not { } stop)
        {
            throw new MusicSpinException(MusicSpinErrorCode.PlayerNotRunning, "The scripted player is not running.");
        }

        var (clientStream, serverStream) = DuplexChannelStream.CreatePair();
        var connection = new Connection(serverStream);
        _connections[connection] = 0;
        _ = ServeAsync(connection, stop.Token);
        return PlayerClient.Connect(Endpoint, clientStream);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task ServeAsync(Connection connection, CancellationToken cancellationToken)
    {
        try
        {
            while (await connection.ReadLineAsync(cancellationToken) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var request = doc.RootElement.Clone();
                var id = request.GetProperty("id").Clone();
                var cmd = request.GetProperty("cmd").GetString()!;
                Requests.Enqueue((cmd, request));
                if (cmd == StopsOn)
                {
                    await StopAsync();
                    return;
                }
                if (_failures.TryGetValue(cmd, out var failure))
                {
                    if (_holds.TryGetValue(cmd, out var held))
                    {
                        await held.Task; // a held failure: the error comes once the test lets it
                    }

                    await connection.WriteAsync(ProtocolMessages.Fail(id, failure.ExitCode, failure.Message));
                    continue;
                }

                switch (cmd)
                {
                    case "subscribe":
                        // As the real player does: subscribed before acknowledging (so no event after the reply is
                        // missed), and the reply carries the status the events follow. Events go out under the
                        // connection's write lock, so none can overtake the reply.
                        await connection.SubscribeAsync(id, Status);
                        break;
                    case "queue":
                        await connection.WriteAsync(ProtocolMessages.Ok(id, QueuePage(request)));
                        break;
                    case "quit":
                        // As the real player: the subscriptions end first, the player stops (held at QuitGate, as a
                        // slow teardown would be: it is still running and its lock still held), and only then does the
                        // quitting connection close, so a client waiting for that can start the next one.
                        await connection.WriteAsync(ProtocolMessages.Ok(id, new { }));
                        foreach (var subscriber in _connections.Keys.Where(c => c.Subscribed))
                        {
                            _connections.TryRemove(subscriber, out _);
                            await subscriber.DisposeAsync();
                        }

                        if (QuitGate is { } quitGate)
                        {
                            await quitGate.Task;
                        }

                        await StopAsync();
                        return;
                    default:
                        PlayerStatus answer;
                        lock (_stateGate)
                        {
                            if (FollowsCommands)
                            {
                                FollowLocked(cmd, request);
                            }

                            answer = _status;
                        }
                        if (_holds.TryGetValue(cmd, out var gate))
                        {
                            await gate.Task;
                        }

                        await connection.WriteAsync(ProtocolMessages.Ok(id, answer));
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // the connection or the player closed
        }
        finally
        {
            _connections.TryRemove(connection, out _);
            await connection.DisposeAsync();
            connection.DisposeReader();
        }
    }

    private QueueListing QueuePage(JsonElement request)
    {
        var offset = request.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
        var limit = request.TryGetProperty("limit", out var l) ? l.GetInt32() : 100;
        IReadOnlyList<QueueEntry> queue;
        int? statusIndex;
        lock (_stateGate)
        {
            queue = _queue;
            statusIndex = _status.QueueIndex;
        }

        // As the real player's: the queue's own current entry, which can be ahead of the last status sent.
        var current = queue.FirstOrDefault(e => e.Current) is { } now ? now.Index : statusIndex;
        return new QueueListing(queue.Count, offset, limit, current, [.. queue.Skip(offset).Take(limit)]);
    }

    private void FollowLocked(string cmd, JsonElement request)
    {
        if (cmd == "seek" && request.TryGetProperty("seconds", out var seconds))
        {
            _status = _status with { PositionSeconds = seconds.GetDouble() };
        }
        else if (cmd == "volume" && request.TryGetProperty("value", out var value))
        {
            _status = _status with { Volume = value.GetSingle(), Muted = false }; // a volume unmutes
        }
        else if (cmd == "eq")
        {
            // A copy of PlayerProtocol.Equalize's apply step, in its order: delete, preset, band, preamp, enabled, save. A
            // preset or a band turns it on unless "enabled" says otherwise; the pre-amp doesn't. The checks are left out
            // (the app's requests are well formed), and so is "gains" (all ten at once): the app never sends it, so a
            // request with it here would need it added. PlayerEqualizerProtocolTests pins these rules for the requests the
            // app sends, so a change to the player's fails there.
            var was = _status.Equalizer;
            var eq = new GraphicEqualizer(
                was is null ? null : new EqualizerSettings(was.Enabled, was.Gains, was.PreampDb, was.Preset),
                was?.UserPresets.Select(p => new EqualizerPreset(p.Key, p.Value, false)));
            if (request.TryGetProperty("delete", out var delete))
            {
                eq.DeletePreset(delete.GetString()!);
            }

            var next = eq.Settings;
            if (request.TryGetProperty("preset", out var preset) && eq.Find(preset.GetString()) is { } chosen)
            {
                next = next with { Enabled = true, Gains = [.. chosen.Gains], Preset = chosen.Name };
            }

            if (request.TryGetProperty("band", out var band) && request.TryGetProperty("gain", out var gain))
            {
                var edited = next.BandGains.ToArray();
                edited[band.GetInt32() - 1] = gain.GetDouble();
                next = next with { Enabled = true, Gains = edited, Preset = eq.Presets.FirstOrDefault(p => p.Gains.SequenceEqual(edited))?.Name };
            }

            if (request.TryGetProperty("preamp", out var preamp))
            {
                next = next with { PreampDb = preamp.GetDouble() };
            }

            if (request.TryGetProperty("enabled", out var on))
            {
                next = next with { Enabled = on.GetBoolean() };
            }

            eq.Configure(next);
            if (request.TryGetProperty("save", out var save))
            {
                eq.SavePreset(save.GetString()!);
            }

            _status = _status with { Equalizer = EqualizerOf(eq) };
        }
        else if (cmd == "normalize" && request.TryGetProperty("mode", out var levelling) && levelling.GetString() is { } named)
        {
            _status = _status with { Normalization = (_status.Normalization ?? new NormalizationStatus("auto", -18, 0)) with { Mode = named } };
        }
        else if (cmd == "mute" && request.TryGetProperty("mode", out var mode))
        {
            _status = _status with { Muted = mode.GetString() switch { "on" => true, "off" => false, _ => !_status.Muted } };
        }
        else if (cmd == "queue.add" && request.TryGetProperty("items", out var items))
        {
            // After the current entry: next, after the up-next entries, or at the end (Status is left as it was).
            var queue = _queue.ToList();
            var current = _status.QueueIndex ?? -1;
            var position = request.TryGetProperty("position", out var p) ? p.GetString() : "end";
            var afterUpNext = current + 1;
            while (afterUpNext < queue.Count && queue[afterUpNext].UpNext)
            {
                afterUpNext++;
            }

            // Clamped: a test's Status may say more than its Queue holds.
            var at = Math.Clamp(position switch { "next" => current + 1, "upnext" => afterUpNext, _ => queue.Count }, 0, queue.Count);
            queue.InsertRange(at,(ProtocolJson.Deserialize<QueueItem[]>(items) ?? []).Select(item => new QueueEntry(0, false, item, position != "end")));
            _queue = Renumber(queue);
        }
        else if (cmd is "queue.set" or "queue.play" && (!request.TryGetProperty("play", out var play) || play.GetBoolean())
                 && request.TryGetProperty("items", out var set) && ProtocolJson.Deserialize<QueueItem[]>(set) is { Length: > 0 } entries)
        {
            // As the player does: a new queue playing from the start entry, and a station on air goes off. A load that
            // doesn't play (the turntable scene's) is left alone: those tests script the status themselves.
            var start = request.TryGetProperty("start", out var s) ? s.GetInt32() : 0;
            SetQueueLocked(entries, Math.Clamp(start, 0, entries.Length - 1), 0);
        }
        else if (cmd == "queue.set")
        {
            // A load that doesn't play still replaces the queue, so a station on air goes off (as the player's does).
            _status = _status with { Radio = null };
        }
        else if (cmd == "radio.end" && _status.Radio is not null && _status.QueueIndex is { } now && now < _queue.Count)
        {
            // As the player does: the current entry and the up-next ones stay (the current one plays on), the picks go.
            var keep = _queue.Skip(now).TakeWhile((e, i) => i == 0 || e.UpNext).Select(e => e.Item).ToList();
            var upNext = keep.Count - 1;
            _queue = [.. keep.Select((item, i) => new QueueEntry(i, i == 0, item, i > 0))];
            _status = _status with { QueueIndex = 0, QueueLength = keep.Count, UpNext = upNext, Radio = null };
        }
        else if (cmd == "radio" && request.TryGetProperty("filter", out var filter) && ProtocolJson.Deserialize<RadioFilter>(filter) is { } station)
        {
            // As the player does: the station goes on air (described as the CLI describes it).
            _status = _status with { Radio = new RadioInfo(station, station.Describe(), 100) };
        }
        else if (cmd == "queue.goto" && request.TryGetProperty("index", out var go) && go.GetInt32() is var jumped
                 && jumped >= 0 && jumped < _queue.Count)
        {
            _queue = [.. _queue.Select(e => e with { Current = e.Index == jumped })];
            var run = 0;
            for (var i = jumped + 1; i < _queue.Count && _queue[i].UpNext; i++)
            {
                run++;
            }

            _status = _status with { QueueIndex = jumped, QueueLength = _queue.Count, Item = _queue[jumped].Item, UpNext = run };
        }
        else if (cmd == "queue.clear" && !(request.TryGetProperty("upNext", out var upNextOnly) && upNextOnly.ValueKind == JsonValueKind.True))
        {
            _queue = [];
            _status = _status with { State = PlayerState.Stopped, QueueIndex = null, QueueLength = 0, Item = null, UpNext = 0, Radio = null };
        }
        else if (cmd == "queue.move" && request.TryGetProperty("from", out var from) && request.TryGetProperty("to", out var to)
                 && from.GetInt32() is var f && to.GetInt32() is var t && f >= 0 && t >= 0 && f < _queue.Count && t < _queue.Count)
        {
            var queue = _queue.ToList();
            var entry = queue[f];
            queue.RemoveAt(f);
            queue.Insert(t, entry);
            _queue = Renumber(queue);
        }
    }

    private static List<QueueEntry> Renumber(List<QueueEntry> queue) => [.. queue.Select((entry, i) => entry with { Index = i })];

    private sealed class Connection(Stream stream) : IAsyncDisposable
    {
        private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        private readonly SemaphoreSlim _write = new(1, 1);
        private volatile bool _subscribed;
        private int _disposed;

        public bool Subscribed
        {
            get => _subscribed;
            set => _subscribed = value;
        }

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken) => await _reader.ReadLineAsync(cancellationToken);

        /// <summary>Marks the connection subscribed and acknowledges with <paramref name="status"/>, both under the write lock.</summary>
        public async Task SubscribeAsync(JsonElement id, PlayerStatus status)
        {
            await _write.WaitAsync();
            Subscribed = true;
            await WriteLockedAsync(ProtocolMessages.Ok(id, status));
        }

        public async Task WriteAsync(string line)
        {
            await _write.WaitAsync();
            await WriteLockedAsync(line);
        }

        private async Task WriteLockedAsync(string line)
        {
            try
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
                await stream.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // gone
            }
            finally
            {
                _write.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return ValueTask.CompletedTask;
            }

            // Close the underlying stream first so any active ReadLineAsync wakes cleanly; ServeAsync disposes _reader
            // once its read loop exits so StreamReader.Dispose never races ReadLineAsync across threads.
            return stream.DisposeAsync();
        }

        public void DisposeReader() => _reader.Dispose();
    }

    private sealed class DuplexChannelStream(ChannelReader<byte[]> incoming, ChannelWriter<byte[]> outgoing) : Stream
    {
        private readonly CancellationTokenSource _closed = new();
        private ReadOnlyMemory<byte> _pending;
        private int _disposed;

        public static (Stream Client, Stream Server) CreatePair()
        {
            var c2s = Channel.CreateUnbounded<byte[]>();
            var s2c = Channel.CreateUnbounded<byte[]>();
            return (new DuplexChannelStream(s2c.Reader, c2s.Writer), new DuplexChannelStream(c2s.Reader, s2c.Writer));
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (buffer.IsEmpty)
            {
                return 0;
            }

            if (!_pending.IsEmpty)
            {
                return TakePending(buffer.Span);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
            try
            {
                while (true)
                {
                    if (incoming.TryRead(out var chunk))
                    {
                        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                        if (chunk.Length == 0)
                        {
                            continue;
                        }

                        _pending = chunk;
                        return TakePending(buffer.Span);
                    }

                    if (!await incoming.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                    {
                        return 0;
                    }
                }
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(DuplexChannelStream));
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (count == 0)
            {
                return;
            }

            if (!outgoing.TryWrite(buffer.AsSpan(offset, count).ToArray()))
            {
                throw new IOException("The connection is closed.");
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                return ValueTask.CompletedTask;
            }

            if (!outgoing.TryWrite(buffer.ToArray()))
            {
                throw new IOException("The connection is closed.");
            }

            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CloseOnce();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            CloseOnce();
            return base.DisposeAsync();
        }

        private int TakePending(Span<byte> dst)
        {
            var n = Math.Min(dst.Length, _pending.Length);
            _pending.Span[..n].CopyTo(dst);
            _pending = _pending[n..];
            return n;
        }

        private void CloseOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            outgoing.TryComplete();
            _closed.Cancel();
        }
    }
}
