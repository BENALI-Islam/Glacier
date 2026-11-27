namespace Glacier.Core.Models;

// Syntactic identity only. Shell must resolve links and canonicalize by handle
// before privileged operations. Constructing an FsPath performs no I/O.
public sealed record FsPath
{
    public string Value { get; }

    public FsPath(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Contains('\0'))
            throw new ArgumentException("Paths cannot contain NUL.", nameof(value));
        Value = value;
    }

    public override string ToString() => Value;
}

public sealed record FsEntry(FsPath Path, string Name, bool IsDirectory,
    long? LogicalSize, DateTimeOffset? ModifiedAt, bool IsLink = false);
public sealed record EnumerateOptions(bool IncludeHidden = false, int BatchSize = 200);
public enum FsChangeKind { Created, Changed, Deleted, Renamed, RescanRequired }
public sealed record FsChange(FsChangeKind Kind, FsPath Path, FsPath? OldPath = null);
public enum ConflictPolicy { Ask, Skip, Replace, KeepBoth }
public sealed record OpProgress(int Completed, int Total, FsPath? Current,
    long BytesCompleted = 0, long? TotalBytes = null, string? Phase = null, double? ElapsedSeconds = null);
public sealed record OpResult(bool Succeeded, bool Cancelled, IReadOnlyList<string> Errors);
public enum SizeMode { Logical, OnDisk }
public enum SizeState { Pending, Complete, Partial, Unavailable }
public sealed record SizeInfo(long Bytes, long FileCount, long DirectoryCount, SizeState State);
public sealed record SizeUpdate(FsPath Path, SizeInfo Size, SizeMode Mode);
public sealed record DiskNode(FsPath Path, string Name, SizeInfo Size, IReadOnlyList<DiskNode> Children);
public sealed record SearchQuery(string Text, FsPath? Scope = null, int Limit = 100);
public sealed record SearchHit(FsEntry Entry, double Rank);
public sealed record Tag(string Name, string Color);
public abstract class PreviewHandle : IDisposable
{
    public abstract void Dispose();
}
public enum RegistrationStatus { Disabled, Enabled, Partial, NeedsRepair }
public enum StorageVolumeKind { Local, Removable, Network, RamDisk, Unknown }
public sealed record StorageCategory(string Name, long Bytes, string Color);
public sealed record StorageVolume(
    string Name,
    string RootPath,
    string FileSystem,
    StorageVolumeKind Kind,
    long TotalBytes,
    long FreeBytes,
    IReadOnlyList<StorageCategory> Categories);

// Logical file bytes. Skipped entries include inaccessible paths and reparse points.
public sealed record StorageFolder(string Path, string Name, long Bytes, long FileCount,
    long DirectFileBytes, IReadOnlyDictionary<string, long> Categories,
    IReadOnlyDictionary<string, long> DirectFileCategories,
    int SkippedEntries, IReadOnlyList<StorageFolder> Children,
    int OmittedChildren = 0, long OmittedBytes = 0);
public sealed record StorageScanProgress(long Files, long Bytes, string CurrentPath);
public enum StorageIndexState { Scanning, Updating, Ready, Paused, Unavailable, Error }
public sealed record IndexedStorageVolume(StorageVolume Volume, StorageIndexState State,
    long IndexedFiles, long IndexedBytes, DateTimeOffset? UpdatedAt, string Status);
