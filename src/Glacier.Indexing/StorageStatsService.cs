using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

public sealed class StorageStatsService : IStorageStatsService
{
    private static readonly TimeSpan CategoryScanBudget = TimeSpan.FromSeconds(5);
    private const int MaximumScannedFiles = 100_000;
    private static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".raw" };
    private static readonly HashSet<string> VideoExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v" };
    private static readonly HashSet<string> AudioExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".wma" };
    private static readonly HashSet<string> DocumentExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf", ".csv", ".json", ".xml" };
    private static readonly HashSet<string> ArchiveExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".zip", ".7z", ".rar", ".tar", ".gz", ".iso" };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<StorageVolume>? _cache;
    private DateTimeOffset _cacheTime;

    public async Task<IReadOnlyList<StorageVolume>> GetVolumesAsync(
        bool refresh = false,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!refresh && _cache is not null &&
                DateTimeOffset.UtcNow - _cacheTime < TimeSpan.FromMinutes(5))
                return _cache;

            _cache = await Task.Run(() => Scan(ct), ct);
            _cacheTime = DateTimeOffset.UtcNow;
            return _cache;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<StorageVolume> Scan(CancellationToken ct)
    {
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var profileRoot = Path.GetPathRoot(profile);
        var results = new List<StorageVolume>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory)
                    continue;

                var totals = new CategoryTotals();
                if (profileRoot is not null &&
                    drive.RootDirectory.FullName.Equals(profileRoot, StringComparison.OrdinalIgnoreCase))
                    ScanUserFiles(profile, totals, ct);

                var used = Math.Max(0, drive.TotalSize - drive.AvailableFreeSpace);
                var known = totals.Images + totals.Video + totals.Audio + totals.Documents + totals.Archives + totals.Other;
                var system = Math.Max(0, used - known);
                var categories = new[]
                {
                    new StorageCategory("Images", totals.Images, "#4AA7E8"),
                    new StorageCategory("Video", totals.Video, "#A26BE0"),
                    new StorageCategory("Audio", totals.Audio, "#F29A38"),
                    new StorageCategory("Documents", totals.Documents, "#49B36B"),
                    new StorageCategory("Archives", totals.Archives, "#E15B64"),
                    new StorageCategory("Other files", totals.Other, "#8B8E94"),
                    new StorageCategory("Unclassified", system, "#5D72D9")
                }.Where(category => category.Bytes > 0).ToArray();

                var name = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? drive.Name.TrimEnd(Path.DirectorySeparatorChar)
                    : drive.VolumeLabel;
                results.Add(new StorageVolume(
                    name,
                    drive.RootDirectory.FullName,
                    drive.DriveFormat,
                    ToVolumeKind(drive.DriveType),
                    drive.TotalSize,
                    drive.AvailableFreeSpace,
                    categories));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A removable or network volume can disappear while the list is being read.
            }
        }
        return results
            .OrderBy(volume => volume.Kind)
            .ThenBy(volume => volume.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ScanUserFiles(string profile, CategoryTotals totals, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var scannedFiles = 0;
        var pending = new Stack<string>();
        pending.Push(profile);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (started.Elapsed >= CategoryScanBudget || scannedFiles >= MaximumScannedFiles)
                return;
            var directory = pending.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            using var enumerator = entries.GetEnumerator();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (started.Elapsed >= CategoryScanBudget || scannedFiles >= MaximumScannedFiles)
                    return;
                string path;
                FileAttributes attributes;
                try
                {
                    if (!enumerator.MoveNext())
                        break;
                    path = enumerator.Current;
                    attributes = File.GetAttributes(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    pending.Push(path);
                    continue;
                }

                long size;
                try
                {
                    size = new FileInfo(path).Length;
                    scannedFiles++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var extension = Path.GetExtension(path);
                if (ImageExtensions.Contains(extension))
                    totals.Images += size;
                else if (VideoExtensions.Contains(extension))
                    totals.Video += size;
                else if (AudioExtensions.Contains(extension))
                    totals.Audio += size;
                else if (DocumentExtensions.Contains(extension))
                    totals.Documents += size;
                else if (ArchiveExtensions.Contains(extension))
                    totals.Archives += size;
                else
                    totals.Other += size;
            }
        }
    }

    private static StorageVolumeKind ToVolumeKind(DriveType driveType) => driveType switch
    {
        DriveType.Fixed => StorageVolumeKind.Local,
        DriveType.Removable => StorageVolumeKind.Removable,
        DriveType.Network => StorageVolumeKind.Network,
        DriveType.Ram => StorageVolumeKind.RamDisk,
        _ => StorageVolumeKind.Unknown
    };

    public Task<StorageFolder> ScanFolderAsync(string path,
        IProgress<StorageScanProgress>? progress = null, CancellationToken ct = default) =>
        Task.Run(() => ScanFolder(Path.GetFullPath(path), progress, ct), ct);

    private static StorageFolder ScanFolder(string path, IProgress<StorageScanProgress>? progress,
        CancellationToken ct)
    {
        var rootInfo = new DirectoryInfo(path);
        if (!rootInfo.Exists)
            throw new DirectoryNotFoundException($"The folder '{path}' is unavailable.");
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Storage scans do not follow linked folders.");

        var root = new ScanNode(path);
        var pending = new Stack<ScanNode>();
        var visited = new List<ScanNode>();
        pending.Push(root);
        long files = 0, bytes = 0;
        var reportTimer = System.Diagnostics.Stopwatch.StartNew();
        while (pending.TryPop(out var node))
        {
            ct.ThrowIfCancellationRequested();
            visited.Add(node);
            try
            {
                foreach (var entry in new DirectoryInfo(node.Path).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            node.Skipped++;
                            continue;
                        }
                        if (entry is DirectoryInfo)
                        {
                            var child = new ScanNode(entry.FullName);
                            node.Children.Add(child);
                            pending.Push(child);
                        }
                        else if (entry is FileInfo file)
                        {
                            var size = file.Length;
                            var category = CategoryFor(file.Extension);
                            node.Direct[category] = node.Direct.GetValueOrDefault(category) + size;
                            node.Files++;
                            files++;
                            bytes += size;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        node.Skipped++;
                    }
                    if (reportTimer.ElapsedMilliseconds >= 200)
                    {
                        progress?.Report(new StorageScanProgress(files, bytes, node.Path));
                        reportTimer.Restart();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                node.Skipped++;
            }
        }

        // Build bottom-up without recursive calls, including very deep trees.
        for (var index = visited.Count - 1; index >= 0; index--)
        {
            ct.ThrowIfCancellationRequested();
            var node = visited[index];
            var totals = new Dictionary<string, long>(node.Direct);
            var children = node.Children.Select(child => child.Result!).ToArray();
            foreach (var child in children)
            {
                foreach (var (category, size) in child.Categories)
                    totals[category] = totals.GetValueOrDefault(category) + size;
                node.Files += child.FileCount;
                node.Skipped += child.SkippedEntries;
            }
            node.Result = new StorageFolder(node.Path, new DirectoryInfo(node.Path).Name,
                totals.Values.Sum(), node.Files, node.Direct.Values.Sum(), totals, node.Direct,
                node.Skipped, children.OrderByDescending(child => child.Bytes)
                    .ThenBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        progress?.Report(new StorageScanProgress(files, bytes, path));
        return root.Result!;
    }

    private static string CategoryFor(string extension) =>
        ImageExtensions.Contains(extension) ? "Images" :
        VideoExtensions.Contains(extension) ? "Video" :
        AudioExtensions.Contains(extension) ? "Audio" :
        DocumentExtensions.Contains(extension) ? "Documents" :
        ArchiveExtensions.Contains(extension) ? "Archives" : "Other files";

    private sealed class ScanNode(string path)
    {
        public string Path { get; } = path;
        public Dictionary<string, long> Direct { get; } = new();
        public List<ScanNode> Children { get; } = [];
        public long Files { get; set; }
        public int Skipped { get; set; }
        public StorageFolder? Result { get; set; }
    }

    private sealed class CategoryTotals
    {
        public long Images;
        public long Video;
        public long Audio;
        public long Documents;
        public long Archives;
        public long Other;
    }
}
