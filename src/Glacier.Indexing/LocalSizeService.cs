using System.Collections.Concurrent;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

public sealed class LocalSizeService : ISizeService
{
    private readonly ConcurrentDictionary<string, CacheEntry> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public async ValueTask<SizeInfo> GetSizeAsync(FsPath path, SizeMode mode, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path.Value);
        if (_cache.TryGetValue(fullPath, out var cached) &&
            DateTimeOffset.UtcNow - cached.CreatedAt < TimeSpan.FromSeconds(10))
        {
            return cached.Value;
        }

        var value = await Task.Run(() => Measure(fullPath, mode, ct), ct);
        _cache[fullPath] = new CacheEntry(value, DateTimeOffset.UtcNow);
        return value;
    }

    public IObservable<SizeUpdate> Watch(FsPath path) => new EmptyObservable<SizeUpdate>();

    public async Task<IReadOnlyList<DiskNode>> GetTreeAsync(FsPath root, int depth, int topN)
    {
        var fullPath = Path.GetFullPath(root.Value);
        return await Task.Run<IReadOnlyList<DiskNode>>(() =>
        {
            if (!Directory.Exists(fullPath))
                return [];
            var nodes = new List<DiskNode>();
            foreach (var path in SafeEnumerateDirectories(fullPath))
            {
                var size = Measure(path, SizeMode.Logical);
                IReadOnlyList<DiskNode> children = depth > 1
                    ? GetTreeAsync(new FsPath(path), depth - 1, topN).GetAwaiter().GetResult()
                    : [];
                nodes.Add(new DiskNode(new FsPath(path), Path.GetFileName(path), size, children));
            }
            return nodes.OrderByDescending(node => node.Size.Bytes).Take(Math.Max(1, topN)).ToArray();
        });
    }

    private static SizeInfo Measure(string path, SizeMode mode, CancellationToken ct = default)
    {
        if (File.Exists(path))
        {
            try
            {
                var length = new FileInfo(path).Length;
                return new SizeInfo(length, 1, 0, SizeState.Complete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SizeInfo(0, 0, 0, SizeState.Unavailable);
            }
        }

        if (!Directory.Exists(path))
            return new SizeInfo(0, 0, 0, SizeState.Unavailable);

        long bytes = 0;
        long files = 0;
        long directories = 0;
        var partial = false;
        var pending = new Stack<string>();
        pending.Push(path);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                partial = true;
                continue;
            }

            using var enumerator = entries.GetEnumerator();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string entry;
                try
                {
                    if (!enumerator.MoveNext())
                        break;
                    entry = enumerator.Current;
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        directories++;
                        pending.Push(entry);
                    }
                    else
                    {
                        files++;
                        bytes += new FileInfo(entry).Length;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    partial = true;
                    // An enumeration failure can leave its enumerator unusable.
                    break;
                }
            }
        }

        _ = mode;
        return new SizeInfo(bytes, files, directories, partial ? SizeState.Partial : SizeState.Complete);
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private sealed record CacheEntry(SizeInfo Value, DateTimeOffset CreatedAt);

    private sealed class EmptyObservable<T> : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            return EmptyDisposable.Instance;
        }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static EmptyDisposable Instance { get; } = new();
        public void Dispose() { }
    }
}
