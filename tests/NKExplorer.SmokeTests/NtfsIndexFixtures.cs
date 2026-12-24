using System.Buffers.Binary;
using System.Text;
using NKExplorer.Core;

namespace NKExplorer.SmokeTests;

/// <summary>A clock whose reads advance by a fixed step and can be advanced explicitly.</summary>
internal sealed class FakeClock : IIndexClock
{
    private double now;

    internal double PerRead { get; set; } = 0.001;
    public double ElapsedMilliseconds
    {
        get
        {
            double value = now;
            now += PerRead;
            return value;
        }
    }

    internal void Set(double milliseconds) => now = milliseconds;
    internal void Advance(double milliseconds) => now += milliseconds;
}

/// <summary>Builds USN_RECORD_V2 and QUERY_FILE_LAYOUT byte buffers for deterministic tests.</summary>
internal static class NtfsRecordWriter
{
    internal const int UsnHeader = 60;
    internal const int LayoutOutputHeader = 16;
    internal const int LayoutEntryHeader = 40;
    internal const int LayoutNameHeader = 24;
    internal const int StreamHeader = 48;
    internal const int LayoutInfoSize = 56;
    internal const uint Primary = 0x1;
    internal const uint Dos = 0x2;

    internal static byte[] UsnBatch(ulong continuation,
        params (ulong Reference, ulong Parent, uint Attributes, string Name, long MisleadingTimestamp)[] records)
    {
        using var stream = new MemoryStream();
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(head, continuation);
        stream.Write(head);
        foreach (var record in records)
        {
            byte[] name = Encoding.Unicode.GetBytes(record.Name);
            int length = (UsnHeader + name.Length + 7) & ~7;
            byte[] buffer = new byte[length];
            var span = buffer.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)length);
            BinaryPrimitives.WriteUInt16LittleEndian(span[4..], 2);
            BinaryPrimitives.WriteUInt16LittleEndian(span[6..], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(span[8..], record.Reference);
            BinaryPrimitives.WriteUInt64LittleEndian(span[16..], record.Parent);
            BinaryPrimitives.WriteInt64LittleEndian(span[24..], 0);
            // A journal timestamp deliberately different from the real last-write
            // time, so tests can detect a substitution.
            BinaryPrimitives.WriteInt64LittleEndian(span[32..], record.MisleadingTimestamp);
            BinaryPrimitives.WriteUInt32LittleEndian(span[40..], 0x100);
            BinaryPrimitives.WriteUInt32LittleEndian(span[52..], record.Attributes);
            BinaryPrimitives.WriteUInt16LittleEndian(span[56..], (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(span[58..], UsnHeader);
            name.CopyTo(span[UsnHeader..]);
            stream.Write(buffer);
        }
        return stream.ToArray();
    }

    internal sealed record LayoutNameSpec(ulong Parent, string Name, uint Flags = Primary);
    internal sealed record StreamSpec(long EndOfFile, uint AttributeType = 0x80, string? Identifier = null, long Allocation = 0, uint Flags = 0);
    internal sealed record LayoutSpec(ulong Reference, uint Attributes, long LastWriteFileTime,
        LayoutNameSpec[] Names, StreamSpec[] Streams, bool IncludeExtra = true);
    internal sealed record LayoutBatch(byte[] Bytes, int[] Offsets);

    internal static LayoutBatch Layout(params LayoutSpec[] entries)
    {
        using var stream = new MemoryStream();
        byte[] headerBytes = new byte[LayoutOutputHeader];
        BinaryPrimitives.WriteUInt32LittleEndian(headerBytes, (uint)entries.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(headerBytes.AsSpan(4), LayoutOutputHeader);
        stream.Write(headerBytes);
        var offsets = new int[entries.Length];
        for (int index = 0; index < entries.Length; index++)
        {
            offsets[index] = (int)stream.Position;
            var entry = entries[index];
            using var body = new MemoryStream();
            byte[] entryHeader = new byte[LayoutEntryHeader];
            body.Write(entryHeader);
            uint firstNameOffset = entry.Names.Length > 0 ? (uint)LayoutEntryHeader : 0;
            for (int n = 0; n < entry.Names.Length; n++)
            {
                var name = entry.Names[n];
                byte[] nameBytes = Encoding.Unicode.GetBytes(name.Name);
                int length = (LayoutNameHeader + nameBytes.Length + 7) & ~7;
                byte[] nameRecord = new byte[length];
                var span = nameRecord.AsSpan();
                BinaryPrimitives.WriteUInt32LittleEndian(span, n + 1 < entry.Names.Length ? (uint)length : 0);
                BinaryPrimitives.WriteUInt32LittleEndian(span[4..], name.Flags);
                BinaryPrimitives.WriteUInt64LittleEndian(span[8..], name.Parent);
                BinaryPrimitives.WriteUInt32LittleEndian(span[16..], (uint)nameBytes.Length);
                nameBytes.CopyTo(span[LayoutNameHeader..]);
                body.Write(nameRecord);
            }
            uint firstStreamOffset = 0;
            if (entry.Streams.Length > 0)
            {
                firstStreamOffset = (uint)body.Length;
                for (int s = 0; s < entry.Streams.Length; s++)
                {
                    var spec = entry.Streams[s];
                    byte[] identifier = spec.Identifier is null ? [] : Encoding.Unicode.GetBytes(spec.Identifier);
                    int length = (StreamHeader + identifier.Length + 7) & ~7;
                    byte[] streamRecord = new byte[length];
                    var span = streamRecord.AsSpan();
                    BinaryPrimitives.WriteUInt32LittleEndian(span, 2);
                    BinaryPrimitives.WriteUInt32LittleEndian(span[4..], s + 1 < entry.Streams.Length ? (uint)length : 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(span[8..], spec.Flags);
                    BinaryPrimitives.WriteInt64LittleEndian(span[16..], spec.Allocation);
                    BinaryPrimitives.WriteInt64LittleEndian(span[24..], spec.EndOfFile);
                    BinaryPrimitives.WriteUInt32LittleEndian(span[36..], spec.AttributeType);
                    BinaryPrimitives.WriteUInt32LittleEndian(span[40..], spec.Flags);
                    BinaryPrimitives.WriteUInt32LittleEndian(span[44..], (uint)identifier.Length);
                    identifier.CopyTo(span[StreamHeader..]);
                    body.Write(streamRecord);
                }
            }
            uint extraInfoOffset = 0;
            if (entry.IncludeExtra)
            {
                extraInfoOffset = (uint)body.Length;
                byte[] info = new byte[LayoutInfoSize];
                BinaryPrimitives.WriteInt64LittleEndian(info.AsSpan(16), entry.LastWriteFileTime);
                BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(32), entry.Attributes);
                body.Write(info);
            }
            byte[] entryBytes = body.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(0), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(4), 0); // NextFileOffset, relative to start
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(8), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(12), entry.Attributes);
            BinaryPrimitives.WriteUInt64LittleEndian(entryBytes.AsSpan(16), entry.Reference);
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(24), firstNameOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(28), firstStreamOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(32), extraInfoOffset);
            // The next entry offset was unknown while writing; use a placeholder
            // equal to the entry size, patched once all entries exist.
            BinaryPrimitives.WriteUInt32LittleEndian(entryBytes.AsSpan(4), (uint)entryBytes.Length);
            stream.Write(entryBytes);
        }
        byte[] result = stream.ToArray();
        // Relocate each NextFileOffset to the real distance to the following entry.
        for (int index = 0; index < entries.Length; index++)
        {
            int next = index + 1 < entries.Length ? offsets[index + 1] : 0;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offsets[index] + 4),
                next == 0 ? 0 : (uint)(next - offsets[index]));
        }
        return new LayoutBatch(result, offsets);
    }

    internal static long FileTime(int year, int month, int day) =>
        new DateTimeOffset(year, month, day, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() * 10_000_000 + 116444736000000000L;

    internal static byte[] Truncated(byte[] source, int cut) => source.AsSpan(0, cut).ToArray();
}

/// <summary>Native volume session double with scripted responses and a recorded call log.</summary>
internal sealed class FakeVolumeSession : INtfsVolumeSession
{
    internal readonly List<byte[]> UsnBatches = [];
    internal readonly List<NtfsRecordWriter.LayoutBatch> LayoutBatches = [];
    /// <summary>Raw scripted layout pages; a page larger than the test buffer is split.</summary>
    internal readonly List<byte[]> LayoutPages = [];
    internal readonly List<string> Checked = [];
    internal readonly HashSet<string> Inaccessible = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<string> Events = [];
    internal NtfsVolumeInfo VolumeInfo { get; set; } = new(123456, 4L * 1024 * 1024, 1024);
    internal VolumeAccessInfo Access { get; set; } = new(@"\?\Volume{test}\", 123456, 7, false);
    internal int UsnErrorsAfterBatch { get; set; } = -1;
    internal int LayoutErrorsAfterBatch { get; set; } = -1;
    internal bool ReturnEofForLayout { get; set; } = true;
    internal bool StopAdvancingUsn { get; set; }
    internal bool StopAdvancingLayout { get; set; }
    internal bool MalformedUsn { get; set; }
    internal bool MalformedLayout { get; set; }
    internal bool DisposeCalled { get; private set; }
    internal FakeClock? Clock { get; set; }
    internal CancellationTokenSource? CancelOnAccessNumber { get; set; }
    internal int CancelAccessCount { get; set; }
    internal int CancelAfterAccessCount { get; set; } = 3;

    NtfsVolumeInfo INtfsVolumeSession.Info => VolumeInfo;
    VolumeAccessInfo INtfsVolumeSession.Access => Access;

    public bool TryEnumerateUsn(ref ulong startFileReference, byte[] buffer, out int returned, out int error)
    {
        Events.Add("usn:" + startFileReference);
        returned = 0;
        error = 0;
        if (UsnErrorsAfterBatch >= 0 && Events.Count(e => e.StartsWith("usn:", StringComparison.Ordinal)) > UsnErrorsAfterBatch)
        {
            error = 5;
            return false;
        }
        Clock?.Advance(0.0001);
        int index = Events.Count(e => e.StartsWith("usn:", StringComparison.Ordinal)) - 1;
        if (UsnBatches.Count == 0)
        {
            error = 1;
            return false;
        }
        byte[] source = UsnBatches[Math.Min(index, UsnBatches.Count - 1)];
        Array.Copy(source, buffer, source.Length);
        if (MalformedUsn)
        {
            returned = Math.Min(source.Length, 8);
            startFileReference = StopAdvancingUsn ? startFileReference : BinaryPrimitives.ReadUInt64LittleEndian(source);
            return true;
        }
        if (StopAdvancingUsn)
        {
            // Keep the same continuation to exercise the non-progressing guard.
        }
        else
        {
            ulong continuation = BinaryPrimitives.ReadUInt64LittleEndian(source);
            // If the scripted batch is the last, the continuation is zero.
            startFileReference = index >= UsnBatches.Count - 1 ? 0 : continuation;
        }
        returned = source.Length;
        return true;
    }

    public bool TryEnumerateLayout(bool restart, byte[] buffer, out int returned, out int error)
    {
        Events.Add("layout:" + (restart ? "restart" : "continue"));
        returned = 0;
        error = 0;
        if (LayoutErrorsAfterBatch >= 0 && Events.Count(e => e.StartsWith("layout:", StringComparison.Ordinal)) > LayoutErrorsAfterBatch)
        {
            error = 5;
            return false;
        }
        Clock?.Advance(0.0001);
        int index = Events.Count(e => e.StartsWith("layout:", StringComparison.Ordinal)) - 1;
        if (LayoutPages.Count > 0)
        {
            if (index >= LayoutPages.Count)
            {
                error = 38;
                return false;
            }
            byte[] pageBytes = LayoutPages[index];
            Array.Copy(pageBytes, buffer, pageBytes.Length);
            returned = pageBytes.Length;
            return true;
        }
        if (LayoutBatches.Count == 0)
        {
            error = 50;
            return false;
        }
        if (index >= LayoutBatches.Count)
        {
            error = ReturnEofForLayout ? 38 : 0;
            return false;
        }
        byte[] source = LayoutBatches[index].Bytes;
        if (MalformedLayout)
        {
            source = source.AsSpan(0, Math.Min(source.Length - 1, 20)).ToArray();
        }
        Array.Copy(source, buffer, source.Length);
        returned = source.Length;
        return true;
    }

    public bool TryCheckDirectoryAccess(string path, out int error)
    {
        Checked.Add(path);
        Events.Add("access:" + path);
        Clock?.Advance(0.0001);
        if (CancelOnAccessNumber is { } source)
        {
            CancelAccessCount++;
            if (CancelAccessCount >= Math.Max(1, CancelAfterAccessCount)) source.Cancel();
        }
        if (Inaccessible.Contains(path))
        {
            error = 5;
            return false;
        }
        error = 0;
        return true;
    }

    public void Dispose() => DisposeCalled = true;
}

/// <summary>Dedicated volume session whose USN and layout passes script the entire tree.</summary>
internal sealed class SyntheticVolume
{
    internal readonly FakeVolumeSession Session = new();
    internal readonly List<(string Path, FileEntry[] Entries)> Ordinary = [];
    internal readonly List<IndexedEntry> Expected = [];
    internal readonly Dictionary<string, long> ExpectedTotals = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> ExpectedScanned = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> ExpectedComplete = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<string> ExpectedInaccessible = [];

    internal void AddDirectory(string path, bool readable, params FileEntry[] entries)
    {
        Ordinary.Add((path, entries));
        if (readable) ExpectedScanned.Add(path);
        else ExpectedInaccessible.Add(path);
    }

    internal static string Fs(long fileTime) =>
        DateTimeOffset.FromFileTime(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
