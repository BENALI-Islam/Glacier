using System.Diagnostics;
using Glacier.Core.Models;
using Glacier.Shell;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace Glacier.Core.Tests;

public sealed class FileTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Glacier.Tests", Guid.NewGuid().ToString("N"));
    private readonly LocalFileOperations _operations = new();
    private readonly IProgress<OpProgress> _progress = new InlineProgress(_ => { });
    private readonly List<string> _junctions = [];

    public FileTransferTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RejectsFolderTransfersIntoTheirOwnTree(bool move, bool child)
    {
        var source = MakeFolder("Source");
        var destination = child ? MakeFolder("Source", "Child") : source;
        var file = Path.Combine(source, "keep.txt");
        await File.WriteAllTextAsync(file, "original");

        var result = await Transfer([source], destination, move);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Contains("subfolders"));
        Assert.Equal("original", await File.ReadAllTextAsync(file));
        Assert.False(Directory.Exists(Path.Combine(destination, "Source")));
    }

    [Fact]
    public async Task SamePathReplacementPreservesTheOriginal()
    {
        var source = Path.Combine(_root, "keep.txt");
        await File.WriteAllTextAsync(source, "original");

        var result = await _operations.CopyAsync([new FsPath(source)], new FsPath(_root), ConflictPolicy.Replace, _progress);

        Assert.False(result.Succeeded);
        Assert.Equal("original", await File.ReadAllTextAsync(source));
    }

    [Fact]
    public async Task ReplacingAnAncestorOfTheSourcePreservesTheWholeTree()
    {
        var source = MakeFolder("Source", "Source");
        var file = Path.Combine(source, "keep.txt");
        await File.WriteAllTextAsync(file, "original");
        var result = await _operations.CopyAsync([new FsPath(source)], new FsPath(_root), ConflictPolicy.Replace, _progress);
        Assert.False(result.Succeeded);
        Assert.Equal("original", await File.ReadAllTextAsync(file));
        Assert.Single(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task MovingToTheSameFolderDoesNotRenameOrCreateAnUndoEntry()
    {
        var source = MakeFolder("Source");
        var result = await Transfer([source], _root, move: true);
        Assert.True(result.Succeeded);
        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(source + " 2"));
        await _operations.UndoLastAsync();
        Assert.True(Directory.Exists(source));
    }

    [Fact]
    public async Task CopyInPlaceKeepsBothAndUndoRemovesOnlyTheCopy()
    {
        var source = Path.Combine(_root, "keep.txt");
        await File.WriteAllTextAsync(source, "original");
        Assert.True((await Transfer([source], _root)).Succeeded);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_root, "keep 2.txt")));
        await _operations.UndoLastAsync();
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(Path.Combine(_root, "keep 2.txt")));
    }

    [Fact]
    public async Task SimilarFolderPrefixesAreNotMistakenForDescendants()
    {
        var source = MakeFolder("Source");
        var destination = MakeFolder("Source-other");
        await File.WriteAllTextAsync(Path.Combine(source, "file.txt"), "contents");
        Assert.True((await Transfer([source], destination)).Succeeded);
        Assert.True(File.Exists(Path.Combine(destination, "Source", "file.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransfersOverlappingSearchResultsOnlyOnce(bool move)
    {
        var source = MakeFolder("Source");
        var child = Path.Combine(source, "file.txt");
        await File.WriteAllTextAsync(child, "contents");
        var destination = MakeFolder("Destination");
        Assert.True((await Transfer([child, source, source + Path.DirectorySeparatorChar], destination, move)).Succeeded);
        Assert.True(File.Exists(Path.Combine(destination, "Source", "file.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "file.txt")));
        Assert.Single(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public async Task CancellationRetainsUndoForEarlierCompletedItems()
    {
        var first = Path.Combine(_root, "first.txt");
        var second = Path.Combine(_root, "second.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        var destination = MakeFolder("Destination");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(value =>
        {
            if (value.Completed == 1) cancellation.Cancel();
        });
        var result = await _operations.CopyAsync([new FsPath(first), new FsPath(second)],
            new FsPath(destination), ConflictPolicy.KeepBoth, progress, cancellation.Token);
        Assert.True(result.Cancelled);
        Assert.True(File.Exists(Path.Combine(destination, "first.txt")));
        await _operations.UndoLastAsync();
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public async Task FailedUndoCanBeRetriedWithoutLosingItsHistory()
    {
        var source = Path.Combine(_root, "file.txt");
        await File.WriteAllTextAsync(source, "original");
        var destination = MakeFolder("Destination");
        Assert.True((await Transfer([source], destination, move: true)).Succeeded);
        await File.WriteAllTextAsync(source, "conflict");
        await Assert.ThrowsAsync<IOException>(() => _operations.UndoLastAsync());
        Assert.Equal("conflict", await File.ReadAllTextAsync(source));
        File.Delete(source);
        await _operations.UndoLastAsync();
        Assert.Equal("original", await File.ReadAllTextAsync(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public async Task UndoDoesNotMergeAMovedFolderIntoANewFolderAtTheOldPath()
    {
        var source = MakeFolder("Source");
        await File.WriteAllTextAsync(Path.Combine(source, "original.txt"), "original");
        var destination = MakeFolder("Destination");
        Assert.True((await Transfer([source], destination, move: true)).Succeeded);
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "new.txt"), "new contents");
        await Assert.ThrowsAsync<IOException>(() => _operations.UndoLastAsync());
        Assert.False(File.Exists(Path.Combine(source, "original.txt")));
        Assert.True(File.Exists(Path.Combine(destination, "Source", "original.txt")));
        Assert.Equal("new contents", await File.ReadAllTextAsync(Path.Combine(source, "new.txt")));
    }

    [Fact]
    public async Task DriveRootTransferIsRejectedBeforeModifyingTheDestination()
    {
        var result = await Transfer([Path.GetPathRoot(_root)!], _root);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Contains("drive root"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task JunctionAliasCannotBypassTheDescendantGuard()
    {
        var source = MakeFolder("Source");
        var child = MakeFolder("Source", "Child");
        var alias = Path.Combine(_root, "Alias");
        CreateJunction(alias, child);
        var result = await Transfer([source], alias);
        Assert.False(result.Succeeded);
        Assert.Empty(Directory.EnumerateFileSystemEntries(child));
    }

    [Fact]
    public async Task RecursiveCopyRejectsJunctionLoopsWithoutFollowingThem()
    {
        var source = MakeFolder("Source");
        CreateJunction(Path.Combine(source, "Loop"), source);
        var result = await Transfer([source], MakeFolder("Destination"));
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Contains("junctions"));
        Assert.False(Directory.Exists(Path.Combine(_root, "Destination", "Source", "Loop")));
    }

    [Theory]
    [InlineData(@"C:\source\a.txt", @"C:\target", DragDropModifiers.None, DataPackageOperation.Move)]
    [InlineData(@"C:\source\a.txt", @"D:\target", DragDropModifiers.None, DataPackageOperation.Copy)]
    [InlineData(@"C:\source\a.txt", @"C:\target", DragDropModifiers.Control, DataPackageOperation.Copy)]
    [InlineData(@"C:\source\a.txt", @"C:\target", DragDropModifiers.Alt, DataPackageOperation.Copy)]
    [InlineData(@"C:\source\a.txt", @"D:\target", DragDropModifiers.Shift, DataPackageOperation.Move)]
    [InlineData(@"\\server\share\a.txt", @"\\server\other", DragDropModifiers.None, DataPackageOperation.Copy)]
    public void DropModifiersAndVolumesChooseTheExpectedOperation(
        string source, string destination, DragDropModifiers modifiers, DataPackageOperation expected)
    {
        Assert.Equal(expected, WindowsFileTransfer.ChooseDropOperation(
            DataPackageOperation.Copy | DataPackageOperation.Move, modifiers, [new FsPath(source)], new FsPath(destination)));
    }

    [Fact]
    public void DropHonorsTheOperationsAllowedByTheSource()
    {
        FsPath[] sources = [new(@"C:\source\a.txt")];
        var destination = new FsPath(@"C:\target");
        Assert.Equal(DataPackageOperation.Copy, WindowsFileTransfer.ChooseDropOperation(
            DataPackageOperation.Copy, DragDropModifiers.None, sources, destination));
        Assert.Equal(DataPackageOperation.None, WindowsFileTransfer.ChooseDropOperation(
            DataPackageOperation.Copy, DragDropModifiers.Shift, sources, destination));
        Assert.Equal(DataPackageOperation.None, WindowsFileTransfer.ChooseDropOperation(
            DataPackageOperation.Link, DragDropModifiers.None, sources, destination));
    }

    [Fact]
    public async Task WindowsStoragePackageRoundTripsFilesAndFolders()
    {
        var folder = MakeFolder("Folder");
        var file = Path.Combine(_root, "file.txt");
        await File.WriteAllTextAsync(file, "contents");
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Move };
        await WindowsFileTransfer.SetItemsAsync(package, [new FsPath(folder), new FsPath(file)]);
        var view = package.GetView();
        var paths = await WindowsFileTransfer.ReadPathsAsync(view);
        Assert.Equal(new[] { folder, file }, paths.Select(path => path.Value));
        Assert.Equal(DataPackageOperation.Move, view.RequestedOperation);
    }

    [Fact]
    public async Task DelayedDragProviderSuppliesRealWindowsStorageItems()
    {
        var file = Path.Combine(_root, "file.txt");
        await File.WriteAllTextAsync(file, "contents");
        Exception? providerError = null;
        var package = new DataPackage();
        WindowsFileTransfer.SetDeferredItems(package, [new FsPath(file)], ex => providerError = ex);
        var paths = await WindowsFileTransfer.ReadPathsAsync(package.GetView()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(providerError);
        Assert.Equal(file, Assert.Single(paths).Value);
    }

    private Task<OpResult> Transfer(string[] sources, string destination, bool move = false) => move
        ? _operations.MoveAsync(sources.Select(path => new FsPath(path)), new FsPath(destination), ConflictPolicy.KeepBoth, _progress)
        : _operations.CopyAsync(sources.Select(path => new FsPath(path)), new FsPath(destination), ConflictPolicy.KeepBoth, _progress);

    [Fact]
    public async Task CopyReportsBytesBeforeCompletionAndPreservesContents()
    {
        var source = Path.Combine(_root, "large.bin");
        var content = new byte[3 * 1024 * 1024];
        Random.Shared.NextBytes(content);
        await File.WriteAllBytesAsync(source, content);
        var destination = MakeFolder("Destination");
        var reports = new List<OpProgress>();
        var result = await _operations.CopyAsync([new FsPath(source)], new FsPath(destination),
            ConflictPolicy.KeepBoth, new InlineProgress(reports.Add));
        Assert.True(result.Succeeded);
        Assert.Contains(reports, report => report.BytesCompleted > 0 && report.BytesCompleted < content.Length);
        Assert.Equal(content.Length, reports[^1].BytesCompleted);
        Assert.Equal(content.Length, reports[^1].TotalBytes);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(destination, "large.bin")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingAnActiveCopyCleansOnlyItsUnfinishedOutput(bool folder)
    {
        var sourceFolder = MakeFolder("Source");
        var file = Path.Combine(sourceFolder, "large.bin");
        await using (var stream = File.Create(file)) stream.SetLength(8 * 1024 * 1024);
        var source = folder ? sourceFolder : file;
        var destination = MakeFolder("Destination");
        var existing = Path.Combine(destination, "keep.txt");
        await File.WriteAllTextAsync(existing, "untouched");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(value =>
        {
            if (value.BytesCompleted > 0 && value.BytesCompleted < value.TotalBytes) cancellation.Cancel();
        });
        var result = await _operations.CopyAsync([new FsPath(source)], new FsPath(destination),
            ConflictPolicy.KeepBoth, progress, cancellation.Token);
        Assert.True(result.Cancelled);
        Assert.Equal(8 * 1024 * 1024, new FileInfo(file).Length);
        Assert.Equal(existing, Assert.Single(Directory.EnumerateFileSystemEntries(destination)));
        Assert.Equal("untouched", await File.ReadAllTextAsync(existing));
    }

    private string MakeFolder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private void CreateJunction(string path, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", path, target })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
        _junctions.Add(path);
    }

    public void Dispose()
    {
        // Remove the links themselves before recursively removing our generated fixture.
        foreach (var junction in _junctions)
            Directory.Delete(junction);
        Directory.Delete(_root, recursive: true);
    }

    private sealed class InlineProgress(Action<OpProgress> report) : IProgress<OpProgress>
    {
        public void Report(OpProgress value) => report(value);
    }
}
