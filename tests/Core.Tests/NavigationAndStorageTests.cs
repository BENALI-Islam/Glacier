using System.Runtime.CompilerServices;
using Glacier.App.ViewModels;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Glacier.Core.Settings;
using Glacier.Indexing;
using Glacier.Shell;

namespace Glacier.Core.Tests;

public sealed class NavigationAndStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Glacier.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<MainWindowViewModel> _models = [];

    public NavigationAndStorageTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "First", "Nested"));
        Directory.CreateDirectory(Path.Combine(_root, "Second"));
        File.WriteAllBytes(Path.Combine(_root, "First", "photo.PNG"), new byte[200]);
        File.WriteAllBytes(Path.Combine(_root, "First", "Nested", "notes.txt"), new byte[30]);
        File.WriteAllBytes(Path.Combine(_root, "Second", "clip.mp4"), new byte[400]);
        File.WriteAllBytes(Path.Combine(_root, "root.txt"), new byte[10]);
    }

    private MainWindowViewModel Create(IFileSystemProvider? provider = null, IFileLauncher? launcher = null,
        IStorageStatsService? storage = null, IFileOperations? operations = null, IDriveCatalog? drives = null)
    {
        var model = new MainWindowViewModel(new ThemePreference(), provider ?? new LocalFileSystemProvider(),
            launcher ?? new RecordingLauncher(), operations ?? new LocalFileOperations(), new NoSizes(), new LocalSearchService(),
            storage ?? new FixtureStorage(_root), FileTagService.Create(Path.Combine(_root, "settings")),
            new JsonSettingsStore(Path.Combine(_root, "settings")), drives ?? new LocalDriveCatalog());
        _models.Add(model);
        return model;
    }

    [Fact]
    public async Task ConnectedDrivesAppearAfterDWithoutChangingBrowsingOrSelection()
    {
        var drives = new ChangingDrives { Snapshot = [new("Windows", "C:\\", 1000), new("Data", "D:\\", 2000)] };
        var vm = Create(drives: drives);
        await vm.InitializeAsync(["glacier", _root]);
        var tab = vm.CurrentTab;
        var file = vm.Entries.First(item => item.Name == "root.txt");
        vm.SetSelection([file]);
        var c = vm.Locations[0];
        var d = vm.Locations[1];
        drives.Snapshot = [new("USB", "E:\\", 3000), new("Data", "D:\\", 2000), new("Windows", "C:\\", 1000)];
        await vm.RefreshLocationsAsync();
        Assert.Equal(new[] { "C:\\", "D:\\", "E:\\" }, vm.Locations.Select(item => item.Path));
        Assert.Same(c, vm.Locations[0]);
        Assert.Same(d, vm.Locations[1]);
        Assert.Same(tab, vm.CurrentTab);
        Assert.Equal(_root, vm.CurrentPath);
        Assert.Equal(new[] { file.FullPath }, vm.SelectionPaths.Select(path => path.Value));
        drives.Snapshot = [new("USB", "A:\\", 500), .. drives.Snapshot, new("Duplicate", "e:\\", 3000)];
        await vm.RefreshLocationsAsync();
        Assert.Equal(new[] { "C:\\", "D:\\", "A:\\", "E:\\" }, vm.Locations.Select(item => item.Path));
    }

    [Fact]
    public async Task DisconnectedDrivesDisappearWithoutResettingTheBrowser()
    {
        var drives = new ChangingDrives { Snapshot = [new("Windows", "C:\\", 1000), new("USB", "E:\\", 3000)] };
        var vm = Create(drives: drives);
        await vm.InitializeAsync(["glacier", _root]);
        var tab = vm.CurrentTab;
        drives.Snapshot = [new("Windows", "C:\\", 1000)];
        await vm.RefreshLocationsAsync();
        Assert.Equal("C:\\", Assert.Single(vm.Locations).Path);
        Assert.Same(tab, vm.CurrentTab);
        Assert.Equal(_root, vm.CurrentPath);
        Assert.Contains(vm.Entries, item => item.Name == "root.txt");
    }

    [Fact]
    public async Task TemporaryDriveDiscoveryFailureRetainsThePreviousRows()
    {
        var drives = new ChangingDrives { Snapshot = [new("Windows", "C:\\", 1000)] };
        var vm = Create(drives: drives);
        await vm.InitializeAsync(["glacier", _root]);
        var c = Assert.Single(vm.Locations);
        drives.Fail = true;
        await vm.RefreshLocationsAsync();
        Assert.Same(c, Assert.Single(vm.Locations));
    }

    [Fact]
    public async Task DriveDiscoverySupportsCancellationBeforeReadingHardware()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LocalDriveCatalog().GetLocationsAsync(cancelled.Token));
    }

    private sealed class ChangingDrives : IDriveCatalog
    {
        public IReadOnlyList<DriveLocation> Snapshot { get; set; } = [];
        public bool Fail { get; set; }
        public Task<IReadOnlyList<DriveLocation>> GetLocationsAsync(CancellationToken ct = default) =>
            Fail ? Task.FromException<IReadOnlyList<DriveLocation>>(new IOException("Device discovery is temporarily unavailable"))
                : Task.FromResult(Snapshot);
    }

    [Fact]
    public async Task SidebarNavigationLeavesStorageAndRestoresTheBrowserTab()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        var browser = vm.CurrentTab;
        await vm.OpenStorageTabAsync();
        Assert.Equal(FileViewMode.DiskMap, vm.ViewMode);
        Assert.Empty(vm.SelectionPaths);
        Assert.False(vm.CanGoBack);
        var changes = 0;
        vm.ViewModeChanged += (_, _) => changes++;
        await vm.NavigateAsync(Path.Combine(_root, "First"));
        Assert.Same(browser, vm.CurrentTab);
        Assert.Equal(FileViewMode.List, vm.ViewMode);
        Assert.Equal(1, changes);
        Assert.True(vm.CanTransferFiles);
        Assert.Contains(vm.Entries, item => item.Name == "photo.PNG");
    }

    [Fact]
    public async Task NewTabFromStorageAndViewButtonsDisplayFiles()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        await vm.OpenStorageTabAsync();
        await vm.NewTabAsync(Path.Combine(_root, "Second"));
        Assert.False(vm.CurrentTab!.IsStorage);
        Assert.Equal(FileViewMode.List, vm.ViewMode);
        await vm.OpenStorageTabAsync();
        await vm.SetFileViewAsync(FileViewMode.Icons);
        Assert.False(vm.CurrentTab!.IsStorage);
        Assert.Equal(FileViewMode.Icons, vm.ViewMode);
        Assert.Contains(vm.Entries, item => item.Name == "clip.mp4");
    }

    [Fact]
    public async Task BackForwardUpdatesTabAndEachTabRetainsHistory()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        var first = vm.CurrentTab!;
        await vm.NavigateAsync(Path.Combine(_root, "First"));
        await vm.NewTabAsync(Path.Combine(_root, "Second"));
        Assert.False(vm.CanGoBack);
        await vm.SelectTabAsync(first);
        Assert.True(vm.CanGoBack);
        await vm.GoBackAsync();
        Assert.Equal(_root, first.Path);
        Assert.True(vm.CanGoForward);
        await vm.GoForwardAsync();
        Assert.Equal("First", first.Title);
        Assert.Equal(first.Path, vm.CurrentPath);
    }

    [Fact]
    public async Task OpeningUsesTheRequestedEntryAndLaunchesFiles()
    {
        var launcher = new RecordingLauncher();
        var vm = Create(launcher: launcher);
        await vm.InitializeAsync(["glacier", _root]);
        vm.SetSelection([vm.Entries.First(item => item.Name == "First")]);
        await vm.OpenAsync(vm.Entries.First(item => item.Name == "Second"));
        Assert.Equal(Path.Combine(_root, "Second"), vm.CurrentPath);
        Assert.Empty(vm.SelectionPaths);
        await vm.OpenAsync(vm.Entries.Single());
        Assert.Equal(Path.Combine(_root, "Second", "clip.mp4"), launcher.Opened);
    }

    [Fact]
    public async Task OldFolderLoadCannotReplaceNewerNavigation()
    {
        var provider = new DelayedProvider(Path.Combine(_root, "First"));
        var vm = Create(provider);
        await vm.InitializeAsync(["glacier", _root]);
        var stale = vm.NavigateAsync(Path.Combine(_root, "First"));
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await vm.NavigateAsync(Path.Combine(_root, "Second"));
        provider.Release.SetResult();
        await stale;
        Assert.Equal(Path.Combine(_root, "Second"), vm.CurrentPath);
        Assert.Equal(vm.CurrentPath, vm.CurrentTab!.Path);
        Assert.Single(vm.Entries);
        Assert.Equal("clip.mp4", vm.Entries[0].Name);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ReturningFromAnOldStorageRequestCannotHideFolderContent()
    {
        var storage = new FixtureStorage(_root) { DelayOverview = true };
        var vm = Create(storage: storage);
        await vm.InitializeAsync(["glacier", _root]);
        var stale = vm.OpenStorageTabAsync();
        await vm.NavigateAsync(Path.Combine(_root, "Second"));
        storage.Release.SetResult();
        await stale;
        Assert.Equal(FileViewMode.List, vm.ViewMode);
        Assert.Equal("clip.mp4", Assert.Single(vm.Entries).Name);
        Assert.Single(vm.StorageVolumes); // The background result is retained without replacing folder content.
    }

    [Fact]
    public async Task TagSwitchingStartsFromAllFolderEntries()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        vm.SetSelection([vm.Entries.First(item => item.Name == "First")]);
        await vm.SetTagAsync(new Tag("Red", "#FF0000"));
        vm.SetSelection([vm.Entries.First(item => item.Name == "Second")]);
        await vm.SetTagAsync(new Tag("Blue", "#0000FF"));
        await vm.FilterByTagAsync("Red");
        Assert.Equal("First", Assert.Single(vm.Entries).Name);
        await vm.FilterByTagAsync("Blue");
        Assert.Equal("Second", Assert.Single(vm.Entries).Name);
        Assert.Empty(vm.SelectionPaths);
    }

    [Fact]
    public async Task InvalidAddressReportsAnErrorWithoutChangingTheFolder()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        string? error = null;
        vm.ErrorOccurred += (_, message) => error = message;
        await vm.NavigateAsync("bad\0path");
        Assert.NotNull(error);
        Assert.Equal(_root, vm.CurrentPath);
    }

    [Fact]
    public async Task StorageTreeCountsNestedAndDirectFilesWithoutDoubleCounting()
    {
        var tree = await new StorageStatsService().ScanFolderAsync(_root);
        Assert.Equal(640, tree.Bytes);
        Assert.Equal(4, tree.FileCount);
        Assert.Equal(10, tree.DirectFileBytes);
        Assert.Equal(40, tree.Categories["Documents"]);
        Assert.Equal(200, tree.Categories["Images"]);
        Assert.Equal(400, tree.Children[0].Bytes);
        Assert.Equal(230, tree.Children[1].Bytes);
        Assert.Equal(30, Assert.Single(tree.Children[1].Children).Bytes);
        Assert.Equal(0, tree.SkippedEntries);
    }

    [Fact]
    public async Task StorageBarsFilterFoldersAndSupportDrillDownAndUp()
    {
        using var volume = new StorageVolumeViewModel(new StorageVolume("Fixture", _root, "NTFS",
            StorageVolumeKind.Local, 1000, 360, []), new StorageStatsService());
        await volume.ExpandAsync();
        Assert.Equal("Second", volume.Folders[0].Name);
        Assert.Contains(volume.Folders, item => item.Name == "Files in this folder" && item.Folder is null);
        await volume.ExpandAsync("Documents");
        var row = volume.Folders.First(item => item.Folder is not null);
        Assert.Equal("First", row.Name);
        Assert.Equal("30 B", row.SizeText);
        volume.OpenFolder(row.Folder!);
        Assert.True(volume.CanGoUp);
        Assert.Equal("Nested", Assert.Single(volume.Folders).Name);
        volume.GoUp();
        Assert.Equal(_root, volume.DetailPath);
        Assert.False(volume.CanGoUp);
        Assert.True(volume.Categories.Sum(category => category.Fraction) <= 1);
    }

    [Fact]
    public async Task StorageCancellationDoesNotCommitALateScan()
    {
        var service = new FixtureStorage(_root) { DelayScan = true };
        using var volume = new StorageVolumeViewModel(service.Volume, service);
        var task = volume.ExpandAsync();
        Assert.True(volume.IsScanning);
        volume.CancelScan();
        service.Release.SetResult();
        await task;
        Assert.False(volume.IsScanning);
        Assert.Empty(volume.Folders);
        Assert.Contains("cancelled", volume.DetailSummary);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new StorageStatsService().ScanFolderAsync(_root, ct: cancelled.Token));
    }

    [Fact]
    public async Task StorageScanContinuesAcrossTabsAndReusesTheCompletedVolume()
    {
        var service = new FixtureStorage(_root) { DelayScan = true };
        var vm = Create(storage: service);
        await vm.InitializeAsync(["glacier", _root]);
        await vm.OpenStorageTabAsync();
        var volume = Assert.Single(vm.StorageVolumes);
        var scan = volume.ExpandAsync();
        Assert.True(volume.IsScanning);
        await vm.NewTabAsync(Path.Combine(_root, "Second"));
        Assert.True(volume.IsScanning);
        service.Release.SetResult();
        await scan;
        await vm.OpenStorageTabAsync();
        Assert.Same(volume, Assert.Single(vm.StorageVolumes));
        Assert.NotEmpty(volume.Folders);
        var reads = service.ScanCalls;
        await volume.ExpandAsync();
        Assert.Equal(reads, service.ScanCalls);
        Assert.Equal(1, service.OverviewCalls);
    }

    [Fact]
    public async Task AppearancePersistsAndOldSettingsKeepTheirOriginalOpacity()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        Assert.Equal(1, vm.GetSettingsSnapshot().SurfaceOpacity);
        await vm.SaveAppearanceAsync(0.05, false);
        var settings = await new JsonSettingsStore(Path.Combine(_root, "settings")).LoadAsync();
        Assert.Equal(0.05, settings.SurfaceOpacity);
        Assert.False(settings.EnableAnimations);
        settings.SurfaceOpacity = -1;
        Assert.Equal(0.05, settings.SurfaceOpacity);
        settings.SurfaceOpacity = double.NaN;
        Assert.Equal(1, settings.SurfaceOpacity);
    }

    [Fact]
    public async Task StorageScanSkipsJunctionsWithoutCountingTheTargetTwice()
    {
        var junction = Path.Combine(_root, "LinkedFirst");
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(junction);
        start.ArgumentList.Add(Path.Combine(_root, "First"));
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            var tree = await new StorageStatsService().ScanFolderAsync(_root);
            Assert.Equal(640, tree.Bytes);
            Assert.Equal(1, tree.SkippedEntries);
            Assert.DoesNotContain(tree.Children, item => item.Name == "LinkedFirst");
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public async Task FolderSizingHonorsCancellation()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new LocalSizeService().GetSizeAsync(new FsPath(_root), SizeMode.Logical, request.Token));
    }

    [Fact]
    public async Task SortingKeepsFoldersFirstUsesNaturalOrderAndRemembersTheChoice()
    {
        foreach (var name in new[] { "file2.txt", "file10.txt", "File1.txt" })
            File.WriteAllBytes(Path.Combine(_root, name), new byte[name.Length]);
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        Assert.Equal(new[] { "First", "Second", "File1.txt", "file2.txt", "file10.txt", "root.txt" }, vm.Entries.Select(item => item.Name));

        await vm.SetSortAsync(FileSortKey.Name); // the active column again: flips direction
        Assert.True(vm.SortDescending);
        Assert.Equal(new[] { "Second", "First", "root.txt", "file10.txt", "file2.txt", "File1.txt" }, vm.Entries.Select(item => item.Name));
        Assert.Equal("", vm.NameSortGlyph);
        Assert.Equal(string.Empty, vm.SizeSortGlyph);

        await vm.SetSortAsync(FileSortKey.Size, descending: false);
        Assert.Equal(new[] { "File1.txt", "file2.txt", "file10.txt", "root.txt" }, vm.Entries.Where(item => !item.IsDirectory).Select(item => item.Name));
        await vm.SetSortAsync(FileSortKey.Size, descending: true);
        Assert.Equal("file10.txt", vm.Entries.First(item => !item.IsDirectory).Name);
        Assert.All(vm.Entries.Take(2), item => Assert.True(item.IsDirectory)); // folders stay on top in every order

        await vm.SetSortAsync(FileSortKey.Kind, descending: false);
        Assert.Equal(FileSortKey.Kind, vm.SortKey);

        var reopened = Create();
        await reopened.InitializeAsync(["glacier", _root]);
        Assert.Equal(FileSortKey.Kind, reopened.SortKey);
        Assert.False(reopened.SortDescending);
        Assert.Equal("", reopened.KindSortGlyph);
    }

    [Fact]
    public void StandardUserFoldersCarryAnEmblemAndOtherFoldersDoNot()
    {
        var documents = new EntryViewModel(new FsEntry(new FsPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)), "Documents", true, null, null));
        Assert.NotEqual(string.Empty, documents.FolderGlyph);
        var ordinary = new EntryViewModel(new FsEntry(new FsPath(Path.Combine(_root, "First")), "First", true, null, null));
        Assert.Equal(string.Empty, ordinary.FolderGlyph);
        var file = new EntryViewModel(new FsEntry(new FsPath(Path.Combine(_root, "root.txt")), "root.txt", false, 10, null));
        Assert.Equal(string.Empty, file.FolderGlyph);
        Assert.True(file.ShowsDocumentIcon);
        Assert.False(file.HasThumbnail);
    }

    [Fact]
    public async Task ProtectedFoldersProduceACalmNoticeNotAnError()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        var errors = new List<string>();
        var notices = new List<(string Title, string Message)>();
        vm.ErrorOccurred += (_, message) => errors.Add(message);
        vm.NoticeOccurred += (_, notice) => notices.Add(notice);
        var result = await vm.TrashStorageFolderAsync(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Assert.False(result.Succeeded);
        Assert.Empty(errors);
        var notice = Assert.Single(notices);
        Assert.Contains("protected", notice.Title, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
    }

    [Fact]
    public void PermissionProblemsAreDescribedInPlainLanguage()
    {
        var protectedMessage = LocalFileOperations.Describe(@"C:\Windows\hosts", new UnauthorizedAccessException("Access to the path is denied."));
        Assert.Contains("hosts", protectedMessage);
        Assert.Contains(LocalFileOperations.ProtectedMarker, protectedMessage);
        Assert.DoesNotContain("Access to the path", protectedMessage);
        var inUse = LocalFileOperations.Describe(@"D:\dataeport.docx", new IOException("sharing", unchecked((int)0x80070020)));
        Assert.Contains(LocalFileOperations.InUseMarker, inUse);
        Assert.StartsWith("other.txt:", LocalFileOperations.Describe(@"D:\other.txt", new IOException("disk error")));
    }

    [Fact]
    public async Task SettingsSnapshotsKeepEveryPreference()
    {
        var vm = Create();
        await vm.InitializeAsync(["glacier", _root]);
        var settings = vm.GetSettingsSnapshot();
        settings.FastIndexing = false;
        settings.SortKey = FileSortKey.Modified;
        settings.SortDescending = true;
        await vm.SaveSettingsAsync(settings);
        var copy = vm.GetSettingsSnapshot();
        Assert.False(copy.FastIndexing);
        Assert.Equal(FileSortKey.Modified, copy.SortKey);
        Assert.True(copy.SortDescending);
    }

    public void Dispose()
    {
        foreach (var vm in _models) vm.Dispose();
        Directory.Delete(_root, true);
    }

    private sealed class RecordingLauncher : IFileLauncher
    {
        public string? Opened { get; private set; }
        public void Open(FsPath path) => Opened = path.Value;
    }

    [Fact]
    public async Task TransferProgressSurvivesTabChangesAndKeepsTheFinalByteCount()
    {
        var operations = new DelayedOperations();
        var vm = Create(operations: operations);
        await vm.InitializeAsync(["glacier", _root]);
        var transfer = vm.TransferAsync([new FsPath(Path.Combine(_root, "root.txt"))], Path.Combine(_root, "Second"), false);
        await operations.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var panel = vm.CurrentOperation;
        Assert.True(vm.IsOperationRunning);
        Assert.True(vm.IsOperationPanelOpen);
        await vm.OpenStorageTabAsync();
        await vm.NewTabAsync(Path.Combine(_root, "First"));
        Assert.Same(panel, vm.CurrentOperation);
        Assert.False(operations.Token.IsCancellationRequested);
        operations.Release.SetResult();
        Assert.True((await transfer).Succeeded);
        Assert.Equal("Completed", panel!.Title);
        Assert.Equal(100, panel.Percentage);
        Assert.Contains("10 B of 10 B", panel.Detail);
        Assert.False(vm.IsOperationRunning);
        Assert.Equal(Path.Combine(_root, "First"), vm.CurrentPath);
    }

    private sealed class DelayedOperations : IFileOperations
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public async Task<OpResult> CopyAsync(IEnumerable<FsPath> src, FsPath dst, ConflictPolicy policy, IProgress<OpProgress> progress, CancellationToken ct = default)
        {
            Token = ct;
            progress.Report(new OpProgress(0, 1, src.First(), 5, 10, "Copying"));
            Started.SetResult();
            await Release.Task.WaitAsync(ct);
            progress.Report(new OpProgress(1, 1, null, 10, 10, "Complete"));
            return new OpResult(true, false, []);
        }
        public Task<OpResult> MoveAsync(IEnumerable<FsPath> src, FsPath dst, ConflictPolicy policy, IProgress<OpProgress> progress, CancellationToken ct = default) => CopyAsync(src, dst, policy, progress, ct);
        public Task<OpResult> TrashAsync(IEnumerable<FsPath> src, IProgress<OpProgress> progress, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpResult> RenameAsync(FsPath path, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OpResult> NewFolderAsync(FsPath parent, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UndoLastAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoSizes : ISizeService
    {
        public ValueTask<SizeInfo> GetSizeAsync(FsPath path, SizeMode mode, CancellationToken ct = default) => new(new SizeInfo(0, 0, 0, SizeState.Complete));
        public IObservable<SizeUpdate> Watch(FsPath path) => throw new NotSupportedException();
        public Task<IReadOnlyList<DiskNode>> GetTreeAsync(FsPath root, int depth, int topN) => throw new NotSupportedException();
    }

    private sealed class FixtureStorage(string root) : IStorageStatsService
    {
        public StorageVolume Volume { get; } = new("Fixture", root, "NTFS", StorageVolumeKind.Local, 1000, 360, []);
        public bool DelayOverview { get; init; }
        public bool DelayScan { get; init; }
        public int OverviewCalls { get; private set; }
        public int ScanCalls { get; private set; }
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<StorageVolume>> GetVolumesAsync(bool refresh = false, CancellationToken ct = default)
        {
            OverviewCalls++;
            if (DelayOverview) await Release.Task; // Deliberately ignores cancellation to exercise stale results.
            return [Volume];
        }
        public async Task<StorageFolder> ScanFolderAsync(string path, IProgress<StorageScanProgress>? progress = null,
            CancellationToken ct = default)
        {
            ScanCalls++;
            if (DelayScan) await Release.Task;
            return await new StorageStatsService().ScanFolderAsync(path);
        }
    }

    private sealed class DelayedProvider(string delayedPath) : IFileSystemProvider
    {
        private readonly LocalFileSystemProvider _inner = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<FsEntry> EnumerateAsync(FsPath path, EnumerateOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (path.Value == delayedPath)
            {
                Started.TrySetResult();
                await Release.Task;
            }
            await foreach (var entry in _inner.EnumerateAsync(path, options, CancellationToken.None)) yield return entry;
        }
        public IObservable<FsChange> Watch(FsPath path) => _inner.Watch(path);
        public Task<FsEntry?> GetAsync(FsPath path, CancellationToken ct) => _inner.GetAsync(path, ct);
    }
}
