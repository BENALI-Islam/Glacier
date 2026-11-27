using System.Collections.Concurrent;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

public sealed class LocalSizeService : ISizeService
{
    private const int MaximumCacheEntries = 256;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public async ValueTask<SizeInfo> GetSizeAsync(FsPath path, SizeMode mode, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path.Value);
        if (_cache.TryGetValue(fullPath, out var cached) &&
            DateTimeOffset.UtcNow - cached.CreatedAt < CacheLifetime)
        {
            return cached.Value;
        }

        var value = await Task.Run(() => Measure(fullPath, mode, ct), ct).ConfigureAwait(false);
        Remember(fullPath, value);
        return value;
    }

    // The cache used to grow without limit for the lifetime of the app.
    private void Remember(string path, SizeInfo value)
    {
        if (_cache.Count >= MaximumCacheEntries)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (key, entry) in _cache)
                if (now - entry.CreatedAt >= CacheLifetime) _cache.TryRemove(key, out _);
            if (_cache.Count >= MaximumCacheEntries) _cache.Clear();
        }
        _cache[path] = new CacheEntry(value, DateTimeOffset.UtcNow);
    }

    public IObservable<SizeUpdate> Watch(FsPath path) => new EmptyObservable<SizeUpdate>();

    public Task<IReadOnlyList<DiskNode>> GetTreeAsync(FsPath root, int depth, int topN)
    {
        var fullPath = Path.GetFullPath(root.Value);
        return Task.Run<IReadOnlyList<DiskNode>>(() =>
        {
            using var background = BackgroundMode.Enter();
            return Directory.Exists(fullPath) ? BuildTree(fullPath, depth, Math.Max(1, topN)) : [];
        });
    }

    private static IReadOnlyList<DiskNode> BuildTree(string path, int depth, int topN)
    {
        var nodes = new List<(string Path, SizeInfo Size)>();
        var tally = DirectoryTally.Read(path);
        foreach (var child in tally.Directories ?? [])
            nodes.Add((child, Measure(child, SizeMode.Logical)));
        return nodes.OrderByDescending(node => node.Size.Bytes).Take(topN)
            .Select(node => new DiskNode(new FsPath(node.Path), Path.GetFileName(node.Path), node.Size,
                depth > 1 ? BuildTree(node.Path, depth - 1, topN) : []))
            .ToArray();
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

        // Iterative walk (no recursion limit on deep trees) over the shared allocation-light reader.
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            var tally = DirectoryTally.Read(current, ct);
            if (tally.Errors > 0 || tally.Missing) partial = true;
            bytes += tally.DirectBytes;
            files += tally.Files;
            if (tally.Directories is not { } children) continue;
            directories += children.Count;
            foreach (var child in children) pending.Push(child);
        }

        _ = mode;
        return new SizeInfo(bytes, files, directories, partial ? SizeState.Partial : SizeState.Complete);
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
