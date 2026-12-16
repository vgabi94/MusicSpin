using System.Collections.Concurrent;
using System.Diagnostics;
using LiteDB;
using MusicSpin.Core.Hosting;

namespace MusicSpin.Core.Library;

/// <summary>
/// Owns the LiteDB file (<c>library.db</c>) and its cross-process lock (<c>library.lock</c>).
/// LiteDB's Direct mode does not lock the file across processes on Linux/macOS, so MusicSpin coordinates access through
/// <c>library.lock</c> (shared for readers, exclusive for writers) plus a thread-agnostic in-process reader-writer gate;
/// contention past the timeout raises <see cref="MusicSpinErrorCode.LibraryLocked"/>.
/// </summary>
internal sealed class LibraryDatabase : IDisposable
{
    private const int InitialBackoffMs = 5;
    private const int MaxBackoffMs = 50;

    private static readonly byte[] LiteDbSignature = "** This is a LiteDB file **"u8.ToArray();
    private static readonly ConcurrentDictionary<string, ProcessLock> ProcessLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly LibraryLock? _lock;
    private bool _closed;

    private LibraryDatabase(LiteDatabase db, LibraryLock? lockHandle, bool readOnly, string? file = null)
    {
        Db = db;
        _lock = lockHandle;
        ReadOnly = readOnly;
        Folders = db.GetCollection<LibraryFolderRecord>("folders");
        Tracks = db.GetCollection<TrackRecord>("tracks");
        Albums = db.GetCollection<AlbumRecord>("albums");
        Artists = db.GetCollection<ArtistRecord>("artists");
        Issues = db.GetCollection<ScanIssueRecord>("scan_issues");
        Playlists = db.GetCollection<PlaylistRecord>("playlists");
        Favorites = db.GetCollection<FavoriteRecord>("favorites");
        CheckVersion(db, readOnly, file);
        if (readOnly)
        {
            return;
        }

        Tracks.EnsureIndex(t => t.PathKey, unique: true);
        Tracks.EnsureIndex(t => t.FolderId);
        Tracks.EnsureIndex(t => t.AlbumId);
        Tracks.EnsureIndex(t => t.ArtistKey);
        Tracks.EnsureIndex(t => t.AlbumArtistKey);
        Tracks.EnsureIndex(t => t.SortKey);
        Albums.EnsureIndex(a => a.AlbumArtistKey);
        Artists.EnsureIndex(a => a.Key);
        Playlists.EnsureIndex(p => p.NameKey, unique: true);
        Favorites.EnsureIndex(f => f.PathKey);
    }

    /// <summary>
    /// Schema version, stored as LiteDB's user version. There are no migrations before the first release: the schema may
    /// change freely, and a database with any other version is refused (delete library.db and rescan).
    /// </summary>
    public const int SchemaVersion = 2;

    public LiteDatabase Db { get; }
    public bool ReadOnly { get; }
    public ILiteCollection<LibraryFolderRecord> Folders { get; }
    public ILiteCollection<TrackRecord> Tracks { get; }
    public ILiteCollection<AlbumRecord> Albums { get; }
    public ILiteCollection<ArtistRecord> Artists { get; }
    public ILiteCollection<ScanIssueRecord> Issues { get; }
    public ILiteCollection<PlaylistRecord> Playlists { get; }
    public ILiteCollection<FavoriteRecord> Favorites { get; }

    internal static BsonMapper Mapper { get; } = CreateMapper();

    /// <summary>Opens (creating if needed) the library for reading and writing.</summary>
    public static LibraryDatabase OpenWritable(DataDirectory dir, TimeSpan lockTimeout)
    {
        AppPaths.EnsureWritable(dir);
        var lockHandle = AcquireWriteLock(dir, lockTimeout);
        try
        {
            _ = ValidateExistingFile(dir.LibraryDatabaseFile);
            return Create(dir.LibraryDatabaseFile, Open(dir.LibraryDatabaseFile, readOnly: false), lockHandle, readOnly: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            lockHandle.Dispose();
            throw AppPaths.NotWritable(dir, $"cannot write '{dir.LibraryDatabaseFile}': {ex.Message}");
        }
        catch
        {
            lockHandle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens for queries in read-only mode under a shared read lock (multiple readers run concurrently; a writer blocks
    /// readers and vice versa). Missing or empty database => empty in-memory library (nothing is created).
    /// </summary>
    public static LibraryDatabase OpenForRead(DataDirectory dir, TimeSpan lockTimeout)
    {
        if (Directory.Exists(dir.Path) && !File.Exists(dir.LibraryDatabaseFile))
        {
            return new LibraryDatabase(new LiteDatabase(new MemoryStream(), Mapper), null, readOnly: true);
        }

        if (!Directory.Exists(dir.Path))
        {
            if (File.Exists(dir.Path))
            {
                throw AppPaths.NotWritable(dir, "a file with that name exists where the data folder should be");
            }

            return new LibraryDatabase(new LiteDatabase(new MemoryStream(), Mapper), null, readOnly: true);
        }

        var lockHandle = AcquireReadLock(dir, lockTimeout);
        try
        {
            if (!ValidateExistingFile(dir.LibraryDatabaseFile))
            {
                lockHandle.Dispose();
                return new LibraryDatabase(new LiteDatabase(new MemoryStream(), Mapper), null, readOnly: true);
            }

            return Create(dir.LibraryDatabaseFile, Open(dir.LibraryDatabaseFile, readOnly: true), lockHandle, readOnly: true);
        }
        catch
        {
            lockHandle.Dispose();
            throw;
        }
    }

    /// <summary>Constructs (touching collections/indexes) and maps LiteDB failures to LibraryCorrupt.</summary>
    private static LibraryDatabase Create(string file, LiteDatabase db, LibraryLock? lockHandle, bool readOnly)
    {
        try
        {
            return new LibraryDatabase(db, lockHandle, readOnly, file);
        }
        catch (Exception ex) when (IsCorruption(ex))
        {
            db.Dispose();
            throw Corrupt(file, ex);
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Stamps a new (empty) database with <see cref="SchemaVersion"/>; refuses one written with another version.
    /// </summary>
    private static void CheckVersion(LiteDatabase db, bool readOnly, string? file)
    {
        var version = db.UserVersion;
        if (version == SchemaVersion)
        {
            return;
        }

        if (version == 0 && !db.GetCollectionNames().Any())
        {
            if (!readOnly)
            {
                db.UserVersion = SchemaVersion;
            }

            return;
        }

        throw new MusicSpinException(MusicSpinErrorCode.LibraryCorrupt,
            $"The library database{(file is null ? string.Empty : $" '{file}'")} was created by a different MusicSpin version (schema {version}; this version uses {SchemaVersion}). " +
            "Delete it (your music files are untouched; playlists saved in the library are lost), then re-add folders with 'music-spin library add' and run 'music-spin library scan'.");
    }

    public void Dispose() => Close(null);

    /// <summary>
    /// Closes the database, then runs <paramref name="whileLocked"/> still holding <c>library.lock</c>, then releases it:
    /// what <paramref name="whileLocked"/> sees on disk is this connection's last state, with no other process's write
    /// mixed in yet.
    /// </summary>
    public void Close(Action? whileLocked)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        try
        {
            Db.Dispose();
            whileLocked?.Invoke();
        }
        finally
        {
            _lock?.Dispose();
        }
    }

    /// <summary>Runs <paramref name="action"/> translating LiteDB failures into <see cref="MusicSpinException"/>.</summary>
    public static T Guard<T>(string file, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (IsCorruption(ex))
        {
            throw Corrupt(file, ex);
        }
    }

    /// <summary>Exceptions LiteDB raises when reading damaged pages.</summary>
    public static bool IsCorruption(Exception ex)
        => ex is LiteException or InvalidCastException or IndexOutOfRangeException or EndOfStreamException
            || (ex is ArgumentException && ex.TargetSite?.DeclaringType?.Namespace?.StartsWith("LiteDB", StringComparison.Ordinal) == true)
            || (ex is ArgumentException && ex.StackTrace?.Contains("LiteDB.", StringComparison.Ordinal) == true);

    public static MusicSpinException Corrupt(string file, Exception ex)
        => new(MusicSpinErrorCode.LibraryCorrupt,
            $"Library database '{file}' is corrupt or not a MusicSpin database ({ex.Message}). " +
            "Move it away (your music files are untouched), then re-add folders with 'music-spin library add' and run 'music-spin library scan'.",
            ex);

    private static LiteDatabase Open(string file, bool readOnly)
    {
        try
        {
            var db = new LiteDatabase(new ConnectionString { Filename = file, Connection = ConnectionType.Direct, ReadOnly = readOnly }, Mapper);
            _ = db.GetCollectionNames().ToList(); // touch the header/collections so corruption surfaces here
            return db;
        }
        catch (LiteException ex)
        {
            throw Corrupt(file, ex);
        }
        catch (IOException ex)
        {
            throw new MusicSpinException(MusicSpinErrorCode.LibraryLocked, $"Library database '{file}' could not be opened: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// LiteDB silently re-initialises small non-database files, which would destroy a user's file or hide corruption.
    /// Any existing non-empty file must carry the LiteDB header signature. Returns true when a non-empty valid file exists.
    /// </summary>
    private static bool ValidateExistingFile(string file)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0)
            {
                return false;
            }

            var header = new byte[64];
            var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (header.AsSpan(0, read).IndexOf(LiteDbSignature) < 0)
            {
                throw Corrupt(file, new InvalidDataException("missing LiteDB header"));
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new MusicSpinException(MusicSpinErrorCode.LibraryLocked, $"Library database '{file}' could not be read: {ex.Message}", ex);
        }
    }

    private static ProcessLock GateFor(string lockFile)
        => ProcessLocks.GetOrAdd(Path.GetFullPath(lockFile), static _ => new ProcessLock());

    private static LibraryLock AcquireWriteLock(DataDirectory dir, TimeSpan timeout)
    {
        var deadline = Deadline(timeout);
        var gate = GateFor(dir.LibraryLockFile);
        if (!gate.TryEnterWrite(deadline))
        {
            throw LockTimeoutException(dir, new IOException("The library lock is held in this process."));
        }

        var delayMs = InitialBackoffMs;
        while (true)
        {
            try
            {
                var stream = new FileStream(dir.LibraryLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                return new LibraryLock(gate, write: true, stream);
            }
            catch (IOException) when (RemainingMs(deadline) > 0)
            {
                SleepBackoff(ref delayMs, deadline);
            }
            catch (IOException ex)
            {
                gate.ExitWrite();
                throw LockTimeoutException(dir, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                gate.ExitWrite();
                throw AppPaths.NotWritable(dir, ex.Message);
            }
            catch
            {
                gate.ExitWrite();
                throw;
            }
        }
    }

    private static LibraryLock AcquireReadLock(DataDirectory dir, TimeSpan timeout)
    {
        var deadline = Deadline(timeout);
        var gate = GateFor(dir.LibraryLockFile);
        if (!gate.TryEnterRead(deadline))
        {
            throw LockTimeoutException(dir, new IOException("The library lock is held in this process."));
        }

        var delayMs = InitialBackoffMs;
        while (true)
        {
            try
            {
                var stream = new FileStream(dir.LibraryLockFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
                return new LibraryLock(gate, write: false, stream);
            }
            catch (FileNotFoundException)
            {
                try
                {
                    using (new FileStream(dir.LibraryLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None))
                    {
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // Read-only data folder with no lock file: no writer can modify it, read without an OS lock file.
                    return new LibraryLock(gate, write: false, file: null);
                }
                catch (IOException) when (RemainingMs(deadline) > 0)
                {
                    SleepBackoff(ref delayMs, deadline);
                }
                catch (IOException ex)
                {
                    gate.ExitRead();
                    throw LockTimeoutException(dir, ex);
                }
                catch
                {
                    gate.ExitRead();
                    throw;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return new LibraryLock(gate, write: false, file: null);
            }
            catch (IOException) when (RemainingMs(deadline) > 0)
            {
                SleepBackoff(ref delayMs, deadline);
            }
            catch (IOException ex)
            {
                gate.ExitRead();
                throw LockTimeoutException(dir, ex);
            }
            catch
            {
                gate.ExitRead();
                throw;
            }
        }
    }

    private static MusicSpinException LockTimeoutException(DataDirectory dir, Exception inner)
        => new(MusicSpinErrorCode.LibraryLocked,
            $"The library is in use by another MusicSpin process (lock '{dir.LibraryLockFile}'). Stop it (e.g. 'library watch' or the app) and retry.",
            inner);

    private static long Deadline(TimeSpan timeout)
    {
        var now = Stopwatch.GetTimestamp();
        return timeout <= TimeSpan.Zero ? now : now + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
    }

    private static int RemainingMs(long deadline)
    {
        var remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
        {
            return 0;
        }

        var ms = remaining * 1000.0 / Stopwatch.Frequency;
        return ms >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)Math.Ceiling(ms));
    }

    private static void SleepBackoff(ref int delayMs, long deadline)
    {
        var remaining = RemainingMs(deadline);
        if (remaining <= 0)
        {
            return;
        }

        Thread.Sleep(Math.Min(delayMs, remaining));
        delayMs = Math.Min(delayMs * 2, MaxBackoffMs);
    }

    /// <summary>
    /// Thread-agnostic in-process reader-writer gate for one lock path: supports cross-thread disposal (across awaits)
    /// and same-thread contention (times out cleanly instead of throwing a recursion exception).
    /// </summary>
    private sealed class ProcessLock
    {
        private readonly object _sync = new();
        private int _readers;
        private bool _writer;

        public bool TryEnterRead(long deadline)
        {
            lock (_sync)
            {
                while (_writer)
                {
                    var remaining = RemainingMs(deadline);
                    if (remaining <= 0)
                    {
                        return false;
                    }

                    Monitor.Wait(_sync, remaining);
                }

                _readers++;
                return true;
            }
        }

        public bool TryEnterWrite(long deadline)
        {
            lock (_sync)
            {
                while (_writer || _readers > 0)
                {
                    var remaining = RemainingMs(deadline);
                    if (remaining <= 0)
                    {
                        return false;
                    }

                    Monitor.Wait(_sync, remaining);
                }

                _writer = true;
                return true;
            }
        }

        public void ExitRead()
        {
            lock (_sync)
            {
                _readers--;
                if (_readers == 0)
                {
                    Monitor.PulseAll(_sync);
                }
            }
        }

        public void ExitWrite()
        {
            lock (_sync)
            {
                _writer = false;
                Monitor.PulseAll(_sync);
            }
        }
    }

    private sealed class LibraryLock(ProcessLock gate, bool write, FileStream? file) : IDisposable
    {
        private FileStream? _file = file;
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            try
            {
                _file?.Dispose();
                _file = null;
            }
            finally
            {
                if (write)
                {
                    gate.ExitWrite();
                }
                else
                {
                    gate.ExitRead();
                }
            }
        }
    }

    private static BsonMapper CreateMapper()
    {
        var mapper = new BsonMapper { EmptyStringToNull = false, TrimWhitespace = false, EnumAsInteger = false };
        mapper.Entity<LibraryFolderRecord>().Id(x => x.Id, autoId: false);
        mapper.Entity<TrackRecord>().Id(x => x.Id, autoId: false);
        mapper.Entity<AlbumRecord>().Id(x => x.Id, autoId: false);
        mapper.Entity<ArtistRecord>().Id(x => x.Id, autoId: false);
        mapper.Entity<ScanIssueRecord>().Id(x => x.Id, autoId: false);
        mapper.Entity<PlaylistRecord>().Id(x => x.Id, autoId: false);
        mapper.Entity<FavoriteRecord>().Id(x => x.Id, autoId: false);

        // LiteDB 5 builds entity mappers lazily on first use and publishes them before their member lists are complete, so two
        // databases serializing a type for the first time on different threads (MCP tool calls, parallel tests) can see a half-built
        // mapper ("Collection was modified", or members silently skipped). Build every mapper once, here, before the mapper is shared.
        foreach (var type in new[] { typeof(LibraryFolderRecord), typeof(TrackRecord), typeof(AlbumRecord), typeof(ArtistRecord), typeof(ScanIssueRecord), typeof(PlaylistRecord), typeof(PlaylistEntryRecord), typeof(FavoriteRecord),
                     typeof(MusicLibrary.RadioRow), typeof(MusicLibrary.CoverRow) }) // the projections read with Select too
        {
            mapper.ToObject(type, mapper.ToDocument(type, Activator.CreateInstance(type)!));
        }

        return mapper;
    }
}
