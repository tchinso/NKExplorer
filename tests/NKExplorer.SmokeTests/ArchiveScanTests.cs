using System.Diagnostics;
using System.Text;
using NKExplorer.Core;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>Volume grouping, legacy naming, recursive scanning and partial/cancelled results.</summary>
internal static class ArchiveScanTests
{
    internal static async Task TestResolutionAndScan(string sandbox)
    {
        TestResolver(sandbox);
        await TestScanAsync(sandbox);
        await TestCancellationAndEdgesAsync(sandbox);
    }

    private static void TestResolver(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-resolver");
        Directory.CreateDirectory(root);

        string numeric = DirectoryFor(root, "explicit-숫자");
        Touch(numeric, "자료.7z.001");
        Touch(numeric, "자료.7z.002");
        Touch(numeric, "자료.7z.010");
        ArchiveCandidate numericCandidate = ResolveFolder(numeric).Single();
        Check(numericCandidate.Set.Format == ArchiveFormat.SevenZip &&
            numericCandidate.Set.Volumes.Select(Path.GetFileName).SequenceEqual(["자료.7z.001", "자료.7z.002", "자료.7z.010"]) &&
            numericCandidate.PreliminaryResult is { IsDamage: true } numericReason &&
            numericReason.Reason.Contains("자료.7z.003", StringComparison.Ordinal),
            "Numeric explicit volumes were not sorted numerically or the gap was not reported: " +
            numericCandidate.PreliminaryResult?.Reason);

        string mixedCase = DirectoryFor(root, "mixed-case");
        Touch(mixedCase, "Case.Zip.001");
        Touch(mixedCase, "case.zip.002");
        ArchiveCandidate mixedCandidate = ResolveFolder(mixedCase).Single();
        Check(mixedCandidate.PreliminaryResult is null && mixedCandidate.Set.Format == ArchiveFormat.Zip &&
            mixedCandidate.Set.Layout == ArchiveVolumeLayout.Concatenated &&
            mixedCandidate.Set.Volumes.Select(Path.GetFileName).SequenceEqual(["Case.Zip.001", "case.zip.002"]),
            "Mixed-case explicit ZIP volumes were not grouped with their original path spelling.");

        string widths = DirectoryFor(root, "part-widths");
        for (int number = 1; number <= 10; number++) Touch(widths, $"set.part{number}.rar");
        ArchiveCandidate widthCandidate = ResolveFolder(widths).Single();
        Check(widthCandidate.PreliminaryResult is null && widthCandidate.Set.Format == ArchiveFormat.Rar &&
            widthCandidate.Set.Layout == ArchiveVolumeLayout.NativeVolumes && widthCandidate.Set.Volumes.Count == 10 &&
            widthCandidate.Set.Volumes[0].EndsWith("set.part1.rar", StringComparison.Ordinal) &&
            widthCandidate.Set.Volumes[^1].EndsWith("set.part10.rar", StringComparison.Ordinal),
            "Part volumes with increasing digit widths were not ordered 1 through 10: " +
            widthCandidate.PreliminaryResult?.Reason);

        string duplicate = DirectoryFor(root, "duplicate");
        Touch(duplicate, "dup.part1.rar");
        Touch(duplicate, "dup.part01.rar");
        ArchiveCandidate duplicateCandidate = ResolveFolder(duplicate).Single();
        Check(duplicateCandidate.PreliminaryResult is { IsDamage: true } duplicateReason &&
            duplicateReason.Reason.Contains("중복", StringComparison.Ordinal),
            "Duplicate volume numbers were not reported as one damaged candidate.");

        string noFirst = DirectoryFor(root, "no-first");
        Touch(noFirst, "no-first.7z.002");
        Touch(noFirst, "no-first.7z.003");
        ArchiveCandidate noFirstCandidate = ResolveFolder(noFirst).Single();
        Check(noFirstCandidate.PreliminaryResult is { IsDamage: true } noFirstReason &&
            noFirstReason.Reason.Contains("no-first.7z.001", StringComparison.Ordinal),
            "A missing first numbered volume was not reported.");

        string gap = DirectoryFor(root, "gap");
        Touch(gap, "gap.7z.001");
        Touch(gap, "gap.7z.003");
        ArchiveCandidate gapCandidate = ResolveFolder(gap).Single();
        Check(gapCandidate.PreliminaryResult is { IsDamage: true } gapReason &&
            gapReason.Reason.Contains("gap.7z.002", StringComparison.Ordinal),
            "A missing middle numbered volume was not reported.");

        string noZip = DirectoryFor(root, "no-zip");
        Touch(noZip, "set.z01");
        Touch(noZip, "set.z02");
        ArchiveCandidate noZipCandidate = ResolveFolder(noZip).Single();
        Check(noZipCandidate.PreliminaryResult is { IsDamage: true } noZipReason &&
            noZipReason.Reason.Contains("set.zip", StringComparison.Ordinal) &&
            noZipCandidate.Set.RepresentativePath.EndsWith("set.z01", StringComparison.Ordinal),
            "A .zNN set without its final .zip was not reported as damaged.");

        string noZ01 = DirectoryFor(root, "no-z01");
        Touch(noZ01, "start.z02");
        Touch(noZ01, "start.zip");
        ArchiveCandidate noZ01Candidate = ResolveFolder(noZ01).Single();
        Check(noZ01Candidate.PreliminaryResult is { IsDamage: true } noZ01Reason &&
            noZ01Reason.Reason.Contains("start.z01", StringComparison.Ordinal),
            "A .zNN set missing its first numbered volume was not reported.");

        string zValid = DirectoryFor(root, "z-valid");
        Touch(zValid, "ok.z01");
        Touch(zValid, "ok.zip");
        ArchiveCandidate zCandidate = ResolveFolder(zValid).Single();
        Check(zCandidate.PreliminaryResult is null && zCandidate.Set.Format == ArchiveFormat.Zip &&
            zCandidate.Set.Layout == ArchiveVolumeLayout.NativeVolumes &&
            zCandidate.Set.Volumes.Select(Path.GetFileName).SequenceEqual(["ok.z01", "ok.zip"]) &&
            zCandidate.Set.RepresentativePath.EndsWith("ok.zip", StringComparison.Ordinal),
            "A valid .z01/.zip set was not grouped with the .zip as representative and last volume.");

        string orphanRar = DirectoryFor(root, "orphan-rar");
        Touch(orphanRar, "orphan.r00");
        ArchiveCandidate orphanCandidate = ResolveFolder(orphanRar).Single();
        Check(orphanCandidate.PreliminaryResult is { IsDamage: true } orphanReason &&
            orphanReason.Reason.Contains("orphan.rar", StringComparison.Ordinal),
            "A .rNN file without its base .rar was not reported as damaged.");

        string legacyGap = DirectoryFor(root, "legacy-gap");
        Touch(legacyGap, "legacy.rar");
        Touch(legacyGap, "legacy.r00");
        Touch(legacyGap, "legacy.r02");
        ArchiveCandidate legacyGapCandidate = ResolveFolder(legacyGap).Single();
        Check(legacyGapCandidate.PreliminaryResult is { IsDamage: true } legacyGapReason &&
            legacyGapReason.Reason.Contains("legacy.r01", StringComparison.Ordinal),
            "A gap in legacy .rar/.rNN volumes was not reported.");

        string partFirst = DirectoryFor(root, "part-first");
        Touch(partFirst, "solo.part02.rar");
        ArchiveCandidate partFirstCandidate = ResolveFolder(partFirst).Single();
        Check(partFirstCandidate.PreliminaryResult is { IsDamage: true } partFirstReason &&
            partFirstReason.Reason.Contains("solo.part01.rar", StringComparison.OrdinalIgnoreCase),
            "A lone .part02.rar was not diagnosed as missing its first volume.");

        string zero = DirectoryFor(root, "zero");
        File.WriteAllBytes(Path.Combine(zero, "zero.7z.001"), []);
        File.WriteAllBytes(Path.Combine(zero, "zero.7z.002"), [1]);
        ArchiveCandidate zeroCandidate = ResolveFolder(zero).Single();
        Check(zeroCandidate.PreliminaryResult is { IsDamage: true } zeroReason &&
            zeroReason.Reason.Contains("0바이트", StringComparison.Ordinal),
            "A zero-byte volume in an explicit set was not reported.");

        // Generic .001 groups are archives only when the recognized first-volume signature is present.
        string sources = DirectoryFor(root, "signature-sources");
        string sourceZip = Path.Combine(sources, "source.zip");
        ArchiveInspectionTests.CreateZip(sourceZip,
            [("one.txt", Encoding.UTF8.GetBytes("one")), ("two.txt", Encoding.UTF8.GetBytes("two"))]);
        string source7z = Path.Combine(sources, "source.7z");
        byte[] random = new byte[12000];
        new Random(31).NextBytes(random);
        ArchiveInspectionTests.CreateSevenZip(source7z, [("one.bin", random)]);
        string emptyZipSource = Path.Combine(sources, "empty.zip");
        ArchiveInspectionTests.CreateZip(emptyZipSource, []);

        string generic = DirectoryFor(root, "generic");
        File.Copy(sourceZip, Path.Combine(generic, "generic.001"));
        File.Copy(source7z, Path.Combine(generic, "seven.001"));
        File.Copy(ArchiveInspectionTests.Fixture("Rar", "Rar5.single.rar"), Path.Combine(generic, "rar.001"));
        File.Copy(emptyZipSource, Path.Combine(generic, "emptyzip.001"));
        File.WriteAllBytes(Path.Combine(generic, "unknown.001"), new byte[8]);
        File.WriteAllBytes(Path.Combine(generic, "lonely.002"), File.ReadAllBytes(sourceZip));
        IReadOnlyList<ArchiveCandidate> genericCandidates = ResolveFolder(generic);
        Check(genericCandidates.Count == 4,
            $"Generic .001 grouping returned {genericCandidates.Count} candidates instead of 4.");
        Check(genericCandidates.Any(c => c.Set.Format == ArchiveFormat.Zip &&
                c.Set.RepresentativePath.EndsWith("generic.001", StringComparison.Ordinal)) &&
            genericCandidates.Any(c => c.Set.Format == ArchiveFormat.SevenZip &&
                c.Set.RepresentativePath.EndsWith("seven.001", StringComparison.Ordinal)) &&
            genericCandidates.Any(c => c.Set.Format == ArchiveFormat.Rar &&
                c.Set.RepresentativePath.EndsWith("rar.001", StringComparison.Ordinal)) &&
            genericCandidates.Any(c => c.Set.Format == ArchiveFormat.Zip &&
                c.Set.RepresentativePath.EndsWith("emptyzip.001", StringComparison.Ordinal)) &&
            genericCandidates.All(c => c.PreliminaryResult is null && c.Set.Layout == ArchiveVolumeLayout.Concatenated),
            "Generic .001 signature detection or layout selection was wrong.");

        string sameA = DirectoryFor(root, "same-a"), sameB = DirectoryFor(root, "same-b");
        File.Copy(sourceZip, Path.Combine(sameA, "base.001"));
        File.Copy(sourceZip, Path.Combine(sameB, "base.001"));
        Check(ArchiveSetResolver.ResolveDirectory(Directory.GetFiles(sameA).Concat(Directory.GetFiles(sameB)).ToArray(),
                CancellationToken.None).Count == 2,
            "Same base names in different directories were merged instead of kept separate.");

        // Standalone and split files with the same base name coexist as separate logical archives.
        string coexist = DirectoryFor(root, "coexist");
        string zipBase = Path.Combine(coexist, "co.zip"), sevenBase = Path.Combine(coexist, "co.7z"),
            rarBase = Path.Combine(coexist, "co.rar");
        File.Copy(sourceZip, zipBase);
        File.Copy(sourceZip, zipBase + ".001");
        File.Copy(source7z, sevenBase);
        ArchiveInspectionTests.Split(source7z, sevenBase, 8192);
        File.Copy(ArchiveInspectionTests.Fixture("Rar", "Rar5.single.rar"), rarBase);
        ArchiveInspectionTests.Split(rarBase, rarBase, 8192);
        IReadOnlyList<ArchiveCandidate> coexistCandidates = ResolveFolder(coexist);
        Check(coexistCandidates.Count == 6,
            $"Standalone/split coexistence produced {coexistCandidates.Count} candidates instead of 6.");
        foreach (ArchiveCandidate candidate in coexistCandidates)
        {
            ArchiveInspectionResult result = candidate.PreliminaryResult ??
                ArchiveStructureInspector.Inspect(candidate.Set, CancellationToken.None);
            ArchiveInspectionTests.CheckStatus(result, ArchiveInspectionStatus.NoStructuralError,
                "standalone or byte-split archive " + candidate.Set.RepresentativePath);
        }

        // Renamed real RAR4 native volumes exercise the legacy .rar/.rNN grouping, not a new format.
        string legacy = DirectoryFor(root, "legacy-real");
        string[] legacyNames = ["legacy.rar", "legacy.r00", "legacy.r01", "legacy.r02", "legacy.r03", "legacy.r04", "legacy.r05"];
        string[] sourceParts = Directory.GetFiles(ArchiveInspectionTests.Fixture("Rar"), "Rar4.multi.part*.rar")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        Check(sourceParts.Length == 7, "The RAR4 multi-volume fixtures were not available.");
        for (int index = 0; index < legacyNames.Length; index++)
            File.Copy(sourceParts[index], Path.Combine(legacy, legacyNames[index]));
        ArchiveCandidate legacyCandidate = ResolveFolder(legacy).Single();
        Check(legacyCandidate.PreliminaryResult is null && legacyCandidate.Set.Format == ArchiveFormat.Rar &&
            legacyCandidate.Set.Volumes.Select(path => Path.GetFileName(path)).SequenceEqual(legacyNames),
            "Legacy .rar/.rNN names were not ordered with the .rar first.");
        ArchiveInspectionTests.CheckStatus(
            ArchiveStructureInspector.Inspect(legacyCandidate.Set, CancellationToken.None),
            ArchiveInspectionStatus.NoStructuralError, "renamed RAR4 native volumes");
        string[] legacyWithGap = Directory.GetFiles(legacy).Where(path => !path.EndsWith("legacy.r02",
            StringComparison.OrdinalIgnoreCase)).ToArray();
        ArchiveCandidate legacyMissing = ArchiveSetResolver.ResolveDirectory(legacyWithGap, CancellationToken.None).Single();
        Check(legacyMissing.PreliminaryResult is { IsDamage: true } legacyMissingReason &&
            legacyMissingReason.Reason.Contains("legacy.r02", StringComparison.Ordinal),
            "A missing legacy .r02 volume was not reported.");
    }

    private static async Task TestScanAsync(string sandbox)
    {
        string root = Path.Combine(sandbox, "archive-scan");
        string outside = Path.Combine(sandbox, "archive-scan-outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string sources = Path.Combine(sandbox, "archive-scan-sources");
        Directory.CreateDirectory(sources);
        string sourceZip = Path.Combine(sources, "source.zip");
        ArchiveInspectionTests.CreateZip(sourceZip,
            [("one.txt", Encoding.UTF8.GetBytes("one")), ("two.txt", Encoding.UTF8.GetBytes("two"))]);
        string source7z = Path.Combine(sources, "source.7z");
        byte[] random = new byte[16000];
        new Random(41).NextBytes(random);
        ArchiveInspectionTests.CreateSevenZip(source7z, [("one.bin", random)]);
        string sourceRar = ArchiveInspectionTests.Fixture("Rar", "Rar5.single.rar");
        string emptyZip = Path.Combine(sources, "empty.zip");
        ArchiveInspectionTests.CreateZip(emptyZip, []);

        File.Copy(sourceZip, Path.Combine(root, "clean.zip"));
        ArchiveInspectionTests.CopyWithoutTail(sourceZip, Path.Combine(root, "bad.zip"), 10);
        string hiddenFile = Path.Combine(root, "hidden-file.zip");
        File.Copy(sourceZip, hiddenFile);
        File.SetAttributes(hiddenFile, File.GetAttributes(hiddenFile) | FileAttributes.Hidden);
        string lockedPath = Path.Combine(root, "locked.zip");
        File.Copy(sourceZip, lockedPath);
        File.Copy(ArchiveInspectionTests.Fixture("Rar", "Rar5.header-encrypted.rar"),
            Path.Combine(root, "encrypted-header.rar"));
        File.WriteAllBytes(Path.Combine(root, "zero.7z.001"), []);
        File.WriteAllBytes(Path.Combine(root, "zero.7z.002"), [1]);
        File.WriteAllBytes(Path.Combine(root, "unknown.001"), new byte[8]);
        File.WriteAllBytes(Path.Combine(root, "unknown.002"), new byte[8]);

        string[] split7z = ArchiveInspectionTests.Split(source7z, Path.Combine(root, "split.7z"), 4096);
        Check(split7z.Length >= 4, "The scan 7z fixture did not split into enough parts.");
        File.Copy(split7z[0], Path.Combine(root, "missing.7z.001"));
        File.Copy(split7z[2], Path.Combine(root, "missing.7z.003"));

        string hiddenFolder = Path.Combine(root, "hidden-folder");
        Directory.CreateDirectory(hiddenFolder);
        File.Copy(source7z, Path.Combine(hiddenFolder, "inside.7z"));
        File.SetAttributes(hiddenFolder, File.GetAttributes(hiddenFolder) | FileAttributes.Hidden);
        string dotFolder = Path.Combine(root, ".dot");
        Directory.CreateDirectory(dotFolder);
        File.Copy(source7z, Path.Combine(dotFolder, "seven.7z"));
        string nested = Path.Combine(root, "nested", "한글-日本語-🐱");
        Directory.CreateDirectory(nested);
        File.Copy(sourceRar, Path.Combine(nested, "clean.rar"));
        Directory.CreateDirectory(Path.Combine(root, "empty-sub"));
        File.Copy(emptyZip, Path.Combine(outside, "outside-clean.zip"));
        string link = Path.Combine(root, "link-outside");
        CreateJunction(link, outside);
        Check((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "The scan fixture junction was not created as a reparse point.");

        Dictionary<string, (long Length, long Ticks)> before = SnapshotTree(root);
        var inline = new InlineProgress<ArchiveScanProgress>(_ => { });
        var service = new ArchiveScanService();
        ArchiveScanSummary summary;
        using (var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            summary = await service.ScanAsync(root, true, inline, CancellationToken.None);
        }

        Check(!summary.Cancelled, "The completed scan reported cancellation.");
        Check(summary.CheckedArchives == 11 && summary.NoStructuralError == 6 &&
            summary.SuspectedDamage == 3 && summary.Inconclusive == 2,
            $"Scan counts were wrong: checked={summary.CheckedArchives}, clean={summary.NoStructuralError}, " +
            $"damaged={summary.SuspectedDamage}, inconclusive={summary.Inconclusive}, issues={summary.Issues.Count}");
        Check(summary.CheckedArchives == summary.NoStructuralError + summary.SuspectedDamage + summary.Inconclusive,
            "Checked archive count did not equal the sum of its three outcomes.");
        Check(summary.Issues.Count == summary.SuspectedDamage + summary.Inconclusive &&
            summary.Issues.All(issue => !issue.IsDirectory),
            "Archive issue rows did not match the damage/inconclusive totals.");
        Check(summary.VisitedDirectories == 6 && summary.SkippedReparsePoints == 1 &&
            summary.InaccessibleDirectories == 0,
            $"Scan traversal summary was wrong: visited={summary.VisitedDirectories}, " +
            $"reparse={summary.SkippedReparsePoints}, inaccessible={summary.InaccessibleDirectories}");
        Check(summary.Issues.Any(issue => issue.Path.EndsWith("bad.zip", StringComparison.OrdinalIgnoreCase) &&
                issue.Status == ArchiveInspectionStatus.SuspectedDamage) &&
            summary.Issues.Any(issue => issue.Path.EndsWith("missing.7z.001", StringComparison.OrdinalIgnoreCase) &&
                issue.Status == ArchiveInspectionStatus.SuspectedDamage) &&
            summary.Issues.Any(issue => issue.Path.EndsWith("encrypted-header.rar", StringComparison.OrdinalIgnoreCase) &&
                issue.Status == ArchiveInspectionStatus.Inconclusive) &&
            summary.Issues.Any(issue => issue.Path.EndsWith("locked.zip", StringComparison.OrdinalIgnoreCase) &&
                issue.Status == ArchiveInspectionStatus.Inconclusive),
            "Expected problem paths or statuses were missing from the scan result.");
        Check(!summary.Issues.Any(issue => issue.Path.Contains("outside", StringComparison.OrdinalIgnoreCase)),
            "The scan followed a reparse point outside the selected folder.");
        Check(inline.Reports.Count >= 2 && inline.Reports[^1].CheckedArchives == summary.CheckedArchives,
            "Progress was not reported at the start and final state.");
        Check(SnapshotTree(root).Count == before.Count && before.All(pair =>
                SnapshotTreeEntryEquals(root, pair.Key, pair.Value)),
            "The scan changed file names, sizes or modification times.");

        ArchiveScanSummary rootLink = await service.ScanAsync(link, true, null, CancellationToken.None);
        Check(!rootLink.Cancelled && rootLink.SkippedReparsePoints == 1 && rootLink.CheckedArchives == 0 &&
            rootLink.InaccessibleDirectories == 0 && rootLink.Issues.Count == 1 && rootLink.Issues[0].IsDirectory &&
            rootLink.Issues[0].Status == ArchiveInspectionStatus.Inconclusive,
            "Scanning a reparse-point root followed it or failed to explain why it was skipped.");

        string emptyRoot = Path.Combine(sandbox, "archive-scan-empty");
        Directory.CreateDirectory(emptyRoot);
        ArchiveScanSummary empty = await service.ScanAsync(emptyRoot, true, null, CancellationToken.None);
        Check(!empty.Cancelled && empty.CheckedArchives == 0 && empty.Issues.Count == 0 &&
            empty.VisitedDirectories == 1 && empty.InaccessibleDirectories == 0,
            "An empty folder was not reported as a clean folder with no archive targets.");

        string missingRoot = Path.Combine(sandbox, "archive-scan-does-not-exist");
        ArchiveScanSummary missing = await service.ScanAsync(missingRoot, true, null, CancellationToken.None);
        Check(!missing.Cancelled && missing.CheckedArchives == 0 && missing.InaccessibleDirectories == 1 &&
            missing.Issues.Count == 1 && missing.Issues[0].IsDirectory,
            "A missing root folder was reported like a successful empty scan.");

        // Long paths are skipped with an explicit issue when the preference is off, and inspected when on.
        string longRoot = Path.Combine(sandbox, "archive-scan-long");
        Directory.CreateDirectory(longRoot);
        string deep = longRoot;
        for (int level = 0; level < 6; level++)
            deep = Path.Combine(deep, $"긴-폴더-{level}-" + new string('k', 24));
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(deep));
        File.Copy(sourceZip, PathPolicy.ToExtendedPath(Path.Combine(deep, "deep.zip")));
        Check(Path.Combine(deep, "deep.zip").Length > 260, "The scan long-path fixture was not long enough.");
        ArchiveScanSummary blockedLong = await service.ScanAsync(longRoot, false, null, CancellationToken.None);
        Check(!blockedLong.Cancelled && blockedLong.CheckedArchives == 0 &&
            blockedLong.InaccessibleDirectories >= 1 && blockedLong.Issues.Any(issue => issue.IsDirectory),
            "A long path with the preference disabled was not reported as uninspected.");
        ArchiveScanSummary allowedLong = await service.ScanAsync(longRoot, true, null, CancellationToken.None);
        Check(!allowedLong.Cancelled && allowedLong.CheckedArchives == 1 &&
            allowedLong.NoStructuralError == 1 && allowedLong.Issues.Count == 0 &&
            allowedLong.InaccessibleDirectories == 0,
            $"A long-path archive could not be scanned with the preference enabled: " +
            string.Join("; ", allowedLong.Issues.Select(issue => issue.Reason)));

        TryDeleteLink(link);
    }

    private static async Task TestCancellationAndEdgesAsync(string sandbox)
    {
        var service = new ArchiveScanService();
        string root = Path.Combine(sandbox, "archive-scan-cancel");
        Directory.CreateDirectory(root);
        string emptyZip = Path.Combine(sandbox, "archive-scan-cancel-source.zip");
        ArchiveInspectionTests.CreateZip(emptyZip, []);
        const int total = 4000;
        for (int index = 0; index < total; index++)
            File.Copy(emptyZip, Path.Combine(root, $"item-{index:D4}.zip"));
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<ArchiveScanProgress>(value =>
        {
            if (value.CheckedArchives > 0) cancellation.Cancel();
        });
        ArchiveScanSummary partial = await service.ScanAsync(root, true, progress, cancellation.Token);
        Check(partial.Cancelled, "Cancelling from the progress callback did not cancel the scan.");
        Check(partial.CheckedArchives > 0 && partial.CheckedArchives < total,
            $"Cancellation completed before partial results were available: checked={partial.CheckedArchives} of {total}.");
        Check(partial.CheckedArchives == partial.NoStructuralError + partial.SuspectedDamage + partial.Inconclusive &&
            partial.Issues.Count == partial.SuspectedDamage + partial.Inconclusive &&
            partial.NoStructuralError == partial.CheckedArchives,
            "A cancelled scan returned inconsistent partial counts.");

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        ArchiveScanSummary immediate = await service.ScanAsync(root, true, null, preCancelled.Token);
        Check(immediate.Cancelled && immediate.CheckedArchives == 0 && immediate.Issues.Count == 0 &&
            immediate.VisitedDirectories == 0,
            "An already-cancelled scan did not return an empty cancelled summary.");
    }

    private static ArchiveCandidate[] ResolveFolder(string directory) =>
        ArchiveSetResolver.ResolveDirectory(Directory.GetFiles(directory), CancellationToken.None).ToArray();

    private static string DirectoryFor(string parent, string name)
    {
        string directory = Path.Combine(parent, name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string Touch(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }

    private static void CreateJunction(string link, string target)
    {
        using Process? process = Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (process is null) throw new InvalidOperationException("The junction helper did not start.");
        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Check(process.ExitCode == 0, "The test junction could not be created.");
    }

    private static void TryDeleteLink(string link)
    {
        try
        {
            if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(link, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Dictionary<string, (long Length, long Ticks)> SnapshotTree(string root)
    {
        var result = new Dictionary<string, (long Length, long Ticks)>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                    continue;
                }
                var info = new FileInfo(entry);
                result[entry] = (info.Length, info.LastWriteTimeUtc.Ticks);
            }
        }
        return result;
    }

    private static bool SnapshotTreeEntryEquals(string root, string path, (long Length, long Ticks) expected)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == expected.Length && info.LastWriteTimeUtc.Ticks == expected.Ticks;
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        internal List<T> Reports { get; } = [];
        public void Report(T value)
        {
            lock (Reports) Reports.Add(value);
            report(value);
        }
    }
}
