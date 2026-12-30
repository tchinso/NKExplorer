using NKExplorer.Core;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>NKHash sampling and file/folder comparison rules.</summary>
internal static class VerificationTests
{
    internal static async Task TestNkHashAndService(string sandbox)
    {
        string root = Path.Combine(sandbox, "verification-core");
        Directory.CreateDirectory(root);

        // Sampling: first 16 KiB, every 0.5 GiB checkpoint, and the last 16 KiB.
        Check(NKHash.GetSamples(0).Count == 0, "An empty file should have no NKHash samples.");
        IReadOnlyList<NKHashSample> small = NKHash.GetSamples(20 * 1024);
        Check(small.Count == 1 && small[0] == new NKHashSample(0, 20 * 1024),
            "A small file should be sampled as one merged whole-file range.");
        IReadOnlyList<NKHashSample> half = NKHash.GetSamples(NKHash.CheckpointInterval);
        Check(half.Count == 2 && half[0] == new NKHashSample(0, NKHash.SampleLength) &&
            half[1] == new NKHashSample(NKHash.CheckpointInterval - NKHash.SampleLength, NKHash.SampleLength),
            "A file at exactly 0.5 GiB should sample only its beginning and end.");
        IReadOnlyList<NKHashSample> oneGiB = NKHash.GetSamples(2 * NKHash.CheckpointInterval);
        Check(oneGiB.Count == 3 && oneGiB[1] == new NKHashSample(NKHash.CheckpointInterval, NKHash.SampleLength),
            "A 1 GiB file should include the 0.5 GiB checkpoint sample.");
        long size22 = 2_362_232_013; // just above 2.2 GiB
        IReadOnlyList<NKHashSample> large = NKHash.GetSamples(size22);
        Check(large.Count == 6 && large[0] == new NKHashSample(0, NKHash.SampleLength) &&
            large[5] == new NKHashSample(size22 - NKHash.SampleLength, NKHash.SampleLength),
            "A 2.2 GiB file should have first, four checkpoint, and last samples.");
        for (int index = 1; index <= 4; index++)
            Check(large[index] == new NKHashSample(index * NKHash.CheckpointInterval, NKHash.SampleLength),
                $"The 2.2 GiB checkpoint sample {index} was at the wrong offset.");
        IReadOnlyList<NKHashSample> nearCheckpoint = NKHash.GetSamples(NKHash.CheckpointInterval + 100);
        Check(nearCheckpoint.Count == 2 &&
            nearCheckpoint[1] == new NKHashSample(NKHash.CheckpointInterval + 100 - NKHash.SampleLength, NKHash.SampleLength),
            "An overlapping checkpoint and end range should merge without duplicate bytes.");

        string empty = Path.Combine(root, "empty.bin");
        File.WriteAllBytes(empty, []);
        byte[] emptyHash = NKHash.Compute(empty);
        Check(emptyHash.Length == 16 && Convert.ToHexString(emptyHash) == "99AA06D3014798D86001C324468D497F",
            "XXH3-128 of an empty NKHash sample was " + Convert.ToHexString(emptyHash));

        var service = new VerificationService();
        string source = Path.Combine(root, "source.bin");
        string target = Path.Combine(root, "target.bin");
        byte[] original = DeterministicBytes(64 * 1024, 17);
        File.WriteAllBytes(source, original);
        File.WriteAllBytes(target, original);
        File.SetLastWriteTimeUtc(target, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        VerificationResult fileMatch = await service.VerifyAsync(source, target, false, true, null, CancellationToken.None);
        Check(fileMatch.Matched && !fileMatch.IsDirectory && fileMatch.ComparedFiles == 1 &&
            fileMatch.MatchedFiles == 1 && fileMatch.HashChecks == 1 && fileMatch.Mismatches.Count == 0,
            "Two identical files with different dates should match through NKHash.");

        byte[] changed = (byte[])original.Clone();
        changed[100] ^= 0xFF;
        File.WriteAllBytes(target, changed);
        VerificationResult hashMismatch = await service.VerifyAsync(source, target, false, true, null, CancellationToken.None);
        Check(!hashMismatch.Matched && hashMismatch.HashChecks == 1 && hashMismatch.HashMismatches == 1 &&
            hashMismatch.SizeMismatches == 0 && hashMismatch.Mismatches.Count == 1 &&
            hashMismatch.Mismatches[0].Kind == VerificationMismatchKind.NKHash,
            "Equal sizes with different sampled bytes should fail via NKHash.");

        // For a 64 KiB file NKHash intentionally samples only the first and last 16 KiB.
        byte[] middleChanged = (byte[])original.Clone();
        middleChanged[30_000] ^= 0xFF;
        File.WriteAllBytes(target, middleChanged);
        VerificationResult middleMatch = await service.VerifyAsync(source, target, false, true, null, CancellationToken.None);
        Check(middleMatch.Matched && middleMatch.HashChecks == 1,
            "Bytes outside the NKHash sample ranges should not change the sampled hash.");

        byte[] shorter = original[..1000];
        File.WriteAllBytes(target, shorter);
        VerificationResult sizeMismatch = await service.VerifyAsync(source, target, false, true, null, CancellationToken.None);
        Check(!sizeMismatch.Matched && sizeMismatch.SizeMismatches == 1 && sizeMismatch.HashChecks == 0 &&
            sizeMismatch.Mismatches.Count == 1 && sizeMismatch.Mismatches[0].Kind == VerificationMismatchKind.Size,
            "A byte-size difference should be reported immediately without NKHash.");

        string left = Path.Combine(root, "left");
        string right = Path.Combine(root, "right");
        Directory.CreateDirectory(Path.Combine(left, "sub"));
        Directory.CreateDirectory(Path.Combine(right, "sub"));
        static byte[] Bytes(int length, byte fill) => Enumerable.Repeat(fill, length).ToArray();
        File.WriteAllBytes(Path.Combine(left, "same.txt"), Bytes(4, 65));
        File.WriteAllBytes(Path.Combine(right, "same.txt"), Bytes(4, 65));
        File.SetLastWriteTimeUtc(Path.Combine(right, "same.txt"), new DateTime(2002, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllBytes(Path.Combine(left, "sub", "nested.bin"), DeterministicBytes(64 * 1024, 3));
        File.WriteAllBytes(Path.Combine(right, "sub", "nested.bin"), DeterministicBytes(64 * 1024, 3));
        File.WriteAllBytes(Path.Combine(left, "middle.bin"), original);
        File.WriteAllBytes(Path.Combine(right, "middle.bin"), middleChanged);
        File.WriteAllBytes(Path.Combine(left, "size.bin"), Bytes(10, 66));
        File.WriteAllBytes(Path.Combine(right, "size.bin"), Bytes(11, 66));
        File.WriteAllBytes(Path.Combine(left, "hash.bin"), original);
        File.WriteAllBytes(Path.Combine(right, "hash.bin"), changed);
        File.WriteAllBytes(Path.Combine(left, "only-left.txt"), Bytes(3, 67));
        File.WriteAllBytes(Path.Combine(right, "only-right.txt"), Bytes(5, 68));

        VerificationResult folder = await service.VerifyAsync(left, right, true, true, null, CancellationToken.None);
        Check(!folder.Matched && folder.IsDirectory && folder.ComparedFiles == 7 && folder.MatchedFiles == 3 &&
            folder.SizeMismatches == 1 && folder.HashMismatches == 1 && folder.MissingMismatches == 2 &&
            folder.ErrorMismatches == 0 && folder.HashChecks == 4 && folder.Mismatches.Count == 4,
            $"Folder comparison counts were wrong: compared={folder.ComparedFiles}, matched={folder.MatchedFiles}, " +
            $"size={folder.SizeMismatches}, hash={folder.HashMismatches}, missing={folder.MissingMismatches}, " +
            $"hashes={folder.HashChecks}, rows={folder.Mismatches.Count}.");
        Check(folder.Mismatches.All(item => item.RelativePath != Path.Combine("sub", "nested.bin") &&
                item.RelativePath != "middle.bin" && item.RelativePath != "same.txt") &&
            folder.Mismatches.Any(item => item.RelativePath == "size.bin" && item.Kind == VerificationMismatchKind.Size) &&
            folder.Mismatches.Any(item => item.RelativePath == "hash.bin" && item.Kind == VerificationMismatchKind.NKHash) &&
            folder.Mismatches.Any(item => item.RelativePath == "only-left.txt" && item.Kind == VerificationMismatchKind.MissingInTarget) &&
            folder.Mismatches.Any(item => item.RelativePath == "only-right.txt" && item.Kind == VerificationMismatchKind.MissingInSource),
            "Folder comparison did not list the expected differing relative paths and reasons.");

        VerificationResult typeError = await service.VerifyAsync(left, source, false, true, null, CancellationToken.None);
        Check(!typeError.Matched && typeError.ErrorMessage is not null && typeError.ErrorMismatches == 1,
            "Comparing a folder as a file did not report an error.");
        VerificationResult folderTypeError = await service.VerifyAsync(left, source, true, true, null, CancellationToken.None);
        Check(!folderTypeError.Matched && folderTypeError.ErrorMessage is not null && folderTypeError.ErrorMismatches == 1,
            "Comparing a file as a folder did not report an error.");
        VerificationResult missingError = await service.VerifyAsync(source, Path.Combine(root, "missing.bin"), false, true, null, CancellationToken.None);
        Check(!missingError.Matched && missingError.ErrorMessage is not null,
            "A missing comparison path did not report an error.");

        // The selection prompt resolves relative paths against the source item's folder.
        Check(VerificationPrompt.TryResolveTarget(source, false, "target.bin", out string resolved, out string promptError) &&
            string.Equals(resolved, target, StringComparison.OrdinalIgnoreCase) && promptError.Length == 0,
            "The prompt did not resolve a sibling file path correctly.");
        Check(!VerificationPrompt.TryResolveTarget(source, false, left, out _, out string fileTypeError) &&
            fileTypeError == "파일을 선택해야 합니다.",
            "The prompt accepted or misdiagnosed a folder for a file comparison.");
        Check(!VerificationPrompt.TryResolveTarget(left, true, source, out _, out string folderPromptTypeError) &&
            folderPromptTypeError == "폴더를 선택해야 합니다.",
            "The prompt accepted or misdiagnosed a file for a folder comparison.");
        Check(!VerificationPrompt.TryResolveTarget(source, false, "", out _, out string emptyError) && emptyError.Length > 0 &&
            !VerificationPrompt.TryResolveTarget(source, false, "does-not-exist.bin", out _, out string missingPromptError) &&
            missingPromptError.Contains("존재하지", StringComparison.Ordinal),
            "The prompt did not reject empty or missing target paths.");
    }

    private static byte[] DeterministicBytes(int length, int seed)
    {
        var random = new Random(seed);
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }
}
