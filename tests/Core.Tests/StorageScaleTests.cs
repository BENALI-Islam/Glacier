using System.Collections.Concurrent;
using Glacier.Core.Models;
using Glacier.Indexing;

namespace Glacier.Core.Tests;

// Scale and consistency tests for the storage indexer: incremental totals must always equal a
// brute-force walk, huge folders must not materialise every child, and event storms must be bounded.
public sealed class StorageScaleTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), "Glacier.Scale.Tests", Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_sandbox, "drive");
    private string Cache => Path.Combine(_sandbox, "cache");

    public StorageScaleTests() => Directory.CreateDirectory(Root);

    private PersistentStorageIndex Create() => new(Cache,
        () => [new StorageVolume("Fixture", Root, "NTFS", StorageVolumeKind.Local, 1_000_000, 500_000, [])],
        _ => new FakeJournal(), watchFileSystem: false,
        options: new StorageIndexOptions(SliceMilliseconds: 50, RestMilliseconds: 0));

    private static long Brute(string path) =>
        new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    private static void Fill(string folder, int files, int size)
    {
        Directory.CreateDirectory(folder);
        for (var index = 0; index < files; index++) File.WriteAllBytes(Path.Combine(folder, $"f{index}.bin"), new byte[size]);
    }

    [Fact]
    public async Task WideAndDeepTreesMatchABruteForceWalk()
    {
        for (var index = 0; index < 120; index++) Fill(Path.Combine(Root, "wide", $"d{index:000}"), 3, 10 + index);
        var deep = Root;
        for (var level = 0; level < 150; level++)
        {
            deep = Path.Combine(deep, "n");
            Fill(deep, 1, level + 1);
        }
        await using var index2 = Create();
        await index2.StartAsync();
        await Ready(index2);
        var root = (await index2.GetFolderAsync(Root))!;
        Assert.Equal(Brute(Root), root.Bytes);
        Assert.Equal(Brute(Path.Combine(Root, "wide")), (await index2.GetFolderAsync(Path.Combine(Root, "wide")))!.Bytes);
        Assert.Equal(Brute(Path.Combine(Root, "n")), (await index2.GetFolderAsync(Path.Combine(Root, "n")))!.Bytes);
    }

    [Fact]
    public async Task DeletesAndRenamesKeepIncrementalTotalsExact()
    {
        for (var index = 0; index < 20; index++) Fill(Path.Combine(Root, "a", $"s{index}", "inner"), 2, 7 + index);
        Fill(Path.Combine(Root, "b"), 4, 100);
        await using var index2 = Create();
        await index2.StartAsync();
        await Ready(index2);

        Directory.Delete(Path.Combine(Root, "a", "s3"), true);
        index2.NotifyChanges([new FsChange(FsChangeKind.Deleted, new FsPath(Path.Combine(Root, "a", "s3")))]);
        Directory.Move(Path.Combine(Root, "a", "s5"), Path.Combine(Root, "b", "s5"));
        index2.NotifyChanges([new FsChange(FsChangeKind.Renamed, new FsPath(Path.Combine(Root, "b", "s5")),
            new FsPath(Path.Combine(Root, "a", "s5")))]);
        await Until(async () => (await index2.GetFolderAsync(Root))!.Bytes == Brute(Root) &&
            index2.Volumes[0].State == StorageIndexState.Ready);

        foreach (var folder in new[] { Root, Path.Combine(Root, "a"), Path.Combine(Root, "b"), Path.Combine(Root, "b", "s5") })
            Assert.Equal(Brute(folder), (await index2.GetFolderAsync(folder))!.Bytes);
    }

    [Fact]
    public async Task HugeFoldersListOnlyTheLargestChildrenAndSummariseTheRest()
    {
        var wide = Path.Combine(Root, "huge");
        for (var index = 0; index < 450; index++) Fill(Path.Combine(wide, $"d{index:000}"), 1, index + 1);
        await using var index2 = Create();
        await index2.StartAsync();
        await Ready(index2);
        var folder = (await index2.GetFolderAsync(wide))!;
        Assert.Equal(300, folder.Children.Count);
        Assert.Equal(150, folder.OmittedChildren);
        Assert.Equal(Brute(wide), folder.Bytes);
        Assert.Equal(folder.Bytes, folder.Children.Sum(child => child.Bytes) + folder.OmittedBytes);
        Assert.Equal(450, folder.Children[0].Bytes); // sorted largest first
        Assert.True(folder.Children.Zip(folder.Children.Skip(1)).All(pair => pair.First.Bytes >= pair.Second.Bytes));
    }

    [Fact]
    public async Task AnEventStormIsBoundedAndTheIndexStaysCorrect()
    {
        Fill(Path.Combine(Root, "a"), 2, 50);
        await using var index = Create();
        await index.StartAsync();
        await Ready(index);
        var expected = Brute(Root);
        // 120k distinct paths used to be 120k queued events; now the buffer overflows into a reconcile.
        index.NotifyChanges(Enumerable.Range(0, 120_000).Select(number =>
            new FsChange(FsChangeKind.Changed, new FsPath(Path.Combine(Root, "a", $"ghost{number}.tmp")))));
        await Until(async () => (await index.GetFolderAsync(Root))!.Bytes == expected &&
            index.Volumes[0].State == StorageIndexState.Ready);
    }

    [Fact]
    public async Task FolderSizesComeFromTheIndexOnceTheDriveIsIndexed()
    {
        Fill(Path.Combine(Root, "a", "b"), 3, 100);
        Fill(Path.Combine(Root, "a"), 2, 10);
        await using var index = Create();
        Assert.False(index.TryGetFolderSize(Path.Combine(Root, "a"), out _)); // nothing indexed yet
        await index.StartAsync();
        await Ready(index);
        Assert.True(index.TryGetFolderSize(Path.Combine(Root, "a"), out var size));
        Assert.Equal(320, size.Bytes);
        Assert.Equal(5, size.FileCount);
        Assert.Equal(SizeState.Complete, size.State);
        Assert.False(index.TryGetFolderSize(Path.Combine(Root, "nope"), out _));
        Assert.False(index.TryGetFolderSize(Path.Combine(_sandbox, "elsewhere"), out _));
    }

    [Fact]
    public async Task NetworkVolumesWaitForTheUserBeforeIndexing()
    {
        Fill(Path.Combine(Root, "a"), 1, 10);
        await using var index = new PersistentStorageIndex(Cache,
            () => [new StorageVolume("Share", Root, "NTFS", StorageVolumeKind.Network, 1000, 500, [])],
            _ => new FakeJournal(), watchFileSystem: false);
        await index.StartAsync();
        await Until(() => Task.FromResult(index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Paused));
        Assert.Equal(0, index.DirectoryReadCount);
        index.Resume(Root);
        await Ready(index);
        Assert.True(index.DirectoryReadCount > 0);
    }

    [Fact]
    public async Task SizeServiceMatchesABruteForceWalkAndCountsEverything()
    {
        for (var index = 0; index < 30; index++) Fill(Path.Combine(Root, $"d{index}", "x"), 2, 11 + index);
        var info = await new LocalSizeService().GetSizeAsync(new FsPath(Root), SizeMode.Logical);
        Assert.Equal(Brute(Root), info.Bytes);
        Assert.Equal(60, info.FileCount);
        Assert.Equal(60, info.DirectoryCount);
        Assert.Equal(SizeState.Complete, info.State);
        var tree = await new LocalSizeService().GetTreeAsync(new FsPath(Root), 2, 5);
        Assert.Equal(5, tree.Count);
        Assert.All(tree, node => Assert.Single(node.Children));
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\Windows", true)]
    [InlineData(@"C:\Windows\System32\drivers", true)]
    [InlineData(@"C:\Program Files", true)]
    [InlineData(@"C:\Users", true)]
    [InlineData(@"C:\$Recycle.Bin\S-1-5", true)]
    [InlineData(@"D:\Games\Old", false)]
    [InlineData(@"D:\", true)]
    public void ProtectedFoldersCannotBeRemoved(string path, bool expected) =>
        Assert.Equal(expected, StoragePathSafety.IsProtected(path, out _));

    [Fact]
    public void TheUserProfileAndItsContainersAreProtectedButContentInsideIsNot()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(StoragePathSafety.IsProtected(profile, out _));
        Assert.True(StoragePathSafety.IsProtected(Path.GetDirectoryName(profile)!, out _));
        Assert.False(StoragePathSafety.IsProtected(Path.Combine(profile, "Downloads", "OldInstallers"), out _));
    }

    private static Task Ready(PersistentStorageIndex index) => Until(() => Task.FromResult(
        index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready));

    private static async Task Until(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < end) { if (await condition()) return; await Task.Delay(40); }
        Assert.True(await condition(), "The index did not reach the expected state.");
    }

    private sealed class FakeJournal : IVolumeChangeJournal
    {
        private static readonly ConcurrentDictionary<string, ulong> Ids = new(StringComparer.OrdinalIgnoreCase);
        private static long _next;
        public JournalCursor Capture() => new(1, 0);
        public JournalChanges ReadSince(JournalCursor cursor, CancellationToken ct) => new(cursor, []);
        public ulong DirectoryId(string path) => Ids.GetOrAdd(path, _ => (ulong)Interlocked.Increment(ref _next));
        public void Dispose() { }
    }

    public void Dispose() { if (Directory.Exists(_sandbox)) Directory.Delete(_sandbox, true); }
}
