using System.Runtime.CompilerServices;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

public sealed class LocalSearchService : ISearchService
{
    public async IAsyncEnumerable<SearchHit> QueryAsync(
        SearchQuery query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.Text))
            yield break;

        var scope = Path.GetFullPath(query.Scope?.Value ??
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var hits = await Task.Run(() => Search(scope, query.Text.Trim(), query.Limit, ct), ct);
        foreach (var hit in hits)
        {
            ct.ThrowIfCancellationRequested();
            yield return hit;
        }
    }

    private static IReadOnlyList<SearchHit> Search(string scope, string text, int limit, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        var pending = new Stack<string>();
        if (Directory.Exists(scope))
            pending.Push(scope);

        while (pending.Count > 0 && hits.Count < Math.Max(1, limit))
        {
            ct.ThrowIfCancellationRequested();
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
            while (hits.Count < Math.Max(1, limit))
            {
                ct.ThrowIfCancellationRequested();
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

                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
                if (isDirectory && !isLink)
                    pending.Push(path);

                var name = Path.GetFileName(path);
                var rank = Rank(name, text);
                if (rank <= 0)
                    continue;

                try
                {
                    var info = isDirectory ? new DirectoryInfo(path) as FileSystemInfo : new FileInfo(path);
                    hits.Add(new SearchHit(
                        new FsEntry(
                            new FsPath(path),
                            name,
                            isDirectory,
                            isDirectory ? null : ((FileInfo)info).Length,
                            info.LastWriteTimeUtc,
                            isLink),
                        rank));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Item disappeared while searching.
                }
            }
        }

        return hits.OrderByDescending(hit => hit.Rank)
            .ThenBy(hit => hit.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    private static double Rank(string name, string query)
    {
        if (name.Equals(query, StringComparison.OrdinalIgnoreCase))
            return 100;
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 75;
        var index = name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
            return 50 - Math.Min(25, index);

        var queryIndex = 0;
        foreach (var character in name)
        {
            if (queryIndex < query.Length &&
                char.ToUpperInvariant(character) == char.ToUpperInvariant(query[queryIndex]))
                queryIndex++;
        }
        return queryIndex == query.Length ? 20 : 0;
    }
}
