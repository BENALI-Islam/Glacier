using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace Glacier.Indexing;

// Shared, allocation-light directory reader used by every size calculation.
//
// Why this shape (see docs/adr/0005-storage-scan-performance.md):
//  * FileSystemEnumerator reads the size/attributes that Windows already returns while listing
//    a directory (NtQueryDirectoryFile), so a file costs zero extra syscalls. The old code
//    called File.GetAttributes + new FileInfo(path).Length per file: three syscalls and two
//    string/object allocations each.
//  * Entries are accumulated inside ShouldIncludeEntry, so no FileSystemInfo/path string is
//    created per file; only directory paths (needed to recurse) are allocated.
//  * A 64 KB buffer batches more entries per kernel call than the 4 KB default.
//  * Access-denied/sharing errors are reported through ContinueOnError instead of exceptions;
//    first-chance exceptions are orders of magnitude slower than a status code.
internal static class StorageCategories
{
    public static readonly string[] Names = ["Images", "Video", "Audio", "Documents", "Archives", "Other files"];
    public static readonly string[] Colors = ["#4AA7E8", "#A26BE0", "#F29A38", "#49B36B", "#E15B64", "#8B8E94"];
    public const int Count = 6;
    public const int Other = 5;

    private static readonly Dictionary<ulong, int> ByExtension = Build();

    private static Dictionary<ulong, int> Build()
    {
        var map = new Dictionary<ulong, int>();
        void Add(int category, string list)
        {
            foreach (var extension in list.Split(' ')) map[Pack(extension)] = category;
        }
        Add(0, ".jpg .jpeg .png .gif .bmp .webp .tif .tiff .heic .raw");
        Add(1, ".mp4 .mkv .mov .avi .wmv .webm .m4v");
        Add(2, ".mp3 .wav .flac .aac .m4a .ogg .wma");
        Add(3, ".pdf .doc .docx .xls .xlsx .ppt .pptx .txt .md .rtf .csv .json .xml");
        Add(4, ".zip .7z .rar .tar .gz .iso");
        return map;
    }

    private static ulong Pack(ReadOnlySpan<char> extension)
    {
        if (extension.Length is 0 or > 8) return 0;
        ulong key = 0;
        foreach (var raw in extension)
        {
            if (raw > 127) return 0;
            var c = raw is >= 'A' and <= 'Z' ? (char)(raw + 32) : raw;
            key = (key << 8) | c;
        }
        return key;
    }

    // Case-insensitive, allocation-free category lookup from a file name.
    public static int Of(ReadOnlySpan<char> fileName)
    {
        var dot = fileName.LastIndexOf('.');
        if (dot < 0) return Other;
        var key = Pack(fileName[dot..]);
        return key != 0 && ByExtension.TryGetValue(key, out var category) ? category : Other;
    }

    public static int Of(string extensionOrName) => Of(extensionOrName.AsSpan());
}

internal sealed class DirectoryTally : FileSystemEnumerator<bool>
{
    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,
        MatchType = MatchType.Win32
    };

    // Initialisers (not constructor assignments) because ContinueOnError can run during the
    // base constructor, before this constructor's body.
    public readonly long[] Direct = new long[StorageCategories.Count];
    public long Files;
    public int Links;
    public int Errors;
    public bool Missing;
    public List<string>? Directories;
    private readonly string _directory;
    private bool _collectNames;

    // Optional file-name capture for the search index: names back to back, each ended by '\0',
    // plus one flag byte per name (bit0 directory, bit1 link). Buffers are pooled; call ReleaseNames().
    public char[]? NameChars;
    public byte[]? NameFlags;
    public int NameLength;
    public int NameCount;

    private DirectoryTally(string directory) : base(directory, Options) => _directory = directory;

    public ReadOnlySpan<char> Names => NameChars is null ? default : NameChars.AsSpan(0, NameLength);

    public void ReleaseNames()
    {
        if (NameChars is not null) System.Buffers.ArrayPool<char>.Shared.Return(NameChars);
        if (NameFlags is not null) System.Buffers.ArrayPool<byte>.Shared.Return(NameFlags);
        NameChars = null;
        NameFlags = null;
    }

    private void AppendName(ReadOnlySpan<char> name, byte flags)
    {
        NameChars ??= System.Buffers.ArrayPool<char>.Shared.Rent(4096);
        NameFlags ??= System.Buffers.ArrayPool<byte>.Shared.Rent(256);
        if (NameLength + name.Length + 1 > NameChars.Length)
        {
            var bigger = System.Buffers.ArrayPool<char>.Shared.Rent(Math.Max(NameChars.Length * 2, NameLength + name.Length + 1));
            NameChars.AsSpan(0, NameLength).CopyTo(bigger);
            System.Buffers.ArrayPool<char>.Shared.Return(NameChars);
            NameChars = bigger;
        }
        if (NameCount + 1 > NameFlags.Length)
        {
            var bigger = System.Buffers.ArrayPool<byte>.Shared.Rent(NameFlags.Length * 2);
            NameFlags.AsSpan(0, NameCount).CopyTo(bigger);
            System.Buffers.ArrayPool<byte>.Shared.Return(NameFlags);
            NameFlags = bigger;
        }
        name.CopyTo(NameChars.AsSpan(NameLength));
        NameLength += name.Length;
        NameChars[NameLength++] = '\0';
        NameFlags[NameCount++] = flags;
    }

    public long DirectBytes
    {
        get { long total = 0; foreach (var value in Direct) total += value; return total; }
    }

    // Reads one directory completely. Never throws for ordinary I/O problems; the outcome is
    // described by Missing/Errors so callers can mark partial results.
    public static DirectoryTally Read(string directory, CancellationToken ct = default, bool collectNames = false)
    {
        ct.ThrowIfCancellationRequested();
        DirectoryTally tally;
        try { tally = new DirectoryTally(directory) { _collectNames = collectNames }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            // Failures that surface from the constructor itself (for example a path that became invalid).
            return Failed(ex is DirectoryNotFoundException or FileNotFoundException);
        }
        try
        {
            var counter = 0;
            while (tally.MoveNext())
            {
                // Entries are consumed inside ShouldIncludeEntry; MoveNext only returns when finished.
                if ((++counter & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tally.Errors++;
            tally.Missing |= ex is DirectoryNotFoundException;
        }
        finally { tally.Dispose(); }
        return tally;
    }

    private static DirectoryTally Failed(bool missing)
    {
        // A tally is only constructible over a real directory; create an inert one over the temp root.
        var inert = new DirectoryTally(Path.GetTempPath());
        inert.Dispose();
        inert.Errors = 1;
        inert.Missing = missing;
        return inert;
    }

    protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
    {
        var attributes = entry.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            Links++;
            if (_collectNames) AppendName(entry.FileName, (byte)(2 | (entry.IsDirectory ? 1 : 0)));
            return false;
        }
        if (entry.IsDirectory)
        {
            (Directories ??= []).Add(Path.Join(_directory, entry.FileName));
            if (_collectNames) AppendName(entry.FileName, 1);
        }
        else
        {
            Direct[StorageCategories.Of(entry.FileName)] += entry.Length;
            Files++;
            if (_collectNames) AppendName(entry.FileName, 0);
        }
        return false;
    }

    protected override bool TransformEntry(ref FileSystemEntry entry) => false;

    protected override bool ContinueOnError(int error)
    {
        // 2/3: the directory vanished; 5/32/33/1920/...: inaccessible. Never throw for these.
        if (error is 2 or 3 or 267) Missing = true;
        else Errors++;
        return true;
    }
}

// Lowers this thread's CPU, I/O and memory priority for a short, purely synchronous scan slice.
// THREAD_MODE_BACKGROUND_BEGIN is per thread and must be ended on the same thread, so it wraps a
// synchronous block and never spans an await.
internal readonly struct BackgroundMode : IDisposable
{
    private const int Begin = 0x00010000, End = 0x00020000;
    private readonly bool _active;

    private BackgroundMode(bool active) => _active = active;

    public static BackgroundMode Enter() =>
        new(OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), Begin));

    public void Dispose()
    {
        if (_active) SetThreadPriority(GetCurrentThread(), End);
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(nint thread, int priority);
}
