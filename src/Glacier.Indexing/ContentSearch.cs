using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Glacier.Core.Models;

namespace Glacier.Indexing;

// "content:invoice 2024" searches inside text files. The file list comes from the name index (or a
// live walk before it exists); files are read in parallel at background priority, binary and huge
// files are skipped, and every term must occur somewhere in the file (case-insensitive).
internal static class ContentSearch
{
    public const string Prefix = "content:";
    private const long MaximumFileBytes = 32L << 20;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".pdb", ".obj", ".lib", ".bin", ".dat", ".iso", ".img", ".vhd", ".vhdx", ".wim", ".msi", ".cab",
        ".zip", ".7z", ".rar", ".gz", ".tar", ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".ico",
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".wma", ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v",
        ".pdf", ".doc", ".xls", ".ppt", ".docx", ".xlsx", ".pptx", ".ttf", ".otf", ".woff", ".woff2", ".db", ".sqlite", ".lock", ".pak"
    };

    public static bool IsContentQuery(string? text, out ParsedQuery? parsed)
    {
        parsed = null;
        var trimmed = text?.TrimStart();
        if (trimmed is null || !trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        parsed = ParsedQuery.Parse(trimmed[Prefix.Length..]);
        return true;
    }

    public static bool WorthReading(string name) => !BinaryExtensions.Contains(Path.GetExtension(name));

    public static async IAsyncEnumerable<SearchHit> SearchAsync(IEnumerable<string> files, ParsedQuery query, int limit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var terms = query.ContentTerms.Select(term => term.Replace("*", string.Empty).Replace("?", string.Empty))
            .Where(term => term.Length > 0).ToArray();
        if (terms.Length == 0) yield break;
        limit = Math.Max(1, limit);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Unbounded is safe: at most `limit` hits are ever written, and a confirmed hit is never dropped by a racing cancel.
        var channel = Channel.CreateUnbounded<SearchHit>(new UnboundedChannelOptions { SingleReader = true });
        var found = 0;
        var producer = Task.Run(() =>
        {
            try
            {
                Parallel.ForEach(files, new ParallelOptions
                {
                    CancellationToken = stop.Token, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2)
                }, path =>
                {
                    using var background = BackgroundMode.Enter();
                    if (query.PathTerms.Length > 0 && !query.PathTerms.All(term => path.Contains(term, StringComparison.OrdinalIgnoreCase))) return;
                    if (!Contains(path, terms, stop.Token) || Interlocked.Increment(ref found) > limit) return;
                    var info = new FileInfo(path);
                    channel.Writer.TryWrite(new SearchHit(new FsEntry(new FsPath(path), info.Name, false, info.Length,
                        info.LastWriteTimeUtc), 50));
                    if (Volatile.Read(ref found) >= limit) stop.Cancel();
                });
            }
            catch (OperationCanceledException) { }
            finally { channel.Writer.TryComplete(); }
        }, CancellationToken.None);

        try
        {
            await foreach (var hit in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return hit;
        }
        finally
        {
            stop.Cancel();
            await producer.ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    // True when every term occurs in the file's text.
    internal static bool Contains(string path, string[] terms, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaximumFileBytes || !WorthReading(info.Name)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                FileOptions.SequentialScan);
            var bytes = new byte[64 * 1024];
            var read = stream.Read(bytes, 0, bytes.Length);
            if (read == 0) return false;
            Encoding encoding;
            var skip = 0;
            if (read >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { encoding = Encoding.Unicode; skip = 2; }
            else if (read >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { encoding = Encoding.BigEndianUnicode; skip = 2; }
            else if (read >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { encoding = Encoding.UTF8; skip = 3; }
            else
            {
                if (bytes.AsSpan(0, read).Contains((byte)0)) return false; // binary
                encoding = Encoding.UTF8;
            }

            var decoder = encoding.GetDecoder();
            var matched = new bool[terms.Length];
            var remaining = terms.Length;
            var overlap = terms.Max(term => term.Length) - 1;
            var chars = new char[bytes.Length + overlap + 4];
            var carry = 0;
            var offset = skip;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var decoded = decoder.GetChars(bytes, offset, read - offset, chars, carry);
                Span<char> window = chars.AsSpan(0, carry + decoded);
                for (var index = 0; index < terms.Length; index++)
                    if (!matched[index] && ((ReadOnlySpan<char>)window).IndexOf(terms[index], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matched[index] = true;
                        if (--remaining == 0) return true;
                    }
                carry = Math.Min(overlap, window.Length);
                window[^carry..].CopyTo(chars);
                read = stream.Read(bytes, 0, bytes.Length);
                if (read == 0) return false;
                offset = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }
}
