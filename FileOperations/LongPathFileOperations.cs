using NKExplorer.Core;

namespace NKExplorer.FileOperations;

/// <summary>
/// Managed copy, move and rename fallback for paths longer than the legacy
/// 260-character limit when the Windows shell cannot create a shell item for
/// them. It never overwrites an existing item, never re-enters a reparse point
/// and never permanently deletes a source that could not be recycled.
/// </summary>
internal static class LongPathFileOperations
{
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
            string destPath = UniqueTarget(target, name, directory);
            bool sameVolume = PathPolicy.SameVolume(source, destPath);
            if (move && sameVolume)
            {
                if (directory) Directory.Move(source, destPath);
                else File.Move(source, destPath);
            }
            else if (move)
            {
                CopyItem(source, destPath, directory);
                DeleteTree(source);
            }
            else CopyItem(source, destPath, directory);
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

    private static void CopyItem(string source, string destination, bool directory)
    {
        if (directory) CopyDirectory(source, destination);
        else File.Copy(source, destination, overwrite: false);
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (IsReparsePoint(source))
            throw new NotSupportedException("심볼릭 링크나 정션은 복사할 수 없습니다: " + source);
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            if (IsReparsePoint(file))
                throw new NotSupportedException("심볼릭 링크 파일은 복사할 수 없습니다: " + file);
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }
        foreach (string folder in Directory.EnumerateDirectories(source))
            CopyDirectory(folder, Path.Combine(destination, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))));
    }

    /// <summary>Deletes a source only after its cross-volume move copy has completed.</summary>
    private static void DeleteTree(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) != 0)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(path, recursive: false);
                return;
            }
            foreach (string file in Directory.EnumerateFiles(path)) DeleteTree(file);
            foreach (string folder in Directory.EnumerateDirectories(path)) DeleteTree(folder);
            Directory.Delete(path, recursive: false);
            return;
        }
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }
}
