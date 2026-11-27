using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

// Tuning knobs for the background indexer. Defaults keep the app responsive on a busy machine:
// short slices at background I/O priority, a rest between slices, and one drive scanned at a time
// per four logical processors.
public sealed record StorageIndexOptions(
    int SliceMilliseconds = 150,
    int RestMilliseconds = 60,
    int MaxConcurrentVolumes = 0,
    bool IndexNetworkVolumes = false,
    bool IndexFileNames = true,
    Mft.IMftSnapshotProvider? MftProvider = null)
{
    public int MaxConcurrentVolumes { get; init; } = MaxConcurrentVolumes > 0
        ? MaxConcurrentVolumes : Math.Max(1, Environment.ProcessorCount / 4);
}

public sealed class PersistentStorageIndex : IStorageIndex, IAsyncDisposable
{
    private const int MaximumFolderChildren = 300;
    private static readonly string[] CategoryNames = StorageCategories.Names;
    private static readonly string[] CategoryColors = StorageCategories.Colors;
    private readonly object _sync = new();
    private readonly string _cacheDirectory;
    private readonly Func<IReadOnlyList<StorageVolume>> _discover;
    private readonly Func<string, IVolumeChangeJournal> _journals;
    private readonly bool _watch;
    private readonly StorageIndexOptions _options;
    private readonly SemaphoreSlim _scanGate;
    private readonly Dictionary<string, VolumeSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VolumeSession> _allSessions = [];
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _startup, _discovery;
    private bool _disposed;
    private long _directoryReads;
    public long DirectoryReadCount => Interlocked.Read(ref _directoryReads);

    public PersistentStorageIndex(string cacheDirectory,
        Func<IReadOnlyList<StorageVolume>>? discover = null,
        Func<string, IVolumeChangeJournal>? journals = null, bool watchFileSystem = true,
        StorageIndexOptions? options = null)
    {
        _options = options ?? new StorageIndexOptions();
        _scanGate = new SemaphoreSlim(_options.MaxConcurrentVolumes);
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
                {
                    try { await DiscoverAsync(_shutdown.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { /* A failed discovery pass must never end drive monitoring. */ }
                }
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
                // A failed pass is retried by the worker itself, so only a disconnected drive needs a new session.
                if (_sessions.TryGetValue(root, out var current) && !current.Stop.IsCancellationRequested)
                    current.Volume = volume;
                else
                {
                    var session = new VolumeSession(volume, root, _journals(root), _shutdown.Token);
                    // Network shares can hold millions of remote files; the user opts in with Resume.
                    if (volume.Kind == StorageVolumeKind.Network && !_options.IndexNetworkVolumes) session.Paused = true;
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
                ? ToFolder(node, includeChildren: true) : null;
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
                var session = FindSession(path);
                session?.Changes.Add(path, change);
                if (change.OldPath is not null && FindSession(Normalize(change.OldPath.Value)) is { } oldSession &&
                    !ReferenceEquals(oldSession, session))
                    oldSession.Changes.Add(Normalize(change.OldPath.Value), new FsChange(FsChangeKind.Deleted, change.OldPath));
            }
    }

    public bool TryGetFolderSize(string path, out SizeInfo size)
    {
        size = new SizeInfo(0, 0, 0, SizeState.Unavailable);
        string normalized;
        try { normalized = Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        lock (_sync)
        {
            if (FindSession(normalized) is not { Complete: true } session ||
                !session.Nodes.TryGetValue(normalized, out var node) || !node.Scanned) return false;
            size = new SizeInfo(Sum(node.Total), node.Files, 0, node.Skipped > 0 ? SizeState.Partial : SizeState.Complete);
            return true;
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
                try
                {
                    var normalized = Normalize(path);
                    if (IsWithin(normalized, _cacheDirectory)) return;
                    session.Changes.Add(normalized, new FsChange(kind, new FsPath(path), old is null ? null : new FsPath(old)));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    session.RecoveryRequired = true;
                }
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
        var failures = 0;
        try
        {
            try
            {
                // First build (or a name-index rebuild) of an NTFS drive: read the file table in one pass
                // instead of listing every folder. Changes during the read are replayed from the journal.
                var imported = false;
                if (_options.MftProvider is { } mft && (!session.Complete || session.NamesStale) &&
                    session.Volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) &&
                    session.Volume.Kind is StorageVolumeKind.Local or StorageVolumeKind.Removable)
                {
                    session.Status = "Reading the NTFS file table";
                    var cursorBeforeRead = session.Journal.Capture();
                    var snapshot = await mft.GetSnapshotAsync(session.Root, ct).ConfigureAwait(false);
                    if (snapshot is not null && await Task.Run(() => TryImportSnapshot(session, snapshot, ct), ct).ConfigureAwait(false))
                    {
                        imported = true;
                        session.Cursor = cursorBeforeRead;
                        session.NamesStale = false;
                        UpdateVolumeSpace(session);
                        session.UpdatedAt = DateTimeOffset.UtcNow;
                        await SaveAsync(session).ConfigureAwait(false);
                        Publish();
                    }
                }
                var journal = session.Journal.Capture();
                var initial = !session.Complete;
                if (session.NamesStale)
                {
                    // Upgrade or damaged name index: list every folder once, in the background.
                    session.NamesStale = false;
                    lock (_sync) foreach (var node in session.Nodes.Values) session.Pending.Add(node.Path);
                    session.Pending.Add(session.Root);
                    session.State = StorageIndexState.Updating;
                    session.Status = "Building the file name index";
                }
                var hasSavedDirectories = session.Nodes.Values.Any(node => node.Scanned);
                var reconcile = !imported && hasSavedDirectories && session.Cursor is null;
                if (session.Cursor is not null)
                {
                    var replay = session.Journal.ReadSince(session.Cursor, ct);
                    if (replay is null) { reconcile = !imported && hasSavedDirectories; session.Cursor = journal; }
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
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Journal or file-table trouble must not stop indexing; fall back to a metadata reconcile.
                RecordProblem(session, "start-up", ex);
                session.Cursor = null;
                session.RecoveryRequired = true;
                session.Pending.Add(session.Root);
            }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RunIterationAsync(session, ct).ConfigureAwait(false);
                    failures = 0;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // A worker that dies silently leaves a drive "Scanning" forever and a stale index.
                    // Report, back off, and reconcile instead of crashing or spinning.
                    failures++;
                    RecordProblem(session, "scan", ex);
                    session.State = StorageIndexState.Error;
                    session.Status = "Storage is temporarily unavailable: " + ex.Message + " · retrying";
                    session.RecoveryRequired = true;
                    Publish();
                    var delay = TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(failures, 5)));
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { await SaveAsync(session).ConfigureAwait(false); }
            catch (Exception) { /* The previous atomically-replaced cache remains valid. */ }
            session.Journal.Dispose();
        }
    }

    private async Task RunIterationAsync(VolumeSession session, CancellationToken ct)
    {
        if (session.Paused)
        {
            if (session.State != StorageIndexState.Paused) await SaveAsync(session).ConfigureAwait(false);
            var announcePause = session.State != StorageIndexState.Paused;
            session.State = StorageIndexState.Paused;
            session.Status = session.Complete || session.Nodes.Count > 1
                ? "Indexing paused · saved results are available"
                : "Indexing paused · choose Resume to index this drive";
            if (announcePause) Publish();
            await Task.Delay(750, ct).ConfigureAwait(false);
            return;
        }
        var changed = DrainChanges(session);
        var read = session.Cursor is null ? null : session.Journal.ReadSince(session.Cursor, ct);
        if (read is not null)
        {
            ApplyJournalChanges(session, read.Changes);
            session.PendingCursor = read.Cursor;
        }
        else if (session.Cursor is not null || session.RecoveryRequired ||
                 (session.WatcherUnavailable && DateTimeOffset.UtcNow - session.LastReconcile > TimeSpan.FromMinutes(5)))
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
                // Slices are short, run at background priority and are rationed by a gate so
                // several drives never saturate the CPU or the disks together.
                await _scanGate.WaitAsync(ct).ConfigureAwait(false);
                try { ScanSlice(session, ct); }
                finally { _scanGate.Release(); }
                changed = true;
                if (Environment.TickCount64 - lastReport >= 500)
                {
                    Publish();
                    lastReport = Environment.TickCount64;
                    if (DateTimeOffset.UtcNow - session.LastSave > session.SaveInterval)
                        await SaveAsync(session).ConfigureAwait(false);
                }
                if (_options.RestMilliseconds > 0 && session.Pending.Count > 0)
                    await Task.Delay(_options.RestMilliseconds, ct).ConfigureAwait(false);
            }
            if (session.Paused) return;
        }
        // Process events received during enumeration before committing the cursor.
        if (!session.Changes.IsEmpty) return;
        session.Cursor = session.PendingCursor ?? session.Cursor;
        session.PendingCursor = null;
        if (!session.Complete || changed)
        {
            session.Complete = true;
            session.NamesReady = _options.IndexFileNames;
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

    private void ScanSlice(VolumeSession session, CancellationToken ct)
    {
        // Purely synchronous: the background mode must begin and end on this same thread.
        using var background = BackgroundMode.Enter();
        var clock = Stopwatch.StartNew();
        while (!session.Paused && clock.ElapsedMilliseconds < _options.SliceMilliseconds)
        {
            ct.ThrowIfCancellationRequested();
            if (!session.Pending.TryDequeue(out var path)) break;
            ScanDirectory(session, path, ct);
        }
    }

    private bool DrainChanges(VolumeSession session)
    {
        var any = false;
        if (session.Changes.TakeOverflow()) session.RecoveryRequired = true;
        foreach (var change in session.Changes.Drain())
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
        bool refreshId;
        lock (_sync)
        {
            if (!session.Nodes.TryGetValue(path, out var existing) || IsWithin(path, _cacheDirectory)) return;
            refreshId = existing.Scanned || existing.Id == 0;
        }
        Interlocked.Increment(ref _directoryReads);

        // All filesystem work happens outside the lock so readers (the UI) are never blocked by I/O.
        var tally = DirectoryTally.Read(path, ct, _options.IndexFileNames);
        try { ApplyScan(session, path, tally, refreshId, ct); }
        finally { tally.ReleaseNames(); }
    }

    private void ApplyScan(VolumeSession session, string path, DirectoryTally tally, bool refreshId, CancellationToken ct)
    {
        if (tally.Missing)
        {
            lock (_sync) RemoveDirectory(session, path);
            return;
        }
        var skipped = tally.Links + tally.Errors;
        var found = tally.Directories ?? [];
        if (found.Count > 0 && IsWithin(_cacheDirectory, path))
        {
            var before = found.Count;
            found.RemoveAll(child => IsWithin(child, _cacheDirectory));
            skipped += before - found.Count;
        }
        var unreadable = tally.Errors > 0 && tally.Files == 0 && found.Count == 0;
        var currentId = refreshId ? session.Journal.DirectoryId(path) : 0UL;

        string[] fresh;
        lock (_sync) fresh = found.Where(child => !session.Nodes.ContainsKey(child)).ToArray();
        var freshIds = new ulong[fresh.Length];
        for (var index = 0; index < fresh.Length; index++)
        {
            if ((index & 0x3F) == 0) ct.ThrowIfCancellationRequested();
            freshIds[index] = session.Journal.DirectoryId(fresh[index]);
        }

        lock (_sync)
        {
            if (!session.Nodes.TryGetValue(path, out var node)) return;
            if (unreadable)
            {
                // Keep the last good totals for a folder that has just become unreadable.
                var marked = Math.Max(1, node.DirectSkipped);
                AddDelta(node, null, 0, marked - node.DirectSkipped, 1);
                node.DirectSkipped = marked;
                node.Scanned = true;
                return;
            }
            if (refreshId && currentId != node.Id)
            {
                if (node.Id != 0) session.Ids.Remove(node.Id);
                node.Id = currentId;
                if (currentId != 0) session.Ids[currentId] = path;
            }

            var delta = new long[StorageCategories.Count];
            for (var index = 0; index < delta.Length; index++) delta[index] = tally.Direct[index] - node.Direct[index];
            var deltaFiles = tally.Files - node.DirectFiles;
            long deltaSkipped = skipped - node.DirectSkipped;

            var kept = new List<DirectoryNode>(found.Count);
            if (node.Children is { Count: > 0 } previous)
            {
                var foundSet = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
                foreach (var child in previous)
                {
                    if (foundSet.Contains(child.Path)) { kept.Add(child); continue; }
                    for (var index = 0; index < delta.Length; index++) delta[index] -= child.Total[index];
                    deltaFiles -= child.Files;
                    deltaSkipped -= child.Skipped;
                    DetachSubtree(session, child);
                }
            }
            for (var index = 0; index < fresh.Length; index++)
            {
                if (session.Nodes.ContainsKey(fresh[index])) continue;
                var created = new DirectoryNode { Path = fresh[index], Id = freshIds[index], Parent = node };
                created.Slot = session.Names.AllocateSlot(created.Path);
                session.Nodes[created.Path] = created;
                if (created.Id != 0) session.Ids[created.Id] = created.Path;
                session.Pending.Add(created.Path);
                kept.Add(created);
            }
            node.Children = kept.Count == 0 ? null : kept;
            if (_options.IndexFileNames)
            {
                if (node.Slot < 0) node.Slot = session.Names.AllocateSlot(node.Path);
                session.Names.ReplaceFiles(node.Slot, tally.Names, tally.NameFlags, tally.NameCount);
            }
            node.Direct = tally.Direct;
            node.DirectFiles = tally.Files;
            node.DirectSkipped = skipped;
            node.Scanned = true;
            // O(depth) instead of re-summing every sibling: a folder with 100k subfolders no
            // longer costs O(n^2) while its children are being indexed.
            AddDelta(node, delta, deltaFiles, deltaSkipped, 1);
        }
    }

    // Adds sign * delta to a node and all of its ancestors.
    private static void AddDelta(DirectoryNode? start, long[]? delta, long files, long skipped, int sign)
    {
        for (var node = start; node is not null; node = node.Parent)
        {
            if (delta is not null)
                for (var index = 0; index < delta.Length; index++) node.Total[index] += sign * delta[index];
            node.Files += sign * files;
            node.Skipped += (int)(sign * skipped);
        }
    }

    private static void DetachSubtree(VolumeSession session, DirectoryNode top)
    {
        var stack = new Stack<DirectoryNode>();
        stack.Push(top);
        while (stack.TryPop(out var node))
        {
            session.Nodes.Remove(node.Path);
            if (node.Id != 0 && session.Ids.TryGetValue(node.Id, out var owner) &&
                owner.Equals(node.Path, StringComparison.OrdinalIgnoreCase))
                session.Ids.Remove(node.Id);
            session.Pending.Remove(node.Path);
            if (node.Slot >= 0) session.Names.FreeSlot(node.Slot);
            if (node.Children is not null) foreach (var child in node.Children) stack.Push(child);
        }
    }

    private static void RemoveDirectory(VolumeSession session, string path)
    {
        if (path.Equals(session.Root, StringComparison.OrdinalIgnoreCase) ||
            !session.Nodes.TryGetValue(path, out var node)) return;
        if (node.Parent is { } parent)
        {
            AddDelta(parent, node.Total, node.Files, node.Skipped, -1);
            parent.Children?.Remove(node);
            if (parent.Children is { Count: 0 }) parent.Children = null;
        }
        DetachSubtree(session, node);
    }

    private static void MoveDirectory(VolumeSession session, string oldPath, string newPath)
    {
        var caseOnly = oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase);
        if (oldPath.Equals(newPath, StringComparison.Ordinal) ||
            (!caseOnly && (session.Nodes.ContainsKey(newPath) || IsWithin(newPath, oldPath))) ||
            !IsWithin(newPath, session.Root) ||
            oldPath.Equals(session.Root, StringComparison.OrdinalIgnoreCase) ||
            !session.Nodes.TryGetValue(oldPath, out var top)) return;

        var newParentPath = Path.GetDirectoryName(newPath);
        if (newParentPath is null || !session.Nodes.TryGetValue(Normalize(newParentPath), out var newParent))
        {
            // Moved to somewhere we do not track: drop it and let the destination folder's own scan decide.
            RemoveDirectory(session, oldPath);
            return;
        }

        var oldParent = top.Parent;
        if (oldParent is not null)
        {
            AddDelta(oldParent, top.Total, top.Files, top.Skipped, -1);
            oldParent.Children?.Remove(top);
            if (oldParent.Children is { Count: 0 }) oldParent.Children = null;
        }

        var affected = new List<DirectoryNode>();
        var stack = new Stack<DirectoryNode>();
        stack.Push(top);
        while (stack.TryPop(out var node))
        {
            affected.Add(node);
            if (node.Children is not null) foreach (var child in node.Children) stack.Push(child);
        }
        foreach (var node in affected) session.Nodes.Remove(node.Path);
        foreach (var node in affected)
        {
            var previous = node.Path;
            node.Path = newPath + previous[oldPath.Length..];
            session.Nodes[node.Path] = node;
            if (node.Id != 0) session.Ids[node.Id] = node.Path;
            if (node.Slot >= 0) session.Names.SetPath(node.Slot, node.Path);
            if (session.Pending.Remove(previous)) session.Pending.Add(node.Path);
        }
        top.Parent = newParent;
        (newParent.Children ??= []).Add(top);
        AddDelta(newParent, top.Total, top.Files, top.Skipped, 1);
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
                VolumeCache? cache;
                await using (var file = File.OpenRead(CachePath(session.Root)))
                await using (var zip = new GZipStream(file, CompressionMode.Decompress))
                    cache = await JsonSerializer.DeserializeAsync<VolumeCache>(zip, cancellationToken: ct).ConfigureAwait(false);
                // The tree is validated and linked off to the side so a large cache never blocks readers.
                var nodes = await Task.Run(() => TryBuildTree(cache, session.Root), ct).ConfigureAwait(false);
                if (nodes is not null)
                {
                    var namesLoaded = _options.IndexFileNames && TryLoadNames(session, nodes, cache!.NamesStamp);
                    lock (_sync)
                    {
                        foreach (var node in nodes.Values)
                        {
                            if (!namesLoaded && _options.IndexFileNames) node.Slot = session.Names.AllocateSlot(node.Path);
                            session.Nodes[node.Path] = node;
                            if (node.Id != 0) session.Ids[node.Id] = node.Path;
                        }
                        session.Complete = cache!.Complete;
                        session.Cursor = cache.Cursor;
                        session.SavedCursor = cache.Cursor;
                        session.UpdatedAt = cache.UpdatedAt;
                        session.NamesStamp = namesLoaded ? cache.NamesStamp : null;
                        session.SavedNamesVersion = namesLoaded ? session.Names.Version : -1;
                        session.NamesReady = namesLoaded && cache.Complete;
                        // Caches from before the name index (or with a damaged one) are re-listed in the background.
                        session.NamesStale = _options.IndexFileNames && !namesLoaded;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
            or ArgumentException or NotSupportedException)
        {
            // A corrupt or unreadable cache is rebuilt from the filesystem.
            lock (_sync) { session.Nodes.Clear(); session.Ids.Clear(); }
        }
        lock (_sync)
        {
            if (!session.Nodes.ContainsKey(session.Root))
            {
                var root = new DirectoryNode { Path = session.Root, Id = session.Journal.DirectoryId(session.Root) };
                if (_options.IndexFileNames) root.Slot = session.Names.AllocateSlot(root.Path);
                session.Nodes[root.Path] = root;
                if (root.Id != 0) session.Ids[root.Id] = root.Path;
                session.Complete = false;
            }
        }
    }

    // Replaces the session's directory tree and name index with a file-table snapshot. Built off to the
    // side and swapped in under the lock, so a bad snapshot leaves the existing state untouched.
    private bool TryImportSnapshot(VolumeSession session, string file, CancellationToken ct)
    {
        try
        {
            var nodes = new List<DirectoryNode?>();
            var names = new FileNameIndex();
            var imported = new List<DirectoryNode>();
            using (var stream = File.OpenRead(file))
                foreach (var directory in Mft.MftSnapshotFile.Read(stream, session.Root))
                {
                    if ((nodes.Count & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    DirectoryNode? parent = directory.Parent < 0 ? null : nodes[directory.Parent];
                    if (directory.Parent >= 0 && parent is null) { nodes.Add(null); continue; }
                    var path = parent is null ? session.Root : Path.Join(parent.Path, directory.Name);
                    if (parent is not null && IsWithin(path, _cacheDirectory)) { nodes.Add(null); continue; } // never count our own cache
                    var node = new DirectoryNode
                    {
                        Path = path, Id = directory.FileRef, Direct = directory.Direct, DirectFiles = directory.Files,
                        DirectSkipped = directory.Links, Scanned = true, Parent = parent
                    };
                    node.Slot = names.AllocateSlot(path);
                    names.ReplaceFiles(node.Slot, directory.NameChars.AsSpan(0, directory.NameLength), directory.Flags, directory.NameCount);
                    if (parent is not null) (parent.Children ??= []).Add(node);
                    nodes.Add(node);
                    imported.Add(node);
                }
            if (imported.Count == 0 || !imported[0].Path.Equals(session.Root, StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var node in imported)
            {
                node.Total = (long[])node.Direct.Clone();
                node.Files = node.DirectFiles;
                node.Skipped = node.DirectSkipped;
            }
            for (var index = imported.Count - 1; index > 0; index--) // children come after their parents
            {
                var node = imported[index];
                var parent = node.Parent!;
                for (var category = 0; category < node.Total.Length; category++) parent.Total[category] += node.Total[category];
                parent.Files += node.Files;
                parent.Skipped += node.Skipped;
            }
            lock (_sync)
            {
                session.Nodes.Clear();
                session.Ids.Clear();
                foreach (var node in imported)
                {
                    session.Nodes[node.Path] = node;
                    if (node.Id != 0) session.Ids[node.Id] = node.Path;
                }
                session.Names = names;
                session.NamesStamp = null;
                session.SavedNamesVersion = -1;
                session.Complete = true;
                session.NamesReady = _options.IndexFileNames;
                session.State = StorageIndexState.Updating;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EndOfStreamException
            or ArgumentException)
        {
            return false;
        }
    }

    private string NamesPath(string root) => Path.ChangeExtension(CachePath(root), null) + ".names.gz";

    // Loads the saved name index if it belongs to exactly this directory cache (matching stamp,
    // consistent slots). Anything else is discarded and rebuilt in the background.
    private bool TryLoadNames(VolumeSession session, Dictionary<string, DirectoryNode> nodes, string? stamp)
    {
        if (stamp is null || !File.Exists(NamesPath(session.Root))) return false;
        try
        {
            using (var file = File.OpenRead(NamesPath(session.Root)))
            using (var zip = new GZipStream(file, CompressionMode.Decompress))
            using (var buffered = new BufferedStream(zip, 256 * 1024))
                session.Names.LoadFrom(buffered, stamp);
            foreach (var node in nodes.Values)
                if (node.Slot < 0 || !session.Names.RestoreSlot(node.Slot, node.Path))
                    throw new InvalidDataException("Duplicate or missing folder slot.");
            session.Names.FinishRestore();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EndOfStreamException
            or ArgumentException or OutOfMemoryException)
        {
            session.Names = new FileNameIndex();
            return false;
        }
    }

    // Validates a cache and links parents/children/totals in O(n log n): each node is summed into its parent once.
    private static Dictionary<string, DirectoryNode>? TryBuildTree(VolumeCache? cache, string root)
    {
        if (cache is not { Version: 1, Nodes: not null } ||
            !string.Equals(cache.Root, root, StringComparison.OrdinalIgnoreCase)) return null;
        var nodes = new Dictionary<string, DirectoryNode>(cache.Nodes.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var node in cache.Nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Path) || !Path.IsPathFullyQualified(node.Path)) return null;
            node.Path = Normalize(node.Path);
            if (!IsWithin(node.Path, root) || node.Direct is null || node.Direct.Length != StorageCategories.Count ||
                node.Direct.Any(bytes => bytes < 0) || node.DirectFiles < 0 || node.DirectSkipped < 0 ||
                !nodes.TryAdd(node.Path, node)) return null;
        }
        if (!nodes.ContainsKey(root)) return null;
        foreach (var node in nodes.Values)
        {
            node.Total = (long[])node.Direct.Clone();
            node.Files = node.DirectFiles;
            node.Skipped = node.DirectSkipped;
            if (node.Path.Equals(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (Path.GetDirectoryName(node.Path) is not { } parentPath ||
                !nodes.TryGetValue(Normalize(parentPath), out var parent) || ReferenceEquals(parent, node)) return null;
            node.Parent = parent;
            (parent.Children ??= []).Add(node);
        }
        // A child's path is always longer than its parent's, so summing in descending length order
        // finishes every child before its parent consumes it.
        var ordered = nodes.Values.ToArray();
        var lengths = ordered.Select(node => node.Path.Length).ToArray();
        Array.Sort(lengths, ordered);
        for (var index = ordered.Length - 1; index >= 0; index--)
        {
            var node = ordered[index];
            if (node.Parent is not { } parent) continue;
            for (var category = 0; category < node.Total.Length; category++) parent.Total[category] += node.Total[category];
            parent.Files += node.Files;
            parent.Skipped += node.Skipped;
        }
        return nodes;
    }

    private async Task SaveAsync(VolumeSession session)
    {
        var destination = CachePath(session.Root);
        var temp = destination + ".tmp";
        var clock = Stopwatch.StartNew();
        DirectoryNode[] snapshot;
        lock (_sync) snapshot = session.Nodes.Values.ToArray();
        // The name index is written first and the directory cache (the commit point) second; they are
        // tied together by a stamp, so a crash between them just triggers a background re-listing.
        string? stamp = null;
        if (_options.IndexFileNames && session.Names.HasData)
        {
            var version = session.Names.Version;
            stamp = session.NamesStamp;
            if (stamp is null || session.SavedNamesVersion != version)
            {
                stamp = Guid.NewGuid().ToString("N");
                var tempNames = NamesPath(session.Root) + ".tmp";
                await Task.Run(() =>
                {
                    using (var stream = new FileStream(tempNames, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
                    using (var zip = new GZipStream(stream, CompressionLevel.Fastest))
                        session.Names.SaveTo(zip, stamp);
                    File.Move(tempNames, NamesPath(session.Root), true);
                }).ConfigureAwait(false);
                session.NamesStamp = stamp;
                session.SavedNamesVersion = version;
            }
        }
        var cache = new VolumeCache(1, session.Root, session.Complete, session.Cursor, session.UpdatedAt, snapshot, stamp);
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
        await using (var zip = new GZipStream(stream, CompressionLevel.Fastest))
            await JsonSerializer.SerializeAsync(zip, cache).ConfigureAwait(false);
        File.Move(temp, destination, true);
        session.LastSave = DateTimeOffset.UtcNow;
        session.SavedCursor = session.Cursor;
        // Checkpoint cost grows with the index; keep saving to roughly 1/9 of the time during long scans.
        session.SaveInterval = TimeSpan.FromSeconds(Math.Clamp(clock.Elapsed.TotalSeconds * 8, 15, 600));
    }

    private string CachePath(string root) => Path.Combine(_cacheDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..24] + ".json.gz");

    private static IndexedStorageVolume Snapshot(VolumeSession session)
    {
        session.Nodes.TryGetValue(session.Root, out var root);
        var categories = root is null ? new List<StorageCategory>() : CategoryNames.Select((name, index) =>
            new StorageCategory(name, root.Total[index], CategoryColors[index])).Where(item => item.Bytes > 0).ToList();
        var indexed = root is null ? 0 : Sum(root.Total);
        var other = Math.Max(0, session.Volume.TotalBytes - session.Volume.FreeBytes - indexed);
        if (other > 0) categories.Add(new StorageCategory("Unclassified", other, "#5D72D9"));
        return new IndexedStorageVolume(session.Volume with { Categories = categories }, session.State,
            root?.Files ?? 0, indexed, session.UpdatedAt, session.Status);
    }

    // Only the largest children are materialised: a folder holding 100k subfolders must not produce
    // 100k view-model rows. The remainder is summarised as an "other" count and byte total.
    private static StorageFolder ToFolder(DirectoryNode node, bool includeChildren)
    {
        IReadOnlyList<StorageFolder> children = [];
        var omitted = 0;
        long omittedBytes = 0;
        if (includeChildren && node.Children is { Count: > 0 } list)
        {
            var items = list.ToArray();
            var sizes = new long[items.Length];
            for (var index = 0; index < items.Length; index++) sizes[index] = Sum(items[index].Total);
            Array.Sort(sizes, items);
            Array.Reverse(items);
            Array.Reverse(sizes);
            var take = Math.Min(items.Length, MaximumFolderChildren);
            children = items.Take(take).Select(child => ToFolder(child, false)).ToArray();
            omitted = items.Length - take;
            for (var index = take; index < sizes.Length; index++) omittedBytes += sizes[index];
        }
        return new StorageFolder(node.Path, Path.GetFileName(node.Path) is { Length: > 0 } name ? name : node.Path,
            Sum(node.Total), node.Files, Sum(node.Direct), Categories(node.Total), Categories(node.Direct), node.Skipped,
            children, omitted, omittedBytes);
    }

    private static long Sum(long[] values)
    {
        long total = 0;
        foreach (var value in values) total += value;
        return total;
    }

    private static Dictionary<string, long> Categories(long[] values) => CategoryNames.Select((name, index) => (name, values[index]))
        .Where(item => item.Item2 != 0).ToDictionary(item => item.name, item => item.Item2);

    // Instant search over the in-memory name index. Returns null when the index cannot answer yet
    // (volume still being indexed, folder outside every indexed volume), so callers can fall back.
    public IReadOnlyList<SearchHit>? SearchNames(SearchQuery query, CancellationToken ct) =>
        SearchNames(query, ct, out _, allowPartial: false);

    // allowPartial: answer from whatever has been indexed so far (instantly) while a drive is still being built;
    // `complete` then says whether the answer can be trusted to be everything.
    public IReadOnlyList<SearchHit>? SearchNames(SearchQuery query, CancellationToken ct, out bool complete, bool allowPartial)
    {
        complete = false;
        if (!_options.IndexFileNames || ParsedQuery.Parse(query.Text) is not { } parsed) return null;
        var limit = Math.Max(1, query.Limit);
        VolumeSession[] targets;
        string? scope = null;
        lock (_sync)
        {
            if (query.Scope is not null)
            {
                scope = Normalize(query.Scope.Value);
                if (FindSession(scope) is not { } session || !session.Nodes.TryGetValue(scope, out var scopeNode)) return null;
                complete = session is { Complete: true, NamesReady: true } && scopeNode.Scanned;
                if (!complete && (!allowPartial || session.Names.LiveCount == 0)) return null;
                targets = [session];
                // The whole volume is the scope: no per-folder scope test is needed.
                if (scope.Equals(session.Root, StringComparison.OrdinalIgnoreCase)) scope = null;
            }
            else
            {
                var ready = _sessions.Values.Where(item => item is { Complete: true, NamesReady: true }).ToArray();
                complete = ready.Length == _sessions.Count(item => item.Value.State != StorageIndexState.Unavailable && !item.Value.Paused);
                targets = allowPartial ? _sessions.Values.Where(item => item.Names.LiveCount > 0).ToArray() : ready;
                if (targets.Length == 0) return null;
            }
        }

        var found = new List<NameHit>();
        foreach (var session in targets) found.AddRange(session.Names.Search(parsed, scope, limit, ct));
        // Size and date are read only for the few rows shown (in parallel: each is a disk stat) and
        // files that vanished since indexing are dropped.
        var ordered = found.OrderByDescending(item => item.Score).ThenBy(item => item.Name.Length)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
        var resolved = new SearchHit?[ordered.Length];
        Parallel.For(0, ordered.Length, new ParallelOptions
        {
            CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2)
        }, index =>
        {
            var hit = ordered[index];
            var full = Path.Join(hit.Directory, hit.Name);
            try
            {
                FileSystemInfo info = hit.IsDirectory ? new DirectoryInfo(full) : new FileInfo(full);
                if (!info.Exists && !hit.IsLink) return;
                resolved[index] = new SearchHit(new FsEntry(new FsPath(full), hit.Name, hit.IsDirectory,
                    hit.IsDirectory ? null : ((FileInfo)info).Length, info.LastWriteTimeUtc, hit.IsLink), hit.Score);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
        return resolved.Where(hit => hit is not null).Select(hit => hit!).ToList();
    }

    // Files under a scope, straight from the name index (no disk walk), or null when the index cannot
    // answer yet. Used by content search to know which files to open.
    internal IEnumerable<string>? EnumerateIndexedFiles(FsPath? scope, CancellationToken ct)
    {
        VolumeSession[] targets;
        string? root = null;
        lock (_sync)
        {
            if (scope is not null)
            {
                root = Normalize(scope.Value);
                if (FindSession(root) is not { Complete: true, NamesReady: true } session ||
                    !session.Nodes.TryGetValue(root, out var node) || !node.Scanned) return null;
                targets = [session];
            }
            else
            {
                targets = _sessions.Values.Where(session => session is { Complete: true, NamesReady: true }).ToArray();
                if (targets.Length == 0) return null;
            }
        }
        return Enumerate();

        IEnumerable<string> Enumerate()
        {
            foreach (var session in targets)
            {
                var cursor = (Chunk: 0, Entry: 0);
                var batch = new List<string>(4096);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    batch.Clear();
                    var more = session.Names.NextFiles(ref cursor, root, ContentSearch.WorthReading, batch, 4096);
                    foreach (var path in batch) yield return path;
                    if (!more && batch.Count == 0) break;
                }
            }
        }
    }

    private VolumeSession? FindSession(string path) => _sessions.Values.FirstOrDefault(session => IsWithin(path, session.Root));

    // Unexpected failures are kept for diagnosis (one small file per drive) instead of vanishing.
    private void RecordProblem(VolumeSession session, string phase, Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(_cacheDirectory, "problems.log"),
                $"{DateTimeOffset.Now:O} {session.Root} {phase}: {ex}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    private void Publish()
    {
        // A faulty subscriber must never take down the indexing worker.
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { }
    }

    private static bool SafeName(string name) => name.Length > 0 && name is not "." and not ".." && name.IndexOfAny(['\\', '/', '\0']) < 0;
    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool IsWithin(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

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
        _scanGate.Dispose();
        _shutdown.Dispose();
    }

    // FIFO work list with O(1) de-duplication and lazy removal. HashSet.First()+Remove, used
    // previously, rescans the set's emptied slots from the start every call, which is quadratic
    // on a drive with millions of folders.
    private sealed class PendingSet
    {
        private readonly Queue<string> _queue = new();
        private readonly HashSet<string> _members = new(StringComparer.OrdinalIgnoreCase);
        public int Count => _members.Count;
        public void Add(string path) { if (_members.Add(path)) _queue.Enqueue(path); }
        public bool Remove(string path) => _members.Remove(path);
        public bool TryDequeue(out string path)
        {
            while (_queue.TryDequeue(out var candidate))
                if (_members.Remove(candidate)) { path = candidate; return true; }
            path = string.Empty;
            return false;
        }
    }

    // Coalesces filesystem events per path and bounds memory: a build or a download that touches
    // millions of files during a long scan used to grow an unbounded queue until the process died.
    private sealed class ChangeBuffer
    {
        private const int Limit = 50_000;
        private readonly ConcurrentDictionary<string, FsChange> _items = new(StringComparer.OrdinalIgnoreCase);
        private int _overflow;
        public bool IsEmpty => _items.IsEmpty;

        public void Add(string normalizedPath, FsChange change)
        {
            if (_items.Count >= Limit && !_items.ContainsKey(normalizedPath))
            {
                // Too many distinct paths: stop tracking individually and request a reconcile instead.
                Interlocked.Exchange(ref _overflow, 1);
                return;
            }
            _items.AddOrUpdate(normalizedPath, change, (_, existing) =>
                existing.Kind == FsChangeKind.Renamed && change.Kind != FsChangeKind.Deleted ? existing : change);
        }

        public bool TakeOverflow()
        {
            if (Interlocked.Exchange(ref _overflow, 0) == 0) return false;
            _items.Clear();
            return true;
        }

        public IEnumerable<FsChange> Drain()
        {
            foreach (var key in _items.Keys.ToArray())
                if (_items.TryRemove(key, out var change)) yield return change;
        }
    }

    private sealed class VolumeSession(StorageVolume volume, string root, IVolumeChangeJournal journal, CancellationToken shutdown)
    {
        public StorageVolume Volume = volume;
        public readonly string Root = root;
        public readonly IVolumeChangeJournal Journal = journal;
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        public readonly Dictionary<string, DirectoryNode> Nodes = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<ulong, string> Ids = new();
        public readonly PendingSet Pending = new();
        public readonly ChangeBuffer Changes = new();
        public FileSystemWatcher? Watcher;
        public Task? Worker, Predecessor;
        public JournalCursor? Cursor, PendingCursor, SavedCursor;
        public volatile bool Paused, CheckRequested, RecoveryRequired;
        public bool Complete, WatcherUnavailable;
        public StorageIndexState State = StorageIndexState.Scanning;
        public string Status = "Loading saved storage index";
        public DateTimeOffset? UpdatedAt;
        public DateTimeOffset LastSave, LastReconcile;
        public TimeSpan SaveInterval = TimeSpan.FromSeconds(15);
        // File-name search index (see FileNameIndex). NamesReady means every folder has been listed.
        public FileNameIndex Names = new();
        public string? NamesStamp;
        public long SavedNamesVersion = -1;
        public volatile bool NamesReady;
        public bool NamesStale;
    }

    public sealed class DirectoryNode
    {
        public string Path { get; set; } = string.Empty;
        public ulong Id { get; set; }
        public long[] Direct { get; set; } = new long[StorageCategories.Count];
        public long DirectFiles { get; set; }
        public int DirectSkipped { get; set; }
        public bool Scanned { get; set; }
        // Slot in the volume's file-name index (-1 = none yet).
        public int Slot { get; set; } = -1;
        // Child/parent links replace per-node hash sets of full path strings (far less memory on
        // drives with millions of folders, and subtree moves/removals no longer scan every node).
        [JsonIgnore] public List<DirectoryNode>? Children { get; set; }
        [JsonIgnore] public DirectoryNode? Parent { get; set; }
        [JsonIgnore] public long[] Total { get; set; } = new long[StorageCategories.Count];
        [JsonIgnore] public long Files { get; set; }
        [JsonIgnore] public int Skipped { get; set; }
    }
    public sealed record VolumeCache(int Version, string Root, bool Complete, JournalCursor? Cursor,
        DateTimeOffset? UpdatedAt, DirectoryNode[] Nodes, string? NamesStamp = null);
}
