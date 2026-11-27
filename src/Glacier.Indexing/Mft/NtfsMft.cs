using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Glacier.Indexing.Mft;

// Reads an NTFS volume's Master File Table directly (the technique used by Everything and WizTree).
// A whole drive is listed from one sequential read of $MFT instead of one directory read per folder.
// Raw volume access needs administrator rights, so this runs in an elevated helper process and
// hands the result to the app as a snapshot file (see MftSnapshotFile).

internal sealed class MftDirectoryRecord
{
    public int Parent = -1;           // index of the parent directory in snapshot order, -1 for the root
    public string Name = string.Empty; // directory name (the root keeps its drive path)
    public ulong FileRef;             // 64-bit file reference (sequence << 48 | record number): the journal's identity
    public long[] Direct = new long[StorageCategories.Count];
    public long Files;
    public int Links;
    public char[] NameChars = [];
    public int NameLength;
    public byte[] Flags = [];
    public int NameCount;
}

// Accumulates parsed MFT records and turns them into a directory tree. Order independent: attributes
// that spilled into extension records are merged into their base record whenever they are seen.
internal sealed class MftTree
{
    public const int FirstUserRecord = 24; // records below this are NTFS metafiles ($MFT, $LogFile, $Extend ...)
    public const int RootRecord = 5;
    private const ulong RecordMask = 0x0000FFFFFFFFFFFF;

    private readonly byte[] _state;      // 1 in use, 2 directory
    private readonly ushort[] _sequence;
    private readonly long[] _size;
    private readonly int[] _parent;      // primary link: parent record, -1 when the record has no usable name
    private readonly int[] _nameStart;
    private readonly ushort[] _nameLength;
    private readonly byte[] _linkFlags;  // 1 reparse point, 2 directory (from $FILE_NAME)
    private char[] _pool = new char[1 << 16];
    private int _poolUsed;
    private readonly List<ExtraLink> _extra = [];

    private readonly record struct ExtraLink(int Record, int Parent, int NameStart, ushort NameLength, byte Flags);

    public MftTree(long recordCount)
    {
        if (recordCount < 1 || recordCount > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(recordCount));
        var count = (int)recordCount;
        RecordCount = count;
        _state = new byte[count];
        _sequence = new ushort[count];
        _size = new long[count];
        _parent = new int[count];
        _nameStart = new int[count];
        _nameLength = new ushort[count];
        _linkFlags = new byte[count];
        Array.Fill(_parent, -1);
    }

    public int RecordCount { get; }

    // Parses one raw file record (fixups are applied in place). Returns false for a torn or invalid record.
    public bool Parse(Span<byte> record, long index)
    {
        if (index < 0 || index >= RecordCount || record.Length < 48 ||
            record[0] != 'F' || record[1] != 'I' || record[2] != 'L' || record[3] != 'E') return false;
        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        if (usaCount < 2 || usaOffset + usaCount * 2 > record.Length) return false;
        for (var sector = 1; sector < usaCount; sector++)
        {
            var end = sector * 512;
            if (end > record.Length || record[end - 2] != record[usaOffset] || record[end - 1] != record[usaOffset + 1]) return false;
            record[end - 2] = record[usaOffset + sector * 2];
            record[end - 1] = record[usaOffset + sector * 2 + 1];
        }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record[0x16..]);
        if ((flags & 1) == 0) return true; // deleted record
        var used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(record[0x18..]), (uint)record.Length);
        var baseReference = BinaryPrimitives.ReadUInt64LittleEndian(record[0x20..]) & RecordMask;
        var target = baseReference == 0 ? index : (long)baseReference;
        if (target >= RecordCount) return true;
        if (baseReference == 0)
        {
            _state[index] = (byte)(1 | ((flags & 2) != 0 ? 2 : 0));
            _sequence[index] = BinaryPrimitives.ReadUInt16LittleEndian(record[0x10..]);
        }

        int offset = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        while (offset + 16 <= used)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]);
            if (type == 0xFFFFFFFF) break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 4)..]);
            if (length < 16 || offset + length > used) break;
            var nonResident = record[offset + 8];
            if (type == 0x30 && nonResident == 0) ParseName(record, offset, used, (int)target);
            else if (type == 0x80 && record[offset + 9] == 0) ParseData(record, offset, nonResident, (int)target);
            offset += length;
        }
        return true;
    }

    private void ParseName(Span<byte> record, int offset, int used, int target)
    {
        var value = offset + BinaryPrimitives.ReadUInt16LittleEndian(record[(offset + 0x14)..]);
        if (value + 0x42 > used) return;
        var nameChars = record[value + 0x40];
        var namespaceId = record[value + 0x41];
        if (namespaceId == 2 || nameChars == 0 || value + 0x42 + nameChars * 2 > used) return; // 8.3 DOS twin
        var parent = (long)(BinaryPrimitives.ReadUInt64LittleEndian(record[value..]) & RecordMask);
        var attributes = BinaryPrimitives.ReadUInt32LittleEndian(record[(value + 0x38)..]);
        var link = (byte)(((attributes & 0x400) != 0 ? 1 : 0) | ((attributes & 0x10000000) != 0 ? 2 : 0));
        if (parent >= RecordCount) return;

        if (_poolUsed + nameChars > _pool.Length) Array.Resize(ref _pool, Math.Max(_pool.Length * 2, _poolUsed + nameChars));
        var start = _poolUsed;
        for (var index = 0; index < nameChars; index++)
            _pool[_poolUsed++] = (char)BinaryPrimitives.ReadUInt16LittleEndian(record[(value + 0x42 + index * 2)..]);

        if (_parent[target] < 0)
        {
            _parent[target] = (int)parent;
            _nameStart[target] = start;
            _nameLength[target] = nameChars;
            _linkFlags[target] = link;
        }
        else _extra.Add(new ExtraLink(target, (int)parent, start, nameChars, link)); // hard link
    }

    private void ParseData(Span<byte> record, int offset, byte nonResident, int target)
    {
        if (nonResident == 0)
            _size[target] = BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 0x10)..]);
        else if (BinaryPrimitives.ReadInt64LittleEndian(record[(offset + 0x10)..]) == 0) // first extent holds the real size
            _size[target] = BinaryPrimitives.ReadInt64LittleEndian(record[(offset + 0x30)..]);
    }

    // Walks from the root and emits one directory at a time, parents before children. Reparse points
    // are listed by name but never followed or counted, exactly like the filesystem scanner.
    public void Emit(string rootPath, Action<MftDirectoryRecord> sink, Func<string, bool>? skipDirectory = null)
    {
        var childCount = new int[RecordCount + 1];
        for (var record = 0; record < RecordCount; record++)
            if (_parent[record] >= 0 && (_state[record] & 1) != 0) childCount[_parent[record]]++;
        foreach (var link in _extra)
            if ((_state[link.Record] & 1) != 0) childCount[link.Parent]++;
        var start = new int[RecordCount + 1];
        for (var record = 0; record < RecordCount; record++) start[record + 1] = start[record] + childCount[record];
        var children = new int[start[RecordCount]];
        var fill = new int[RecordCount];
        for (var record = 0; record < RecordCount; record++)
            if (_parent[record] >= 0 && (_state[record] & 1) != 0) children[start[_parent[record]] + fill[_parent[record]]++] = record;
        for (var index = 0; index < _extra.Count; index++)
        {
            var link = _extra[index];
            if ((_state[link.Record] & 1) != 0) children[start[link.Parent] + fill[link.Parent]++] = -(index + 1);
        }

        var visited = new bool[RecordCount];
        var queue = new Queue<(int Record, int ParentOrder, string Name, string Path)>();
        queue.Enqueue((RootRecord, -1, rootPath, rootPath));
        visited[RootRecord] = true;
        var order = 0;
        while (queue.TryDequeue(out var item))
        {
            var directory = new MftDirectoryRecord
            {
                Parent = item.ParentOrder, Name = item.Name, FileRef = ((ulong)_sequence[item.Record] << 48) | (uint)item.Record
            };
            var names = new List<(int Start, int Length, byte Flags)>();
            for (var slot = start[item.Record]; slot < start[item.Record + 1]; slot++)
            {
                var entry = children[slot];
                int record, nameStart;
                ushort nameLength;
                byte linkFlags;
                if (entry >= 0)
                {
                    record = entry;
                    nameStart = _nameStart[record]; nameLength = _nameLength[record]; linkFlags = _linkFlags[record];
                }
                else
                {
                    var extra = _extra[-entry - 1];
                    record = extra.Record; nameStart = extra.NameStart; nameLength = extra.NameLength; linkFlags = extra.Flags;
                }
                if (record < FirstUserRecord || record == item.Record) continue; // NTFS metafiles
                var isDirectory = (_state[record] & 2) != 0 || (linkFlags & 2) != 0;
                if ((linkFlags & 1) != 0)
                {
                    directory.Links++;
                    names.Add((nameStart, nameLength, (byte)(2 | (isDirectory ? 1 : 0))));
                    continue;
                }
                if (isDirectory)
                {
                    names.Add((nameStart, nameLength, 1));
                    if (visited[record]) continue;
                    var childName = new string(_pool, nameStart, nameLength);
                    var childPath = System.IO.Path.Join(item.Path, childName);
                    if (skipDirectory?.Invoke(childPath) == true) continue;
                    visited[record] = true;
                    queue.Enqueue((record, order, childName, childPath));
                }
                else
                {
                    names.Add((nameStart, nameLength, 0));
                    directory.Direct[StorageCategories.Of(_pool.AsSpan(nameStart, nameLength))] += _size[record];
                    directory.Files++;
                }
            }
            var chars = 0;
            foreach (var name in names) chars += name.Length + 1;
            directory.NameChars = new char[chars];
            directory.Flags = new byte[names.Count];
            var position = 0;
            for (var index = 0; index < names.Count; index++)
            {
                _pool.AsSpan(names[index].Start, names[index].Length).CopyTo(directory.NameChars.AsSpan(position));
                position += names[index].Length;
                directory.NameChars[position++] = '\0';
                directory.Flags[index] = names[index].Flags;
            }
            directory.NameLength = chars;
            directory.NameCount = names.Count;
            sink(directory);
            order++;
        }
    }
}

// Raw NTFS volume access (administrator only).
internal static class NtfsVolume
{
    public static void Dump(string root, string outputFile, CancellationToken ct, Func<bool>? cancelRequested = null)
    {
        if (!OperatingSystem.IsWindows() || root.Length < 2 || root[1] != ':') throw new NotSupportedException("Only drive letters are supported.");
        using var handle = CreateFile($@"\\.\{root[0]}:", 0x80000000, 7, 0, 3, 0x08000000, 0);
        if (handle.IsInvalid) throw new IOException("Cannot open the volume (administrator rights are required).",
            new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));

        var boot = new byte[4096];
        ReadAligned(handle, boot, 0);
        if (boot[3] != 'N' || boot[4] != 'T' || boot[5] != 'F' || boot[6] != 'S') throw new NotSupportedException("The volume is not NTFS.");
        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(0x0B));
        int clusterSize = bytesPerSector * boot[0x0D];
        var mftOffset = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(0x30)) * clusterSize;
        var recordSizeCode = (sbyte)boot[0x40];
        var recordSize = recordSizeCode > 0 ? recordSizeCode * clusterSize : 1 << -recordSizeCode;
        if (clusterSize <= 0 || recordSize < 512 || recordSize > 65536) throw new InvalidDataException("Unsupported NTFS geometry.");

        var first = new byte[Math.Max(recordSize, bytesPerSector)];
        ReadAligned(handle, first, mftOffset);
        var runs = ReadMftRuns(first.AsSpan(0, recordSize), out var mftBytes);
        var tree = new MftTree(mftBytes / recordSize);

        var chunk = new byte[(8 << 20) / clusterSize * clusterSize];
        long done = 0;
        foreach (var (lcn, clusters) in runs)
        {
            var runBytes = clusters * clusterSize;
            for (long consumed = 0; consumed < runBytes && done < mftBytes;)
            {
                ct.ThrowIfCancellationRequested();
                if (cancelRequested?.Invoke() == true) throw new OperationCanceledException();
                var want = (int)Math.Min(chunk.Length, runBytes - consumed); // runs and chunks are cluster multiples
                ReadAligned(handle, chunk.AsSpan(0, want), lcn * clusterSize + consumed);
                for (var position = 0; position + recordSize <= want && done < mftBytes; position += recordSize, done += recordSize)
                    tree.Parse(chunk.AsSpan(position, recordSize), done / recordSize);
                consumed += want;
            }
        }

        var temp = outputFile + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
        using (var writer = new MftSnapshotFile.Writer(stream, root))
            tree.Emit(root, writer.Write);
        File.Move(temp, outputFile, true);
    }

    // Decodes $MFT's own $DATA run list from record 0 and returns its real size.
    internal static List<(long Lcn, long Clusters)> ReadMftRuns(Span<byte> record, out long realSize)
    {
        if (record[0] != 'F' || record[1] != 'I' || record[2] != 'L' || record[3] != 'E') throw new InvalidDataException("$MFT record is invalid.");
        int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        for (var sector = 1; sector < usaCount && sector * 512 <= record.Length; sector++)
        {
            record[sector * 512 - 2] = record[usaOffset + sector * 2];
            record[sector * 512 - 1] = record[usaOffset + sector * 2 + 1];
        }
        var offset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        while (offset + 16 <= record.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]);
            if (type == 0xFFFFFFFF) break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 4)..]);
            if (length < 16) break;
            if (type == 0x80 && record[offset + 8] != 0 && record[offset + 9] == 0)
            {
                realSize = BinaryPrimitives.ReadInt64LittleEndian(record[(offset + 0x30)..]);
                var position = offset + BinaryPrimitives.ReadUInt16LittleEndian(record[(offset + 0x20)..]);
                var end = offset + length;
                var runs = new List<(long, long)>();
                long lcn = 0;
                while (position < end && record[position] != 0)
                {
                    var lengthBytes = record[position] & 0xF;
                    var offsetBytes = record[position] >> 4;
                    position++;
                    long clusters = 0;
                    for (var index = 0; index < lengthBytes; index++) clusters |= (long)record[position + index] << (8 * index);
                    position += lengthBytes;
                    if (offsetBytes > 0)
                    {
                        long delta = 0;
                        for (var index = 0; index < offsetBytes; index++) delta |= (long)record[position + index] << (8 * index);
                        if ((record[position + offsetBytes - 1] & 0x80) != 0) delta -= 1L << (8 * offsetBytes);
                        position += offsetBytes;
                        lcn += delta;
                        runs.Add((lcn, clusters));
                    }
                }
                if (runs.Count == 0) throw new InvalidDataException("$MFT has no data runs.");
                return runs;
            }
            offset += length;
        }
        throw new NotSupportedException("$MFT layout (attribute list) is not supported; falling back to a folder scan.");
    }

    private static void ReadAligned(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(handle, buffer[total..], offset + total);
            if (read <= 0) throw new EndOfStreamException("Unexpected end of the volume.");
            total += read;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
}

// The hand-off between the elevated helper and the app: one record per directory with its direct file
// totals and its entry names, gzip compressed. Written to a temp name and renamed, so a half-written
// snapshot is never read.
internal static class MftSnapshotFile
{
    private const string Magic = "GMF1";

    public sealed class Writer : IDisposable
    {
        private readonly System.IO.Compression.GZipStream _zip;
        private readonly BinaryWriter _writer;

        public Writer(Stream stream, string root)
        {
            _zip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest);
            _writer = new BinaryWriter(_zip, System.Text.Encoding.UTF8);
            _writer.Write(Magic);
            _writer.Write(root);
        }

        public void Write(MftDirectoryRecord directory)
        {
            _writer.Write((byte)1);
            _writer.Write(directory.Parent);
            _writer.Write(directory.FileRef);
            _writer.Write(directory.Name);
            foreach (var value in directory.Direct) _writer.Write(value);
            _writer.Write(directory.Files);
            _writer.Write(directory.Links);
            _writer.Write(directory.NameCount);
            _writer.Write(directory.NameLength);
            _writer.Write(MemoryMarshal.AsBytes(directory.NameChars.AsSpan(0, directory.NameLength)));
            _writer.Write(directory.Flags.AsSpan(0, directory.NameCount));
        }

        public void Dispose()
        {
            _writer.Write((byte)0);
            _writer.Dispose();
        }
    }

    public static IEnumerable<MftDirectoryRecord> Read(Stream stream, string expectedRoot)
    {
        using var zip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new BinaryReader(new BufferedStream(zip, 256 * 1024), System.Text.Encoding.UTF8);
        if (reader.ReadString() != Magic) throw new InvalidDataException("Not a Glacier file-table snapshot.");
        if (!string.Equals(reader.ReadString(), expectedRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Snapshot is for another volume.");
        var index = 0;
        while (reader.ReadByte() == 1)
        {
            var directory = new MftDirectoryRecord
            {
                Parent = reader.ReadInt32(), FileRef = reader.ReadUInt64(), Name = reader.ReadString()
            };
            if (directory.Parent >= index || (index == 0) != (directory.Parent < 0)) throw new InvalidDataException("Snapshot order is invalid.");
            for (var category = 0; category < directory.Direct.Length; category++) directory.Direct[category] = reader.ReadInt64();
            directory.Files = reader.ReadInt64();
            directory.Links = reader.ReadInt32();
            directory.NameCount = reader.ReadInt32();
            directory.NameLength = reader.ReadInt32();
            if (directory.NameCount < 0 || directory.NameLength < 0 || directory.NameLength > 1 << 28 || directory.Files < 0) throw new InvalidDataException();
            directory.NameChars = new char[directory.NameLength];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(directory.NameChars.AsSpan()));
            directory.Flags = new byte[directory.NameCount];
            reader.BaseStream.ReadExactly(directory.Flags);
            index++;
            yield return directory;
        }
    }
}
