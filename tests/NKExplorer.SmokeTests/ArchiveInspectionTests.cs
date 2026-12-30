using System.IO.Compression;
using System.Text;
using NKExplorer.Core;
using NKExplorer.UI;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>Format-by-format structural inspection checks against generated and attributed fixtures.</summary>
internal static class ArchiveInspectionTests
{
    internal static Task TestFormatsAndFixtures(string sandbox)
    {
        TestZip(sandbox);
        TestSevenZip(sandbox);
       TestRar(sandbox);
       TestCommonErrors(sandbox);
        TestFileShrinksDuringInspection(sandbox);
        string notices = Dialogs.LoadThirdPartyNotices();
        Check(notices.Contains("SharpCompress 0.50.12", StringComparison.Ordinal) &&
            notices.Contains("The MIT License (MIT)", StringComparison.Ordinal) &&
            notices.Contains("Adam Hathcock", StringComparison.Ordinal) &&
            notices.Contains("test archive fixtures", StringComparison.OrdinalIgnoreCase),
            "The embedded third-party notices were missing or incomplete.");
        return Task.CompletedTask;
    }

    private static void TestZip(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-zip");
        Directory.CreateDirectory(root);
        byte[] payload = Encoding.UTF8.GetBytes("PAYLOAD-MARKER-" + new string('x', 128));
        string normal = Path.Combine(root, "normal.zip");
        CreateZip(normal, [("one.txt", Encoding.UTF8.GetBytes("hello")), ("folder/two.txt", payload)]);
        CheckStatus(InspectSingle(ArchiveFormat.Zip, normal), ArchiveInspectionStatus.NoStructuralError, "normal ZIP");

        string empty = Path.Combine(root, "empty.zip");
        CreateZip(empty, []);
        ArchiveInspectionResult emptyResult = InspectSingle(ArchiveFormat.Zip, empty);
        CheckStatus(emptyResult, ArchiveInspectionStatus.NoStructuralError, "empty ZIP");
        Check(emptyResult.Reason.Contains("빈 압축파일", StringComparison.Ordinal),
            "An empty ZIP was not reported as an empty archive: " + emptyResult.Reason);

        string truncated = Path.Combine(root, "truncated.zip");
        CopyWithoutTail(normal, truncated, 10);
        CheckStatus(InspectSingle(ArchiveFormat.Zip, truncated), ArchiveInspectionStatus.SuspectedDamage, "truncated ZIP");

        string noDirectory = Path.Combine(root, "no-central-directory.zip");
        byte[] broken = File.ReadAllBytes(normal);
        int central = IndexOf(broken, "PK\u0001\u0002"u8);
        Check(central >= 0, "The generated ZIP central directory signature was not found.");
        broken[central + 2] ^= 0x7F;
        File.WriteAllBytes(noDirectory, broken);
        CheckStatus(InspectSingle(ArchiveFormat.Zip, noDirectory), ArchiveInspectionStatus.SuspectedDamage,
            "ZIP with a corrupt central directory");

        // Only the body is modified: structure still passes; full CRC is deliberately not checked.
        string bodyOnly = Path.Combine(root, "body-modified.zip");
        byte[] modified = File.ReadAllBytes(normal);
        int data = IndexOf(modified, "PAYLOAD-MARKER-"u8);
        Check(data >= 0, "The stored ZIP body marker was not found.");
        modified[data + 4] ^= 0xFF;
        File.WriteAllBytes(bodyOnly, modified);
        CheckStatus(InspectSingle(ArchiveFormat.Zip, bodyOnly), ArchiveInspectionStatus.NoStructuralError,
            "ZIP with only its stored body modified");

        // An 8 MiB stored body must not be read to validate the archive structure.
        string large = Path.Combine(root, "large-uncompressed.zip");
        byte[] largeBody = new byte[8 * 1024 * 1024];
        new Random(11).NextBytes(largeBody);
        CreateZip(large, [("large.bin", largeBody)]);
        var counter = new ArchiveStructureInspector.ArchiveIoCounter();
        ArchiveInspectionResult largeResult = ArchiveStructureInspector.Inspect(
            new ArchiveSet(ArchiveFormat.Zip, large, [large]), CancellationToken.None, counter);
        CheckStatus(largeResult, ArchiveInspectionStatus.NoStructuralError, "8 MiB stored ZIP");
        Check(counter.BytesRead < 1024 * 1024,
            $"ZIP structure inspection read {counter.BytesRead:N0} bytes of an 8 MiB stored body.");
        Check(counter.SeekCalls > 0 && counter.ReadCalls > 0,
            "ZIP structure inspection did not report its header reads and seeks.");
        Console.WriteLine($"  INFO 8 MiB stored ZIP: {counter.BytesRead:N0} bytes read, " +
            $"{counter.ReadCalls} reads, {counter.SeekCalls} seeks");

        string z01 = Fixture("Zip", "Infozip.nocomp.multi.z01");
        string zip = Fixture("Zip", "Infozip.nocomp.multi.zip");
        CheckStatus(InspectSet(ArchiveFormat.Zip, zip, z01, zip), ArchiveInspectionStatus.NoStructuralError,
            "real split ZIP (z01 + zip)");
        CheckStatus(InspectSet(ArchiveFormat.Zip, z01, z01), ArchiveInspectionStatus.SuspectedDamage,
            "split ZIP missing its last volume");
        CheckStatus(InspectSet(ArchiveFormat.Zip, zip, zip), ArchiveInspectionStatus.SuspectedDamage,
            "split ZIP missing its first volume");
    }

    private static void TestSevenZip(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-7z");
        Directory.CreateDirectory(root);
        string normal = Path.Combine(root, "normal.7z");
        byte[] random = new byte[4096];
        new Random(23).NextBytes(random);
        CreateSevenZip(normal, [("one.txt", Encoding.UTF8.GetBytes("hello 7z")), ("two.bin", random)]);
        CheckStatus(InspectSingle(ArchiveFormat.SevenZip, normal), ArchiveInspectionStatus.NoStructuralError, "normal 7z");

        string truncated = Path.Combine(root, "truncated.7z");
        CopyWithoutTail(normal, truncated, 10);
        CheckStatus(InspectSingle(ArchiveFormat.SevenZip, truncated), ArchiveInspectionStatus.SuspectedDamage,
            "truncated 7z");

        string corruptHeader = Path.Combine(root, "corrupt-header.7z");
        byte[] corrupt = File.ReadAllBytes(normal);
        corrupt[12] ^= 0x20;
        File.WriteAllBytes(corruptHeader, corrupt);
        CheckStatus(InspectSingle(ArchiveFormat.SevenZip, corruptHeader), ArchiveInspectionStatus.SuspectedDamage,
            "7z with a corrupt start header");

        string[] parts = Split(normal, Path.Combine(root, "split.7z"), 700);
        Check(parts.Length >= 3, "The 7z split fixture did not produce at least three volumes.");
        CheckStatus(InspectSet(ArchiveFormat.SevenZip, Path.Combine(root, "split.7z.001"), parts),
            ArchiveInspectionStatus.NoStructuralError, "valid split 7z");
        CheckStatus(InspectSet(ArchiveFormat.SevenZip, Path.Combine(root, "split.7z.001"), parts[..^1]),
            ArchiveInspectionStatus.SuspectedDamage, "split 7z missing its last volume");
        string[] missingMiddle = parts.Where((_, index) => index != 1).ToArray();
        CheckStatus(InspectSet(ArchiveFormat.SevenZip, Path.Combine(root, "split.7z.001"), missingMiddle),
            ArchiveInspectionStatus.SuspectedDamage, "split 7z missing a middle volume");
        CheckStatus(InspectSet(ArchiveFormat.SevenZip, Path.Combine(root, "split.7z.002"), parts[1..]),
            ArchiveInspectionStatus.SuspectedDamage, "split 7z missing its first volume");
        // This sample has encrypted file bodies but a readable header/list; structural scope reports clean.
        CheckStatus(InspectSingle(ArchiveFormat.SevenZip, Fixture("SevenZip", "7zip-content-encrypted.7z")),
            ArchiveInspectionStatus.NoStructuralError, "7z with encrypted content but readable entries");
    }

    private static void TestRar(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-rar");
        Directory.CreateDirectory(root);
        CheckStatus(InspectSingle(ArchiveFormat.Rar, Fixture("Rar", "Rar4.single.rar")),
            ArchiveInspectionStatus.NoStructuralError, "RAR4 single volume");
        CheckStatus(InspectSingle(ArchiveFormat.Rar, Fixture("Rar", "Rar5.single.rar")),
            ArchiveInspectionStatus.NoStructuralError, "RAR5 single volume");

        string truncatedRar4 = Path.Combine(root, "rar4-truncated.rar");
        CopyWithoutTail(Fixture("Rar", "Rar4.single.rar"), truncatedRar4, 120);
        CheckStatus(InspectSingle(ArchiveFormat.Rar, truncatedRar4), ArchiveInspectionStatus.SuspectedDamage,
            "truncated RAR4");
        string truncatedRar5 = Path.Combine(root, "rar5-truncated.rar");
        CopyWithoutTail(Fixture("Rar", "Rar5.single.rar"), truncatedRar5, 120);
        CheckStatus(InspectSingle(ArchiveFormat.Rar, truncatedRar5), ArchiveInspectionStatus.SuspectedDamage,
            "truncated RAR5");

        string[] rar4 = Enumerable.Range(1, 7)
            .Select(index => Fixture("Rar", $"Rar4.multi.part{index:D2}.rar")).ToArray();
        CheckStatus(InspectSet(ArchiveFormat.Rar, rar4[0], rar4), ArchiveInspectionStatus.NoStructuralError,
            "RAR4 multi-volume");
        CheckStatus(InspectSet(ArchiveFormat.Rar, rar4[0], rar4[..^1]), ArchiveInspectionStatus.SuspectedDamage,
            "RAR4 multi-volume missing its last part");
        CheckStatus(InspectSet(ArchiveFormat.Rar, rar4[0], rar4.Where((_, index) => index != 2).ToArray()),
            ArchiveInspectionStatus.SuspectedDamage, "RAR4 multi-volume missing a middle part");

        string[] rar5 = Enumerable.Range(1, 6)
            .Select(index => Fixture("Rar", $"Rar5.multi.part{index:D2}.rar")).ToArray();
        CheckStatus(InspectSet(ArchiveFormat.Rar, rar5[0], rar5), ArchiveInspectionStatus.NoStructuralError,
            "RAR5 multi-volume");
        CheckStatus(InspectSet(ArchiveFormat.Rar, rar5[0], rar5[..^1]), ArchiveInspectionStatus.SuspectedDamage,
            "RAR5 multi-volume missing its last part");
        CheckStatus(InspectSet(ArchiveFormat.Rar, rar5[0], rar5.Where((_, index) => index != 2).ToArray()),
            ArchiveInspectionStatus.SuspectedDamage, "RAR5 multi-volume missing a middle part");

        CheckStatus(InspectSingle(ArchiveFormat.Rar, Fixture("Rar", "Rar5.header-encrypted.rar")),
            ArchiveInspectionStatus.Inconclusive, "RAR5 header-encrypted archive");
    }

    private static void TestCommonErrors(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-common");
        Directory.CreateDirectory(root);
        string missing = Path.Combine(root, "missing.zip");
        AccountResult(InspectSingle(ArchiveFormat.Zip, missing), ArchiveInspectionStatus.SuspectedDamage,
            "missing volume");

        string zero = Path.Combine(root, "zero.7z");
        File.WriteAllBytes(zero, []);
        CheckStatus(InspectSingle(ArchiveFormat.SevenZip, zero), ArchiveInspectionStatus.SuspectedDamage,
            "zero-byte volume");

        string shared = Path.Combine(root, "shared.zip");
        CreateZip(shared, [("a.txt", Encoding.UTF8.GetBytes("a"))]);
        using (var exclusive = new FileStream(shared, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            CheckStatus(InspectSingle(ArchiveFormat.Zip, shared), ArchiveInspectionStatus.Inconclusive,
                "archive locked by another process");
        }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool cancelled = false;
        try
        {
            ArchiveStructureInspector.Inspect(new ArchiveSet(ArchiveFormat.Zip, shared, [shared]), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Check(cancelled, "A cancelled structural inspection did not stop.");
    }

    private static void TestFileShrinksDuringInspection(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-shrink");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "shrinking.zip");
        byte[] body = new byte[512 * 1024];
        new Random(71).NextBytes(body);
        CreateZip(path, [("body.bin", body)]);
        int fired = 0;
        ArchiveStructureInspector.VolumeReadHookForTests = _ =>
        {
            if (Interlocked.Exchange(ref fired, 1) != 0) return;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.SetLength(stream.Length / 2);
        };
        try
        {
            Task<ArchiveInspectionResult> inspection = Task.Run(() => ArchiveStructureInspector.Inspect(
                new ArchiveSet(ArchiveFormat.Zip, path, [path], ArchiveVolumeLayout.Single), CancellationToken.None));
            Check(inspection.Wait(TimeSpan.FromSeconds(10)), "Inspection hung after the archive shrank mid-read.");
            CheckStatus(inspection.Result, ArchiveInspectionStatus.Inconclusive, "archive shrinking during inspection");
            Check(fired == 1, "The shrink-during-inspection fixture did not run.");
        }
        finally
        {
            ArchiveStructureInspector.VolumeReadHookForTests = null;
        }
    }

    internal static void CheckStatus(ArchiveInspectionResult result, ArchiveInspectionStatus expected, string context) =>
        Check(result.Status == expected, $"{context}: expected {expected}, got {result.Status} ({result.Reason})");

    private static void AccountResult(ArchiveInspectionResult result, ArchiveInspectionStatus expected, string context) =>
        CheckStatus(result, expected, context);

    private static ArchiveInspectionResult InspectSingle(ArchiveFormat format, string path) =>
        ArchiveStructureInspector.Inspect(new ArchiveSet(format, path, [path]), CancellationToken.None);

    private static ArchiveInspectionResult InspectSet(ArchiveFormat format, string representative, params string[] volumes) =>
        ArchiveStructureInspector.Inspect(new ArchiveSet(format, representative, volumes), CancellationToken.None);

    internal static string Fixture(params string[] parts) =>
        Path.Combine([AppContext.BaseDirectory, "Fixtures", "Archives", .. parts]);

    internal static void CreateZip(string path, IReadOnlyList<(string Name, byte[] Data)> entries)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false);
        foreach ((string name, byte[] data) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
            using Stream stream = entry.Open();
            stream.Write(data);
        }
    }

    internal static void CreateSevenZip(string path, IReadOnlyList<(string Name, byte[] Data)> entries)
    {
        var options = new SevenZipWriterOptions(CompressionType.LZMA2) { CompressHeader = true, LeaveStreamOpen = true };
        using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using IWriter writer = SevenZipWriter.OpenWriter(file, options);
        foreach ((string name, byte[] data) in entries)
        {
            using var source = new MemoryStream(data);
            writer.Write(name, source, DateTime.UtcNow);
        }
    }

    internal static string[] Split(string source, string basePath, int chunkSize)
    {
        byte[] data = File.ReadAllBytes(source);
        int count = Math.Max(1, (data.Length + chunkSize - 1) / chunkSize);
        int width = Math.Max(3, count.ToString().Length);
        string[] parts = new string[count];
        for (int index = 0; index < count; index++)
        {
            string path = basePath + "." + (index + 1).ToString(new string('0', width));
            int offset = index * chunkSize;
            int length = Math.Min(chunkSize, data.Length - offset);
            File.WriteAllBytes(path, data.AsSpan(offset, length).ToArray());
            parts[index] = path;
        }
        return parts;
    }

    internal static void CopyWithoutTail(string source, string destination, int removeBytes)
    {
        byte[] data = File.ReadAllBytes(source);
        File.WriteAllBytes(destination, data.AsSpan(0, data.Length - removeBytes).ToArray());
    }

    private static int IndexOf(byte[] data, ReadOnlySpan<byte> pattern)
    {
        for (int index = 0; index <= data.Length - pattern.Length; index++)
            if (data.AsSpan(index, pattern.Length).SequenceEqual(pattern)) return index;
        return -1;
    }
}
