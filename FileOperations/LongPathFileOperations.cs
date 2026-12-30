using System.Security;
using NKExplorer.Core;
using NKExplorer.UI;

namespace NKExplorer.FileOperations;

/// <summary>
/// Managed copy, move and rename fallback for paths longer than the legacy
/// 260-character limit when the Windows shell cannot create a shell item for
/// them. Copies are staged under a job-unique .nkexplorer-<GUID>.partial name
/// in the destination folder and published by rename, so an interrupted copy
/// never leaves a partial file under the final name. It never overwrites an
/// existing item and never re-enters a reparse point.
/// </summary>
internal static class LongPathFileOperations
{
    private const string PartialPrefix = ".nkexplorer-";
    private const string PartialSuffix = ".partial";

    public static bool CopyOrMove(IReadOnlyList<string> paths, string destination, bool move)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string target = PathPolicy.Normalize(destination);
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException("대상 폴더를 찾을 수 없습니다: " + destination);

        var sources = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            string source = PathPolicy.Normalize(path);
            bool directory = Directory.Exists(source);
            if (!directory && !File.Exists(source))
                throw new FileNotFoundException("원본 항목을 찾을 수 없습니다: " + path, source);
            if (PathPolicy.Parent(source) is null)
                throw new ArgumentException("드라이브나 공유의 루트는 복사하거나 이동할 수 없습니다: " + source);
            if (IsReparsePoint(source))
                throw new NotSupportedException("심볼릭 링크나 정션은 긴 경로 복사에서 지원하지 않습니다: " + source);
            bool sameVolume = PathPolicy.SameVolume(source, target);
            if (move && sameVolume && PathPolicy.IsUnderOrEqual(target, source))
                throw new IOException("폴더를 자기 자신이나 하위 폴더로 이동할 수 없습니다: " + source);
            if (!move && PathPolicy.IsUnderOrEqual(target, source))
                throw new IOException("폴더를 자기 자신이나 하위 폴더로 복사할 수 없습니다: " + source);
            sources.Add(source);
        }

        // Validation above completes before anything is changed; a failure during
        // the loop can leave earlier items completed, matching shell behaviour.
        foreach (string source in sources)
        {
            bool directory = Directory.Exists(source);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
            bool sameVolume = PathPolicy.SameVolume(source, target);
            if (move && sameVolume)
            {
                string destPath = UniqueTarget(target, name, directory);
                if (directory) Directory.Move(source, destPath);
                else File.Move(source, destPath);
            }
            else
            {
                CopyWithStaging(source, target, name, directory, removeSource: move);
            }
        }
        return true;
    }

    public static bool Rename(string sourcePath, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName) || newName is "." or ".." ||
            newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("사용할 수 없는 이름입니다.", nameof(newName));
        string source = PathPolicy.Normalize(sourcePath);
        bool directory = Directory.Exists(source);
        if (!directory && !File.Exists(source))
            throw new FileNotFoundException("이름을 바꿀 항목을 찾을 수 없습니다: " + sourcePath, source);
        string? parent = PathPolicy.Parent(source);
        if (parent is null) throw new IOException("드라이브나 공유의 루트 이름은 바꿀 수 없습니다.");
        string destPath = Path.Combine(parent, newName);
        if (string.Equals(source, destPath, StringComparison.OrdinalIgnoreCase)) return true;
        if (File.Exists(destPath) || Directory.Exists(destPath))
            throw new IOException("같은 이름의 항목이 이미 있습니다: " + newName);
        if (directory) Directory.Move(source, destPath);
        else File.Move(source, destPath);
        return true;
    }

    public static bool CreateDirectory(string path)
    {
        string normalized = PathPolicy.Normalize(path);
        if (Directory.Exists(normalized) || File.Exists(normalized)) return false;
        Directory.CreateDirectory(normalized);
        return true;
    }

    private static void CopyWithStaging(string source, string targetDirectory, string name, bool directory,
        bool removeSource)
    {
        string temporary = Path.Combine(targetDirectory,
            PartialPrefix + Guid.NewGuid().ToString("N") + PartialSuffix);
        bool published = false;
        try
        {
            var manifest = new List<SourceEntry>();
            if (directory) CopyDirectoryTracked(source, temporary, manifest);
            else CopyFileTracked(source, temporary, relativePath: "", manifest);

            PublishStaged(temporary, targetDirectory, name, directory, out published);

            if (!removeSource) return;
            try
            {
                if (!SourceUnchanged(source, directory, manifest))
                    throw new IOException("원본 항목이 변경되었거나 새 항목이 생겼습니다.");
                DeleteVerifiedSource(source, directory, manifest);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                throw new IOException(
                    "대상에 복사했지만 원본을 모두 정리하지 못했습니다. 원본과 대상을 확인하세요. " + exception.Message,
                    exception);
            }
        }
        finally
        {
            if (!published) TryDeleteTemporary(temporary);
        }
    }

    private static string PublishStaged(string temporary, string targetDirectory, string originalName, bool directory,
        out bool published)
    {
        published = false;
        for (int attempt = 0; attempt < 100; attempt++)
        {
            string candidate = UniqueTarget(targetDirectory, originalName, directory);
            try
            {
                if (directory) Directory.Move(temporary, candidate);
                else File.Move(temporary, candidate);
                published = true;
                return candidate;
            }
            catch (IOException) when (Exists(candidate))
            {
                // The chosen name was claimed after it was checked. Pick the next
                // available name without overwriting the other item.
            }
        }
        throw new IOException("사용할 수 있는 대상 이름을 찾지 못했습니다: " + originalName);
    }

    private static string UniqueTarget(string target, string name, bool directory)
    {
        string candidate = Path.Combine(target, name);
        if (!Exists(candidate)) return candidate;
        string stem = directory ? name : Path.GetFileNameWithoutExtension(name);
        string extension = directory ? string.Empty : Path.GetExtension(name);
        for (int number = 1; number < int.MaxValue; number++)
        {
            candidate = Path.Combine(target, $"{stem} ({number}){extension}");
            if (!Exists(candidate)) return candidate;
        }
        throw new IOException("사용할 수 있는 대상 이름을 찾지 못했습니다: " + name);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void CopyFileTracked(string source, string destination, string relativePath,
        List<SourceEntry> manifest)
    {
        if (IsReparsePoint(source))
            throw new NotSupportedException("심볼릭 링크 파일은 복사할 수 없습니다: " + source);
        SourceEntry before = CaptureEntry(source, relativePath, directory: false);
        File.Copy(source, destination, overwrite: false);
        SourceEntry after = CaptureEntry(source, relativePath, directory: false);
        if (!before.Matches(after))
            throw new IOException("복사 중 원본 파일이 변경되었습니다: " + source);
        manifest.Add(after);
    }

    private static void CopyDirectoryTracked(string source, string destination, List<SourceEntry> manifest)
    {
        CopyDirectoryTracked(source, destination, relativePath: "", manifest);
    }

    private static void CopyDirectoryTracked(string source, string destination, string relativePath,
        List<SourceEntry> manifest)
    {
        if (IsReparsePoint(source))
            throw new NotSupportedException("심볼릭 링크나 정션은 복사할 수 없습니다: " + source);
        Directory.CreateDirectory(destination);
        manifest.Add(CaptureEntry(source, relativePath, directory: true));

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            string childRelative = relativePath.Length == 0 ? name : Path.Combine(relativePath, name);
            CopyFileTracked(file, Path.Combine(destination, name), childRelative, manifest);
        }
        foreach (string folder in Directory.EnumerateDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            string childRelative = relativePath.Length == 0 ? name : Path.Combine(relativePath, name);
            CopyDirectoryTracked(folder, Path.Combine(destination, name), childRelative, manifest);
        }
    }

    private static SourceEntry CaptureEntry(string path, string relativePath, bool directory)
    {
        bool hasIdentity = MoveUndoHistory.FileIdentity.TryRead(path, out MoveUndoHistory.FileIdentity identity);
        if (directory)
            return new SourceEntry(relativePath, true, hasIdentity, identity, 0, 0);
        var info = new FileInfo(path);
        return new SourceEntry(relativePath, false, hasIdentity, identity, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    /// <summary>
    /// Checks the complete copied tree before removing a cross-volume move's
    /// source. A new, removed or modified entry makes the result uncertain, so
    /// the source is left untouched rather than deleting something not copied.
    /// </summary>
    private static bool SourceUnchanged(string root, bool directory, IReadOnlyList<SourceEntry> manifest)
    {
        try
        {
            if (!directory)
            {
                if (!File.Exists(root) || IsReparsePoint(root) || manifest.Count != 1 ||
                    manifest[0].IsDirectory) return false;
                return manifest[0].Matches(CaptureEntry(root, string.Empty, directory: false));
            }

            if (!Directory.Exists(root) || IsReparsePoint(root)) return false;
            var expected = new Dictionary<string, SourceEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (SourceEntry entry in manifest)
            {
                if (!entry.HasIdentity) return false;
                if (!expected.TryAdd(entry.RelativePath, entry)) return false;
            }
            if (!expected.TryGetValue(string.Empty, out SourceEntry rootEntry) || !rootEntry.IsDirectory ||
                !rootEntry.Matches(CaptureEntry(root, string.Empty, directory: true))) return false;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };
            if (!VerifyDirectoryContents(root, string.Empty, expected, seen)) return false;
            return seen.Count == expected.Count;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static bool VerifyDirectoryContents(string directory, string relativePath,
        Dictionary<string, SourceEntry> expected, HashSet<string> seen)
    {
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (IsReparsePoint(file)) return false;
            string relative = CombineRelative(relativePath, Path.GetFileName(file));
            if (!expected.TryGetValue(relative, out SourceEntry entry) || entry.IsDirectory) return false;
            if (!entry.Matches(CaptureEntry(file, relative, directory: false))) return false;
            if (!seen.Add(relative)) return false;
        }
        foreach (string folder in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (IsReparsePoint(folder)) return false;
            string relative = CombineRelative(relativePath, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));
            if (!expected.TryGetValue(relative, out SourceEntry entry) || !entry.IsDirectory) return false;
            if (!entry.Matches(CaptureEntry(folder, relative, directory: true))) return false;
            if (!seen.Add(relative)) return false;
            if (!VerifyDirectoryContents(folder, relative, expected, seen)) return false;
        }
        return true;
    }

    private static string CombineRelative(string parent, string name) =>
        parent.Length == 0 ? name : Path.Combine(parent, name);

    private static void DeleteVerifiedSource(string root, bool directory, IReadOnlyList<SourceEntry> manifest)
    {
        if (!directory)
        {
            VerifyBeforeDelete(root, string.Empty, manifest[0], directory: false);
            DeleteFileClearingReadOnly(root);
            return;
        }

        foreach (SourceEntry entry in manifest.Where(entry => !entry.IsDirectory)
                     .OrderByDescending(entry => entry.RelativePath.Count(character =>
                         character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar)))
        {
            string path = Path.Combine(root, entry.RelativePath);
            VerifyBeforeDelete(path, entry.RelativePath, entry, directory: false);
            DeleteFileClearingReadOnly(path);
        }
        foreach (SourceEntry entry in manifest.Where(entry => entry.IsDirectory)
                     .OrderByDescending(entry => entry.RelativePath.Length))
        {
            string path = entry.RelativePath.Length == 0 ? root : Path.Combine(root, entry.RelativePath);
            VerifyBeforeDelete(path, entry.RelativePath, entry, directory: true);
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            Directory.Delete(path, recursive: false);
        }
    }

    private static void VerifyBeforeDelete(string path, string relativePath, SourceEntry expected, bool directory)
    {
        if (IsReparsePoint(path))
            throw new IOException("원본 항목이 링크로 바뀌어 정리를 중단했습니다: " + path);
        SourceEntry current = CaptureEntry(path, relativePath, directory);
        if (!expected.Matches(current))
            throw new IOException("원본 항목이 변경되어 정리를 중단했습니다: " + path);
    }

    private static void DeleteFileClearingReadOnly(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException("심볼릭 링크 파일은 정리하지 않습니다: " + path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                DeleteFileClearingReadOnly(path);
                return;
            }
            if (!Directory.Exists(path)) return;
            // The staging name is expected to be a plain directory. If it was
            // replaced by a link, leave it alone instead of following its target.
            FileAttributes rootAttributes = File.GetAttributes(path);
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0) return;
            DeleteTemporaryContents(path);
            rootAttributes = File.GetAttributes(path);
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0) return;
            if ((rootAttributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, rootAttributes & ~FileAttributes.ReadOnly);
            Directory.Delete(path, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Only this job's temporary name is ever passed here. If cleanup
            // itself fails, the original copy error is still more useful.
        }
    }

    /// <summary>Deletes only regular entries of this job's staging directory, one level at a time.</summary>
    private static void DeleteTemporaryContents(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((attributes & FileAttributes.Directory) == 0)
            {
                try { DeleteFileClearingReadOnly(entry); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException) { }
                continue;
            }
            try
            {
                DeleteTemporaryContents(entry);
                FileAttributes current = File.GetAttributes(entry);
                if ((current & FileAttributes.ReparsePoint) != 0) continue;
                if ((current & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(entry, current & ~FileAttributes.ReadOnly);
                Directory.Delete(entry, recursive: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException) { }
        }
    }

    private readonly record struct SourceEntry(string RelativePath, bool IsDirectory, bool HasIdentity,
        MoveUndoHistory.FileIdentity Identity, long Length, long LastWriteTimeUtcTicks)
    {
        internal bool Matches(SourceEntry other) =>
            HasIdentity && other.HasIdentity && IsDirectory == other.IsDirectory && Identity == other.Identity &&
            (IsDirectory || (Length == other.Length && LastWriteTimeUtcTicks == other.LastWriteTimeUtcTicks));
    }
}
