using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Glacier.Indexing;
using Glacier.Indexing.Mft;

namespace Glacier.Core.Tests;

// The elevated path cannot run in CI, so the parser is verified against hand-built NTFS file records
// (fixups, hard links, DOS twins, extension records, junctions) and the import against a fake provider.
public sealed class MftAndContentTests : IDisposable
{
    private const int RecordSize = 1024;
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), "Glacier.Mft.Tests", Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_sandbox, "drive");
    private string Cache => Path.Combine(_sandbox, "cache");

    public MftAndContentTests() => Directory.CreateDirectory(Root);

    // ----- synthetic NTFS records -----

    private static byte[] Pad(byte[] bytes)
    {
        var padded = new byte[(bytes.Length + 7) / 8 * 8];
        bytes.CopyTo(padded, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(4), (uint)padded.Length);
        return padded;
    }

    private static byte[] FileName(long parent, string name, byte ns = 1, uint attributes = 0)
    {
        var value = new byte[0x42 + name.Length * 2];
        BinaryPrimitives.WriteUInt64LittleEndian(value, (ulong)parent | (1UL << 48));
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(0x38), attributes);
        value[0x40] = (byte)name.Length;
        value[0x41] = ns;
        Encoding.Unicode.GetBytes(name).CopyTo(value, 0x42);
        var attribute = new byte[0x18 + value.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(0x10), (uint)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x14), 0x18);
        value.CopyTo(attribute, 0x18);
        return Pad(attribute);
    }

    private static byte[] ResidentData(int size)
    {
        var attribute = new byte[0x18 + size];
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute.AsSpan(0x10), (uint)size);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x14), 0x18);
        return Pad(attribute);
    }

    private static byte[] NonResidentData(long realSize, byte[]? runs = null)
    {
        runs ??= [0x11, 0x01, 0x10, 0x00];
        var attribute = new byte[0x40 + runs.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, 0x80);
        attribute[8] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(attribute.AsSpan(0x20), 0x40);
        BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x30), realSize);
        runs.CopyTo(attribute, 0x40);
        return Pad(attribute);
    }

    private static byte[] Record(ushort sequence, ushort flags, long baseRecord, params byte[][] attributes)
    {
        var record = new byte[RecordSize];
        "FILE"u8.CopyTo(record);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), (ushort)(RecordSize / 512 + 1));
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x10), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x14), 0x38);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x16), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x20), (ulong)baseRecord);
        var position = 0x38;
        foreach (var attribute in attributes) { attribute.CopyTo(record, position); position += attribute.Length; }
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(position), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x18), (uint)(position + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x1C), RecordSize);
        // Update sequence: the real last two bytes of each sector (zero here) move into the array,
        // and the sequence number is stamped over them.
        record[0x30] = 0xAB; record[0x31] = 0xCD;
        for (var sector = 1; sector <= RecordSize / 512; sector++)
        {
            record[0x30 + sector * 2] = record[sector * 512 - 2];
            record[0x30 + sector * 2 + 1] = record[sector * 512 - 1];
            record[sector * 512 - 2] = 0xAB; record[sector * 512 - 1] = 0xCD;
        }
        return record;
    }

    private static MftTree BuildTree(params (long Index, byte[] Record)[] records)
    {
        var tree = new MftTree(64);
        foreach (var (index, record) in records) tree.Parse(record, index);
        return tree;
    }

    private static List<MftDirectoryRecord> Emit(MftTree tree)
    {
        var directories = new List<MftDirectoryRecord>();
        tree.Emit(@"X:\", directories.Add);
        return directories;
    }

    private static string[] NamesOf(MftDirectoryRecord directory) =>
        new string(directory.NameChars, 0, directory.NameLength).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void ParsesFoldersFilesSizesAndCategoriesFromRawRecords()
    {
        var tree = BuildTree(
            (5, Record(5, 3, 0, FileName(5, "."))),
            (30, Record(1, 3, 0, FileName(5, "docs"))),
            (31, Record(1, 1, 0, FileName(30, "a.txt"), ResidentData(10))),
            (32, Record(1, 1, 0, FileName(30, "movie.mp4"), NonResidentData(5_000_000))),
            (33, Record(1, 1, 0, FileName(5, "root.png"), NonResidentData(777))));
        var directories = Emit(tree);
        Assert.Equal(2, directories.Count);
        var root = directories[0];
        Assert.Equal(@"X:\", root.Name);
        Assert.Equal(1, root.Files);
        Assert.Equal(777, root.Direct[0]); // Images
        Assert.Equal(["docs", "root.png"], NamesOf(root).Order());
        var docs = directories[1];
        Assert.Equal("docs", docs.Name);
        Assert.Equal(0, docs.Parent);
        Assert.Equal(10, docs.Direct[3]);        // Documents
        Assert.Equal(5_000_000, docs.Direct[1]); // Video
        Assert.Equal(2, docs.Files);
        Assert.Equal((1UL << 48) | 30, docs.FileRef);
    }

    [Fact]
    public void SkipsDosTwinsDeletedRecordsMetafilesAndTornRecords()
    {
        var torn = Record(1, 1, 0, FileName(5, "torn.txt"), ResidentData(5));
        torn[510] = 0x11; // sector end no longer matches the update sequence number
        var tree = new MftTree(64);
        Assert.False(tree.Parse(torn, 40));
        tree.Parse(Record(5, 3, 0, FileName(5, ".")), 5);
        tree.Parse(Record(1, 1, 0, FileName(5, "LONGNA~1.TXT", ns: 2), FileName(5, "LongName.txt", ns: 1), ResidentData(100)), 30);
        tree.Parse(Record(1, 0, 0, FileName(5, "deleted.txt"), ResidentData(9)), 31); // not in use
        tree.Parse(Record(1, 1, 0, FileName(5, "$MFT"), NonResidentData(900_000_000)), 0); // metafile
        tree.Parse(Record(1, 1, 0, FileName(5, "$LogFile"), NonResidentData(900_000_000)), 2);
        var root = Emit(tree)[0];
        Assert.Equal(["LongName.txt"], NamesOf(root));
        Assert.Equal(100, root.Direct.Sum());
    }

    [Fact]
    public void MergesExtensionRecordsAndCountsEachHardLink()
    {
        var tree = new MftTree(64);
        tree.Parse(Record(5, 3, 0, FileName(5, ".")), 5);
        tree.Parse(Record(1, 3, 0, FileName(5, "one")), 30);
        tree.Parse(Record(1, 3, 0, FileName(5, "two")), 31);
        // File 40: its $DATA lives in extension record 41 (attribute list overflow); two hard links.
        tree.Parse(Record(1, 1, 0, FileName(30, "linked.log"), FileName(31, "alias.log")), 40);
        tree.Parse(Record(1, 1, 40, NonResidentData(4_096)), 41);
        var directories = Emit(tree);
        var one = directories.Single(directory => directory.Name == "one");
        var two = directories.Single(directory => directory.Name == "two");
        Assert.Equal(4_096, one.Direct.Sum());
        Assert.Equal(4_096, two.Direct.Sum());
        Assert.Equal(["linked.log"], NamesOf(one));
        Assert.Equal(["alias.log"], NamesOf(two));
    }

    [Fact]
    public void ReparsePointsAreListedButNeverFollowedOrCounted()
    {
        var tree = new MftTree(64);
        tree.Parse(Record(5, 3, 0, FileName(5, ".")), 5);
        tree.Parse(Record(1, 3, 0, FileName(5, "junction", attributes: 0x400 | 0x10000000)), 30);
        tree.Parse(Record(1, 1, 0, FileName(30, "hidden-behind-link.txt"), ResidentData(500)), 31);
        var directories = Emit(tree);
        var root = Assert.Single(directories);
        Assert.Equal(1, root.Links);
        Assert.Equal(0, root.Direct.Sum());
        Assert.Equal(["junction"], NamesOf(root));
        Assert.Equal(2, root.Flags[0] & 2); // flagged as a link
    }

    [Fact]
    public void DecodesDataRunsWithNegativeOffsets()
    {
        // run 1: 8 clusters at LCN 0x100; run 2: 4 clusters at 0x100 - 0x20 = 0xE0
        var runs = NonResidentData(12 * 4096, [0x21, 0x08, 0x00, 0x01, 0x11, 0x04, 0xE0, 0x00]);
        var record = Record(1, 1, 0, FileName(5, "$MFT"), runs);
        var decoded = NtfsVolume.ReadMftRuns(record, out var size);
        Assert.Equal(12 * 4096, size);
        Assert.Equal([(0x100L, 8L), (0xE0L, 4L)], decoded);
    }

    [Fact]
    public void SnapshotsRoundTripAndRejectCorruption()
    {
        var tree = BuildTree(
            (5, Record(5, 3, 0, FileName(5, "."))),
            (30, Record(1, 3, 0, FileName(5, "docs"))),
            (31, Record(1, 1, 0, FileName(30, "a.txt"), ResidentData(10))));
        var file = Path.Combine(_sandbox, "round.gmf");
        using (var stream = File.Create(file))
        using (var writer = new MftSnapshotFile.Writer(stream, @"X:\"))
            tree.Emit(@"X:\", writer.Write);
        using (var stream = File.OpenRead(file))
        {
            var read = MftSnapshotFile.Read(stream, @"X:\").ToList();
            Assert.Equal(["X:\\", "docs"], read.Select(directory => directory.Name));
            Assert.Equal(10, read[1].Direct[3]);
        }
        using (var stream = File.OpenRead(file))
            Assert.Throws<InvalidDataException>(() => MftSnapshotFile.Read(stream, @"Y:\").ToList());
        var bytes = File.ReadAllBytes(file);
        File.WriteAllBytes(file, bytes[..(bytes.Length / 2)]);
        using (var stream = File.OpenRead(file))
            Assert.ThrowsAny<Exception>(() => MftSnapshotFile.Read(stream, @"X:\").ToList());
    }

    // ----- import into the index -----

    private sealed class FakeProvider(Func<string, string?> snapshot) : IMftSnapshotProvider
    {
        public int Requests;
        public Task<string?> GetSnapshotAsync(string root, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(snapshot(root));
        }
    }

    private string WriteSnapshot(string root, params (string Name, int Parent, long Bytes, string[] Files)[] directories)
    {
        var file = Path.Combine(_sandbox, "import-" + Guid.NewGuid().ToString("N") + ".gmf");
        using var stream = File.Create(file);
        using var writer = new MftSnapshotFile.Writer(stream, root);
        var order = 0;
        foreach (var directory in directories)
        {
            var names = directory.Files.Append("\u0001").Where(name => name != "\u0001").ToArray();
            var chars = string.Concat(names.Select(name => name + "\0"));
            var record = new MftDirectoryRecord
            {
                Parent = directory.Parent, Name = directory.Name, FileRef = (ulong)(5000 + order++),
                Files = directory.Files.Length, NameChars = chars.ToCharArray(), NameLength = chars.Length,
                Flags = new byte[names.Length], NameCount = names.Length
            };
            record.Direct[3] = directory.Bytes;
            writer.Write(record);
        }
        return file;
    }

    private PersistentStorageIndex CreateWith(IMftSnapshotProvider? provider, string? root = null, string kind = "NTFS") => new(Cache,
        () => [new StorageVolume("Fixture", root ?? Root, kind, StorageVolumeKind.Local, 100000, 90000, [])],
        _ => new FakeJournal(), false, new StorageIndexOptions(SliceMilliseconds: 50, RestMilliseconds: 0, MftProvider: provider));

    [Fact]
    public async Task AFileTableSnapshotBuildsTheIndexWithoutReadingAnyFolder()
    {
        var snapshot = WriteSnapshot(Root,
            (Root, -1, 0, ["root-note.txt"]),
            ("alpha", 0, 4000, ["alpha-one.txt", "alpha-two.txt"]),
            ("beta", 0, 600, ["beta.txt"]));
        var provider = new FakeProvider(_ => snapshot);
        await using var index = CreateWith(provider);
        await index.StartAsync();
        await Until(() => index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready);
        Assert.Equal(0, index.DirectoryReadCount);
        Assert.Equal(1, provider.Requests);
        var root = (await index.GetFolderAsync(Root))!;
        Assert.Equal(4600, root.Bytes);
        Assert.Equal(["alpha", "beta"], root.Children.Select(child => child.Name).Order());
        Assert.Equal(4000, (await index.GetFolderAsync(Path.Combine(Root, "alpha")))!.Bytes);
        var hits = index.SearchNames(new SearchQuery("alpha", new FsPath(Root)), default);
        Assert.NotNull(hits); // names came from the snapshot (the files do not exist, so they are dropped as vanished)
        Assert.DoesNotContain(hits!, hit => hit.Entry.Name.Contains("alpha-one"));
    }

    [Fact]
    public async Task AnImportIsNotFollowedByAFullRescanEvenWithoutAChangeJournal()
    {
        Directory.CreateDirectory(Path.Combine(Root, "alpha"));
        var snapshot = WriteSnapshot(Root, (Root, -1, 0, []), ("alpha", 0, 123, []), ("beta", 0, 5, []));
        await using var index = new PersistentStorageIndex(Cache,
            () => [new StorageVolume("Fixture", Root, "NTFS", StorageVolumeKind.Local, 100000, 90000, [])],
            _ => new NoJournal(), false, new StorageIndexOptions(SliceMilliseconds: 50, RestMilliseconds: 0,
                MftProvider: new FakeProvider(_ => snapshot)));
        await index.StartAsync();
        await Until(() => index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready);
        await Task.Delay(500);
        Assert.Equal(0, index.DirectoryReadCount);
        Assert.Equal(128, (await index.GetFolderAsync(Root))!.Bytes);
    }

    private sealed class NoJournal : IVolumeChangeJournal
    {
        public JournalCursor? Capture() => null;
        public JournalChanges? ReadSince(JournalCursor cursor, CancellationToken ct) => null;
        public ulong DirectoryId(string path) => 0;
        public void Dispose() { }
    }

    [Fact]
    public async Task ChangesAfterAnImportCorrectTheSnapshotThroughNormalRescans()
    {
        Directory.CreateDirectory(Path.Combine(Root, "alpha"));
        File.WriteAllBytes(Path.Combine(Root, "alpha", "real.txt"), new byte[40]);
        var snapshot = WriteSnapshot(Root, (Root, -1, 0, []), ("alpha", 0, 9999, ["ghost.txt"]));
        await using var index = CreateWith(new FakeProvider(_ => snapshot));
        await index.StartAsync();
        await Until(() => index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready);
        Assert.Equal(9999, (await index.GetFolderAsync(Path.Combine(Root, "alpha")))!.Bytes);
        index.NotifyChanges([new FsChange(FsChangeKind.Changed, new FsPath(Path.Combine(Root, "alpha", "real.txt")))]);
        await Until(async () => (await index.GetFolderAsync(Path.Combine(Root, "alpha")))!.Bytes == 40);
        Assert.Equal(40, (await index.GetFolderAsync(Root))!.Bytes);
    }

    [Fact]
    public async Task ABadSnapshotOrNoProviderFallsBackToScanningFolders()
    {
        Directory.CreateDirectory(Path.Combine(Root, "alpha"));
        File.WriteAllBytes(Path.Combine(Root, "alpha", "real.txt"), new byte[40]);
        var broken = Path.Combine(_sandbox, "broken.gmf");
        File.WriteAllText(broken, "not a snapshot");
        await using (var index = CreateWith(new FakeProvider(_ => broken)))
        {
            await index.StartAsync();
            await Until(() => index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready);
            Assert.Equal(40, (await index.GetFolderAsync(Root))!.Bytes);
            Assert.True(index.DirectoryReadCount >= 2);
        }
        Directory.Delete(Cache, true);
        await using var declined = CreateWith(new FakeProvider(_ => null));
        await declined.StartAsync();
        await Until(() => declined.Volumes.Count == 1 && declined.Volumes[0].State == StorageIndexState.Ready);
        Assert.Equal(40, (await declined.GetFolderAsync(Root))!.Bytes);
    }

    [Fact]
    public async Task OnlyNtfsVolumesAskForAFileTableSnapshot()
    {
        var provider = new FakeProvider(_ => null);
        await using var index = CreateWith(provider, kind: "exFAT");
        await index.StartAsync();
        await Until(() => index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready);
        Assert.Equal(0, provider.Requests);
    }

    // ----- scope: a search runs only where the user is -----

    [Fact]
    public async Task SearchRunsOnlyInTheVolumeOrFolderTheUserIsIn()
    {
        var second = Path.Combine(_sandbox, "second-drive");
        foreach (var (volume, tag) in new[] { (Root, "c"), (second, "d") })
        {
            Directory.CreateDirectory(Path.Combine(volume, "work"));
            File.WriteAllText(Path.Combine(volume, "work", $"invoice-{tag}.txt"), "x");
            File.WriteAllText(Path.Combine(volume, $"invoice-root-{tag}.txt"), "x");
        }
        await using var index = new PersistentStorageIndex(Cache,
            () => [new StorageVolume("C", Root, "NTFS", StorageVolumeKind.Local, 1000, 500, []),
                new StorageVolume("D", second, "NTFS", StorageVolumeKind.Local, 1000, 500, [])],
            _ => new FakeJournal(), false, new StorageIndexOptions(SliceMilliseconds: 50, RestMilliseconds: 0));
        await index.StartAsync();
        await Until(() => index.Volumes.Count == 2 && index.Volumes.All(volume => volume.State == StorageIndexState.Ready));

        string[] Names(IReadOnlyList<SearchHit>? hits) => hits!.Select(hit => hit.Entry.Name).Order().ToArray();
        Assert.Equal(["invoice-c.txt", "invoice-root-c.txt"], Names(index.SearchNames(new SearchQuery("invoice", new FsPath(Root)), default)));
        Assert.Equal(["invoice-d.txt", "invoice-root-d.txt"], Names(index.SearchNames(new SearchQuery("invoice", new FsPath(second)), default)));
        Assert.Equal(["invoice-c.txt"], Names(index.SearchNames(new SearchQuery("invoice", new FsPath(Path.Combine(Root, "work"))), default)));
        Assert.Equal(4, index.SearchNames(new SearchQuery("invoice"), default)!.Count); // no scope: every drive
        Assert.Null(index.SearchNames(new SearchQuery("invoice", new FsPath(Path.Combine(_sandbox, "not-indexed"))), default));
    }

    // ----- content search -----

    private void Write(string relative, string text, Encoding? encoding = null)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
    }

    private static async Task<List<SearchHit>> Collect(ISearchService service, string text, string? scope, int limit = 100)
    {
        var hits = new List<SearchHit>();
        await foreach (var hit in service.QueryAsync(new SearchQuery(text, scope is null ? null : new FsPath(scope), limit), CancellationToken.None))
            hits.Add(hit);
        return hits;
    }

    private void SeedContent()
    {
        Write(@"notes\meeting.txt", "Quarterly INVOICE total is due; budget approved.");
        Write(@"notes\other.md", "nothing relevant here");
        Write(@"code\app.cs", "// handles the invoice and the budget\nclass A {}");
        Write(@"code\wide.txt", "utf16 invoice budget", Encoding.Unicode);
        File.WriteAllBytes(Path.Combine(Root, "code", "blob.bin"), Encoding.ASCII.GetBytes("invoice budget"));
        File.WriteAllBytes(Path.Combine(Root, "code", "fake.txt"), [0x69, 0x6E, 0x76, 0x6F, 0x69, 0x63, 0x65, 0, 0, 0]);
        Write(@"deep\a\b\c\late.txt", new string('x', 200_000) + " the invoice and budget appear late");
    }

    [Fact]
    public async Task ContentSearchFindsTextInsideFilesUsingTheIndexAndTheLiveWalk()
    {
        SeedContent();
        await using var index = CreateWith(null);
        await index.StartAsync();
        await Until(() => index.Volumes.Count == 1 && index.Volumes[0].State == StorageIndexState.Ready);
        var indexed = new IndexedSearchService(index, new LocalSearchService());
        var live = new LocalSearchService();
        foreach (var service in new ISearchService[] { indexed, live })
        {
            var both = (await Collect(service, "content:invoice budget", Root)).Select(hit => hit.Entry.Name).Order().ToArray();
            Assert.Equal(["app.cs", "late.txt", "meeting.txt", "wide.txt"], both);
            Assert.Equal(["meeting.txt"], (await Collect(service, "content:\"INVOICE total\"", Root)).Select(hit => hit.Entry.Name));
            Assert.Equal(["app.cs"], (await Collect(service, @"content:budget code\app", Root)).Select(hit => hit.Entry.Name));
            Assert.Empty(await Collect(service, "content:zzz-not-present", Root));
            Assert.Equal(2, (await Collect(service, "content:invoice", Root, limit: 2)).Count);
            Assert.DoesNotContain("blob.bin", (await Collect(service, "content:invoice", Root)).Select(hit => hit.Entry.Name));
            Assert.DoesNotContain("fake.txt", (await Collect(service, "content:invoice", Root)).Select(hit => hit.Entry.Name));
        }
        var scoped = await Collect(indexed, "content:invoice", Path.Combine(Root, "notes"));
        Assert.Equal(["meeting.txt"], scoped.Select(hit => hit.Entry.Name));
    }

    [Fact]
    public async Task ContentSearchStopsPromptlyWhenCancelled()
    {
        for (var number = 0; number < 300; number++) Write($"many{Path.DirectorySeparatorChar}f{number}.txt", new string('y', 50_000));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        var started = DateTime.UtcNow;
        try
        {
            await foreach (var _ in new LocalSearchService().QueryAsync(
                               new SearchQuery("content:never-found-text", new FsPath(Root)), cancel.Token)) { }
        }
        catch (OperationCanceledException) { }
        Assert.True((DateTime.UtcNow - started).TotalSeconds < 10);
    }

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < end) { if (condition()) return; await Task.Delay(30); }
        Assert.True(condition(), "The expected state was not reached.");
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < end) { if (await condition()) return; await Task.Delay(30); }
        Assert.True(await condition(), "The expected state was not reached.");
    }

    private sealed class FakeJournal : IVolumeChangeJournal
    {
        private static readonly ConcurrentDictionary<string, ulong> Ids = new(StringComparer.OrdinalIgnoreCase);
        private static long _next = 2_000_000;
        public JournalCursor Capture() => new(9, 0);
        public JournalChanges ReadSince(JournalCursor cursor, CancellationToken ct) => new(cursor, []);
        public ulong DirectoryId(string path) => Ids.GetOrAdd(path, _ => (ulong)Interlocked.Increment(ref _next));
        public void Dispose() { }
    }

    public void Dispose() { if (Directory.Exists(_sandbox)) Directory.Delete(_sandbox, true); }
}
