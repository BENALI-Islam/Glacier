using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

public sealed class PersistentStorageIndex : IStorageIndex, IAsyncDisposable
{
    private static readonly string[] CategoryNames = ["Images", "Video", "Audio", "Documents", "Archives", "Other files"];
    private static readonly string[] CategoryColors = ["#4AA7E8", "#A26BE0", "#F29A38", "#49B36B", "#E15B64", "#8B8E94"];
    private readonly object _sync = new();
    private readonly string _cacheDirectory;
    private readonly Func<IReadOnlyList<StorageVolume>> _discover;
    private readonly Func<string, IVolumeChangeJournal> _journals;
    private readonly bool _watch;
    private readonly Dictionary<string, VolumeSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VolumeSession> _allSessions = [];
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _startup, _discovery;
    private bool _disposed;
    private long _directoryReads;
    public long DirectoryReadCount => Interlocked.Read(ref _directoryReads);

    public PersistentStorageIndex(string cacheDirectory,
        Func<IReadOnlyList<StorageVolume>>? discover = null,
        Func<string, IVolumeChangeJournal>? journals = null, bool watchFileSystem = true)
    {
        _cacheDirectory = Normalize(cacheDirectory);
        _discover = discover ?? DiscoverVolumes;
        _journals = journals ?? (root => new VolumeChangeJournal(root));
        _watch = watchFileSystem;
    }

    public event EventHandler? Changed;
    public IReadOnlyList<IndexedStorageVolume> Volumes
    {
        get
        {
            lock (_sync) return _sessions.Values.Select(session => Snapshot(session))
                .OrderBy(item => item.Volume.Kind).ThenBy(item => item.Volume.RootPath, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _startup ??= StartCoreAsync();
            return _startup.WaitAsync(ct);
        }
    }

    private async Task StartCoreAsync()
    {
        Directory.CreateDirectory(_cacheDirectory);
        await DiscoverAsync(_shutdown.Token).ConfigureAwait(false);
        _discovery = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
                while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false))
                    await DiscoverAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        var volumes = await Task.Run(_discover, ct).ConfigureAwait(false);
        var added = new List<VolumeSession>();
        lock (_sync)
        {
            var roots = volumes.Select(volume => Normalize(volume.RootPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (root, session) in _sessions.ToArray())
                if (!roots.Contains(root))
                {
                    session.Stop.Cancel();
                    session.Watcher?.Dispose();
                    session.State = StorageIndexState.Unavailable;
                    session.Status = "Drive disconnected";
                }
            foreach (var volume in volumes)
            {
                var root = Normalize(volume.RootPath);
                if (_sessions.TryGetValue(root, out var current) && !current.Stop.IsCancellationRequested && current.State != StorageIndexState.Error)
                    current.Volume = volume;
                else
                {
                    var session = new VolumeSession(volume, root, _journals(root), _shutdown.Token);
                    if (current is not null)
                    {
                        current.Stop.Cancel();
                        current.Watcher?.Dispose();
                        session.Predecessor = current.Worker;
                    }
                    _sessions[root] = session;
                    _allSessions.Add(session);
                    added.Add(session);
                }
            }
        }
        foreach (var session in added)
        {
            if (session.Predecessor is not null) await session.Predecessor.WaitAsync(ct).ConfigureAwait(false);
            await LoadAsync(session, ct).ConfigureAwait(false);
            StartWatcher(session);
            session.Worker = Task.Run(() => RunVolumeAsync(session), CancellationToken.None);
        }
        Publish();
    }

    public async Task<IReadOnlyList<StorageVolume>> GetVolumesAsync(bool refresh = false, CancellationToken ct = default)
    {
        await StartAsync(ct).ConfigureAwait(false);
        if (refresh)
            lock (_sync) foreach (var session in _sessions.Values) session.CheckRequested = true;
        return Volumes.Select(item => item.Volume).ToArray();
    }

    public async Task<StorageFolder?> GetFolderAsync(string path, CancellationToken ct = default)
    {
        await StartAsync(ct).ConfigureAwait(false);
        lock (_sync)
        {
            var normalized = Normalize(path);
            var session = FindSession(normalized);
            return session is not null && session.Nodes.TryGetValue(normalized, out var node)
                ? ToFolder(session, node, includeChildren: true) : null;
        }
    }

    public async Task<StorageFolder> ScanFolderAsync(string path, IProgress<StorageScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var folder = await GetFolderAsync(path, ct).ConfigureAwait(false);
        if (folder is null) throw new DirectoryNotFoundException("This folder has not been indexed yet.");
        progress?.Report(new StorageScanProgress(folder.FileCount, folder.Bytes, folder.Path));
        return folder;
    }

    public void NotifyChanges(IEnumerable<FsChange> changes)
    {
        lock (_sync)
            foreach (var change in changes)
            {
                var path = Normalize(change.Path.Value);
                if (IsWithin(path, _cacheDirectory)) continue;
                FindSession(path)?.Changes.Enqueue(change);
                if (change.OldPath is not null && FindSession(Normalize(change.OldPath.Value)) is { } oldSession &&
                    !ReferenceEquals(oldSession, FindSession(path)))
                    oldSession.Changes.Enqueue(new FsChange(FsChangeKind.Deleted, change.OldPath));
            }
    }

    public void Pause(string rootPath)
    {
        lock (_sync)
            if (FindSession(Normalize(rootPath)) is { } session) session.Paused = true;
    }

    public void Resume(string rootPath)
    {
        lock (_sync)
            if (FindSession(Normalize(rootPath)) is { } session)
            {
                session.Paused = false;
                session.CheckRequested = true;
            }
    }

    private void StartWatcher(VolumeSession session)
    {
        if (!_watch) return;
        try
        {
            var watcher = new FileSystemWatcher(session.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024
            };
            watcher.Created += (_, args) => Enqueue(FsChangeKind.Created, args.FullPath);
            watcher.Changed += (_, args) => Enqueue(FsChangeKind.Changed, args.FullPath);
            watcher.Deleted += (_, args) => Enqueue(FsChangeKind.Deleted, args.FullPath);
            watcher.Renamed += (_, args) => Enqueue(FsChangeKind.Renamed, args.FullPath, args.OldFullPath);
            watcher.Error += (_, _) => session.RecoveryRequired = true;
            session.Watcher = watcher;
            watcher.EnableRaisingEvents = true;
            void Enqueue(FsChangeKind kind, string path, string? old = null)
            {
                if (IsWithin(Normalize(path), _cacheDirectory)) return;
                session.Changes.Enqueue(new FsChange(kind, new FsPath(path), old is null ? null : new FsPath(old)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            session.RecoveryRequired = true;
            session.WatcherUnavailable = true;
        }
    }

    private async Task RunVolumeAsync(VolumeSession session)
    {
        var ct = session.Stop.Token;
        try
        {
            var journal = session.Journal.Capture();
            var initial = !session.Complete;
            var hasSavedDirectories = session.Nodes.Values.Any(node => node.Scanned);
            var reconcile = hasSavedDirectories && session.Cursor is null;
            if (session.Cursor is not null)
            {
                var replay = session.Journal.ReadSince(session.Cursor, ct);
                if (replay is null) { reconcile = hasSavedDirectories; session.Cursor = journal; }
                else
                {
                    ApplyJournalChanges(session, replay.Changes);
                    session.PendingCursor = replay.Cursor;
                }
            }
            else session.Cursor = journal;
            if (initial || reconcile)
            {
                session.State = initial ? StorageIndexState.Scanning : StorageIndexState.Updating;
                session.Status = initial ? "Indexing this drive in the background" : "Checking changes made while Glacier was closed";
                if (reconcile)
                {
                    session.Cursor = journal;
                    lock (_sync) foreach (var node in session.Nodes.Values) session.Pending.Add(node.Path);
                }
                else lock (_sync) foreach (var node in session.Nodes.Values.Where(node => !node.Scanned)) session.Pending.Add(node.Path);
                session.Pending.Add(session.Root);
            }
            while (!ct.IsCancellationRequested)
            {
                if (session.Paused)
                {
                    if (session.State != StorageIndexState.Paused) await SaveAsync(session).ConfigureAwait(false);
                    var announcePause = session.State != StorageIndexState.Paused;
                    session.State = StorageIndexState.Paused;
                    session.Status = "Indexing paused · saved results are available";
                    if (announcePause) Publish();
                    await Task.Delay(750, ct).ConfigureAwait(false);
                    continue;
                }
                var changed = DrainChanges(session);
                var read = session.Cursor is null ? null : session.Journal.ReadSince(session.Cursor, ct);
                if (read is not null)
                {
                    ApplyJournalChanges(session, read.Changes);
                    session.PendingCursor = read.Cursor;
                }
                else if (session.Cursor is not null || session.RecoveryRequired ||
                         (session.WatcherUnavailable && DateTimeOffset.UtcNow - session.LastReconcile > TimeSpan.FromSeconds(30)))
                {
                    // A rolled-over journal or dropped watcher events are a real gap.
                    // Retain cached totals while reconciling; ordinary edits never take this path.
                    lock (_sync) foreach (var node in session.Nodes.Values) session.Pending.Add(node.Path);
                    session.Pending.Add(session.Root);
                    session.Cursor = session.Journal.Capture();
                    session.LastReconcile = DateTimeOffset.UtcNow;
                    session.RecoveryRequired = false;
                    session.Status = "Checking missed filesystem changes";
                }
                if (session.CheckRequested)
                {
                    // Refresh checks queued/journal changes; it does not throw away the index.
                    session.CheckRequested = false;
                    session.Pending.Add(session.Root);
                }
                if (session.Pending.Count > 0)
                {
                    session.State = session.Complete ? StorageIndexState.Updating : StorageIndexState.Scanning;
                    session.Status = session.Complete ? "Updating changed folders" : "Indexing this drive in the background";
                    var lastReport = Environment.TickCount64;
                    while (session.Pending.Count > 0 && !session.Paused)
                    {
                        ct.ThrowIfCancellationRequested();
                        var path = session.Pending.First();
                        session.Pending.Remove(path);
                        ScanDirectory(session, path, ct);
                        changed = true;
                        if (Environment.TickCount64 - lastReport >= 500)
                        {
                            Publish();
                            lastReport = Environment.TickCount64;
                            if (DateTimeOffset.UtcNow - session.LastSave > TimeSpan.FromSeconds(15))
                                await SaveAsync(session).ConfigureAwait(false);
                        }
                    }
                    if (session.Paused) continue;
                }
                // Process events received during enumeration before committing the cursor.
                if (!session.Changes.IsEmpty) continue;
                session.Cursor = session.PendingCursor ?? session.Cursor;
                session.PendingCursor = null;
                if (!session.Complete || changed)
                {
                    session.Complete = true;
                    session.UpdatedAt = DateTimeOffset.UtcNow;
                    UpdateVolumeSpace(session);
                    await SaveAsync(session).ConfigureAwait(false);
                }
                else if (session.Cursor != session.SavedCursor && DateTimeOffset.UtcNow - session.LastSave > TimeSpan.FromSeconds(10))
                    await SaveAsync(session).ConfigureAwait(false);
                var announceReady = changed || session.State != StorageIndexState.Ready;
                session.State = StorageIndexState.Ready;
                session.Status = "Up to date · changes update automatically";
                if (announceReady) Publish();
                await Task.Delay(750, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            session.State = StorageIndexState.Error;
            session.Status = "Storage is temporarily unavailable: " + ex.Message;
            Publish();
        }
        finally
        {
            try { await SaveAsync(session).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            session.Journal.Dispose();
        }
    }

    private bool DrainChanges(VolumeSession session)
    {
        var any = false;
        while (session.Changes.TryDequeue(out var change))
        {
            any = true;
            var path = Normalize(change.Path.Value);
            lock (_sync)
            {
                if (change.Kind == FsChangeKind.Renamed && change.OldPath is not null)
                {
                    var old = Normalize(change.OldPath.Value);
                    if (session.Nodes.ContainsKey(old) && IsWithin(path, session.Root)) MoveDirectory(session, old, path);
                    QueueKnownParent(session, old);
                }
                if (change.Kind == FsChangeKind.Deleted && session.Nodes.ContainsKey(path)) RemoveDirectory(session, path);
                if (session.Nodes.ContainsKey(path)) session.Pending.Add(path);
                else QueueKnownParent(session, path);
            }
        }
        return any;
    }

    private void ApplyJournalChanges(VolumeSession session, IReadOnlyList<JournalChange> changes)
    {
        if (changes.Count == 0) return;
        var directories = changes.Where(change => change.IsDirectory)
            .GroupBy(change => change.FileId).ToDictionary(group => group.Key, group => group.Last());
        lock (_sync)
            foreach (var change in changes)
            {
                var parentId = change.ParentId;
                var seen = new HashSet<ulong>();
                while (!session.Ids.ContainsKey(parentId) && directories.TryGetValue(parentId, out var parent) && seen.Add(parentId))
                    parentId = parent.ParentId;
                if (!session.Ids.TryGetValue(parentId, out var parentPath)) continue;
                if (change.IsDirectory && (change.Reason & 0x2000) != 0 && parentId == change.ParentId &&
                    session.Ids.TryGetValue(change.FileId, out var oldPath) && SafeName(change.Name))
                    MoveDirectory(session, oldPath, Normalize(Path.Combine(parentPath, change.Name)));
                if (IsWithin(parentPath, _cacheDirectory)) continue;
                if (parentId == change.ParentId && SafeName(change.Name) &&
                    IsWithin(Normalize(Path.Combine(parentPath, change.Name)), _cacheDirectory)) continue;
                session.Pending.Add(parentPath);
            }
    }

    private void ScanDirectory(VolumeSession session, string path, CancellationToken ct)
    {
        lock (_sync) if (!session.Nodes.ContainsKey(path) || IsWithin(path, _cacheDirectory)) return;
        Interlocked.Increment(ref _directoryReads);
        var direct = new long[CategoryNames.Length];
        long files = 0;
        var skipped = 0;
        var children = new List<string>();
        try
        {
            var info = new DirectoryInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || IsWithin(Normalize(entry.FullName), _cacheDirectory))
                    { skipped++; continue; }
                    if (entry is DirectoryInfo) children.Add(Normalize(entry.FullName));
                    else if (entry is FileInfo file) { direct[CategoryIndex(file.Extension)] += file.Length; files++; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
        }
        catch (DirectoryNotFoundException)
        {
            lock (_sync) RemoveDirectory(session, path);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_sync)
                if (session.Nodes.TryGetValue(path, out var inaccessible))
                {
                    inaccessible.DirectSkipped = Math.Max(1, inaccessible.DirectSkipped);
                    inaccessible.Scanned = true;
                    RollUp(session, path);
                }
            return;
        }
        lock (_sync)
        {
            if (!session.Nodes.TryGetValue(path, out var node)) return;
            var currentId = session.Journal.DirectoryId(path);
            if (currentId != node.Id)
            {
                if (node.Id != 0) session.Ids.Remove(node.Id);
                node.Id = currentId;
                if (currentId != 0) session.Ids[currentId] = path;
            }
            var found = children.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var removed in node.Children.Where(child => !found.Contains(child)).ToArray()) RemoveDirectory(session, removed);
            foreach (var child in children)
                if (!session.Nodes.ContainsKey(child))
                {
                    var created = new DirectoryNode { Path = child, Id = session.Journal.DirectoryId(child) };
                    session.Nodes[child] = created;
                    if (created.Id != 0) session.Ids[created.Id] = child;
                    session.Pending.Add(child);
                }
            node.Children = found;
            node.Direct = direct;
            node.DirectFiles = files;
            node.DirectSkipped = skipped;
            node.Scanned = true;
            RollUp(session, path);
        }
    }

    private static void RollUp(VolumeSession session, string path)
    {
        while (session.Nodes.TryGetValue(path, out var node))
        {
            node.Total = (long[])node.Direct.Clone();
            node.Files = node.DirectFiles;
            node.Skipped = node.DirectSkipped;
            foreach (var childPath in node.Children)
                if (session.Nodes.TryGetValue(childPath, out var child))
                {
                    for (var index = 0; index < node.Total.Length; index++) node.Total[index] += child.Total[index];
                    node.Files += child.Files;
                    node.Skipped += child.Skipped;
                }
            if (path.Equals(session.Root, StringComparison.OrdinalIgnoreCase)) break;
            var parent = Path.GetDirectoryName(path);
            if (parent is null) break;
            path = Normalize(parent);
        }
    }

    private static void RemoveDirectory(VolumeSession session, string path)
    {
        if (path.Equals(session.Root, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var key in session.Nodes.Keys.Where(key => IsWithin(key, path)).ToArray())
        {
            var node = session.Nodes[key];
            if (node.Id != 0) session.Ids.Remove(node.Id);
            session.Nodes.Remove(key);
            session.Pending.Remove(key);
        }
        if (Path.GetDirectoryName(path) is { } parent && session.Nodes.TryGetValue(Normalize(parent), out var parentNode))
        {
            parentNode.Children.Remove(path);
            RollUp(session, Normalize(parent));
        }
    }

    private static void MoveDirectory(VolumeSession session, string oldPath, string newPath)
    {
        var caseOnly = oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase);
        if (oldPath.Equals(newPath, StringComparison.Ordinal) ||
            (!caseOnly && (session.Nodes.ContainsKey(newPath) || IsWithin(newPath, oldPath))) ||
            !IsWithin(newPath, session.Root)) return;
        var affected = session.Nodes.Values.Where(node => IsWithin(node.Path, oldPath)).ToArray();
        foreach (var node in affected) session.Nodes.Remove(node.Path);
        foreach (var node in affected)
        {
            var previous = node.Path;
            node.Path = newPath + previous[oldPath.Length..];
            node.Children = node.Children.Select(child => newPath + child[oldPath.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            session.Nodes[node.Path] = node;
            if (node.Id != 0) session.Ids[node.Id] = node.Path;
            if (session.Pending.Remove(previous)) session.Pending.Add(node.Path);
        }
        if (Path.GetDirectoryName(oldPath) is { } oldParent && session.Nodes.TryGetValue(Normalize(oldParent), out var oldNode))
        { oldNode.Children.Remove(oldPath); RollUp(session, Normalize(oldParent)); }
        if (Path.GetDirectoryName(newPath) is { } newParent && session.Nodes.TryGetValue(Normalize(newParent), out var newNode))
        { newNode.Children.Add(newPath); RollUp(session, Normalize(newParent)); }
    }

    private static void QueueKnownParent(VolumeSession session, string path)
    {
        for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
            if (session.Nodes.ContainsKey(Normalize(parent))) { session.Pending.Add(Normalize(parent)); break; }
    }

    private async Task LoadAsync(VolumeSession session, CancellationToken ct)
    {
        try
        {
            if (File.Exists(CachePath(session.Root)))
            {
                await using var file = File.OpenRead(CachePath(session.Root));
                await using var zip = new GZipStream(file, CompressionMode.Decompress);
                var cache = await JsonSerializer.DeserializeAsync<VolumeCache>(zip, cancellationToken: ct).ConfigureAwait(false);
                if (IsValidCache(cache, session.Root))
                {
                    lock (_sync)
                    {
                        foreach (var node in cache!.Nodes)
                        {
                            node.Path = Normalize(node.Path);
                            node.Children = new(StringComparer.OrdinalIgnoreCase);
                            session.Nodes[node.Path] = node;
                            if (node.Id != 0) session.Ids[node.Id] = node.Path;
                        }
                        foreach (var node in session.Nodes.Values)
                            if (Path.GetDirectoryName(node.Path) is { } parent &&
                                session.Nodes.TryGetValue(Normalize(parent), out var parentNode) && !ReferenceEquals(parentNode, node))
                                parentNode.Children.Add(node.Path);
                        foreach (var node in session.Nodes.Values.OrderByDescending(node => node.Path.Length)) RollUp(session, node.Path);
                        session.Complete = cache.Complete;
                        session.Cursor = cache.Cursor;
                        session.SavedCursor = cache.Cursor;
                        session.UpdatedAt = cache.UpdatedAt;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException) { }
        lock (_sync)
        {
            if (!session.Nodes.ContainsKey(session.Root))
            {
                var root = new DirectoryNode { Path = session.Root, Id = session.Journal.DirectoryId(session.Root) };
                session.Nodes[root.Path] = root;
                if (root.Id != 0) session.Ids[root.Id] = root.Path;
                session.Complete = false;
            }
        }
    }

    private static bool IsValidCache(VolumeCache? cache, string root)
    {
        if (cache is not { Version: 1, Nodes: not null } ||
            !string.Equals(cache.Root, root, StringComparison.OrdinalIgnoreCase)) return false;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in cache.Nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Path) || !Path.IsPathFullyQualified(node.Path) ||
                !IsWithin(Normalize(node.Path), root) || node.Direct is null || node.Direct.Length != CategoryNames.Length ||
                node.Direct.Any(bytes => bytes < 0) || node.DirectFiles < 0 || !paths.Add(Normalize(node.Path))) return false;
        }
        return paths.Contains(root) && paths.All(path => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            (Path.GetDirectoryName(path) is { } parent && paths.Contains(Normalize(parent))));
    }

    private async Task SaveAsync(VolumeSession session)
    {
        var destination = CachePath(session.Root);
        var temp = destination + ".tmp";
        var cache = new VolumeCache(1, session.Root, session.Complete, session.Cursor, session.UpdatedAt, session.Nodes.Values.ToArray());
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
        await using (var zip = new GZipStream(stream, CompressionLevel.Fastest))
            await JsonSerializer.SerializeAsync(zip, cache).ConfigureAwait(false);
        File.Move(temp, destination, true);
        session.LastSave = DateTimeOffset.UtcNow;
        session.SavedCursor = session.Cursor;
    }

    private string CachePath(string root) => Path.Combine(_cacheDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..24] + ".json.gz");

    private static IndexedStorageVolume Snapshot(VolumeSession session)
    {
        session.Nodes.TryGetValue(session.Root, out var root);
        var categories = root is null ? new List<StorageCategory>() : CategoryNames.Select((name, index) =>
            new StorageCategory(name, root.Total[index], CategoryColors[index])).Where(item => item.Bytes > 0).ToList();
        var indexed = root?.Total.Sum() ?? 0;
        var other = Math.Max(0, session.Volume.TotalBytes - session.Volume.FreeBytes - indexed);
        if (other > 0) categories.Add(new StorageCategory("Unclassified", other, "#5D72D9"));
        return new IndexedStorageVolume(session.Volume with { Categories = categories }, session.State,
            root?.Files ?? 0, indexed, session.UpdatedAt, session.Status);
    }

    private static StorageFolder ToFolder(VolumeSession session, DirectoryNode node, bool includeChildren) =>
        new(node.Path, Path.GetFileName(node.Path) is { Length: > 0 } name ? name : node.Path,
            node.Total.Sum(), node.Files, node.Direct.Sum(), Categories(node.Total), Categories(node.Direct), node.Skipped,
            includeChildren ? node.Children.Where(session.Nodes.ContainsKey).Select(path => ToFolder(session, session.Nodes[path], false))
                .OrderByDescending(child => child.Bytes).ToArray() : []);

    private static Dictionary<string, long> Categories(long[] values) => CategoryNames.Select((name, index) => (name, values[index]))
        .Where(item => item.Item2 != 0).ToDictionary(item => item.name, item => item.Item2);

    private VolumeSession? FindSession(string path) => _sessions.Values.FirstOrDefault(session => IsWithin(path, session.Root));
    private void Publish() => Changed?.Invoke(this, EventArgs.Empty);
    private static bool SafeName(string name) => name.Length > 0 && name is not "." and not ".." && name.IndexOfAny(['\\', '/', '\0']) < 0;
    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool IsWithin(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static int CategoryIndex(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".heic" or ".raw" => 0,
        ".mp4" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".webm" or ".m4v" => 1,
        ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" or ".wma" => 2,
        ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".rtf" or ".csv" or ".json" or ".xml" => 3,
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".iso" => 4,
        _ => 5
    };

    private static IReadOnlyList<StorageVolume> DiscoverVolumes()
    {
        var volumes = new List<StorageVolume>();
        foreach (var drive in DriveInfo.GetDrives())
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory) continue;
                volumes.Add(new StorageVolume(string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name.TrimEnd('\\') : drive.VolumeLabel,
                    drive.RootDirectory.FullName, drive.DriveFormat, drive.DriveType switch
                    { DriveType.Fixed => StorageVolumeKind.Local, DriveType.Removable => StorageVolumeKind.Removable,
                        DriveType.Network => StorageVolumeKind.Network, DriveType.Ram => StorageVolumeKind.RamDisk, _ => StorageVolumeKind.Unknown },
                    drive.TotalSize, drive.AvailableFreeSpace, []));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return volumes;
    }

    private static void UpdateVolumeSpace(VolumeSession session)
    {
        try
        {
            if (Normalize(Path.GetPathRoot(session.Root)!) != session.Root) return; // isolated fixture roots
            var drive = new DriveInfo(session.Root);
            session.Volume = session.Volume with { TotalBytes = drive.TotalSize, FreeBytes = drive.AvailableFreeSpace };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        _shutdown.Cancel();
        if (_startup is not null) try { await _startup.ConfigureAwait(false); } catch (OperationCanceledException) { }
        VolumeSession[] sessions;
        lock (_sync) sessions = _allSessions.ToArray();
        foreach (var session in sessions) session.Watcher?.Dispose();
        if (_discovery is not null) await _discovery.ConfigureAwait(false);
        await Task.WhenAll(sessions.Select(session => session.Worker ?? Task.CompletedTask)).ConfigureAwait(false);
        foreach (var session in sessions)
        {
            if (session.Worker is null) session.Journal.Dispose();
            session.Stop.Dispose();
        }
        _shutdown.Dispose();
    }

    private sealed class VolumeSession(StorageVolume volume, string root, IVolumeChangeJournal journal, CancellationToken shutdown)
    {
        public StorageVolume Volume = volume;
        public readonly string Root = root;
        public readonly IVolumeChangeJournal Journal = journal;
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        public readonly Dictionary<string, DirectoryNode> Nodes = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<ulong, string> Ids = new();
        public readonly HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentQueue<FsChange> Changes = new();
        public FileSystemWatcher? Watcher;
        public Task? Worker, Predecessor;
        public JournalCursor? Cursor, PendingCursor, SavedCursor;
        public volatile bool Paused, CheckRequested, RecoveryRequired;
        public bool Complete, WatcherUnavailable;
        public StorageIndexState State = StorageIndexState.Scanning;
        public string Status = "Loading saved storage index";
        public DateTimeOffset? UpdatedAt;
        public DateTimeOffset LastSave, LastReconcile;
    }

    public sealed class DirectoryNode
    {
        public string Path { get; set; } = string.Empty;
        public ulong Id { get; set; }
        public long[] Direct { get; set; } = new long[6];
        public long DirectFiles { get; set; }
        public int DirectSkipped { get; set; }
        public bool Scanned { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public HashSet<string> Children { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        [System.Text.Json.Serialization.JsonIgnore] public long[] Total { get; set; } = new long[6];
        [System.Text.Json.Serialization.JsonIgnore] public long Files { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public int Skipped { get; set; }
    }
    public sealed record VolumeCache(int Version, string Root, bool Complete, JournalCursor? Cursor,
        DateTimeOffset? UpdatedAt, DirectoryNode[] Nodes);
}
