using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Glacier.Indexing;

public sealed record JournalCursor(ulong Id, long NextUsn);
public sealed record JournalChange(ulong FileId, ulong ParentId, string Name, bool IsDirectory, uint Reason);
public sealed record JournalChanges(JournalCursor Cursor, IReadOnlyList<JournalChange> Changes);

public interface IVolumeChangeJournal : IDisposable
{
    JournalCursor? Capture();
    JournalChanges? ReadSince(JournalCursor cursor, CancellationToken ct);
    ulong DirectoryId(string path);
}

// Read-only journal access: no journal creation, registry changes or elevation.
// Windows' unprivileged read control supports catching up after Glacier was closed.
public sealed class VolumeChangeJournal : IVolumeChangeJournal
{
    private readonly SafeFileHandle? _volume;
    private bool _readUnavailable;

    public int LastError { get; private set; }

    public VolumeChangeJournal(string root)
    {
        if (!OperatingSystem.IsWindows() || root.Length != 3 || root[1] != ':') return;
        // Unprivileged journal controls use a directory handle on the volume.
        // A raw \\.\C: device handle cannot query the journal without elevation.
        _volume = CreateFile(root, 0, 7, 0, 3, 0x02000000, 0);
        if (_volume.IsInvalid) LastError = Marshal.GetLastWin32Error();
    }

    public JournalCursor? Capture()
    {
        var info = Query();
        return info is null ? null : new JournalCursor(info.Value.Id, info.Value.Next);
    }

    private (ulong Id, long First, long Next)? Query()
    {
        if (_readUnavailable || _volume is null || _volume.IsInvalid) return null;
        var data = new byte[80];
        if (!DeviceIoControl(_volume, 0x000900f4, null, 0, data, data.Length, out var count, 0) || count < 32)
        { LastError = Marshal.GetLastWin32Error(); return null; }
        return (BinaryPrimitives.ReadUInt64LittleEndian(data),
            Math.Max(BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8)),
                BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(24))),
            BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(16)));
    }

    public JournalChanges? ReadSince(JournalCursor cursor, CancellationToken ct)
    {
        var info = Query();
        if (info is null || info.Value.Id != cursor.Id || cursor.NextUsn < info.Value.First || cursor.NextUsn > info.Value.Next)
            return null;
        var changes = new List<JournalChange>();
        var next = cursor.NextUsn;
        var target = info.Value.Next;
        var input = new byte[40];
        var output = new byte[64 * 1024];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), cursor.Id);
        while (next < target)
        {
            ct.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt64LittleEndian(input, next);
            if (!DeviceIoControl(_volume!, 0x000903ab, input, input.Length, output, output.Length, out var count, 0))
            {
                LastError = Marshal.GetLastWin32Error();
                _readUnavailable = true;
                return null;
            }
            if (count < 8) return null;
            var following = BinaryPrimitives.ReadInt64LittleEndian(output);
            if (following <= next) return null;
            for (var offset = 8; offset < count;)
            {
                if (offset + 60 > count) return null;
                var record = output.AsSpan(offset, count - offset);
                var length = BinaryPrimitives.ReadInt32LittleEndian(record);
                if (length < 60 || length > record.Length) return null;
                // NTFS V2 uses the same 64-bit identities returned by file handles.
                // Other formats require reconciliation rather than guessing an ID.
                if (BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) != 2) return null;
                var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(record[56..]);
                var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[58..]);
                if (nameOffset < 60 || nameOffset + nameLength > length || nameLength % 2 != 0) return null;
                changes.Add(new JournalChange(BinaryPrimitives.ReadUInt64LittleEndian(record[8..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(record[16..]),
                    Encoding.Unicode.GetString(record.Slice(nameOffset, nameLength)),
                    (BinaryPrimitives.ReadUInt32LittleEndian(record[52..]) & 0x10) != 0,
                    BinaryPrimitives.ReadUInt32LittleEndian(record[40..])));
                offset += length;
            }
            next = following;
        }
        return new JournalChanges(new JournalCursor(cursor.Id, next), changes);
    }

    public ulong DirectoryId(string path)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        using var handle = CreateFile(path, 0, 7, 0, 3, 0x02000000, 0);
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var info)
            ? ((ulong)info.IndexHigh << 32) | info.IndexLow : 0;
    }

    public void Dispose() => _volume?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputSize,
        byte[] output, int outputSize, out int returned, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
