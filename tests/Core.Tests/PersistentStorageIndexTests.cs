using System.Collections.Concurrent;
using Glacier.Core.Models;
using Glacier.Indexing;

namespace Glacier.Core.Tests;

public sealed class PersistentStorageIndexTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), "Glacier.Index.Tests", Guid.NewGuid().ToString("N"));
    private readonly JournalState _journal = new();
    private string Root => Path.Combine(_sandbox, "drive");
    private string Cache => Path.Combine(_sandbox, "cache");
    private string A => Path.Combine(Root, "A");
    private string B => Path.Combine(Root, "B");

    public PersistentStorageIndexTests()
    {
        Directory.CreateDirectory(A);
        Directory.CreateDirectory(B);
        File.WriteAllBytes(Path.Combine(A, "photo.png"), new byte[200]);
        File.WriteAllBytes(Path.Combine(B, "notes.txt"), new byte[40]);
    }

    private PersistentStorageIndex Create(bool watch = false) => new(Cache,
        () => [new StorageVolume("Fixture", Root, "NTFS", StorageVolumeKind.Local, 10000, 9760, [])],
        _ => new FakeJournal(_journal), watch);

    [Fact]
    public async Task InitialScanIndexesEveryFolderAndWarmStartReadsTheSavedIndex()
    {
        await using (var index = Create())
        {
            await index.StartAsync();
            await Ready(index, 240);
            Assert.Equal(3, index.DirectoryReadCount);
            Assert.Equal(2, (await index.GetFolderAsync(Root))!.FileCount);
        }
        Assert.Single(Directory.GetFiles(Cache, "*.json.gz"));
        await using var reopened = Create();
        await reopened.StartAsync();
        await Ready(reopened, 240);
        Assert.Equal(0, reopened.DirectoryReadCount);
        Assert.Equal(200, (await reopened.GetFolderAsync(A))!.Bytes);
    }

    [Fact]
    public async Task UpdatingOneFileReadsOnlyItsParentAndUpdatesAncestors()
    {
        await using var index = Create();
        await index.StartAsync();
        await Ready(index, 240);
        var reads = index.DirectoryReadCount;
        var file = Path.Combine(A, "photo.png");
        File.WriteAllBytes(file, new byte[700]);
        index.NotifyChanges([new FsChange(FsChangeKind.Changed, new FsPath(file))]);
        await Ready(index, 740);
        Assert.Equal(1, index.DirectoryReadCount - reads);
        Assert.Equal(40, (await index.GetFolderAsync(B))!.Bytes);
        Assert.Equal(700, (await index.GetFolderAsync(Root))!.Categories["Images"]);
    }

    [Fact]
    public async Task ExternalChangesAreObservedWithoutAppNotifications()
    {
        await using var index = Create(watch: true);
        await index.StartAsync();
        await Ready(index, 240);
        File.WriteAllBytes(Path.Combine(A, "outside.txt"), new byte[80]);
        await Ready(index, 320);
        File.Delete(Path.Combine(B, "notes.txt"));
        await Ready(index, 280);
    }

    [Fact]
    public async Task OfflineChangesReplayTheJournalWithoutScanningUnchangedFolders()
    {
        await using (var index = Create()) { await index.StartAsync(); await Ready(index, 240); }
        File.WriteAllBytes(Path.Combine(A, "photo.png"), new byte[500]);
        _journal.Changes.Add(new JournalChange(99, _journal.Id(A), "photo.png", false, 1));
        await using var reopened = Create();
        await reopened.StartAsync();
        await Ready(reopened, 540);
        Assert.Equal(1, reopened.DirectoryReadCount);
    }

    [Fact]
    public async Task WindowsJournalReplaysAnOfflineEditInAnIsolatedFolder()
    {
        using var journal = new VolumeChangeJournal(Path.GetPathRoot(Root)!);
        var cursor = journal.Capture();
        if (cursor is null) return; // Non-NTFS or journal-disabled test hosts use the fake-journal coverage.
        PersistentStorageIndex RealIndex() => new(Cache,
            () => [new StorageVolume("Fixture", Root, "NTFS", StorageVolumeKind.Local, 10000, 9760, [])],
            _ => new VolumeChangeJournal(Path.GetPathRoot(Root)!), watchFileSystem: false);
        await using (var index = RealIndex()) { await index.StartAsync(); await Ready(index, 240); }
        File.WriteAllBytes(Path.Combine(A, "photo.png"), new byte[500]);
        var replay = journal.ReadSince(cursor, CancellationToken.None);
        Assert.NotNull(replay);
        // Unprivileged records may omit names; parent identities still identify the changed folder.
        Assert.Contains(replay.Changes, change => change.ParentId == journal.DirectoryId(A));
        await using var reopened = RealIndex();
        await reopened.StartAsync();
        await Ready(reopened, 540);
        Assert.Equal(1, reopened.DirectoryReadCount);
    }

    [Fact]
    public async Task FolderRenamePreservesItsIndexedDescendants()
    {
        Directory.CreateDirectory(Path.Combine(A, "Nested"));
        File.WriteAllBytes(Path.Combine(A, "Nested", "music.mp3"), new byte[90]);
        await using var index = Create();
        await index.StartAsync();
        await Ready(index, 330);
        var reads = index.DirectoryReadCount;
        var renamed = Path.Combine(Root, "Renamed");
        Directory.Move(A, renamed);
        index.NotifyChanges([new FsChange(FsChangeKind.Renamed, new FsPath(renamed), new FsPath(A))]);
        await Until(async () => (await index.GetFolderAsync(Path.Combine(renamed, "Nested")))?.Bytes == 90 &&
                                index.Volumes[0].State == StorageIndexState.Ready && index.DirectoryReadCount > reads);
        Assert.Null(await index.GetFolderAsync(A));
        Assert.True(index.DirectoryReadCount - reads <= 2, "A rename must not rescan the moved subtree.");
    }

    [Fact]
    public async Task AddingAndRemovingADirectoryUpdatesOnlyThatBranch()
    {
        await using var index = Create();
        await index.StartAsync();
        await Ready(index, 240);
        var nested = Path.Combine(A, "New", "Deep");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "video.mp4"), new byte[100]);
        var reads = index.DirectoryReadCount;
        index.NotifyChanges([new FsChange(FsChangeKind.Created, new FsPath(Path.Combine(A, "New")))]);
        await Ready(index, 340);
        Assert.Equal(3, index.DirectoryReadCount - reads);
        Directory.Delete(Path.Combine(A, "New"), true);
        index.NotifyChanges([new FsChange(FsChangeKind.Deleted, new FsPath(Path.Combine(A, "New")))]);
        await Ready(index, 240);
        Assert.Null(await index.GetFolderAsync(nested));
    }

    [Fact]
    public async Task LostJournalReconcilesWithoutDiscardingTheCachedSnapshot()
    {
        await using (var index = Create()) { await index.StartAsync(); await Ready(index, 240); }
        _journal.JournalId++;
        File.WriteAllBytes(Path.Combine(B, "notes.txt"), new byte[100]);
        await using var reopened = Create();
        await reopened.StartAsync();
        await Ready(reopened, 300);
        Assert.Equal(3, reopened.DirectoryReadCount);
    }

    [Fact]
    public async Task ExplicitPauseRetainsChangesForResume()
    {
        await using var index = Create();
        await index.StartAsync();
        await Ready(index, 240);
        index.Pause(Root);
        await Until(() => Task.FromResult(index.Volumes[0].State == StorageIndexState.Paused));
        var file = Path.Combine(B, "notes.txt");
        File.WriteAllBytes(file, new byte[120]);
        index.NotifyChanges([new FsChange(FsChangeKind.Changed, new FsPath(file))]);
        Assert.Equal(240, (await index.GetFolderAsync(Root))!.Bytes);
        index.Resume(Root);
        await Ready(index, 320);
    }

    private static Task Ready(PersistentStorageIndex index, long bytes) => Until(() => Task.FromResult(
        index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready && index.Volumes[0].IndexedBytes == bytes));

    [Fact]
    public async Task CaseOnlyFolderRenameUpdatesCachedPathsWithoutRescanningDescendants()
    {
        Directory.CreateDirectory(Path.Combine(A, "Nested"));
        File.WriteAllBytes(Path.Combine(A, "Nested", "file.txt"), new byte[5]);
        await using var index = Create();
        await index.StartAsync();
        await Ready(index, 245);
        var renamed = Path.Combine(Root, "a");
        var reads = index.DirectoryReadCount;
        index.NotifyChanges([new FsChange(FsChangeKind.Renamed, new FsPath(renamed), new FsPath(A))]);
        await Until(async () => (await index.GetFolderAsync(Path.Combine(renamed, "Nested")))?.Path == Path.Combine(renamed, "Nested") &&
                                index.Volumes[0].State == StorageIndexState.Ready);
        Assert.True(index.DirectoryReadCount - reads <= 2);
    }

    [Fact]
    public async Task CorruptCacheIsRebuiltWithoutLosingFilesystemContents()
    {
        await using (var index = Create()) { await index.StartAsync(); await Ready(index, 240); }
        var path = Assert.Single(Directory.GetFiles(Cache, "*.json.gz"));
        await using (var file = File.Create(path))
        await using (var zip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Compress))
            await System.Text.Json.JsonSerializer.SerializeAsync(zip, new { Version = 1, Root, Nodes = new object?[] { null } });
        await using var reopened = Create();
        await reopened.StartAsync();
        await Ready(reopened, 240);
        Assert.Equal(3, reopened.DirectoryReadCount);
        Assert.True(File.Exists(Path.Combine(A, "photo.png")));
    }

    [Fact]
    public async Task StartupIndexesAllDiscoveredVolumesWithoutOpeningStorage()
    {
        var second = Directory.CreateDirectory(Path.Combine(_sandbox, "second-drive")).FullName;
        File.WriteAllBytes(Path.Combine(second, "file.bin"), new byte[25]);
        await using var index = new PersistentStorageIndex(Cache,
            () => [new StorageVolume("One", Root, "NTFS", StorageVolumeKind.Local, 1000, 500, []),
                new StorageVolume("Two", second, "NTFS", StorageVolumeKind.Removable, 1000, 500, [])],
            _ => new FakeJournal(_journal), watchFileSystem: false);
        await index.StartAsync();
        await Until(() => Task.FromResult(index.Volumes.Count == 2 && index.Volumes.All(volume => volume.State == StorageIndexState.Ready)));
        Assert.Equal(265, index.Volumes.Sum(volume => volume.IndexedBytes));
        Assert.Equal(2, Directory.GetFiles(Cache, "*.json.gz").Length);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < end) { if (await condition()) return; await Task.Delay(40); }
        Assert.True(await condition(), "The index did not reach the expected state.");
    }

    private sealed class JournalState
    {
        private readonly ConcurrentDictionary<string, ulong> _ids = new(StringComparer.OrdinalIgnoreCase);
        private long _nextId;
        public ulong JournalId = 123;
        public List<JournalChange> Changes { get; } = [];
        public ulong Id(string path) => _ids.GetOrAdd(path, _ => (ulong)Interlocked.Increment(ref _nextId));
    }

    private sealed class FakeJournal(JournalState state) : IVolumeChangeJournal
    {
        public JournalCursor Capture() => new(state.JournalId, state.Changes.Count);
        public JournalChanges? ReadSince(JournalCursor cursor, CancellationToken ct) => cursor.Id != state.JournalId
            ? null : new JournalChanges(Capture(), state.Changes.Skip((int)cursor.NextUsn).ToArray());
        public ulong DirectoryId(string path) => state.Id(path);
        public void Dispose() { }
    }

    public void Dispose() { if (Directory.Exists(_sandbox)) Directory.Delete(_sandbox, true); }
}
