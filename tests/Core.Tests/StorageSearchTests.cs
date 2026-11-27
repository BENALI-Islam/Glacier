using System.Collections.Concurrent;
using Glacier.Core.Models;
using Glacier.Indexing;

namespace Glacier.Core.Tests;

public sealed class StorageSearchTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), "Glacier.Search.Tests", Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_sandbox, "drive");
    private string Cache => Path.Combine(_sandbox, "cache");

    public StorageSearchTests()
    {
        Touch("docs", "Quarterly Report.pdf");
        Touch("docs", "report.txt");
        Touch("docs", "notes.md");
        Touch("docs", "archive", "Report-final.docx");
        Touch("music", "song.MP3");
        Touch("music", "my report song.mp3");
        Directory.CreateDirectory(Path.Combine(Root, "Reports"));
    }

    private void Touch(params string[] parts)
    {
        var path = Path.Combine([Root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[10]);
    }

    private PersistentStorageIndex Create(bool watch = false) => new(Cache,
        () => [new StorageVolume("Fixture", Root, "NTFS", StorageVolumeKind.Local, 100000, 90000, [])],
        _ => new FakeJournal(), watch, new StorageIndexOptions(SliceMilliseconds: 50, RestMilliseconds: 0));

    private static async Task<List<SearchHit>> Query(PersistentStorageIndex index, string text, string? scope = null, int limit = 100)
    {
        IReadOnlyList<SearchHit>? hits = null;
        await Until(() => (hits = index.SearchNames(new SearchQuery(text, scope is null ? null : new FsPath(scope), limit), default)) is not null);
        return hits!.ToList();
    }

    [Fact]
    public async Task FindsFilesAndFoldersCaseInsensitivelyAndRanksBestFirst()
    {
        await using var index = Create();
        await index.StartAsync();
        var hits = await Query(index, "REPORT");
        var names = hits.Select(hit => hit.Entry.Name).ToArray();
        Assert.Equal(["Reports", "report.txt"], names.Take(2)); // prefix matches first, shorter name first
        Assert.Equal("Reports", names[0]);
        Assert.Contains("Reports", names);
        Assert.Contains("Quarterly Report.pdf", names);
        Assert.Contains("my report song.mp3", names);
        Assert.Contains("Report-final.docx", names);
        Assert.DoesNotContain("notes.md", names);
        Assert.True(hits.Single(hit => hit.Entry.Name == "Reports").Entry.IsDirectory);
        Assert.All(hits, hit => Assert.True(File.Exists(hit.Entry.Path.Value) || Directory.Exists(hit.Entry.Path.Value)));
        Assert.Equal(10, hits.Single(hit => hit.Entry.Name == "report.txt").Entry.LogicalSize);
    }

    [Fact]
    public async Task MultipleTermsMustAllMatchAndWildcardsMatchTheWholeName()
    {
        await using var index = Create();
        await index.StartAsync();
        Assert.Equal(["my report song.mp3"], (await Query(index, "report song")).Select(hit => hit.Entry.Name));
        Assert.Equal(["notes.md"], (await Query(index, "*.md")).Select(hit => hit.Entry.Name));
        Assert.Equal(new[] { "song.MP3", "my report song.mp3" }.Order(),(await Query(index, "*.mp3")).Select(hit => hit.Entry.Name).Order());
        Assert.Equal(["report.txt"], (await Query(index, "rep?rt.t*")).Select(hit => hit.Entry.Name));
        Assert.Equal(["my report song.mp3"], (await Query(index, "\"my report\"")).Select(hit => hit.Entry.Name));
        Assert.Empty(await Query(index, "zzz-no-such-file"));
    }

    [Fact]
    public async Task PathTermsAndScopeRestrictResults()
    {
        await using var index = Create();
        await index.StartAsync();
        var inArchive = await Query(index, @"archive\report");
        Assert.Equal(["Report-final.docx"], inArchive.Select(hit => hit.Entry.Name));
        var scoped = await Query(index, "report", Path.Combine(Root, "music"));
        Assert.Equal(["my report song.mp3"], scoped.Select(hit => hit.Entry.Name));
        Assert.All(scoped, hit => Assert.StartsWith(Path.Combine(Root, "music"), hit.Entry.Path.Value));
    }

    [Fact]
    public async Task PathTermsMatchTheParentFolderAndTheNameQuickly()
    {
        await using var index = Create();
        await index.StartAsync();
        Assert.Equal(["Report-final.docx"], (await Query(index, @"docs\archive\Report-final")).Select(hit => hit.Entry.Name));
        Assert.Equal(["Report-final.docx"], (await Query(index, @"archive\final")).Select(hit => hit.Entry.Name));
        Assert.Empty(await Query(index, @"music\Report-final"));           // right name, wrong parent folder
        Assert.Equal(["Report-final.docx"], (await Query(index, Path.Combine(Root, "docs", "archive") + @"\Report")).Select(hit => hit.Entry.Name));
        // A trailing separator means "everything inside such a folder".
        var inside = (await Query(index, @"music\")).Select(hit => hit.Entry.Name).Order().ToArray();
        Assert.Equal(new[] { "my report song.mp3", "song.MP3" }.Order(), inside);
        Assert.Equal(["my report song.mp3"], (await Query(index, @"music\ song report")).Select(hit => hit.Entry.Name));
    }

    [Fact]
    public async Task SearchAnswersFromTheIndexedPartWhileTheDriveIsStillBeingBuilt()
    {
        for (var number = 0; number < 40; number++) Touch($"batch{number:00}", $"unique-item-{number:00}.txt");
        await using var index = new PersistentStorageIndex(Cache,
            () => [new StorageVolume("Fixture", Root, "NTFS", StorageVolumeKind.Local, 100000, 90000, [])],
            _ => new FakeJournal(), false, new StorageIndexOptions(SliceMilliseconds: 1, RestMilliseconds: 200));
        await index.StartAsync();
        IReadOnlyList<SearchHit>? hits = null;
        var complete = true;
        await Until(() =>
        {
            hits = index.SearchNames(new SearchQuery("unique-item", new FsPath(Root), 250), default, out complete, allowPartial: true);
            return hits is { Count: > 0 };
        });
        Assert.False(complete);                    // answered while indexing, from what exists so far
        Assert.True(hits!.Count < 40);
        Assert.Null(index.SearchNames(new SearchQuery("unique-item", new FsPath(Root), 250), default)); // strict mode still waits
        // Once indexing completes the same query returns everything.
        await Until(() => index.Volumes[0].State == StorageIndexState.Ready &&
            index.SearchNames(new SearchQuery("unique-item", new FsPath(Root), 250), default) is { Count: 40 });
    }

    [Fact]
    public async Task LimitKeepsTheBestMatchesNotJustTheFirstFound()
    {
        for (var number = 0; number < 300; number++) Touch("bulk", $"xx-notes-{number:000}.log");
        Touch("zz", "notes");
        await using var index = Create();
        await index.StartAsync();
        var hits = await Query(index, "notes", limit: 5);
        Assert.Equal(5, hits.Count);
        Assert.Equal("notes", hits[0].Entry.Name);   // exact match beats 300 earlier substring matches
        Assert.Equal("notes.md", hits[1].Entry.Name); // then prefix matches
    }

    [Fact]
    public async Task ChangesAreSearchableWithoutRebuildingTheIndex()
    {
        await using var index = Create();
        await index.StartAsync();
        await Query(index, "report");
        var reads = index.DirectoryReadCount;

        Touch("docs", "brand-new-budget.xlsx");
        File.Delete(Path.Combine(Root, "docs", "report.txt"));
        index.NotifyChanges([new FsChange(FsChangeKind.Changed, new FsPath(Path.Combine(Root, "docs", "brand-new-budget.xlsx"))),
            new FsChange(FsChangeKind.Deleted, new FsPath(Path.Combine(Root, "docs", "report.txt")))]);
        await Until(async () => (await Query(index, "budget")).Count == 1 && (await Query(index, "report.txt")).Count == 0);
        Assert.Equal(1, index.DirectoryReadCount - reads);

        Directory.Move(Path.Combine(Root, "docs", "archive"), Path.Combine(Root, "music", "archive"));
        index.NotifyChanges([new FsChange(FsChangeKind.Renamed, new FsPath(Path.Combine(Root, "music", "archive")),
            new FsPath(Path.Combine(Root, "docs", "archive")))]);
        await Until(async () => (await Query(index, "report-final")).SingleOrDefault()?.Entry.Path.Value ==
                                Path.Combine(Root, "music", "archive", "Report-final.docx"));

        Directory.Delete(Path.Combine(Root, "music", "archive"), true);
        index.NotifyChanges([new FsChange(FsChangeKind.Deleted, new FsPath(Path.Combine(Root, "music", "archive")))]);
        await Until(async () => (await Query(index, "report-final")).Count == 0);
    }

    [Fact]
    public async Task WarmStartSearchesTheSavedIndexWithoutReadingFolders()
    {
        await using (var index = Create()) { await index.StartAsync(); await Query(index, "report"); await Task.Delay(300); }
        await using var reopened = Create();
        await reopened.StartAsync();
        var hits = await Query(reopened, "report");
        Assert.Equal(5, hits.Count);
        Assert.Equal(0, reopened.DirectoryReadCount);
    }

    [Fact]
    public async Task AMissingOrOldNameIndexIsRebuiltInTheBackground()
    {
        await using (var index = Create()) { await index.StartAsync(); await Query(index, "report"); await Task.Delay(300); }
        foreach (var file in Directory.GetFiles(Cache, "*.names.gz")) File.Delete(file);
        await using var reopened = Create();
        await reopened.StartAsync();
        var hits = await Query(reopened, "report"); // waits until the rebuild finished; falls back meanwhile
        Assert.Equal(5, hits.Count);
        Assert.True(reopened.DirectoryReadCount > 0);
    }

    [Fact]
    public async Task HeavyChurnCompactsWithoutLosingOrDuplicatingEntries()
    {
        for (var number = 0; number < 5000; number++) Touch("churn", $"item-{number:0000}.dat");
        await using var index = Create();
        await index.StartAsync();
        Assert.Equal(5000, (await Query(index, "item-", limit: 6000)).Count);
        for (var round = 0; round < 3; round++)
        {
            File.WriteAllBytes(Path.Combine(Root, "churn", $"item-0000.dat"), new byte[round + 1]);
            index.NotifyChanges([new FsChange(FsChangeKind.Changed, new FsPath(Path.Combine(Root, "churn", "item-0000.dat")))]);
            await Until(() => Task.FromResult(index.Volumes[0].State == StorageIndexState.Ready));
            var hits = await Query(index, "item-", limit: 6000);
            Assert.Equal(5000, hits.Count);
            Assert.Equal(5000, hits.Select(hit => hit.Entry.Path.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact]
    public async Task TheServiceFallsBackToALiveWalkUntilTheIndexIsReady()
    {
        await using var index = Create(); // never started: nothing indexed yet
        var service = new IndexedSearchService(index, new LocalSearchService());
        var hits = new List<SearchHit>();
        await foreach (var hit in service.QueryAsync(new SearchQuery("song", new FsPath(Root)), CancellationToken.None)) hits.Add(hit);
        Assert.Equal(2, hits.Count);
        Assert.Equal("song.MP3", hits[0].Entry.Name);
    }

    [Fact]
    public async Task TheLiveWalkRanksEverythingItVisitsAndHonoursTheLimit()
    {
        for (var number = 0; number < 400; number++) Touch("a-bulk", $"xx-target-{number:000}.log");
        Touch("zz-last", "target");
        var hits = new List<SearchHit>();
        await foreach (var hit in new LocalSearchService().QueryAsync(new SearchQuery("target", new FsPath(Root), 3), CancellationToken.None))
            hits.Add(hit);
        Assert.Equal(3, hits.Count);
        Assert.Equal("target", hits[0].Entry.Name);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < end) { if (await condition()) return; await Task.Delay(30); }
        Assert.True(await condition(), "The expected state was not reached.");
    }

    private static Task Until(Func<bool> condition) => Until(() => Task.FromResult(condition()));

    private sealed class FakeJournal : IVolumeChangeJournal
    {
        private static readonly ConcurrentDictionary<string, ulong> Ids = new(StringComparer.OrdinalIgnoreCase);
        private static long _next = 1_000_000;
        public JournalCursor Capture() => new(7, 0);
        public JournalChanges ReadSince(JournalCursor cursor, CancellationToken ct) => new(cursor, []);
        public ulong DirectoryId(string path) => Ids.GetOrAdd(path, _ => (ulong)Interlocked.Increment(ref _next));
        public void Dispose() { }
    }

    public void Dispose() { if (Directory.Exists(_sandbox)) Directory.Delete(_sandbox, true); }
}
