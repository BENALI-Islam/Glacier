using System.Runtime.InteropServices;

namespace Glacier.Indexing;

// A parsed search string. Space separates terms (all must match); "quoted phrases" keep spaces;
// a term containing a path separator matches the full path; * and ? are wildcards that must
// match the whole file name (for example *.pdf).
internal sealed class ParsedQuery
{
    public string[] Terms { get; }
    public string[] PathTerms { get; }
    // The words the user typed as plain terms (without the name part of any path term): what content search reads.
    public string[] ContentTerms { get; }
    // A term such as installer\Glacier-Setup is split at its last separator: "Glacier-Setup" becomes an ordinary
    // name term (so it can drive the vectorised scan) and "installer" must end the file's directory path.
    // A term ending in a separator (Users\islam\) means "anything inside such a folder".
    public string[] PathPrefixes { get; }
    public bool[] PrefixIsContainer { get; }
    // Literal substring used to drive the vectorised scan (the most selective one). Empty = scan all.
    public string Drive { get; }

    private ParsedQuery(string[] terms, string[] contentTerms, string[] pathTerms, string[] prefixes, bool[] containers, string drive)
    {
        Terms = terms;
        ContentTerms = contentTerms;
        PathTerms = pathTerms;
        PathPrefixes = prefixes;
        PrefixIsContainer = containers;
        Drive = drive;
    }

    public static ParsedQuery? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var names = new List<string>();
        var paths = new List<string>();
        var contentTerms = new List<string>();
        var prefixes = new List<string>();
        var containers = new List<bool>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        void Flush()
        {
            if (current.Length == 0) return;
            var token = current.ToString().Replace('/', '\\');
            current.Clear();
            if (!token.Contains('\\')) { names.Add(token); contentTerms.Add(token); return; }
            paths.Add(token);
            var separator = token.LastIndexOf('\\');
            var prefix = token[..separator].Trim('\\');
            var tail = token[(separator + 1)..];
            if (prefix.Length > 0) { prefixes.Add(prefix); containers.Add(tail.Length == 0); }
            if (tail.Length > 0) names.Add(tail);
        }
        foreach (var character in text)
        {
            if (character == '"') { quoted = !quoted; continue; }
            if (character == '\0') continue;
            if (char.IsWhiteSpace(character) && !quoted) { Flush(); continue; }
            current.Append(character);
        }
        Flush();
        if (names.Count == 0 && paths.Count == 0) return null;

        var drive = string.Empty;
        foreach (var term in names)
            foreach (var run in term.Split(['*', '?'], StringSplitOptions.RemoveEmptyEntries))
                if (run.Length > drive.Length) drive = run;
        return new ParsedQuery(names.ToArray(), contentTerms.ToArray(), paths.ToArray(), prefixes.ToArray(), containers.ToArray(), drive);
    }

    // Returns a rank (higher is better) or -1 when the name does not satisfy every term.
    public double Score(ReadOnlySpan<char> name)
    {
        if (Terms.Length == 0) return 30;
        double total = 0;
        foreach (var term in Terms)
        {
            if (term.AsSpan().IndexOfAny('*', '?') >= 0)
            {
                if (!WildcardMatch(name, term)) return -1;
                total += 40;
                continue;
            }
            var index = name.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return -1;
            total += index == 0 ? (name.Length == term.Length ? 100 : 75) : 50 - Math.Min(25, index);
        }
        return total / Terms.Length;
    }

    // True when the directory satisfies every path prefix (evaluated once per folder, not once per file).
    public bool DirectoryMatches(string directory)
    {
        if (PathPrefixes.Length == 0) return true;
        var trimmed = directory.TrimEnd('\\');
        for (var index = 0; index < PathPrefixes.Length; index++)
        {
            var prefix = PathPrefixes[index];
            var ok = PrefixIsContainer[index]
                ? directory.Contains(prefix, StringComparison.OrdinalIgnoreCase)
                : trimmed.EndsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (!ok) return false;
        }
        return true;
    }

    public bool PathMatches(string directory, ReadOnlySpan<char> name) => DirectoryMatches(directory);

    public static bool WildcardMatch(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' ||
                char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t]))) { t++; p++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

internal readonly record struct NameHit(string Directory, string Name, bool IsDirectory, bool IsLink, double Score);

// Everything-style in-memory file name index for one volume.
//
// Names live back to back in large char chunks, each terminated by '\0', so a query is one
// vectorised, case-insensitive substring scan over contiguous memory (parallel across ranges)
// instead of a filesystem walk. A match position maps back to its entry by binary search. Per file
// the cost is two ints plus the name itself, and size/date are read only for the few results shown.
// Directories own "slots"; rescanning a directory tombstones its old entries and appends new ones,
// and chunks are compacted once they are mostly tombstones.
internal sealed class FileNameIndex
{
    private const int MaxChunkChars = 4 << 20;
    private const int SlotMask = 0x0FFFFFFF;
    private const int FlagShift = 28;
    private const int ParallelThreshold = 1 << 20;

    private sealed class Chunk
    {
        public char[] Chars = new char[4096];
        public int Used;
        public int[] Starts = new int[256];
        public int[] Meta = new int[256]; // slot (28 bits) | flags << 28; SlotMask = tombstone
        public int Count;
        public int Dead;
    }

    private struct SlotSpan { public int Chunk, First, Count; }

    private readonly ReaderWriterLockSlim _lock = new();
    private readonly List<Chunk> _chunks = [];
    private readonly Stack<int> _free = new();
    private string?[] _paths = new string?[256];
    private SlotSpan[] _spans = new SlotSpan[256];
    private int _slots;
    private long _version;

    public long Version => Interlocked.Read(ref _version);

    // Entries currently held (tombstones excluded); cheap, used to decide whether a partial index has anything to offer.
    public long LiveCount
    {
        get
        {
            _lock.EnterReadLock();
            try { return _chunks.Sum(chunk => (long)chunk.Count - chunk.Dead); }
            finally { _lock.ExitReadLock(); }
        }
    }

    public int AllocateSlot(string path)
    {
        _lock.EnterWriteLock();
        try
        {
            int slot;
            if (_free.Count > 0) slot = _free.Pop();
            else
            {
                slot = _slots++;
                if (slot >= _paths.Length)
                {
                    Array.Resize(ref _paths, _paths.Length * 2);
                    Array.Resize(ref _spans, _spans.Length * 2);
                }
            }
            _paths[slot] = path;
            _spans[slot] = new SlotSpan { Chunk = -1 };
            return slot;
        }
        finally { _lock.ExitWriteLock(); }
    }

    public void SetPath(int slot, string path)
    {
        _lock.EnterWriteLock();
        try { if (slot >= 0 && slot < _slots) _paths[slot] = path; }
        finally { _lock.ExitWriteLock(); }
    }

    public void FreeSlot(int slot)
    {
        _lock.EnterWriteLock();
        try
        {
            if (slot < 0 || slot >= _slots || _paths[slot] is null) return;
            Tombstone(slot);
            _paths[slot] = null;
            _free.Push(slot);
            Interlocked.Increment(ref _version);
        }
        finally { _lock.ExitWriteLock(); }
    }

    // names: each file name followed by '\0'; flags: bit0 directory, bit1 link; one per name.
    public void ReplaceFiles(int slot, ReadOnlySpan<char> names, ReadOnlySpan<byte> flags, int count)
    {
        _lock.EnterWriteLock();
        try
        {
            if (slot < 0 || slot >= _slots || _paths[slot] is null) return;
            Tombstone(slot);
            Interlocked.Increment(ref _version);
            if (count == 0) return;

            var chunkIndex = _chunks.Count - 1;
            var chunk = chunkIndex >= 0 ? _chunks[chunkIndex] : null;
            if (chunk is null || (chunk.Used > 0 && chunk.Used + names.Length > MaxChunkChars))
            {
                chunk = new Chunk();
                _chunks.Add(chunk);
                chunkIndex = _chunks.Count - 1;
            }
            Grow(ref chunk.Chars, chunk.Used + names.Length);
            Grow(ref chunk.Starts, chunk.Count + count);
            Grow(ref chunk.Meta, chunk.Count + count);
            names.CopyTo(chunk.Chars.AsSpan(chunk.Used));
            var first = chunk.Count;
            var position = 0;
            for (var index = 0; index < count; index++)
            {
                var length = names[position..].IndexOf('\0');
                if (length < 0) break;
                chunk.Starts[chunk.Count] = chunk.Used + position;
                chunk.Meta[chunk.Count] = slot | ((flags[index] & 3) << FlagShift);
                chunk.Count++;
                position += length + 1;
            }
            chunk.Used += names.Length;
            _spans[slot] = new SlotSpan { Chunk = chunkIndex, First = first, Count = chunk.Count - first };
        }
        finally { _lock.ExitWriteLock(); }
    }

    private static void Grow<T>(ref T[] array, int needed)
    {
        if (array.Length >= needed) return;
        Array.Resize(ref array, (int)Math.Min(Array.MaxLength, Math.Max((long)array.Length * 2, needed)));
    }

    private void Tombstone(int slot)
    {
        var span = _spans[slot];
        if (span.Chunk < 0 || span.Count == 0) { _spans[slot] = new SlotSpan { Chunk = -1 }; return; }
        var chunk = _chunks[span.Chunk];
        for (var index = span.First; index < span.First + span.Count; index++)
            chunk.Meta[index] |= SlotMask;
        chunk.Dead += span.Count;
        _spans[slot] = new SlotSpan { Chunk = -1 };
        if (chunk.Dead > 4096 && chunk.Dead * 2 > chunk.Count) Compact(span.Chunk);
    }

    private void Compact(int chunkIndex)
    {
        var old = _chunks[chunkIndex];
        var live = old.Count - old.Dead;
        var next = new Chunk();
        Grow(ref next.Starts, Math.Max(256, live));
        Grow(ref next.Meta, Math.Max(256, live));
        var chars = 0;
        for (var index = 0; index < old.Count; index++)
            if ((old.Meta[index] & SlotMask) != SlotMask)
                chars += (index + 1 < old.Count ? old.Starts[index + 1] : old.Used) - old.Starts[index];
        Grow(ref next.Chars, Math.Max(4096, chars));
        // A folder's live entries stay contiguous, so its span is rebuilt from first sight + count.
        for (var index = 0; index < old.Count; index++)
            if ((old.Meta[index] & SlotMask) is var owner && owner != SlotMask)
                _spans[owner] = new SlotSpan { Chunk = chunkIndex, First = -1, Count = 0 };
        for (var index = 0; index < old.Count; index++)
        {
            var meta = old.Meta[index];
            var slot = meta & SlotMask;
            if (slot == SlotMask) continue;
            var start = old.Starts[index];
            var length = (index + 1 < old.Count ? old.Starts[index + 1] : old.Used) - start;
            old.Chars.AsSpan(start, length).CopyTo(next.Chars.AsSpan(next.Used));
            if (_spans[slot].First < 0) _spans[slot].First = next.Count;
            next.Starts[next.Count] = next.Used;
            next.Meta[next.Count] = meta;
            next.Used += length;
            next.Count++;
            _spans[slot].Count++;
        }
        _chunks[chunkIndex] = next;
    }

    private readonly record struct Candidate(double Score, int Length, int Chunk, int Entry);

    public List<NameHit> Search(ParsedQuery query, string? scope, int limit, CancellationToken ct)
    {
        limit = Math.Max(1, limit);
        _lock.EnterReadLock();
        try
        {
            var ranges = new List<(int Chunk, int From, int To)>();
            for (var chunkIndex = 0; chunkIndex < _chunks.Count; chunkIndex++)
            {
                var chunk = _chunks[chunkIndex];
                if (chunk.Count == 0) continue;
                // Split large chunks at entry boundaries so ranges can be scanned in parallel.
                var from = 0;
                while (from < chunk.Count)
                {
                    var to = chunk.Count;
                    var target = chunk.Starts[from] + ParallelThreshold / 2;
                    if (target < chunk.Used)
                    {
                        var found = Array.BinarySearch(chunk.Starts, from, chunk.Count - from, target);
                        to = Math.Min(chunk.Count, (found < 0 ? ~found : found) + 1);
                    }
                    ranges.Add((chunkIndex, from, Math.Max(to, from + 1)));
                    from = Math.Max(to, from + 1);
                }
            }

            // Scope and path prefixes are decided once per folder; each entry then costs one array lookup.
            bool[]? slotOk = null;
            if (scope is not null || query.PathPrefixes.Length > 0)
            {
                var mask = new bool[_slots];
                void Fill(int slot)
                {
                    var path = _paths[slot];
                    mask[slot] = path is not null && (scope is null || IsWithin(path, scope)) && query.DirectoryMatches(path);
                }
                if (_slots > 20_000) Parallel.For(0, _slots, new ParallelOptions { CancellationToken = ct }, Fill);
                else for (var slot = 0; slot < _slots; slot++) Fill(slot);
                slotOk = mask;
            }

            var merged = new List<Candidate>();
            if (query.Drive.Length == 0 && slotOk is not null)
            {
                // Nothing literal to scan for (for example "Users\islam\"): visit only the matching folders' entries.
                var heap = NewHeap();
                for (var slot = 0; slot < _slots; slot++)
                {
                    if (!slotOk[slot] || _spans[slot].Chunk < 0) continue;
                    if ((slot & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                    var span = _spans[slot];
                    for (var entry = span.First; entry < span.First + span.Count; entry++)
                        Consider(span.Chunk, entry, query, slotOk, limit, heap);
                }
                merged.AddRange(Drain(heap));
            }
            else if (ranges.Sum(range => _chunks[range.Chunk].Used) < ParallelThreshold)
            {
                var heap = NewHeap();
                foreach (var range in ranges) ScanRange(range.Chunk, range.From, range.To, query, slotOk, limit, heap, ct);
                merged.AddRange(Drain(heap));
            }
            else
            {
                var gate = new object();
                Parallel.ForEach(ranges, new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2)
                }, () => NewHeap(), (range, _, heap) =>
                {
                    ScanRange(range.Chunk, range.From, range.To, query, slotOk, limit, heap, ct);
                    return heap;
                }, heap => { lock (gate) merged.AddRange(Drain(heap)); });
            }

            return merged.OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Length)
                .Take(limit).Select(Materialise)
                .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Name.Length)
                .ThenBy(hit => hit.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally { _lock.ExitReadLock(); }
    }

    // Lists regular files under a scope in batches, re-taking the read lock each time so a long
    // content search never blocks the scanner. The cursor is (chunk, entry); finished when it passes the end.
    public bool NextFiles(ref (int Chunk, int Entry) cursor, string? scope, Func<string, bool> accept, List<string> sink, int max)
    {
        _lock.EnterReadLock();
        try
        {
            while (cursor.Chunk < _chunks.Count)
            {
                var chunk = _chunks[cursor.Chunk];
                for (; cursor.Entry < chunk.Count; cursor.Entry++)
                {
                    if (sink.Count >= max) return true;
                    var meta = chunk.Meta[cursor.Entry];
                    var slot = meta & SlotMask;
                    if (slot == SlotMask || ((meta >> FlagShift) & 3) != 0) continue; // dead, directory or link
                    var directory = _paths[slot];
                    if (directory is null || (scope is not null && !IsWithin(directory, scope))) continue;
                    var start = chunk.Starts[cursor.Entry];
                    var length = (cursor.Entry + 1 < chunk.Count ? chunk.Starts[cursor.Entry + 1] : chunk.Used) - start - 1;
                    var name = new string(chunk.Chars, start, length);
                    if (accept(name)) sink.Add(Path.Join(directory, name));
                }
                cursor = (cursor.Chunk + 1, 0);
            }
            return sink.Count > 0;
        }
        finally { _lock.ExitReadLock(); }
    }

    private static PriorityQueue<Candidate, (double, int)> NewHeap() => new();

    private static IEnumerable<Candidate> Drain(PriorityQueue<Candidate, (double, int)> heap)
    {
        while (heap.TryDequeue(out var candidate, out _)) yield return candidate;
    }

    private NameHit Materialise(Candidate candidate)
    {
        var chunk = _chunks[candidate.Chunk];
        var meta = chunk.Meta[candidate.Entry];
        var start = chunk.Starts[candidate.Entry];
        return new NameHit(_paths[meta & SlotMask]!, new string(chunk.Chars, start, candidate.Length),
            ((meta >> FlagShift) & 1) != 0, ((meta >> FlagShift) & 2) != 0, candidate.Score);
    }

    private void Consider(int chunkIndex, int entry, ParsedQuery query, bool[]? slotOk, int limit,
        PriorityQueue<Candidate, (double, int)> heap)
    {
        var chunk = _chunks[chunkIndex];
        var meta = chunk.Meta[entry];
        var slot = meta & SlotMask;
        if (slot == SlotMask || (slotOk is not null && !slotOk[slot])) return;
        var start = chunk.Starts[entry];
        var length = (entry + 1 < chunk.Count ? chunk.Starts[entry + 1] : chunk.Used) - start - 1;
        var score = query.Score(chunk.Chars.AsSpan(start, length));
        if (score < 0) return;
        var priority = (score, -length);
        if (heap.Count >= limit)
        {
            heap.TryPeek(out _, out var worst);
            if (priority.CompareTo(worst) <= 0) return;
            heap.EnqueueDequeue(new Candidate(score, length, chunkIndex, entry), priority);
        }
        else heap.Enqueue(new Candidate(score, length, chunkIndex, entry), priority);
    }

    private void ScanRange(int chunkIndex, int firstEntry, int endEntry, ParsedQuery query, bool[]? slotOk, int limit,
        PriorityQueue<Candidate, (double, int)> heap, CancellationToken ct)
    {
        var chunk = _chunks[chunkIndex];
        var charFrom = chunk.Starts[firstEntry];
        var charTo = endEntry < chunk.Count ? chunk.Starts[endEntry] : chunk.Used;

        void Evaluate(int entry) => Consider(chunkIndex, entry, query, slotOk, limit, heap);

        if (query.Drive.Length == 0)
        {
            for (var entry = firstEntry; entry < endEntry; entry++)
            {
                if ((entry & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                Evaluate(entry);
            }
            return;
        }

        ReadOnlySpan<char> window = chunk.Chars.AsSpan(charFrom, charTo - charFrom);
        var position = 0;
        var checks = 0;
        while (position < window.Length)
        {
            var relative = window[position..].IndexOf(query.Drive, StringComparison.OrdinalIgnoreCase);
            if (relative < 0) break;
            var absolute = charFrom + position + relative;
            var entry = Array.BinarySearch(chunk.Starts, firstEntry, endEntry - firstEntry, absolute);
            if (entry < 0) entry = ~entry - 1;
            if ((++checks & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            Evaluate(entry);
            // Continue after this name: one entry is evaluated at most once.
            position = (entry + 1 < endEntry ? chunk.Starts[entry + 1] : charTo) - charFrom;
        }
    }

    private static bool IsWithin(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    // ----- persistence -----

    public bool HasData
    {
        get
        {
            _lock.EnterReadLock();
            try { return _chunks.Count > 0; }
            finally { _lock.ExitReadLock(); }
        }
    }

    public void SaveTo(Stream stream, string stamp)
    {
        _lock.EnterReadLock();
        try
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write("GNI1");
            writer.Write(stamp);
            writer.Write(_slots);
            writer.Write(_chunks.Count);
            foreach (var chunk in _chunks)
            {
                writer.Write(chunk.Count);
                writer.Write(chunk.Used);
                writer.Write(chunk.Dead);
                writer.Write(MemoryMarshal.AsBytes(chunk.Chars.AsSpan(0, chunk.Used)));
                writer.Write(MemoryMarshal.AsBytes(chunk.Starts.AsSpan(0, chunk.Count)));
                writer.Write(MemoryMarshal.AsBytes(chunk.Meta.AsSpan(0, chunk.Count)));
            }
        }
        finally { _lock.ExitReadLock(); }
    }

    // Replaces this index with saved contents. Throws InvalidDataException for anything inconsistent.
    public void LoadFrom(Stream stream, string expectedStamp)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadString() != "GNI1" || reader.ReadString() != expectedStamp) throw new InvalidDataException("Stale name index.");
        var slots = reader.ReadInt32();
        var chunkCount = reader.ReadInt32();
        if (slots < 0 || slots >= SlotMask || chunkCount < 0 || chunkCount > 1 << 16) throw new InvalidDataException();
        var chunks = new List<Chunk>(chunkCount);
        for (var index = 0; index < chunkCount; index++)
        {
            var count = reader.ReadInt32();
            var used = reader.ReadInt32();
            var dead = reader.ReadInt32();
            if (count < 0 || used < 0 || dead < 0 || dead > count || count > used) throw new InvalidDataException();
            var chunk = new Chunk
            {
                Chars = new char[Math.Max(4096, used)], Starts = new int[Math.Max(256, count)],
                Meta = new int[Math.Max(256, count)], Count = count, Used = used, Dead = dead
            };
            ReadExactly(reader, MemoryMarshal.AsBytes(chunk.Chars.AsSpan(0, used)));
            ReadExactly(reader, MemoryMarshal.AsBytes(chunk.Starts.AsSpan(0, count)));
            ReadExactly(reader, MemoryMarshal.AsBytes(chunk.Meta.AsSpan(0, count)));
            for (var entry = 0; entry < count; entry++)
            {
                var slot = chunk.Meta[entry] & SlotMask;
                var start = chunk.Starts[entry];
                var end = entry + 1 < count ? chunk.Starts[entry + 1] : used;
                if ((slot != SlotMask && slot >= slots) || start < 0 || end <= start || end > used ||
                    chunk.Chars[end - 1] != '\0') throw new InvalidDataException();
            }
            chunks.Add(chunk);
        }

        _lock.EnterWriteLock();
        try
        {
            _chunks.Clear();
            _chunks.AddRange(chunks);
            _free.Clear();
            _slots = slots;
            _paths = new string?[Math.Max(256, slots)];
            _spans = new SlotSpan[Math.Max(256, slots)];
            for (var slot = 0; slot < slots; slot++) _spans[slot] = new SlotSpan { Chunk = -1 };
            for (var chunkIndex = 0; chunkIndex < _chunks.Count; chunkIndex++)
            {
                var chunk = _chunks[chunkIndex];
                for (var entry = 0; entry < chunk.Count; entry++)
                {
                    var slot = chunk.Meta[entry] & SlotMask;
                    if (slot == SlotMask) continue;
                    ref var span = ref _spans[slot];
                    if (span.Chunk != chunkIndex || span.Count == 0) span = new SlotSpan { Chunk = chunkIndex, First = entry, Count = 1 };
                    else if (span.First + span.Count == entry) span.Count++;
                    else throw new InvalidDataException("Entries of a folder must be contiguous.");
                }
            }
        }
        finally { _lock.ExitWriteLock(); }
    }

    // Reconnects a saved slot to its directory path (paths come from the directory index).
    public bool RestoreSlot(int slot, string path)
    {
        _lock.EnterWriteLock();
        try
        {
            if (slot < 0 || slot >= _slots || _paths[slot] is not null) return false;
            _paths[slot] = path;
            return true;
        }
        finally { _lock.ExitWriteLock(); }
    }

    // Slots whose directory vanished while saved are released.
    public void FinishRestore()
    {
        _lock.EnterWriteLock();
        try
        {
            for (var slot = 0; slot < _slots; slot++)
                if (_paths[slot] is null)
                {
                    Tombstone(slot);
                    _free.Push(slot);
                }
        }
        finally { _lock.ExitWriteLock(); }
    }

    private static void ReadExactly(BinaryReader reader, Span<byte> destination) => reader.BaseStream.ReadExactly(destination);
}
