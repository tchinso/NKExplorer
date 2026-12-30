using System.Security;

namespace NKExplorer.Core;

internal enum VerificationMismatchKind
{
    Size,
    NKHash,
    MissingInTarget,
    MissingInSource,
    Error
}

/// <summary>One file or directory difference found while verifying two paths.</summary>
internal sealed record VerificationMismatch(
    string RelativePath,
    VerificationMismatchKind Kind,
    string Reason,
    long? SourceSize = null,
    long? TargetSize = null);

internal sealed record VerificationProgress(
    string CurrentPath, int ComparedFiles, int MatchedFiles, int HashChecks, int MismatchCount);

internal sealed record VerificationResult(
    string SourcePath,
    string TargetPath,
    bool IsDirectory,
    bool Cancelled,
    bool Matched,
    string? ErrorMessage,
    int ComparedFiles,
    int MatchedFiles,
    int SizeMismatches,
    int HashMismatches,
    int MissingMismatches,
    int ErrorMismatches,
    int HashChecks,
    int SkippedReparsePoints,
    int InaccessibleDirectories,
    IReadOnlyList<VerificationMismatch> Mismatches);

/// <summary>
/// Compares a file with another file, or two folder trees file by file. Sizes are
/// compared first and a size difference is reported without hashing. Equal-sized
/// files are compared with NKHash. Modification dates are never read.
/// </summary>
internal sealed class VerificationService
{
    private const int ProgressIntervalMilliseconds = 200;

    internal Task<VerificationResult> VerifyAsync(string source, string target, bool isDirectory,
        bool longPathsEnabled, IProgress<VerificationProgress>? progress, CancellationToken token) =>
        Task.Run(() => isDirectory
            ? VerifyFolderCore(source, target, longPathsEnabled, progress, token)
            : VerifyFileCore(source, target, longPathsEnabled, progress, token));

    private static VerificationResult VerifyFileCore(string inputSource, string inputTarget,
        bool longPathsEnabled, IProgress<VerificationProgress>? progress, CancellationToken token)
    {
        var mismatches = new List<VerificationMismatch>();
        int compared = 0, matched = 0, sizeMismatches = 0, hashMismatches = 0, hashChecks = 0;
        bool cancelled = false;
        string? errorMessage = null;
        string source = inputSource ?? string.Empty;
        string target = inputTarget ?? string.Empty;
        string current = source;
        long lastReportTicks = long.MinValue;

        void Report(bool force)
        {
            long now = Environment.TickCount64;
            if (!force && lastReportTicks != long.MinValue && now - lastReportTicks < ProgressIntervalMilliseconds)
                return;
            lastReportTicks = now;
            progress?.Report(new VerificationProgress(current, compared, matched, hashChecks, mismatches.Count));
        }

        try
        {
            token.ThrowIfCancellationRequested();
            source = PathPolicy.Normalize(source);
            target = PathPolicy.Normalize(target);
            current = source;
            Report(true);
            if (!longPathsEnabled && (PathPolicy.IsLongPath(source) || PathPolicy.IsLongPath(target)))
            {
                errorMessage = "긴 경로 지원이 꺼져 있어 검사하지 않았습니다.";
            }
            else
            {
                FileAttributes sourceAttributes = File.GetAttributes(source);
                FileAttributes targetAttributes = File.GetAttributes(target);
                if ((sourceAttributes & FileAttributes.Directory) != 0 ||
                    (targetAttributes & FileAttributes.Directory) != 0)
                {
                    errorMessage = "파일끼리 비교해야 합니다.";
                }
                else
                {
                    compared = 1;
                    long sourceSize = new FileInfo(source).Length;
                    long targetSize = new FileInfo(target).Length;
                    string name = FileNameOf(source);
                    if (sourceSize != targetSize)
                    {
                        sizeMismatches++;
                        mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.Size,
                            $"크기 다름 (원본 {sourceSize:N0} B, 대상 {targetSize:N0} B)", sourceSize, targetSize));
                    }
                    else
                    {
                        token.ThrowIfCancellationRequested();
                        byte[] sourceHash = NKHash.Compute(source, token);
                        token.ThrowIfCancellationRequested();
                        byte[] targetHash = NKHash.Compute(target, token);
                        hashChecks = 1;
                        if (sourceHash.AsSpan().SequenceEqual(targetHash)) matched = 1;
                        else
                        {
                            hashMismatches++;
                            mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.NKHash,
                                "NKHash 다름", sourceSize, targetSize));
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            errorMessage ??= "검사할 수 없습니다: " + exception.Message;
        }

        if (errorMessage is not null && mismatches.Count == 0)
            mismatches.Add(new VerificationMismatch(FileNameOf(source), VerificationMismatchKind.Error, errorMessage));
        Report(true);
        return new VerificationResult(source, target, false, cancelled,
            !cancelled && errorMessage is null && mismatches.Count == 0, errorMessage, compared, matched,
            sizeMismatches, hashMismatches, 0, mismatches.Count(item => item.Kind == VerificationMismatchKind.Error),
            hashChecks, 0, 0, mismatches);
    }

    private static VerificationResult VerifyFolderCore(string inputSource, string inputTarget,
        bool longPathsEnabled, IProgress<VerificationProgress>? progress, CancellationToken token)
    {
        var mismatches = new List<VerificationMismatch>();
        int compared = 0, matched = 0, sizeMismatches = 0, hashMismatches = 0, missingMismatches = 0, hashChecks = 0;
        int skippedReparsePoints = 0, inaccessibleDirectories = 0;
        bool cancelled = false;
        string? errorMessage = null;
        string source = inputSource ?? string.Empty;
        string target = inputTarget ?? string.Empty;
        string current = source;
        long lastReportTicks = long.MinValue;
        FolderScan? sourceScan = null;
        FolderScan? targetScan = null;

        void Report(bool force)
        {
            long now = Environment.TickCount64;
            if (!force && lastReportTicks != long.MinValue && now - lastReportTicks < ProgressIntervalMilliseconds)
                return;
            lastReportTicks = now;
            progress?.Report(new VerificationProgress(current, compared, matched, hashChecks, mismatches.Count));
        }

        try
        {
            token.ThrowIfCancellationRequested();
            source = PathPolicy.Normalize(source);
            target = PathPolicy.Normalize(target);
            current = source;
            Report(true);
            string? validation = ValidateFolderRoot(source, "원본", longPathsEnabled);
            if (validation is null) validation = ValidateFolderRoot(target, "대상", longPathsEnabled);
            if (validation is not null)
            {
                errorMessage = validation;
            }
            else
            {
                current = source;
                sourceScan = CollectFolder(source, longPathsEnabled, token);
                Report(false);
                token.ThrowIfCancellationRequested();
                current = target;
                targetScan = CollectFolder(target, longPathsEnabled, token);
                current = source;
                Report(false);

                skippedReparsePoints = sourceScan.SkippedReparsePoints + targetScan.SkippedReparsePoints;
                inaccessibleDirectories = sourceScan.InaccessibleDirectories + targetScan.InaccessibleDirectories;
                foreach ((string relativePath, string message) in sourceScan.Errors)
                    mismatches.Add(new VerificationMismatch(relativePath, VerificationMismatchKind.Error,
                        "원본: " + message));
                foreach ((string relativePath, string message) in targetScan.Errors)
                    mismatches.Add(new VerificationMismatch(relativePath, VerificationMismatchKind.Error,
                        "대상: " + message));

                var names = new HashSet<string>(sourceScan.Files.Keys, StringComparer.OrdinalIgnoreCase);
                names.UnionWith(targetScan.Files.Keys);
                foreach (string name in names.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    bool hasSource = sourceScan.Files.TryGetValue(name, out FileSnapshot? sourceFile);
                    bool hasTarget = targetScan.Files.TryGetValue(name, out FileSnapshot? targetFile);
                    current = hasSource ? sourceFile!.FullPath : targetFile!.FullPath;
                    compared++;
                    if (!hasTarget)
                    {
                        missingMismatches++;
                        mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.MissingInTarget,
                            $"대상 폴더에 없음 (원본 {sourceFile!.Length:N0} B)", sourceFile.Length, null));
                    }
                    else if (!hasSource)
                    {
                        missingMismatches++;
                        mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.MissingInSource,
                            $"원본 폴더에 없음 (대상 {targetFile!.Length:N0} B)", null, targetFile.Length));
                    }
                    else if (sourceFile!.Length != targetFile!.Length)
                    {
                        sizeMismatches++;
                        mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.Size,
                            $"크기 다름 (원본 {sourceFile.Length:N0} B, 대상 {targetFile.Length:N0} B)",
                            sourceFile.Length, targetFile.Length));
                    }
                    else
                    {
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            byte[] sourceHash = NKHash.Compute(sourceFile.FullPath, token);
                            token.ThrowIfCancellationRequested();
                            byte[] targetHash = NKHash.Compute(targetFile.FullPath, token);
                            hashChecks++;
                            if (sourceHash.AsSpan().SequenceEqual(targetHash)) matched++;
                            else
                            {
                                hashMismatches++;
                                mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.NKHash,
                                    "NKHash 다름", sourceFile.Length, targetFile.Length));
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception exception) when (IsRecoverable(exception))
                        {
                            mismatches.Add(new VerificationMismatch(name, VerificationMismatchKind.Error,
                                "파일을 검사할 수 없습니다: " + exception.Message, sourceFile.Length, targetFile.Length));
                        }
                    }
                    Report(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            errorMessage ??= "검사할 수 없습니다: " + exception.Message;
        }

        if (errorMessage is not null && mismatches.Count == 0)
            mismatches.Add(new VerificationMismatch(".", VerificationMismatchKind.Error, errorMessage));
        VerificationMismatch[] ordered = mismatches
            .OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Kind)
            .ThenBy(item => item.Reason, StringComparer.Ordinal)
            .ToArray();
        Report(true);
        return new VerificationResult(source, target, true, cancelled,
            !cancelled && errorMessage is null && ordered.Length == 0, errorMessage, compared, matched,
            sizeMismatches, hashMismatches, missingMismatches,
            ordered.Count(item => item.Kind == VerificationMismatchKind.Error), hashChecks,
            skippedReparsePoints, inaccessibleDirectories, ordered);
    }

    private static string? ValidateFolderRoot(string path, string label, bool longPathsEnabled)
    {
        if (!longPathsEnabled && PathPolicy.IsLongPath(path))
            return $"{label} 폴더는 긴 경로 지원이 꺼져 있어 검사하지 않았습니다.";
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return $"{label} 폴더를 열 수 없습니다: {exception.Message}";
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return $"{label} 폴더가 재분석 지점(심볼릭 링크/정션)이라 검사하지 않았습니다.";
        if ((attributes & FileAttributes.Directory) == 0)
            return $"{label} 경로가 폴더가 아닙니다.";
        return null;
    }

    private static FolderScan CollectFolder(string root, bool longPathsEnabled, CancellationToken token)
    {
        var scan = new FolderScan();
        var pending = new Stack<(string Path, string Relative)>();
        pending.Push((root, string.Empty));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            (string directory, string relativeDirectory) = pending.Pop();
            string displayDirectory = string.IsNullOrEmpty(relativeDirectory) ? "." : relativeDirectory;
            var entries = new List<string>();
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*",
                             CreateEnumerationOptions()))
                {
                    token.ThrowIfCancellationRequested();
                    entries.Add(entry);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsRecoverable(exception))
            {
                scan.InaccessibleDirectories++;
                scan.Errors.Add((displayDirectory, "폴더를 열거할 수 없습니다: " + exception.Message));
            }

            foreach (string entry in entries)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(entry);
                string relativePath = string.IsNullOrEmpty(relativeDirectory)
                    ? name : Path.Combine(relativeDirectory, name);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (IsRecoverable(exception))
                {
                    scan.InaccessibleDirectories++;
                    scan.Errors.Add((relativePath, "항목 정보를 읽을 수 없습니다: " + exception.Message));
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    scan.SkippedReparsePoints++;
                    continue;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!longPathsEnabled && PathPolicy.IsLongPath(entry))
                    {
                        scan.InaccessibleDirectories++;
                        scan.Errors.Add((relativePath, "긴 경로 지원이 꺼져 있어 폴더를 검사하지 않았습니다."));
                    }
                    else
                    {
                        pending.Push((entry, relativePath));
                    }
                }
                else if (!longPathsEnabled && PathPolicy.IsLongPath(entry))
                {
                    scan.Errors.Add((relativePath, "긴 경로 지원이 꺼져 있어 파일을 검사하지 않았습니다."));
                }
                else
                {
                    try
                    {
                        long length = new FileInfo(entry).Length;
                        scan.Files[relativePath] = new FileSnapshot(entry, length);
                    }
                    catch (Exception exception) when (IsRecoverable(exception))
                    {
                        scan.Errors.Add((relativePath, "파일 크기를 읽을 수 없습니다: " + exception.Message));
                    }
                }
            }
        }
        return scan;
    }

    private static EnumerationOptions CreateEnumerationOptions() => new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false
    };

    private static string FileNameOf(string path)
    {
        try
        {
            string name = Path.GetFileName(path);
            return string.IsNullOrEmpty(name) ? path : name;
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    private static bool IsRecoverable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException;

    private sealed record FileSnapshot(string FullPath, long Length);

    private sealed class FolderScan
    {
        internal Dictionary<string, FileSnapshot> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal List<(string RelativePath, string Message)> Errors { get; } = [];
        internal int SkippedReparsePoints;
        internal int InaccessibleDirectories;
    }
}
