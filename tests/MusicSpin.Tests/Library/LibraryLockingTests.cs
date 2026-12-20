using LiteDB;
using MusicSpin.Core;
using MusicSpin.Core.Hosting;
using MusicSpin.Core.Library;
using MusicSpin.Tests.Shared;

namespace MusicSpin.Tests.Library;

/// <summary>
/// Shared read locks, read-only LiteDB opens, and reader-writer coordination (#236): concurrent readers never block
/// each other, touch no write probe or WAL log, and still block cleanly against writers and foreign exclusive locks.
/// </summary>
public sealed class LibraryLockingTests : LibraryTestBase
{
    private static readonly TimeSpan WaitCap = TimeSpan.FromSeconds(30);

    private static Task StartDedicated(Action work)
        => Task.Factory.StartNew(work, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Task<T> StartDedicated<T>(Func<T> work)
        => Task.Factory.StartNew(work, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Fact]
    public async Task Concurrent_readers_run_in_parallel_without_probes_or_log_files()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        var probesBefore = AppPaths.WriteProbeCount(Data);
        var logFile = Path.Combine(Data.Path, "library-log.db");
        Assert.False(File.Exists(logFile));

        const int readerCount = 6;
        using var barrier = new Barrier(readerCount);
        var tasks = Enumerable.Range(0, readerCount).Select(_ => StartDedicated(() =>
        {
            using var library = MusicLibrary.OpenForRead(Data, WaitCap);
            Assert.True(library.IsReadOnly);
            // All six readers must hold the library open at the exact same instant.
            Assert.True(barrier.SignalAndWait(WaitCap), "concurrent readers blocked each other");
            Assert.Equal(6, library.Tracks(new TrackQuery()).Total);
            Assert.Equal(4, library.Albums(new AlbumQuery()).Total);
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(probesBefore, AppPaths.WriteProbeCount(Data));
        Assert.False(File.Exists(logFile));
    }

    [Fact]
    public void Zero_byte_database_reads_as_empty_without_modifying_the_file()
    {
        Directory.CreateDirectory(Data.Path);
        File.WriteAllBytes(Data.LibraryDatabaseFile, []);

        using var library = MusicLibrary.OpenForRead(Data, WaitCap);

        Assert.True(library.IsReadOnly);
        Assert.Equal(0, library.Tracks(new TrackQuery()).Total);
        Assert.Equal(0, new FileInfo(Data.LibraryDatabaseFile).Length);
    }

    [Fact]
    public async Task Reader_waits_for_active_writer_and_wakes_when_it_closes()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        using var writer = MusicLibrary.OpenWritable(Data, lockTimeout: WaitCap);
        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerTask = StartDedicated(() =>
        {
            readerStarted.SetResult();
            using var read = MusicLibrary.OpenForRead(Data, WaitCap);
            return read.Tracks(new TrackQuery()).Total;
        });

        await readerStarted.Task.WaitAsync(WaitCap, TestContext.Current.CancellationToken);
        // Same-process immediate check confirms the writer currently excludes reads.
        Assert.Equal(MusicSpinErrorCode.LibraryLocked,
            Assert.Throws<MusicSpinException>(() => MusicLibrary.OpenForRead(Data, TimeSpan.Zero)).Code);

        writer.Dispose();

        Assert.Equal(6, await readerTask.WaitAsync(WaitCap, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Writer_waits_for_all_active_readers_before_proceeding()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        using var reader1 = MusicLibrary.OpenForRead(Data, WaitCap);
        using var reader2 = MusicLibrary.OpenForRead(Data, WaitCap);
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerTask = StartDedicated(() =>
        {
            writerStarted.SetResult();
            using var write = MusicLibrary.OpenWritable(Data, lockTimeout: WaitCap);
            writerEntered.SetResult();
            return write.CreatePlaylist("AfterReaders").Playlist.Name;
        });

        await writerStarted.Task.WaitAsync(WaitCap, TestContext.Current.CancellationToken);
        reader1.Dispose();

        // While reader2 still holds its shared lock, a zero-timeout write must still be refused.
        Assert.Equal(MusicSpinErrorCode.LibraryLocked,
            Assert.Throws<MusicSpinException>(() => MusicLibrary.OpenWritable(Data, lockTimeout: TimeSpan.Zero)).Code);
        Assert.False(writerEntered.Task.IsCompleted);

        reader2.Dispose();

        Assert.Equal("AfterReaders", await writerTask.WaitAsync(WaitCap, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cross_thread_disposal_releases_read_and_write_locks_cleanly()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        var read = MusicLibrary.OpenForRead(Data, WaitCap);
        await Task.Run(() => read.Dispose(), TestContext.Current.CancellationToken);

        var write = MusicLibrary.OpenWritable(Data, lockTimeout: WaitCap);
        await Task.Run(() => write.Dispose(), TestContext.Current.CancellationToken);

        using var verify = MusicLibrary.OpenWritable(Data, lockTimeout: TimeSpan.Zero);
        Assert.Equal(6, verify.Tracks(new TrackQuery()).Total);
    }

    [Fact]
    public void Read_with_missing_lock_file_recreates_it_and_still_excludes_writers()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();
        File.Delete(Data.LibraryLockFile);
        Assert.False(File.Exists(Data.LibraryLockFile));

        using var reader = MusicLibrary.OpenForRead(Data, WaitCap);
        Assert.True(File.Exists(Data.LibraryLockFile));
        Assert.Equal(6, reader.Tracks(new TrackQuery()).Total);
        Assert.Equal(MusicSpinErrorCode.LibraryLocked,
            Assert.Throws<MusicSpinException>(() => MusicLibrary.OpenWritable(Data, lockTimeout: TimeSpan.Zero)).Code);
    }

    [Fact]
    public void Read_only_open_reads_database_even_when_an_uncheckpointed_log_file_is_present()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        // Simulate a dirty WAL log left behind by an unclean process termination (committed write, not checkpointed).
        using (var raw = new LiteDatabase(new ConnectionString { Filename = Data.LibraryDatabaseFile, Connection = ConnectionType.Direct }))
        {
            raw.CheckpointSize = 0; // disable automatic checkpointing
            var playlists = raw.GetCollection<PlaylistRecord>("playlists");
            playlists.Insert(new PlaylistRecord
            {
                Id = "pl-wal",
                Name = "FromWal",
                NameKey = "fromwal",
                CreatedUtcTicks = 1,
                ModifiedUtcTicks = 1,
                Entries = [],
            });
            // Copy db and log while raw still holds uncheckpointed pages in the log file, then close raw.
            var logPath = Path.Combine(Data.Path, "library-log.db");
            if (File.Exists(logPath))
            {
                var copyDir = new DataDirectory(Path.Combine(Root, "wal-copy"), DataDirectorySource.Override);
                Directory.CreateDirectory(copyDir.Path);
                CopyShared(Data.LibraryDatabaseFile, copyDir.LibraryDatabaseFile);
                CopyShared(logPath, Path.Combine(copyDir.Path, "library-log.db"));

                using var readCopy = MusicLibrary.OpenForRead(copyDir, WaitCap);
                Assert.True(readCopy.IsReadOnly);
                Assert.Contains(readCopy.Playlists(), p => p.Name == "FromWal");
            }
        }

        using var read = MusicLibrary.OpenForRead(Data, WaitCap);
        Assert.Contains(read.Playlists(), p => p.Name == "FromWal");
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void Foreign_exclusive_lock_blocks_reads_with_library_locked_and_io_cause()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        using var foreign = new FileStream(Data.LibraryLockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var ex = Assert.Throws<MusicSpinException>(() => MusicLibrary.OpenForRead(Data, TimeSpan.FromMilliseconds(30)));
        Assert.Equal(MusicSpinErrorCode.LibraryLocked, ex.Code);
        Assert.IsAssignableFrom<IOException>(ex.InnerException);
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void In_process_writer_blocks_reads_with_io_inner_exception_for_busy_detection()
    {
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan();

        using var writer = MusicLibrary.OpenWritable(Data, lockTimeout: WaitCap);

        var ex = Assert.Throws<MusicSpinException>(() => MusicLibrary.OpenForRead(Data, TimeSpan.Zero));
        Assert.Equal(MusicSpinErrorCode.LibraryLocked, ex.Code);
        Assert.IsAssignableFrom<IOException>(ex.InnerException);
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void Cached_writability_detects_posix_chmod_to_read_only()
    {
        RequirePosixNonRoot();
        LibraryTestData.CreateSmallLibrary(Music);
        AddAndScan(); // warms AppPaths writable cache

        Chmod(Data.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.False(AppPaths.IsWritable(Data, out _));
            Assert.Equal(MusicSpinErrorCode.DataDirectoryNotWritable,
                Assert.Throws<MusicSpinException>(() => MusicLibrary.OpenWritable(Data, lockTimeout: TimeSpan.Zero)).Code);

            using var read = MusicLibrary.OpenForRead(Data, WaitCap);
            Assert.True(read.IsReadOnly);
            Assert.Equal(6, read.Tracks(new TrackQuery()).Total);
        }
        finally
        {
            Chmod(Data.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void CopyShared(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }
}
