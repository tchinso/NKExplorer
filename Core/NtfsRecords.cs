using System.Buffers.Binary;
using System.Text;

namespace NKExplorer.Core;

/// <summary>One validated USN_RECORD_V2 entry from the volume journal enumeration.</summary>
internal readonly record struct UsnRecordV2(
    ulong FileReferenceNumber, ulong ParentFileReferenceNumber, uint FileAttributes, string Name);

/// <summary>One accepted name of a file layout entry.</summary>
internal readonly record struct LayoutName(
    ulong ParentFileReferenceNumber, bool Primary, bool Dos, string Name);

/// <summary>One validated FILE_LAYOUT_ENTRY with its validated streams and extra info.</summary>
internal sealed class LayoutFileEntry
{
    internal ulong FileReferenceNumber { get; init; }
    internal uint FileAttributes { get; set; }
    internal List<LayoutName> Names { get; init; } = [];
    internal bool HasExtraInfo { get; set; }
    internal long LastWriteTimeFileTime { get; set; }
    internal uint ExtraInfoAttributes { get; set; }
    internal bool HasDataStream { get; set; }
    internal long DataEndOfFile { get; set; }
}

/// <summary>
/// Byte-level parsers for the two native passes. Every offset, length and
/// version is validated before use; malformed or truncated input returns false
/// so the caller can fall back to ordinary enumeration.
/// </summary>
internal static class NtfsRecordParser
{
    internal const int UsnRecordHeaderBytes = 60;
    internal const int LayoutOutputHeaderBytes = 16;
    internal const int LayoutEntryHeaderBytes = 40;
    internal const int LayoutNameHeaderBytes = 24;
    internal const int LayoutStreamHeaderBytes = 48;
    internal const int LayoutInfoBytes = 56;

    /// <summary>Parses the records after the leading continuation file reference.</summary>
    internal static bool TryParseUsnBatch(ReadOnlySpan<byte> buffer, int returned, List<UsnRecordV2> records,
        out ulong nextStart)
    {
        nextStart = 0;
        // Every response starts with the continuation file reference even when it
        // carries no records.
        if (returned < 8 || returned > buffer.Length) return false;
        nextStart = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        int offset = 8;
        while (offset < returned)
        {
            if (returned - offset < UsnRecordHeaderBytes) return false;
            uint recordLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            if (recordLength < UsnRecordHeaderBytes || recordLength > (uint)(returned - offset)) return false;
            if ((recordLength & 7) != 0) return false; // records are 8-byte aligned
            ushort major = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 4, 2));
            ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 6, 2));
            if (major != 2 || minor != 0) return false;
            ulong fileReference = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset + 8, 8));
            ulong parent = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset + 16, 8));
            if (fileReference == 0) return false;
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 52, 4));
            ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 56, 2));
            ushort nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 58, 2));
            if (nameOffset < UsnRecordHeaderBytes || (nameLength & 1) != 0) return false;
            if (nameLength == 0 || nameOffset + nameLength > recordLength) return false;
            ReadOnlySpan<byte> nameBytes = buffer.Slice(offset + nameOffset, nameLength);
            records.Add(new UsnRecordV2(fileReference, parent, attributes,
                Encoding.Unicode.GetString(nameBytes)));
            offset += (int)recordLength;
        }
        return offset == returned;
    }

    /// <summary>Parses a complete QUERY_FILE_LAYOUT_OUTPUT buffer and all referenced entries.</summary>
    internal static bool TryParseLayoutBatch(ReadOnlySpan<byte> buffer, int returned,
        List<LayoutFileEntry> entries)
    {
        if (returned < LayoutOutputHeaderBytes || returned > buffer.Length) return false;
        uint fileEntryCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
        uint firstFileOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(4, 4));
        if (fileEntryCount == 0) return false;
        if (firstFileOffset < LayoutOutputHeaderBytes || firstFileOffset > (uint)returned) return false;
        if (fileEntryCount > (uint)(returned / LayoutEntryHeaderBytes) + 1) return false;

        long entryOffset = firstFileOffset;
        for (uint index = 0; index < fileEntryCount; index++)
        {
            if (entryOffset < LayoutOutputHeaderBytes || entryOffset > returned - LayoutEntryHeaderBytes) return false;
            int start = (int)entryOffset;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start, 4));
            if (version != 1) return false;
            uint nextFileOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 4, 4));
            if (index + 1 < fileEntryCount && nextFileOffset == 0) return false;
            long entryEnd = nextFileOffset == 0 ? returned : (long)start + nextFileOffset;
            if (entryEnd > returned || entryEnd <= start) return false;
            int end = (int)entryEnd;

            uint layoutAttributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 12, 4));
            ulong fileReference = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(start + 16, 8));
            uint firstNameOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 24, 4));
            uint firstStreamOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 28, 4));
            uint extraInfoOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 32, 4));

            if (!TryReadNames(buffer, start, end, firstNameOffset, out List<LayoutName> names)) return false;

            bool hasInfo = false;
            long lastWrite = 0;
            uint infoAttributes = 0;
            if (extraInfoOffset != 0)
            {
                long info = (long)start + extraInfoOffset;
                if (extraInfoOffset < LayoutEntryHeaderBytes || info > end - LayoutInfoBytes) return false;
                hasInfo = true;
                lastWrite = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice((int)info + 16, 8));
                infoAttributes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice((int)info + 32, 4));
            }

            bool hasData = false;
            long dataSize = 0;
            if (!TryReadStreams(buffer, start, end, firstStreamOffset, ref hasData, ref dataSize)) return false;

            entries.Add(new LayoutFileEntry
            {
                FileReferenceNumber = fileReference,
                FileAttributes = hasInfo ? infoAttributes : layoutAttributes,
                Names = names,
                HasExtraInfo = hasInfo,
                LastWriteTimeFileTime = lastWrite,
                ExtraInfoAttributes = infoAttributes,
                HasDataStream = hasData,
                DataEndOfFile = dataSize
            });

            if (index + 1 < fileEntryCount)
            {
                entryOffset += nextFileOffset;
            }
        }
        return true;
    }

    private static bool TryReadNames(ReadOnlySpan<byte> buffer, int entryStart, int entryEnd,
        uint firstNameOffset, out List<LayoutName> names)
    {
        names = [];
        if (firstNameOffset == 0) return true;
        if (firstNameOffset < LayoutEntryHeaderBytes || (long)entryStart + firstNameOffset > entryEnd) return false;
        long offset = firstNameOffset;
        int guard = 0;
        while (offset != 0)
        {
            if (++guard > 4096) return false;
            long absolute = (long)entryStart + offset;
            if (offset < LayoutEntryHeaderBytes || absolute > entryEnd - LayoutNameHeaderBytes) return false;
            int start = (int)absolute;
            uint nextNameOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 4, 4));
            ulong parent = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(start + 8, 8));
            uint nameLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 16, 4));
            if ((nameLength & 1) != 0 || nameLength == 0) return false;
            if (nameLength > (uint)(entryEnd - (start + LayoutNameHeaderBytes))) return false;
            string name = Encoding.Unicode.GetString(buffer.Slice(start + LayoutNameHeaderBytes, (int)nameLength));
            names.Add(new LayoutName(parent, (flags & NtfsVolumeNative.FileLayoutNamePrimary) != 0,
                (flags & NtfsVolumeNative.FileLayoutNameDos) != 0, name));
            if (nextNameOffset == 0) break;
            if ((long)start + nextNameOffset <= start || (long)entryStart + offset + nextNameOffset > entryEnd)
                return false;
            offset = (long)start + nextNameOffset - entryStart;
        }
        return true;
    }

    private static bool TryReadStreams(ReadOnlySpan<byte> buffer, int entryStart, int entryEnd,
        uint firstStreamOffset, ref bool hasData, ref long dataSize)
    {
        if (firstStreamOffset == 0) return true;
        if (firstStreamOffset < LayoutEntryHeaderBytes || (long)entryStart + firstStreamOffset > entryEnd) return false;
        long offset = firstStreamOffset;
        int guard = 0;
        while (offset != 0)
        {
            if (++guard > 16384) return false;
            long absolute = (long)entryStart + offset;
            if (offset < LayoutEntryHeaderBytes || absolute > entryEnd - LayoutStreamHeaderBytes) return false;
            int start = (int)absolute;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start, 4));
            if (version is not (1 or 2)) return false;
            uint nextStreamOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 4, 4));
            long endOfFile = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(start + 24, 8));
            uint attributeTypeCode = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 36, 4));
            uint identifierLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start + 44, 4));
            if ((identifierLength & 1) != 0) return false;
            if (identifierLength > (uint)(entryEnd - (start + LayoutStreamHeaderBytes))) return false;
            if (endOfFile < 0) return false;
            bool unnamedData = attributeTypeCode == NtfsVolumeNative.DataAttributeTypeCode && identifierLength == 0;
            if (unnamedData)
            {
                if (hasData && dataSize != endOfFile) return false;
                hasData = true;
                dataSize = endOfFile;
            }
            if (nextStreamOffset == 0) break;
            if ((long)start + nextStreamOffset <= start || (long)entryStart + offset + nextStreamOffset > entryEnd)
                return false;
            offset = (long)start + nextStreamOffset - entryStart;
        }
        return true;
    }

    /// <summary>Converts an NTFS FILETIME to UTC; zero or pre-1601 values are unavailable.</summary>
    internal static bool TryFileTimeToUtc(long fileTime, out DateTimeOffset value)
    {
        value = default;
        if (fileTime <= 0) return false;
        try
        {
            value = new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime), TimeSpan.Zero);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
