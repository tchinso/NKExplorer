using System.Buffers.Binary;
using System.Security;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace NKExplorer.Core;

/// <summary>
/// Fast structural inspection of ZIP, 7z and RAR archives. It reads signatures,
/// headers, central directories and entry metadata only; it never opens an
/// entry stream, extracts data or computes body CRCs. Results therefore say
/// nothing about whether the compressed file contents are intact.
/// </summary>
internal static class ArchiveStructureInspector
{
    internal sealed class ArchiveIoCounter
    {
        internal long BytesRead { get; private set; }
        internal long ReadCalls { get; private set; }
        internal long SeekCalls { get; private set; }
        internal void AddRead(int count)
        {
            if (count <= 0) return;
            BytesRead += count;
            ReadCalls++;
        }
        internal void AddSeek() => SeekCalls++;
    }

    private static readonly byte[] ZipLocalSignature = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] ZipCentralSignature = [0x50, 0x4B, 0x01, 0x02];
    private static readonly byte[] ZipEndSignature = [0x50, 0x4B, 0x05, 0x06];
    private static readonly byte[] Zip64LocatorSignature = [0x50, 0x4B, 0x06, 0x06];
    private static readonly byte[] Zip64EndSignature = [0x50, 0x4B, 0x06, 0x07];
    private static readonly byte[] SevenZipSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static readonly byte[] Rar4Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
    private static readonly byte[] Rar5Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];
    private const long MaxSevenZipHeaderBytes = 64L * 1024 * 1024;
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>Test-only hook invoked before a logical volume read to simulate external file changes.</summary>
    internal static Action<string>? VolumeReadHookForTests { get; set; }

    internal static ArchiveInspectionResult Inspect(ArchiveSet set, CancellationToken token) =>
        Inspect(set, token, null);

    /// <summary>Test/diagnostic overload that also records header bytes read and seeks.</summary>
    internal static ArchiveInspectionResult Inspect(ArchiveSet set, CancellationToken token, ArchiveIoCounter? io)
    {
        ArgumentNullException.ThrowIfNull(set);
        token.ThrowIfCancellationRequested();
        if (set.Volumes is null || set.Volumes.Count == 0)
            return SuspectedDamage("압축 볼륨 목록이 비어 있습니다.");

        List<FileSnapshot> before;
        try
        {
            before = CaptureSnapshots(set.Volumes, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArchiveBoundaryException exception)
        {
            return SuspectedDamage(exception.Message);
        }
        catch (Exception exception) when (IsInconclusiveAccess(exception))
        {
            return Inconclusive("압축파일을 읽을 수 없습니다: " + exception.Message);
        }

        ArchiveInspectionResult result;
        try
        {
            ArchiveVolumeLayout layout = EffectiveLayout(set, token);
            switch (set.Format)
            {
                case ArchiveFormat.Zip:
                    CheckZipBoundaries(set, layout, token, io);
                    break;
                case ArchiveFormat.SevenZip:
                    CheckSevenZipBoundaries(set, token, io);
                    break;
                case ArchiveFormat.Rar:
                    CheckRarSignature(set, token, io);
                    break;
                default:
                    throw new ArchiveInconclusiveException("지원하지 않는 압축 형식입니다.");
            }

            token.ThrowIfCancellationRequested();
            result = InspectWithLibrary(set, layout, token, io);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArchiveBoundaryException exception)
        {
            result = SuspectedDamage(exception.Message);
        }
        catch (ArchiveInconclusiveException exception)
        {
            result = Inconclusive(exception.Message);
        }
        catch (Exception exception) when (IsInconclusiveAccess(exception))
        {
            result = Inconclusive("압축파일을 읽을 수 없습니다: " + exception.Message);
        }

        // A file that changed or vanished while it was being inspected makes every
        // other verdict, including a boundary failure, inconclusive.
        if (!FilesUnchanged(before, token))
            return Inconclusive("검사 중 압축파일이 변경되어 결과를 확정할 수 없습니다.");
        return result;
    }

    private static ArchiveInspectionResult InspectWithLibrary(ArchiveSet set, ArchiveVolumeLayout layout,
        CancellationToken token, ArchiveIoCounter? io)
    {
        var streams = new List<Stream>();
        try
        {
            if (layout == ArchiveVolumeLayout.Concatenated && set.Volumes.Count > 1)
            {
                streams.Add(new VolumeStream(set.Volumes, io, token));
            }
            else
            {
                foreach (string path in set.Volumes)
                {
                    token.ThrowIfCancellationRequested();
                    var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
                    streams.Add(new CountingStream(file, io, token));
                    token.ThrowIfCancellationRequested();
                }
            }
            // Format-specific entry points are required for split .z01/.zip sets:
            // the first volume alone is not a recognizable standalone ZIP to the
            // auto-detecting factory.
            using IArchive archive = OpenArchive(set.Format, streams);
            token.ThrowIfCancellationRequested();

            ArchiveType expected = set.Format switch
            {
                ArchiveFormat.Zip => ArchiveType.Zip,
                ArchiveFormat.SevenZip => ArchiveType.SevenZip,
                ArchiveFormat.Rar => ArchiveType.Rar,
                _ => throw new ArchiveInconclusiveException("지원하지 않는 압축 형식입니다.")
            };
            if (archive.Type != expected)
                return SuspectedDamage($"압축 형식이 {set.Format}과 다릅니다({archive.Type}).");

            int volumeCount = 0;
            foreach (object _ in archive.Volumes)
            {
                token.ThrowIfCancellationRequested();
                volumeCount++;
                if (volumeCount > set.Volumes.Count)
                    return SuspectedDamage("압축 볼륨 수가 제공된 파일 수보다 많습니다.");
            }
            if (volumeCount == 0)
                return SuspectedDamage("압축 볼륨 메타데이터를 찾을 수 없습니다.");

            long entryCount = 0;
            foreach (IArchiveEntry entry in archive.Entries)
            {
                if ((++entryCount & 127) == 0) token.ThrowIfCancellationRequested();
                // Reading these metadata properties makes SharpCompress validate
                // split entry completeness and header ranges, without reading data.
                string? key = entry.Key;
                if (key is null)
                    return SuspectedDamage("압축 항목 이름 메타데이터가 없습니다.");
                long size = entry.Size;
                long compressedSize = entry.CompressedSize;
                _ = entry.IsDirectory;
                _ = entry.IsEncrypted;
                if (size < 0 || compressedSize < 0)
                    return SuspectedDamage($"압축 항목 '{key}'의 크기 메타데이터가 올바르지 않습니다.");
            }
            token.ThrowIfCancellationRequested();

            string summary = entryCount == 0
                ? "구조 오류 없음(빈 압축파일)"
                : $"구조 오류 없음 · 항목 {entryCount:N0}개";
            if (volumeCount > 1) summary += $" · 볼륨 {volumeCount:N0}개";
            return new ArchiveInspectionResult(ArchiveInspectionStatus.NoStructuralError,
                summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IncompleteArchiveException exception)
        {
            return SuspectedDamage("압축 구조가 잘렸거나 항목 메타데이터가 불완전합니다: " + exception.Message);
        }
        catch (InvalidFormatException exception)
        {
            return IsPasswordRelated(exception)
                ? Inconclusive("암호화된 헤더 또는 암호가 필요한 압축파일입니다: " + exception.Message)
                : SuspectedDamage("압축 헤더/형식이 올바르지 않습니다: " + exception.Message);
        }
        catch (Exception exception) when (exception is SharpCompress.Common.CryptographicException
            or System.Security.Cryptography.CryptographicException)
        {
            return Inconclusive("암호화된 헤더 또는 암호가 필요한 압축파일입니다: " + exception.Message);
        }
        catch (EndOfStreamException exception)
        {
            return SuspectedDamage("압축 헤더/데이터 경계를 읽는 중 파일 끝에 도달했습니다: " + exception.Message);
        }
        catch (ArchiveOperationException exception)
        {
            string message = exception.Message + " " + exception.InnerException?.Message;
            if (message.Contains("End of stream", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("Cannot seek to position", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("No files to open", StringComparison.OrdinalIgnoreCase))
            {
                return SuspectedDamage("압축 헤더/데이터 경계를 벗어났거나 파일이 잘렸습니다: " + exception.Message);
            }
            return Inconclusive("압축 형식을 판별하거나 열 수 없습니다: " + exception.Message);
        }
        catch (NotSupportedException exception)
        {
            return Inconclusive("지원하지 않는 압축 형식, 암호화 또는 옵션입니다: " + exception.Message);
        }
        catch (Exception exception) when (IsInconclusiveAccess(exception))
        {
            return Inconclusive("압축파일을 읽을 수 없습니다: " + exception.Message);
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException
            or OverflowException or InvalidDataException or InvalidOperationException)
        {
            return Inconclusive("압축 라이브러리가 이 구조를 해석하지 못했습니다: " + exception.Message);
        }
        finally
        {
            foreach (Stream stream in streams) stream.Dispose();
        }
    }

    private static IArchive OpenArchive(ArchiveFormat format, IReadOnlyList<Stream> streams)
    {
        bool single = streams.Count == 1;
        ReaderOptions options = ReaderOptions.ForExternalStream;
        return format switch
        {
            ArchiveFormat.Zip => single
                ? ZipArchive.OpenArchive(streams[0], options)
                : ZipArchive.OpenArchive(streams, options),
            ArchiveFormat.SevenZip => single
                ? SevenZipArchive.OpenArchive(streams[0], options)
                : SevenZipArchive.OpenArchive(streams, options),
            ArchiveFormat.Rar => single
                ? RarArchive.OpenArchive(streams[0], options)
                : RarArchive.OpenArchive(streams, options),
            _ => throw new ArchiveInconclusiveException("지원하지 않는 압축 형식입니다.")
        };
    }

    internal static ArchiveFormat? DetectFormatBySignature(ReadOnlySpan<byte> signature)
    {
        if (signature.Length >= 4 && signature[0] == 0x50 && signature[1] == 0x4B &&
            ((signature[2] == 0x03 && signature[3] == 0x04) ||
             (signature[2] == 0x05 && signature[3] == 0x06) ||
             (signature[2] == 0x07 && signature[3] == 0x08)))
            return ArchiveFormat.Zip;
        if (signature.Length >= SevenZipSignature.Length &&
            signature[..SevenZipSignature.Length].SequenceEqual(SevenZipSignature))
            return ArchiveFormat.SevenZip;
        if ((signature.Length >= Rar4Signature.Length &&
             signature[..Rar4Signature.Length].SequenceEqual(Rar4Signature)) ||
            (signature.Length >= Rar5Signature.Length &&
             signature[..Rar5Signature.Length].SequenceEqual(Rar5Signature)))
            return ArchiveFormat.Rar;
        return null;
    }

    private static ArchiveVolumeLayout EffectiveLayout(ArchiveSet set, CancellationToken token)
    {
        if (set.Layout != ArchiveVolumeLayout.Auto) return set.Layout;
        if (set.Volumes.Count <= 1) return ArchiveVolumeLayout.Single;
        if (set.Format == ArchiveFormat.SevenZip) return ArchiveVolumeLayout.Concatenated;
        if (set.Format == ArchiveFormat.Rar)
        {
            token.ThrowIfCancellationRequested();
            byte[] second = ReadFirstBytes(set.Volumes[1]);
            return DetectFormatBySignature(second) == ArchiveFormat.Rar
                ? ArchiveVolumeLayout.NativeVolumes : ArchiveVolumeLayout.Concatenated;
        }
        string first = Path.GetFileName(set.Volumes[0]);
        if (Regex.IsMatch(first, @"\.z[0-9]{2,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return ArchiveVolumeLayout.NativeVolumes;
        if (first.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && set.Volumes.Skip(1).Any(path =>
                Regex.IsMatch(Path.GetFileName(path), @"\.z[0-9]{2,}$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            return ArchiveVolumeLayout.NativeVolumes;
        return Regex.IsMatch(first, @"\.[0-9]{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? ArchiveVolumeLayout.Concatenated : ArchiveVolumeLayout.NativeVolumes;
    }

    private static byte[] ReadFirstBytes(string path)
    {
        byte[] buffer = new byte[8];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 8, FileOptions.SequentialScan);
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0) break;
            total += read;
        }
        return total == buffer.Length ? buffer : buffer[..total];
    }

    private static void CheckZipBoundaries(ArchiveSet set, ArchiveVolumeLayout layout, CancellationToken token,
        ArchiveIoCounter? io)
    {
        using var stream = new VolumeStream(set.Volumes, io, token);
        long length = stream.Length;
        if (length < 22)
            throw new ArchiveBoundaryException("ZIP 종단 레코드가 없을 정도로 파일이 짧습니다.");

        int tailLength = (int)Math.Min(length, 22L + ushort.MaxValue);
        byte[] tail = new byte[tailLength];
        ReadAt(stream, length - tailLength, tail);
        int eocdInTail = FindEndOfCentralDirectory(tail);
        if (eocdInTail < 0)
            throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 종단 레코드(EOCD)를 찾을 수 없습니다.");
        long eocdOffset = length - tailLength + eocdInTail;
        ReadOnlySpan<byte> eocd = tail.AsSpan(eocdInTail, 22);
        ulong diskNumber = U16(eocd, 4);
        ulong centralDisk = U16(eocd, 6);
        ulong entriesOnDisk = U16(eocd, 8);
        ulong totalEntries = U16(eocd, 10);
        ulong centralSize = U32(eocd, 12);
        ulong centralOffset = U32(eocd, 16);
        bool zip64 = diskNumber == 0xFFFF || centralDisk == 0xFFFF || entriesOnDisk == 0xFFFF ||
            totalEntries == 0xFFFF || centralSize == 0xFFFFFFFF || centralOffset == 0xFFFFFFFF;
        long upperBound = eocdOffset;
        bool enforceDiskRange = layout != ArchiveVolumeLayout.Concatenated;
        ulong volumeCount = (ulong)stream.VolumeStarts.Count;

        if (zip64)
        {
            if (eocdOffset < 20)
                throw new ArchiveBoundaryException("ZIP64 위치 레코드가 없습니다.");
            byte[] locator = new byte[20];
            ReadAt(stream, eocdOffset - 20, locator);
            if (!locator.AsSpan(0, 4).SequenceEqual(Zip64LocatorSignature))
                throw new ArchiveBoundaryException("ZIP64 위치 레코드가 없습니다.");
            if (enforceDiskRange)
            {
                ulong locatorDisk = U32(locator, 4);
                ulong totalDisks = U32(locator, 16);
                if (locatorDisk >= volumeCount || totalDisks == 0 || totalDisks > volumeCount)
                    throw new ArchiveBoundaryException(
                        $"ZIP64 위치 레코드의 디스크 번호/전체 디스크 수가 제공된 볼륨 수 {volumeCount}와 맞지 않습니다.");
            }
            ulong zip64Offset = U64(locator, 8);
            var zip64Candidates = new List<long>();
            AddZip64Candidate(zip64Candidates, zip64Offset, length, eocdOffset - 20);
            if (stream.VolumeStarts.Count > 0)
                AddZip64Candidate(zip64Candidates, (ulong)stream.VolumeStarts[^1] + zip64Offset, length, eocdOffset - 20);
            long zip64Absolute = -1;
            byte[] zip64Record = new byte[56];
            foreach (long candidate in zip64Candidates)
            {
                if (candidate > eocdOffset - 20 - 56) continue;
                ReadAt(stream, candidate, zip64Record);
                if (zip64Record.AsSpan(0, 4).SequenceEqual(Zip64EndSignature))
                {
                    zip64Absolute = candidate;
                    break;
                }
            }
            if (zip64Absolute < 0)
                throw new ArchiveBoundaryException("ZIP64 종단 레코드 위치가 아카이브 범위와 맞지 않습니다.");
            ulong recordSize = U64(zip64Record, 4);
            if (recordSize < 44 || recordSize > (ulong)(eocdOffset - 20 - zip64Absolute - 12))
                throw new ArchiveBoundaryException("ZIP64 종단 레코드 크기가 올바르지 않습니다.");
            diskNumber = U32(zip64Record, 16);
            centralDisk = U32(zip64Record, 20);
            entriesOnDisk = U64(zip64Record, 24);
            totalEntries = U64(zip64Record, 32);
            centralSize = U64(zip64Record, 40);
            centralOffset = U64(zip64Record, 48);
            upperBound = zip64Absolute;
        }

        if (entriesOnDisk > totalEntries)
            throw new ArchiveBoundaryException("ZIP 디스크별 항목 수가 전체 항목 수보다 큽니다.");
        if (enforceDiskRange)
        {
            if (diskNumber >= volumeCount)
                throw new ArchiveBoundaryException(
                    $"ZIP 마지막 디스크 번호 {diskNumber}가 제공된 볼륨 수 {volumeCount}를 벗어났습니다.");
            if (centralDisk >= volumeCount)
                throw new ArchiveBoundaryException(
                    $"ZIP 중앙 디렉터리 시작 디스크 {centralDisk}가 제공된 볼륨 수 {volumeCount}를 벗어났습니다.");
            if (centralDisk > diskNumber)
                throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 시작 디스크가 마지막 디스크보다 큽니다.");
        }
        if (centralDisk == diskNumber && entriesOnDisk != totalEntries)
            throw new ArchiveBoundaryException("ZIP 중앙 디렉터리의 항목 수가 서로 일치하지 않습니다.");
        if (centralSize > (ulong)length || centralOffset > (ulong)length)
            throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 위치/크기가 아카이브 범위를 벗어났습니다.");

        // Split ZIP writers differ: some offsets are relative to the archive start,
        // others to the disk holding the central directory. Accept only a candidate
        // whose bounds and signature are actually valid.
        var directoryCandidates = new List<long>();
        AddUnique(directoryCandidates, (long)centralOffset);
        if (centralDisk < (ulong)stream.VolumeStarts.Count)
            AddUnique(directoryCandidates, stream.VolumeStarts[(int)centralDisk] + (long)centralOffset);
        long directoryAbsolute = -1;
        foreach (long candidate in directoryCandidates)
        {
            if (candidate < 0 || candidate > upperBound || centralSize > (ulong)(upperBound - candidate)) continue;
            if (totalEntries == 0)
            {
                if (centralSize != 0) continue;
                directoryAbsolute = candidate;
                break;
            }
            if (centralSize < 46 || candidate + 46 > length) continue;
            byte[] signature = new byte[4];
            ReadAt(stream, candidate, signature);
            if (!signature.AsSpan().SequenceEqual(ZipCentralSignature)) continue;
            directoryAbsolute = candidate;
            break;
        }
        if (directoryAbsolute < 0)
            throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 위치/크기가 아카이브 범위와 맞지 않습니다.");
        if (totalEntries > centralSize / 46)
            throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 항목 수가 디렉터리 크기보다 많습니다.");

        long directoryEnd = directoryAbsolute + (long)centralSize;
        long position = directoryAbsolute;
        byte[] fixedHeader = new byte[46];
        byte[] localHeader = new byte[30];
        for (ulong index = 0; index < totalEntries; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            if (position + 46 > directoryEnd)
                throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 항목 수와 디렉터리 크기가 일치하지 않습니다.");
            ReadAt(stream, position, fixedHeader);
            if (!fixedHeader.AsSpan(0, 4).SequenceEqual(ZipCentralSignature))
                throw new ArchiveBoundaryException($"ZIP 중앙 디렉터리 항목 {index + 1}의 서명이 올바르지 않습니다.");
            ulong compressedSize = U32(fixedHeader, 20);
            ulong uncompressedSize = U32(fixedHeader, 24);
            ushort nameLength = U16(fixedHeader, 28);
            ushort extraLength = U16(fixedHeader, 30);
            ushort commentLength = U16(fixedHeader, 32);
            ulong entryDisk = U16(fixedHeader, 34);
            ulong localOffset = U32(fixedHeader, 42);
            long recordLength = 46L + nameLength + extraLength + commentLength;
            if (position + recordLength > directoryEnd)
                throw new ArchiveBoundaryException($"ZIP 중앙 디렉터리 항목 {index + 1}이 디렉터리 범위를 넘습니다.");

            bool needUncompressed = uncompressedSize == 0xFFFFFFFF;
            bool needCompressed = compressedSize == 0xFFFFFFFF;
            bool needOffset = localOffset == 0xFFFFFFFF;
            bool needDisk = entryDisk == 0xFFFF;
            if (needUncompressed || needCompressed || needOffset || needDisk)
            {
                if (extraLength == 0)
                    throw new ArchiveBoundaryException($"ZIP 항목 {index + 1}에 필요한 ZIP64 확장 필드가 없습니다.");
                byte[] extra = new byte[extraLength];
                ReadAt(stream, position + 46 + nameLength, extra);
                ApplyZip64Extra(extra, needUncompressed, needCompressed, needOffset, needDisk,
                    ref uncompressedSize, ref compressedSize, ref localOffset, ref entryDisk);
            }
            if (enforceDiskRange && entryDisk >= volumeCount)
                throw new ArchiveBoundaryException(
                    $"ZIP 항목 {index + 1}이 참조하는 디스크 {entryDisk}가 제공된 볼륨 수 {volumeCount}를 벗어났습니다.");

            if (compressedSize > (ulong)directoryAbsolute || localOffset > (ulong)directoryAbsolute)
                throw new ArchiveBoundaryException($"ZIP 항목 {index + 1}의 데이터/로컬 헤더 위치가 중앙 디렉터리 범위를 넘습니다.");
            var localCandidates = new List<long>();
            AddUnique(localCandidates, (long)localOffset);
            if (entryDisk < (ulong)stream.VolumeStarts.Count)
                AddUnique(localCandidates, stream.VolumeStarts[(int)entryDisk] + (long)localOffset);
            bool localValid = false;
            string localProblem = "로컬 헤더를 찾을 수 없습니다.";
            foreach (long candidate in localCandidates)
            {
                if (candidate < 0 || candidate > directoryAbsolute - 30)
                {
                    localProblem = "로컬 헤더 위치가 중앙 디렉터리 범위를 벗어났습니다.";
                    continue;
                }
                ReadAt(stream, candidate, localHeader);
                if (!localHeader.AsSpan(0, 4).SequenceEqual(ZipLocalSignature))
                {
                    localProblem = "로컬 헤더 서명이 올바르지 않습니다.";
                    continue;
                }
                ushort localNameLength = U16(localHeader, 26);
                ushort localExtraLength = U16(localHeader, 28);
                ulong dataStart = (ulong)candidate + 30 + localNameLength + localExtraLength;
                if (dataStart > (ulong)directoryAbsolute)
                {
                    localProblem = "로컬 헤더 확장 영역이 중앙 디렉터리 범위를 넘습니다.";
                    continue;
                }
                if (compressedSize > (ulong)directoryAbsolute - dataStart)
                {
                    localProblem = "압축 데이터 범위가 중앙 디렉터리 범위를 넘습니다.";
                    continue;
                }
                localValid = true;
                break;
            }
            if (!localValid)
                throw new ArchiveBoundaryException($"ZIP 항목 {index + 1}의 로컬 헤더/데이터 범위가 올바르지 않습니다: {localProblem}");
            position += recordLength;
        }

        if (position != directoryEnd)
        {
            if (directoryEnd - position < 6)
                throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 크기와 항목 합계가 일치하지 않습니다.");
            byte[] signature = new byte[4];
            ReadAt(stream, position, signature);
            if (BinaryPrimitives.ReadUInt32LittleEndian(signature) != 0x05054B50)
                throw new ArchiveBoundaryException("ZIP 중앙 디렉터리 크기와 항목 합계가 일치하지 않습니다.");
        }
    }

    private static void AddZip64Candidate(List<long> candidates, ulong offset, long length, long limit)
    {
        if (offset > (ulong)Math.Max(0, limit - 56)) return;
        AddUnique(candidates, (long)offset);
    }

    private static void AddUnique(List<long> values, long value)
    {
        if (!values.Contains(value)) values.Add(value);
    }

    private static int FindEndOfCentralDirectory(ReadOnlySpan<byte> tail)
    {
        for (int index = tail.Length - 22; index >= 0; index--)
        {
            if (tail[index] != 0x50 || tail[index + 1] != 0x4B || tail[index + 2] != 0x05 || tail[index + 3] != 0x06)
                continue;
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(index + 20, 2));
            if (commentLength != tail.Length - index - 22) continue;
            return index;
        }
        return -1;
    }

    private static void ApplyZip64Extra(byte[] extra, bool needUncompressed, bool needCompressed,
        bool needOffset, bool needDisk, ref ulong uncompressedSize, ref ulong compressedSize,
        ref ulong localOffset, ref ulong entryDisk)
    {
        int position = 0;
        while (position + 4 <= extra.Length)
        {
            ushort identifier = U16(extra, position);
            ushort size = U16(extra, position + 2);
            position += 4;
            if (position + size > extra.Length)
                throw new ArchiveBoundaryException("ZIP 확장 필드 길이가 손상되었습니다.");
            if (identifier != 0x0001)
            {
                position += size;
                continue;
            }
            int cursor = position;
            int end = position + size;
            if (needUncompressed)
            {
                RequireZip64Field(cursor, 8, end);
                uncompressedSize = U64(extra, cursor);
                cursor += 8;
            }
            if (needCompressed)
            {
                RequireZip64Field(cursor, 8, end);
                compressedSize = U64(extra, cursor);
                cursor += 8;
            }
            if (needOffset)
            {
                RequireZip64Field(cursor, 8, end);
                localOffset = U64(extra, cursor);
                cursor += 8;
            }
            if (needDisk)
            {
                RequireZip64Field(cursor, 4, end);
                entryDisk = U32(extra, cursor);
            }
            return;
        }
        throw new ArchiveBoundaryException("ZIP64 확장 필드를 찾지 못했습니다.");
    }

    private static void RequireZip64Field(int cursor, int length, int end)
    {
        if (cursor > end - length)
            throw new ArchiveBoundaryException("ZIP64 확장 필드가 필요한 크기 값을 담고 있지 않습니다.");
    }

    private static void CheckSevenZipBoundaries(ArchiveSet set, CancellationToken token, ArchiveIoCounter? io)
    {
        using var stream = new VolumeStream(set.Volumes, io, token);
        if (stream.Length < 32)
            throw new ArchiveBoundaryException("7z 시작 헤더가 없을 정도로 파일이 짧습니다.");
        byte[] header = new byte[32];
        ReadAt(stream, 0, header);
        if (!header.AsSpan(0, 6).SequenceEqual(SevenZipSignature))
            throw new ArchiveBoundaryException("7z 서명이 올바르지 않습니다.");
        if (header[6] != 0)
            throw new ArchiveInconclusiveException($"지원하지 않는 7z 형식 버전입니다({header[6]}.{header[7]}).");
        if (Crc32(header.AsSpan(12, 20), token) != U32(header, 8))
            throw new ArchiveBoundaryException("7z 시작 헤더 CRC가 일치하지 않습니다.");
        ulong nextOffset = U64(header, 12);
        ulong nextSize = U64(header, 20);
        uint nextCrc = U32(header, 28);
        ulong payloadLength = (ulong)stream.Length - 32;
        if (nextSize > payloadLength || nextOffset > payloadLength - nextSize)
            throw new ArchiveBoundaryException("7z 다음 헤더 위치/크기가 아카이브 범위를 벗어났습니다.");
        if (nextSize > (ulong)MaxSevenZipHeaderBytes)
            throw new ArchiveInconclusiveException("7z 다음 헤더가 빠른 검사 한도를 초과합니다.");
        if (nextSize > 0)
        {
            token.ThrowIfCancellationRequested();
            byte[] nextHeader = new byte[(int)nextSize];
            ReadAt(stream, 32 + (long)nextOffset, nextHeader);
            if (Crc32(nextHeader, token) != nextCrc)
                throw new ArchiveBoundaryException("7z 다음 헤더 CRC가 일치하지 않습니다.");
        }
        else if (nextCrc != 0)
        {
            throw new ArchiveBoundaryException("7z 다음 헤더 CRC가 0이 아닙니다.");
        }
    }

    private static void CheckRarSignature(ArchiveSet set, CancellationToken token, ArchiveIoCounter? io)
    {
        using FileStream first = new(set.Volumes[0], FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        Span<byte> signature = stackalloc byte[8];
        int read = first.Read(signature);
        io?.AddRead(read);
        bool rar4 = read >= Rar4Signature.Length && signature[..Rar4Signature.Length].SequenceEqual(Rar4Signature);
        bool rar5 = read >= Rar5Signature.Length && signature[..Rar5Signature.Length].SequenceEqual(Rar5Signature);
        if (!rar4 && !rar5)
            throw new ArchiveBoundaryException("RAR 서명이 올바르지 않습니다.");
        ValidateRarVolumeNames(set.Volumes);
        foreach (string path in set.Volumes.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            if (new FileInfo(path).Length == 0)
                throw new ArchiveBoundaryException("RAR 볼륨 파일 크기가 0바이트입니다: " + path);
        }
    }

    /// <summary>Named sequential volumes must not skip a number inside the supplied set.</summary>
    private static void ValidateRarVolumeNames(IReadOnlyList<string> volumes)
    {
        string first = Path.GetFileName(volumes[0]);
        Match part = Regex.Match(first, @"^(?<base>.*)\.part(?<n>[0-9]+)\.rar$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (part.Success)
        {
            long expected = 1;
            foreach (string volume in volumes)
            {
                Match match = Regex.Match(Path.GetFileName(volume), @"^(?<base>.*)\.part(?<n>[0-9]+)\.rar$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success ||
                    !string.Equals(match.Groups["base"].Value, part.Groups["base"].Value,
                        StringComparison.OrdinalIgnoreCase))
                    throw new ArchiveBoundaryException("RAR 파트 볼륨 이름이 서로 같은 세트가 아닙니다.");
                ArchiveSetResolver.VolumeNumber number =
                    ArchiveSetResolver.ParseVolumeNumber(match.Groups["n"].Value);
                if (number.Oversized || number.Value != expected)
                    throw new ArchiveBoundaryException(expected == 1
                        ? "첫 RAR 파트 볼륨(.part1)이 아닌 파일에서 시작하거나 볼륨 번호가 너무 큽니다."
                        : "RAR 파트 볼륨 번호가 연속되지 않거나 볼륨이 누락되었습니다.");
                expected++;
            }
            return;
        }

        if (volumes.Count < 2) return;
        Match numbered = Regex.Match(first, @"^(?<base>.*)\.(?<n>[0-9]+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (numbered.Success)
        {
            long expected = 1;
            foreach (string volume in volumes)
            {
                Match match = Regex.Match(Path.GetFileName(volume), @"^(?<base>.*)\.(?<n>[0-9]+)$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success ||
                    !string.Equals(match.Groups["base"].Value, numbered.Groups["base"].Value,
                        StringComparison.OrdinalIgnoreCase))
                    throw new ArchiveBoundaryException("RAR 숫자 볼륨 이름이 서로 같은 세트가 아닙니다.");
                ArchiveSetResolver.VolumeNumber number =
                    ArchiveSetResolver.ParseVolumeNumber(match.Groups["n"].Value);
                if (number.Oversized || number.Value != expected)
                    throw new ArchiveBoundaryException("RAR 볼륨 번호가 연속되지 않거나 볼륨이 누락되었습니다.");
                expected++;
            }
            return;
        }

        if (first.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
        {
            long expectedIndex = 1;
            foreach (string volume in volumes.Skip(1))
            {
                Match match = Regex.Match(Path.GetFileName(volume), @"^(?<base>.*)\.(?<letter>[r-z])(?<n>[0-9]{2})$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success ||
                    !string.Equals(match.Groups["base"].Value, Path.GetFileNameWithoutExtension(first),
                        StringComparison.OrdinalIgnoreCase))
                    throw new ArchiveBoundaryException("RAR 볼륨 번호가 연속되지 않거나 볼륨이 누락되었습니다.");
                ArchiveSetResolver.VolumeNumber number =
                    ArchiveSetResolver.ParseVolumeNumber(match.Groups["n"].Value);
                int letter = char.ToLowerInvariant(match.Groups["letter"].Value[0]) - 'r';
                if (number.Oversized || number.Value > 99 ||
                    1L + letter * 100L + number.Value != expectedIndex)
                    throw new ArchiveBoundaryException("RAR 볼륨 번호가 연속되지 않거나 볼륨이 누락되었습니다.");
                expectedIndex++;
            }
        }
    }

    private static List<FileSnapshot> CaptureSnapshots(IReadOnlyList<string> volumes, CancellationToken token)
    {
        var snapshots = new List<FileSnapshot>(volumes.Count);
        foreach (string path in volumes)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
                throw new ArchiveBoundaryException("압축 볼륨 경로가 비어 있습니다.");
            FileInfo info;
            try { info = new FileInfo(path); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            { throw new ArchiveBoundaryException("압축 볼륨 경로가 올바르지 않습니다: " + exception.Message); }
            if (Directory.Exists(path))
                throw new ArchiveBoundaryException("압축 볼륨 경로가 파일이 아니라 폴더입니다: " + path);
            long length;
            DateTime lastWriteTimeUtc;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
                token.ThrowIfCancellationRequested();
                length = stream.Length;
                info.Refresh();
                lastWriteTimeUtc = info.LastWriteTimeUtc;
                token.ThrowIfCancellationRequested();
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            { throw new ArchiveBoundaryException("압축 볼륨 파일이 없습니다: " + path); }
            if (length == 0)
                throw new ArchiveBoundaryException("압축 볼륨 파일 크기가 0바이트입니다: " + path);
            snapshots.Add(new FileSnapshot(path, length, lastWriteTimeUtc));
        }
        return snapshots;
    }

    private static bool FilesUnchanged(IReadOnlyList<FileSnapshot> snapshots, CancellationToken token)
    {
        try
        {
            foreach (FileSnapshot snapshot in snapshots)
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(snapshot.Path);
                if (!info.Exists || info.Length != snapshot.Length || info.LastWriteTimeUtc != snapshot.LastWriteTimeUtc)
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (IsInconclusiveAccess(exception))
        {
            return false;
        }
    }

    private static bool IsPasswordRelated(InvalidFormatException exception)
    {
        string text = exception.Message + " " + exception.InnerException?.Message;
        return text.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("encrypted", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("encryption", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("암호", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInconclusiveAccess(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException;

    private static ArchiveInspectionResult SuspectedDamage(string reason) =>
        new(ArchiveInspectionStatus.SuspectedDamage, reason);

    private static ArchiveInspectionResult Inconclusive(string reason) =>
        new(ArchiveInspectionStatus.Inconclusive, reason);

    private static void ReadAt(Stream stream, long offset, Span<byte> buffer)
    {
        if (offset < 0 || buffer.Length > stream.Length || offset > stream.Length - buffer.Length)
            throw new ArchiveBoundaryException("압축 구조가 가리키는 범위가 파일 크기를 벗어났습니다.");
        stream.Position = offset;
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0)
                throw new ArchiveBoundaryException("압축 구조를 읽는 중 파일 끝에 도달했습니다.");
            total += read;
        }
    }

    private static ushort U16(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset, 2));

    private static uint U32(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));

    private static ulong U64(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset, 8));

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint value = index;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> data, CancellationToken token = default)
    {
        uint crc = 0xFFFFFFFFu;
        int examined = 0;
        foreach (byte value in data)
        {
            if ((++examined & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    private sealed record FileSnapshot(string Path, long Length, DateTime LastWriteTimeUtc);

    private sealed class ArchiveBoundaryException(string message) : Exception(message);

    private sealed class ArchiveInconclusiveException(string message) : Exception(message);

    /// <summary>Counts reads and seeks the archive library performs through the supplied volumes.</summary>
    private sealed class CountingStream(Stream inner, ArchiveIoCounter? counter, CancellationToken token) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set
            {
                token.ThrowIfCancellationRequested();
                counter?.AddSeek();
                inner.Position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            int read = inner.Read(buffer, offset, count);
            counter?.AddRead(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int read = inner.Read(buffer);
            counter?.AddRead(read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            token.ThrowIfCancellationRequested();
            counter?.AddSeek();
            return inner.Seek(offset, origin);
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Read-only concatenation of volumes used for logical ZIP/7z offsets.</summary>
    private sealed class VolumeStream : Stream
    {
        private readonly FileStream[] streams;
        private readonly long[] starts;
        private readonly long[] lengths;
        private readonly long length;
        private readonly ArchiveIoCounter? counter;
        private readonly CancellationToken token;
        private long position;
        private bool disposed;

        internal VolumeStream(IReadOnlyList<string> paths, ArchiveIoCounter? counter, CancellationToken token)
        {
            this.counter = counter;
            this.token = token;
            streams = new FileStream[paths.Count];
            starts = new long[paths.Count];
            lengths = new long[paths.Count];
            try
            {
                long total = 0;
                for (int index = 0; index < paths.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    starts[index] = total;
                    streams[index] = new FileStream(paths[index], FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
                    lengths[index] = streams[index].Length;
                    total = checked(total + lengths[index]);
                    token.ThrowIfCancellationRequested();
                }
                length = total;
            }
            catch
            {
                for (int index = 0; index < streams.Length; index++) streams[index]?.Dispose();
                throw;
            }
        }

        internal IReadOnlyList<long> VolumeStarts => starts;
        public override bool CanRead => !disposed;
        public override bool CanSeek => !disposed;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => position;
            set
            {
                token.ThrowIfCancellationRequested();
                if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value));
                if (value != position) counter?.AddSeek();
                position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(buffer);
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
            int totalRead = 0;
            while (count > 0 && position < length)
            {
                int index = SegmentOf(position);
                long within = position - starts[index];
                FileStream source = streams[index];
                long expectedLength = lengths[index];
                VolumeReadHookForTests?.Invoke(source.Name);
                if (within >= expectedLength)
                    throw new ArchiveInconclusiveException("검사 중 볼륨 파일의 경계가 변경되었습니다: " + source.Name);
                if (source.Length != expectedLength)
                    throw new ArchiveInconclusiveException("검사 중 볼륨 파일 크기가 변경되었습니다: " + source.Name);
                source.Position = within;
                int chunk = (int)Math.Min(count, expectedLength - within);
                int read = source.Read(buffer, offset, chunk);
                if (read <= 0)
                    throw new ArchiveInconclusiveException("검사 중 볼륨 파일이 예상보다 일찍 끝났습니다: " + source.Name);
                counter?.AddRead(read);
                offset += read;
                count -= read;
                position += read;
                totalRead += read;
            }
            return totalRead;
        }

        private int SegmentOf(long target)
        {
            int low = 0, high = starts.Length - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (starts[middle] <= target) low = middle;
                else high = middle - 1;
            }
            return low;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            token.ThrowIfCancellationRequested();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0 || target > length) throw new IOException("Seek outside the logical archive.");
            counter?.AddSeek();
            position = target;
            return position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                foreach (FileStream stream in streams) stream.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
