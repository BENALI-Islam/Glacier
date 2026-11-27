using Glacier.Core.Models;
using Glacier.Core.Settings;

namespace Glacier.Core.Interfaces;

public interface IDriveCatalog
{
    Task<IReadOnlyList<DriveLocation>> GetLocationsAsync(CancellationToken ct = default);
}

public interface IFileSystemProvider
{
    IAsyncEnumerable<FsEntry> EnumerateAsync(FsPath path, EnumerateOptions options, CancellationToken ct);
    IObservable<FsChange> Watch(FsPath path);
    Task<FsEntry?> GetAsync(FsPath path, CancellationToken ct);
}

public interface IFileLauncher
{
    void Open(FsPath path);
}

public interface IFileOperations
{
    Task<OpResult> CopyAsync(IEnumerable<FsPath> src, FsPath dst, ConflictPolicy policy,
        IProgress<OpProgress> progress, CancellationToken ct = default);
    Task<OpResult> MoveAsync(IEnumerable<FsPath> src, FsPath dst, ConflictPolicy policy,
        IProgress<OpProgress> progress, CancellationToken ct = default);
    Task<OpResult> TrashAsync(IEnumerable<FsPath> src, IProgress<OpProgress> progress,
        CancellationToken ct = default);
    Task<OpResult> RenameAsync(FsPath path, string newName, CancellationToken ct = default);
    Task<OpResult> NewFolderAsync(FsPath parent, CancellationToken ct = default);
    Task UndoLastAsync(CancellationToken ct = default);
}

public interface ISizeService
{
    ValueTask<SizeInfo> GetSizeAsync(FsPath path, SizeMode mode, CancellationToken ct = default);
    IObservable<SizeUpdate> Watch(FsPath path);
    Task<IReadOnlyList<DiskNode>> GetTreeAsync(FsPath root, int depth, int topN);
}

public interface ISearchService
{
    IAsyncEnumerable<SearchHit> QueryAsync(SearchQuery query, CancellationToken ct);
}

public interface ITagService
{
    Task<IReadOnlyList<Tag>> GetTagsAsync(FsPath path);
    Task SetTagsAsync(FsPath path, IEnumerable<Tag> tags);
}

public interface IPreviewService
{
    Task<PreviewHandle> OpenAsync(FsPath path, CancellationToken ct);
}

public interface IShellRegistration
{
    Task EnableAsync();
    Task DisableAsync();
    RegistrationStatus GetStatus();
}

public interface ISettingsStore
{
    Task<GlacierSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(GlacierSettings settings, CancellationToken ct = default);
}

public interface IStorageStatsService
{
    Task<IReadOnlyList<StorageVolume>> GetVolumesAsync(
        bool refresh = false,
        CancellationToken ct = default);

    Task<StorageFolder> ScanFolderAsync(string path,
        IProgress<StorageScanProgress>? progress = null, CancellationToken ct = default);
}

// An application-lifetime index. Reading a folder or switching a tab never starts a scan.
public interface IStorageIndex : IStorageStatsService
{
    event EventHandler? Changed;
    IReadOnlyList<IndexedStorageVolume> Volumes { get; }
    Task StartAsync(CancellationToken ct = default);
    Task<StorageFolder?> GetFolderAsync(string path, CancellationToken ct = default);
    void NotifyChanges(IEnumerable<FsChange> changes);
    void Pause(string rootPath);
    void Resume(string rootPath);
    // Instant folder size from the index; false while the drive is still being indexed or for unknown folders.
    bool TryGetFolderSize(string path, out SizeInfo size);
}
