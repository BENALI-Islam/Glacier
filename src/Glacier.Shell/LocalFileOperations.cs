using System.Diagnostics;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Microsoft.VisualBasic.FileIO;

namespace Glacier.Shell;

public sealed class LocalFileOperations : IFileOperations
{
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Stack<Func<CancellationToken, Task>> _undo = new();

    public Task<OpResult> CopyAsync(
        IEnumerable<FsPath> src,
        FsPath dst,
        ConflictPolicy policy,
        IProgress<OpProgress> progress,
        CancellationToken ct = default) =>
        ExecuteAsync(src, dst, policy, progress, move: false, ct);

    public Task<OpResult> MoveAsync(
        IEnumerable<FsPath> src,
        FsPath dst,
        ConflictPolicy policy,
        IProgress<OpProgress> progress,
        CancellationToken ct = default) =>
        ExecuteAsync(src, dst, policy, progress, move: true, ct);

    public async Task<OpResult> TrashAsync(
        IEnumerable<FsPath> src,
        IProgress<OpProgress> progress,
        CancellationToken ct = default)
    {
        var paths = src.Select(item => Path.GetFullPath(item.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var errors = new List<string>();
        var trashed = new List<string>();
        var startedAt = DateTime.UtcNow;
        await _operationGate.WaitAsync(ct);
        try
        {
            progress.Report(new OpProgress(0, paths.Length, null, Phase: "Preparing to move to Trash"));
            for (var index = 0; index < paths.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var path = paths[index];
                progress.Report(new OpProgress(index, paths.Length, new FsPath(path), Phase: "Moving to Trash"));
                try
                {
                    await Task.Run(() =>
                    {
                        if (Directory.Exists(path))
                        {
                            FileSystem.DeleteDirectory(
                                path,
                                UIOption.OnlyErrorDialogs,
                                RecycleOption.SendToRecycleBin,
                                UICancelOption.ThrowException);
                        }
                        else if (File.Exists(path))
                        {
                            FileSystem.DeleteFile(
                                path,
                                UIOption.OnlyErrorDialogs,
                                RecycleOption.SendToRecycleBin,
                                UICancelOption.ThrowException);
                        }
                    }, ct);
                    if (!Directory.Exists(path) && !File.Exists(path)) trashed.Add(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    if (ex is OperationCanceledException)
                        return new OpResult(false, true, errors);
                    errors.Add(Describe(path, ex));
                }
            }

            // Undo puts the items back from the Recycle Bin (only those that really left their folder).
            if (trashed.Count > 0)
                _undo.Push(_ => RecycleBin.RestoreAsync(trashed.ToArray(), startedAt));
            progress.Report(new OpProgress(paths.Length, paths.Length, null));
            return new OpResult(errors.Count == 0, false, errors);
        }
        catch (OperationCanceledException) { return new OpResult(false, true, errors); }
        finally
        {
            _operationGate.Release();
        }
    }

    // Plain-language reasons instead of raw exception text. The wording is also how the app recognises
    // "you are not allowed to do this" (shown as a calm notice) versus a genuine failure.
    public const string ProtectedMarker = "protected by Windows";
    public const string InUseMarker = "in use by another program";

    public static string Describe(string path, Exception ex)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (string.IsNullOrEmpty(name)) name = path;
        return ex switch
        {
            UnauthorizedAccessException => $"\u201C{name}\u201D is {ProtectedMarker} or needs administrator permission, so it can\u2019t be moved to the Trash.",
            IOException when ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) =>
                $"\u201C{name}\u201D is {InUseMarker}. Close it and try again.",
            _ => $"{name}: {ex.Message}"
        };
    }

    public async Task<OpResult> RenameAsync(FsPath path, string newName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newName) ||
            newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return Failure("The new name is not valid.");
        }

        var source = Path.GetFullPath(path.Value);
        var parent = Path.GetDirectoryName(source);
        if (parent is null)
            return Failure("The item has no parent folder.");
        var destination = Path.Combine(parent, newName.Trim());
        if (Exists(destination))
            return Failure($"An item named '{newName}' already exists.");

        await _operationGate.WaitAsync(ct);
        try
        {
            await Task.Run(() => MoveSingle(source, destination), ct);
            _undo.Push(token => Task.Run(() => MoveSingle(destination, source), token));
            return Success();
        }
        catch (OperationCanceledException)
        {
            return new OpResult(false, true, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex.Message);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<OpResult> NewFolderAsync(FsPath parent, CancellationToken ct = default)
    {
        var directory = Path.GetFullPath(parent.Value);
        if (!Directory.Exists(directory))
            return Failure("The parent folder does not exist.");
        var created = GetUniquePath(Path.Combine(directory, "New Folder"));

        await _operationGate.WaitAsync(ct);
        try
        {
            await Task.Run(() => Directory.CreateDirectory(created), ct);
            _undo.Push(token => Task.Run(() =>
            {
                if (Directory.Exists(created) && !Directory.EnumerateFileSystemEntries(created).Any())
                    Directory.Delete(created);
            }, token));
            return Success();
        }
        catch (OperationCanceledException)
        {
            return new OpResult(false, true, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex.Message);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task UndoLastAsync(CancellationToken ct = default)
    {
        await _operationGate.WaitAsync(ct);
        try
        {
            if (!_undo.TryPeek(out var action))
                return;
            await action(ct);
            _undo.Pop();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<OpResult> ExecuteAsync(
        IEnumerable<FsPath> sourcePaths,
        FsPath destinationFolder,
        ConflictPolicy policy,
        IProgress<OpProgress> progress,
        bool move,
        CancellationToken ct)
    {
        var sources = sourcePaths.Select(item => Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Value)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Search results can contain both a folder and its descendants. Transfer each tree once.
        var selectedPaths = sources.ToHashSet(StringComparer.OrdinalIgnoreCase);
        sources = sources.Where(source =>
        {
            for (var parent = Path.GetDirectoryName(source); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (selectedPaths.Contains(parent) && Directory.Exists(parent))
                    return false;
            }
            return true;
        }).ToArray();
        var destination = Path.GetFullPath(destinationFolder.Value);
        if (!Directory.Exists(destination))
            return Failure("The destination folder does not exist.");

        var errors = new List<string>();
        var completed = new List<(string Source, string Destination)>();
        await _operationGate.WaitAsync(ct);
        try
        {
            progress.Report(new OpProgress(0, sources.Length, null, Phase: "Preparing"));
            var sizes = await Task.Run(() => sources.ToDictionary(source => source,
                source => Path.GetDirectoryName(source) is null ? 0 : MeasureTransfer(source, ct), StringComparer.OrdinalIgnoreCase), ct);
            var transfer = new TransferProgress(progress, sources.Length, sizes.Values.Sum(), move);
            for (var index = 0; index < sources.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var source = sources[index];
                transfer.Index = index;
                transfer.Current = source;
                transfer.Report(force: true);
                try
                {
                    if (!Exists(source))
                    {
                        errors.Add($"{source}: item no longer exists.");
                        continue;
                    }
                    if (Path.GetDirectoryName(source) is null)
                        throw new IOException("A drive root cannot be copied or moved. Select its contents instead.");

                    var target = Path.Combine(destination, Path.GetFileName(source));
                    var physicalSource = ResolvePhysicalPath(source);
                    var physicalDestination = ResolvePhysicalPath(destination);
                    if (Directory.Exists(source) && IsWithin(physicalDestination, physicalSource))
                        throw new IOException("A folder cannot be copied or moved into itself or one of its subfolders.");
                    if (policy == ConflictPolicy.Replace && Directory.Exists(target) &&
                        IsWithin(physicalSource, ResolvePhysicalPath(target)))
                        throw new IOException("A transfer cannot replace a folder that contains its source.");
                    if (PathsEqual(physicalSource, ResolvePhysicalPath(target)))
                    {
                        // Dropping a cut item back into its own folder is a no-op, not a rename.
                        if (move || policy == ConflictPolicy.Skip)
                            continue;
                        if (policy != ConflictPolicy.KeepBoth)
                            throw new IOException("An item cannot replace itself.");
                    }
                    RejectLink(source);
                    target = ResolveConflict(target, policy);
                    if (target.Length == 0)
                        continue;

                    await Task.Run(() => TransferSingleAsync(source, target, move, sizes[source], transfer, ct), ct);
                    completed.Add((source, target));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{source}: {ex.Message}");
                }
            }

            progress.Report(new OpProgress(sources.Length, sources.Length, null,
                transfer.Bytes, transfer.TotalBytes, "Complete", transfer.ElapsedSeconds));
            return new OpResult(errors.Count == 0, false, errors);
        }
        catch (OperationCanceledException)
        {
            return new OpResult(false, true, errors);
        }
        finally
        {
            // Keep completed work undoable even if a later item was cancelled.
            if (completed.Count > 0)
            {
                _undo.Push(async token =>
                {
                    while (completed.Count > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = completed[^1];
                        if (move)
                            await Task.Run(() => MoveSingle(item.Destination, item.Source), token);
                        else
                            await Task.Run(() => DeletePermanent(item.Destination), token);
                        completed.RemoveAt(completed.Count - 1);
                    }
                });
            }
            _operationGate.Release();
        }
    }

    private static string ResolveConflict(string destination, ConflictPolicy policy)
    {
        if (!Exists(destination))
            return destination;
        return policy switch
        {
            ConflictPolicy.Skip => string.Empty,
            ConflictPolicy.Replace => DeleteAndReturn(destination),
            ConflictPolicy.KeepBoth => GetUniquePath(destination),
            _ => throw new IOException($"An item named '{Path.GetFileName(destination)}' already exists.")
        };
    }

    private static string DeleteAndReturn(string path)
    {
        DeletePermanent(path);
        return path;
    }

    private static long MeasureTransfer(string path, CancellationToken ct)
    {
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                RejectLink(current);
                if (Directory.Exists(current))
                    foreach (var child in Directory.EnumerateFileSystemEntries(current)) pending.Push(child);
                else if (File.Exists(current)) bytes += new FileInfo(current).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return bytes;
    }

    private static async Task TransferSingleAsync(string source, string destination, bool move,
        long measuredBytes, TransferProgress progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (move && string.Equals(Path.GetPathRoot(ResolvePhysicalPath(source)),
                Path.GetPathRoot(ResolvePhysicalPath(destination)), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.Exists(source)) Directory.Move(source, destination);
                else File.Move(source, destination);
                progress.Bytes += measuredBytes;
                progress.Report(force: true);
                return;
            }
            catch (IOException) when (!Exists(destination)) { }
        }
        var created = false;
        var copied = false;
        var ownedPath = destination;
        try
        {
            if (Directory.Exists(source))
            {
                ownedPath = Path.Combine(Path.GetDirectoryName(destination)!, ".glacier-transfer-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(ownedPath);
                created = true;
                File.SetAttributes(ownedPath, FileAttributes.Directory | FileAttributes.Hidden);
                var pending = new Stack<(string Source, string Destination)>();
                pending.Push((source, ownedPath));
                while (pending.TryPop(out var folder))
                {
                    ct.ThrowIfCancellationRequested();
                    RejectLink(folder.Source);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(folder.Source))
                    {
                        ct.ThrowIfCancellationRequested();
                        RejectLink(entry);
                        var target = Path.Combine(folder.Destination, Path.GetFileName(entry));
                        if (Directory.Exists(entry))
                        {
                            Directory.CreateDirectory(target);
                            pending.Push((entry, target));
                        }
                        else await CopyFileWithProgressAsync(entry, target, progress, ct).ConfigureAwait(false);
                    }
                }
                ct.ThrowIfCancellationRequested();
                File.SetAttributes(ownedPath, File.GetAttributes(source) & ~FileAttributes.ReparsePoint);
                Directory.Move(ownedPath, destination);
                ownedPath = destination;
            }
            else
            {
                // CreateNew below owns the destination; never delete a pre-existing item on failure.
                await CopyFileWithProgressAsync(source, destination, progress, ct).ConfigureAwait(false);
                created = true;
            }
            ct.ThrowIfCancellationRequested();
            copied = true;
            if (move) DeletePermanent(source);
        }
        catch
        {
            // A failed cross-volume move must keep its source. Once copying finished,
            // retain the complete destination if deleting the source encounters an error.
            if (created && !copied) DeleteCreatedTransfer(ownedPath);
            throw;
        }
    }

    private static async Task CopyFileWithProgressAsync(string source, string destination,
        TransferProgress progress, CancellationToken ct)
    {
        RejectLink(source);
        var created = false;
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                var buffer = new byte[1024 * 1024];
                progress.Current = source;
                int count;
                while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    progress.Bytes += count;
                    progress.TotalBytes = Math.Max(progress.TotalBytes, progress.Bytes);
                    progress.Report();
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            File.SetCreationTimeUtc(destination, File.GetCreationTimeUtc(source));
            File.SetAttributes(destination, File.GetAttributes(source) & ~FileAttributes.ReparsePoint);
            progress.Report();
        }
        catch
        {
            if (created) DeleteCreatedTransfer(destination);
            throw;
        }
    }

    private static void DeleteCreatedTransfer(string path)
    {
        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", System.IO.SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(path, true);
        }
        else if (File.Exists(path))
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
    }

    private sealed class TransferProgress(IProgress<OpProgress> sink, int total, long totalBytes, bool move)
    {
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        public double ElapsedSeconds => _elapsed.Elapsed.TotalSeconds;
        private long _lastReport;
        private bool _reportedBytes;
        public int Index;
        public string? Current;
        public long Bytes;
        public long TotalBytes = totalBytes;
        public void Report(bool force = false)
        {
            if (!force && (_reportedBytes || Bytes == 0) && Environment.TickCount64 - _lastReport < 80) return;
            if (Bytes > 0) _reportedBytes = true;
            _lastReport = Environment.TickCount64;
            sink.Report(new OpProgress(Index, total, Current is null ? null : new FsPath(Current),
                Bytes, TotalBytes, move ? "Moving" : "Copying", ElapsedSeconds));
        }
    }

    private static void CopySingle(string source, string destination, CancellationToken ct)
    {
        if (Directory.Exists(source))
        {
            CopyDirectory(source, destination, ct);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: false);
    }

    private static void CopyDirectory(string source, string destination, CancellationToken ct = default)
    {
        RejectLink(source);
        Directory.CreateDirectory(destination);
        var pending = new Stack<(string Source, string Destination)>();
        pending.Push((source, destination));
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current.Source))
            {
                ct.ThrowIfCancellationRequested();
                RejectLink(entry);
                var target = Path.Combine(current.Destination, Path.GetFileName(entry));
                if (Directory.Exists(entry))
                {
                    Directory.CreateDirectory(target);
                    pending.Push((entry, target));
                }
                else
                    File.Copy(entry, target, overwrite: false);
            }
        }
    }

    private static void RejectLink(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.LinkTarget is not null)
            throw new IOException($"Transferring symbolic links or junctions is not supported: {path}");
    }

    private static string ResolvePhysicalPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var resolved = root;
        foreach (var component in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, component);
            FileSystemInfo info = Directory.Exists(resolved) ? new DirectoryInfo(resolved) : new FileInfo(resolved);
            if (info.LinkTarget is not null)
                resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    ?? throw new IOException($"Cannot resolve the link: {resolved}");
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static bool PathsEqual(string first, string second) => string.Equals(
        Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second), StringComparison.OrdinalIgnoreCase);

    private static bool IsWithin(string path, string parent) => PathsEqual(path, parent) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static void MoveSingle(string source, string destination)
    {
        if (Exists(destination))
            throw new IOException($"An item named '{Path.GetFileName(destination)}' already exists.");
        if (Directory.Exists(source))
        {
            try
            {
                Directory.Move(source, destination);
            }
            catch (IOException)
            {
                CopyDirectory(source, destination);
                Directory.Delete(source, recursive: true);
            }
            return;
        }

        try
        {
            File.Move(source, destination);
        }
        catch (IOException)
        {
            File.Copy(source, destination, overwrite: false);
            File.Delete(source);
        }
    }

    private static void DeletePermanent(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static string GetUniquePath(string path)
    {
        if (!Exists(path))
            return path;
        var directory = Path.GetDirectoryName(path)!;
        var extension = Path.GetExtension(path);
        var name = Path.GetFileNameWithoutExtension(path);
        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{name} {index}{extension}");
            if (!Exists(candidate))
                return candidate;
        }
        throw new IOException("Could not create a unique item name.");
    }

    private static OpResult Success() => new(true, false, []);
    private static OpResult Failure(string error) => new(false, false, [error]);
}
