using System.Runtime.CompilerServices;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Shell;

public sealed class LocalFileSystemProvider : IFileSystemProvider
{
    public async IAsyncEnumerable<FsEntry> EnumerateAsync(
        FsPath path,
        EnumerateOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var directory = NormalizeDirectory(path);
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        var count = 0;
        using var enumerator = entries.GetEnumerator();
        while (true)
        {
            string current;
            try
            {
                if (!enumerator.MoveNext())
                    break;
                current = enumerator.Current;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            ct.ThrowIfCancellationRequested();
            FsEntry? entry;
            try
            {
                entry = CreateEntry(current, options.IncludeHidden);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entry = null;
            }

            if (entry is not null)
                yield return entry;

            count++;
            if (count % Math.Max(1, options.BatchSize) == 0)
                await Task.Yield();
        }
    }

    public IObservable<FsChange> Watch(FsPath path) =>
        new DirectoryChangeObservable(NormalizeDirectory(path));

    public Task<FsEntry?> GetAsync(FsPath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            try
            {
                return CreateEntry(Path.GetFullPath(path.Value), includeHidden: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }, ct);
    }

    private static string NormalizeDirectory(FsPath path)
    {
        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Value));
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException(fullPath);
        return fullPath;
    }

    private static FsEntry? CreateEntry(string path, bool includeHidden)
    {
        var attributes = File.GetAttributes(path);
        if (!includeHidden && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            return null;

        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
        var info = isDirectory ? new DirectoryInfo(path) as FileSystemInfo : new FileInfo(path);
        long? size = isDirectory ? null : ((FileInfo)info).Length;
        return new FsEntry(
            new FsPath(info.FullName),
            info.Name,
            isDirectory,
            size,
            info.LastWriteTimeUtc,
            isLink);
    }

    private sealed class DirectoryChangeObservable(string path) : IObservable<FsChange>
    {
        public IDisposable Subscribe(IObserver<FsChange> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = false
            };

            FileSystemEventHandler onCreated = (_, e) =>
                observer.OnNext(new FsChange(FsChangeKind.Created, new FsPath(e.FullPath)));
            FileSystemEventHandler onChanged = (_, e) =>
                observer.OnNext(new FsChange(FsChangeKind.Changed, new FsPath(e.FullPath)));
            FileSystemEventHandler onDeleted = (_, e) =>
                observer.OnNext(new FsChange(FsChangeKind.Deleted, new FsPath(e.FullPath)));
            RenamedEventHandler onRenamed = (_, e) =>
                observer.OnNext(new FsChange(
                    FsChangeKind.Renamed,
                    new FsPath(e.FullPath),
                    new FsPath(e.OldFullPath)));
            ErrorEventHandler onError = (_, _) =>
                observer.OnNext(new FsChange(FsChangeKind.RescanRequired, new FsPath(path)));

            watcher.Created += onCreated;
            watcher.Changed += onChanged;
            watcher.Deleted += onDeleted;
            watcher.Renamed += onRenamed;
            watcher.Error += onError;
            watcher.EnableRaisingEvents = true;

            return new WatchSubscription(watcher);
        }
    }

    private sealed class WatchSubscription(FileSystemWatcher watcher) : IDisposable
    {
        public void Dispose() => watcher.Dispose();
    }
}
