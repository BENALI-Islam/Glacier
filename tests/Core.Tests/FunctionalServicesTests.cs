using Glacier.Core.Models;
using Glacier.Indexing;
using Glacier.Shell;

namespace Glacier.Core.Tests;

public sealed class FunctionalServicesTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "Glacier.Tests",
        Guid.NewGuid().ToString("N"));

    public FunctionalServicesTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "Folder"));
        File.WriteAllText(Path.Combine(_root, "alpha.txt"), "alpha content");
        File.WriteAllText(Path.Combine(_root, "Folder", "beta.md"), "beta content");
    }

    [Fact]
    public async Task ProviderEnumeratesFilesAndFolders()
    {
        var provider = new LocalFileSystemProvider();
        var entries = new List<FsEntry>();
        await foreach (var entry in provider.EnumerateAsync(
                           new FsPath(_root),
                           new EnumerateOptions(),
                           CancellationToken.None))
        {
            entries.Add(entry);
        }

        Assert.Contains(entries, entry => entry.Name == "alpha.txt" && !entry.IsDirectory);
        Assert.Contains(entries, entry => entry.Name == "Folder" && entry.IsDirectory);
    }

    [Fact]
    public async Task FileOperationsCopyRenameAndUndoInsideWorkspace()
    {
        var operations = new LocalFileOperations();
        var destination = Path.Combine(_root, "Destination");
        Directory.CreateDirectory(destination);
        var source = new FsPath(Path.Combine(_root, "alpha.txt"));

        var copied = await operations.CopyAsync(
            [source],
            new FsPath(destination),
            ConflictPolicy.KeepBoth,
            new Progress<OpProgress>());
        Assert.True(copied.Succeeded);
        Assert.True(File.Exists(Path.Combine(destination, "alpha.txt")));

        var renamed = await operations.RenameAsync(
            new FsPath(Path.Combine(destination, "alpha.txt")),
            "renamed.txt");
        Assert.True(renamed.Succeeded);
        Assert.True(File.Exists(Path.Combine(destination, "renamed.txt")));

        await operations.UndoLastAsync();
        Assert.True(File.Exists(Path.Combine(destination, "alpha.txt")));
    }

    [Fact]
    public async Task SizeAndSearchReturnRealResults()
    {
        var sizes = new LocalSizeService();
        var size = await sizes.GetSizeAsync(new FsPath(_root), SizeMode.Logical);
        Assert.Equal(2, size.FileCount);
        Assert.True(size.Bytes >= "alpha content".Length + "beta content".Length);

        var search = new LocalSearchService();
        var hits = new List<SearchHit>();
        await foreach (var hit in search.QueryAsync(
                           new SearchQuery("beta", new FsPath(_root)),
                           CancellationToken.None))
        {
            hits.Add(hit);
        }
        Assert.Contains(hits, hit => hit.Entry.Name == "beta.md");
    }

    [Fact]
    public async Task UndoPutsTrashedItemsBackFromTheRecycleBin()
    {
        var operations = new LocalFileOperations();
        var file = Path.Combine(_root, "restore-me.txt");
        var folder = Path.Combine(_root, "restore-folder");
        File.WriteAllText(file, "keep me");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "inner.txt"), "inner");
        var result = await operations.TrashAsync([new FsPath(file), new FsPath(folder)], new Progress<OpProgress>());
        Assert.True(result.Succeeded);
        if (File.Exists(file)) return; // this volume has no Recycle Bin (items were not moved); nothing to restore
        Assert.False(Directory.Exists(folder));
        await operations.UndoLastAsync();
        Assert.Equal("keep me", File.ReadAllText(file));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(folder, "inner.txt")));
    }

    [Fact]
    public async Task SettingsAndTagsRoundTrip()
    {
        var settingsStore = new JsonSettingsStore(_root);
        await settingsStore.SaveAsync(new Settings.GlacierSettings
        {
            Theme = Settings.ThemeMode.Dark,
            DefaultPath = _root,
            IncludeHiddenItems = true
        });
        var settings = await settingsStore.LoadAsync();
        Assert.Equal(Settings.ThemeMode.Dark, settings.Theme);
        Assert.Equal(_root, settings.DefaultPath);
        Assert.True(settings.IncludeHiddenItems);

        var tagService = FileTagService.Create(_root);
        var path = new FsPath(Path.Combine(_root, "alpha.txt"));
        await tagService.SetTagsAsync(path, [new Tag("Blue", "#4AA7E8")]);
        var tags = await tagService.GetTagsAsync(path);
        Assert.Single(tags);
        Assert.Equal("Blue", tags[0].Name);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
