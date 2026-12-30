using System.Security;
using System.Text.RegularExpressions;

namespace NKExplorer.Core;

internal sealed record ArchiveScanIssue(string Path, ArchiveInspectionStatus Status, string Reason, bool IsDirectory);

internal sealed record ArchiveScanProgress(string CurrentPath, int VisitedDirectories, int CheckedArchives,
    int NoStructuralError, int SuspectedDamage, int Inconclusive, int SkippedReparsePoints,
    int InaccessibleDirectories);

internal sealed record ArchiveScanSummary(string Root, bool Cancelled, int VisitedDirectories,
    int CheckedArchives, int NoStructuralError, int SuspectedDamage, int Inconclusive,
    int SkippedReparsePoints, int InaccessibleDirectories, IReadOnlyList<ArchiveScanIssue> Issues);

/// <summary>
/// Recursively groups and inspects archives below one folder on a background task.
/// It does not use the in-memory search index or the list's hidden-item filter,
/// skips reparse points, and reports directory failures separately from archive
/// counts. User cancellation returns the partial summary with Cancelled=true.
/// </summary>
internal sealed class ArchiveScanService
{
    private const int ProgressIntervalMilliseconds = 200;
    private static readonly Regex ArchiveLikeSuffix = new(
        @"\.(?:part[0-9]+\.rar|z[0-9]{2,}|[r-z][0-9]{2}|[0-9]{3,})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public Task<ArchiveScanSummary> ScanAsync(string root, bool longPathsEnabled,
        IProgress<ArchiveScanProgress>? progress, CancellationToken token) =>
        Task.Run(() => ScanCore(root ?? string.Empty, longPathsEnabled, progress, token));

    private static ArchiveScanSummary ScanCore(string inputRoot, bool longPathsEnabled,
        IProgress<ArchiveScanProgress>? progress, CancellationToken token)
    {
        var issues = new List<ArchiveScanIssue>();
        int visitedDirectories = 0, noStructuralError = 0, suspectedDamage = 0, inconclusive = 0;
        int skippedReparsePoints = 0, inaccessibleDirectories = 0;
        long lastReportTicks = long.MinValue;
        string currentPath = inputRoot;
        string root = inputRoot;
        bool cancelled = false;

        void Report(bool force)
        {
            long now = Environment.TickCount64;
            if (!force && lastReportTicks != long.MinValue && now - lastReportTicks < ProgressIntervalMilliseconds)
                return;
            lastReportTicks = now;
            progress?.Report(new ArchiveScanProgress(currentPath, visitedDirectories,
                noStructuralError + suspectedDamage + inconclusive, noStructuralError, suspectedDamage,
                inconclusive, skippedReparsePoints, inaccessibleDirectories));
        }

        ArchiveScanSummary Summary() => new(root, cancelled, visitedDirectories,
            noStructuralError + suspectedDamage + inconclusive, noStructuralError, suspectedDamage,
            inconclusive, skippedReparsePoints, inaccessibleDirectories, issues.ToArray());

        void AddDirectoryIssue(string path, Exception? error, string message)
        {
            inaccessibleDirectories++;
            string reason = error is null ? message : $"{message}: {error.Message}";
            issues.Add(new ArchiveScanIssue(path, ArchiveInspectionStatus.Inconclusive, reason, true));
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(inputRoot))
            {
                AddDirectoryIssue(inputRoot, null, "검사할 폴더 경로가 비어 있습니다.");
                Report(true);
                return Summary();
            }
            try
            {
                root = PathPolicy.Normalize(inputRoot);
            }
            catch (Exception exception) when (IsRecoverable(exception))
            {
                AddDirectoryIssue(inputRoot, exception, "검사할 폴더 경로가 올바르지 않습니다");
                Report(true);
                return Summary();
            }
            currentPath = root;
            if (!longPathsEnabled && PathPolicy.IsLongPath(root))
            {
                AddDirectoryIssue(root, null, "긴 경로 지원이 꺼져 있어 이 폴더를 검사하지 않았습니다.");
                Report(true);
                return Summary();
            }

            FileAttributes rootAttributes;
            try
            {
                token.ThrowIfCancellationRequested();
                rootAttributes = File.GetAttributes(root);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsRecoverable(exception))
            {
                AddDirectoryIssue(root, exception, "검사할 폴더를 열 수 없습니다");
                Report(true);
                return Summary();
            }
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            {
                skippedReparsePoints++;
                issues.Add(new ArchiveScanIssue(root, ArchiveInspectionStatus.Inconclusive,
                    "선택한 폴더가 재분석 지점(심볼릭 링크/정션)이라 검사하지 않았습니다.", true));
                Report(true);
                return Summary();
            }
            if ((rootAttributes & FileAttributes.Directory) == 0)
            {
                AddDirectoryIssue(root, null, "선택한 경로가 폴더가 아닙니다");
                Report(true);
                return Summary();
            }

            var pending = new Stack<string>();
            pending.Push(root);
            Report(true);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string directory = pending.Pop();
                currentPath = directory;
                visitedDirectories++;
                Exception? enumerationError = null;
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
                    enumerationError = exception;
                }
                if (enumerationError is not null)
                    AddDirectoryIssue(directory, enumerationError, "폴더를 열거할 수 없습니다");

                var files = new List<string>();
                var longSkippedFiles = new List<string>();
                var childDirectories = new List<string>();
                foreach (string entry in entries)
                {
                    token.ThrowIfCancellationRequested();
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
                        if (Directory.Exists(entry))
                            AddDirectoryIssue(entry, exception, "하위 폴더 정보를 읽을 수 없습니다");
                        else
                            files.Add(entry);
                        continue;
                    }
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        skippedReparsePoints++;
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!longPathsEnabled && PathPolicy.IsLongPath(entry))
                        {
                            AddDirectoryIssue(entry, null,
                                "긴 경로 지원이 꺼져 있어 하위 폴더를 검사하지 않았습니다");
                        }
                        else
                        {
                            childDirectories.Add(entry);
                        }
                    }
                    else if (!longPathsEnabled && PathPolicy.IsLongPath(entry))
                    {
                        longSkippedFiles.Add(entry);
                    }
                    else
                    {
                        files.Add(entry);
                    }
                }

                IReadOnlyList<ArchiveCandidate> candidates;
                try
                {
                    candidates = ArchiveSetResolver.ResolveDirectory(files, token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (IsRecoverable(exception))
                {
                    AddDirectoryIssue(directory, exception, "압축파일 목록을 구성할 수 없습니다");
                    candidates = [];
                }

                foreach (ArchiveCandidate candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    currentPath = candidate.Set.RepresentativePath;
                    ArchiveInspectionResult result;
                    try
                    {
                        result = candidate.PreliminaryResult ??
                            ArchiveStructureInspector.Inspect(candidate.Set, token);
                        token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception) when (IsRecoverable(exception))
                    {
                        result = new ArchiveInspectionResult(ArchiveInspectionStatus.Inconclusive,
                            "검사 중 오류가 발생했습니다: " + exception.Message);
                    }
                    switch (result.Status)
                    {
                        case ArchiveInspectionStatus.NoStructuralError:
                            noStructuralError++;
                            break;
                        case ArchiveInspectionStatus.SuspectedDamage:
                            suspectedDamage++;
                            break;
                        default:
                            inconclusive++;
                            break;
                    }
                    if (result.Status != ArchiveInspectionStatus.NoStructuralError)
                    {
                        issues.Add(new ArchiveScanIssue(candidate.Set.RepresentativePath, result.Status,
                            result.Reason, false));
                    }
                    Report(false);
                }

                foreach (string file in longSkippedFiles)
                {
                    token.ThrowIfCancellationRequested();
                    if (!LooksLikeArchiveName(Path.GetFileName(file))) continue;
                    inconclusive++;
                    issues.Add(new ArchiveScanIssue(file, ArchiveInspectionStatus.Inconclusive,
                        "긴 경로 지원이 꺼져 있어 압축파일을 검사하지 않았습니다.", false));
                    Report(false);
                }

                for (int index = childDirectories.Count - 1; index >= 0; index--)
                    pending.Push(childDirectories[index]);
                Report(false);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Report(true);
        return Summary();
    }

    private static EnumerationOptions CreateEnumerationOptions() => new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false
    };

    private static bool IsRecoverable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException;

    private static bool LooksLikeArchiveName(string name)
    {
        string extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is ".7z" or ".zip" or ".rar" || ArchiveLikeSuffix.IsMatch(name);
    }
}
