namespace NKExplorer.Core;

/// <summary>
/// Normalizes user-entered folders to ordinary drive or UNC paths and converts
/// them to the extended form only for Win32 calls that need it.
/// </summary>
internal static class PathPolicy
{
    public const int LegacyMaxPath = 260;

    /// <summary>True when the path needs long-path support to be opened.</summary>
    public static bool IsLongPath(string path) => path.Length >= LegacyMaxPath;

    /// <summary>
    /// Expands, quotes and resolves a requested path. Extended drive and UNC
    /// spellings are accepted and returned in ordinary form; device namespaces
    /// such as \\.\ are rejected because they are not folders.
    /// </summary>
    public static string Normalize(string input, string? currentDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        // Check the raw text first: ExpandEnvironmentVariables stops at an embedded NUL.
        string raw = input.Trim().Trim('"').Trim();
        if (raw.Length == 0) throw new ArgumentException("경로가 비어 있습니다.", nameof(input));
        if (raw.IndexOf('\0') >= 0 || raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("경로에 사용할 수 없는 문자가 있습니다.", nameof(input));
        string expanded = Environment.ExpandEnvironmentVariables(raw).Trim();
        if (expanded.Length == 0) throw new ArgumentException("경로가 비어 있습니다.", nameof(input));
        if (expanded.IndexOf('\0') >= 0 || expanded.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("경로에 사용할 수 없는 문자가 있습니다.", nameof(input));

        // \\?\UNC\server\share becomes \\server\share; \\?\C:\... becomes C:\...
        if (expanded.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            expanded = @"\\" + expanded[8..];
        else if (expanded.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            string rest = expanded[4..];
            if (rest.Length >= 3 && char.IsLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\') expanded = rest;
            else throw new ArgumentException("장치 경로는 폴더로 열 수 없습니다.", nameof(input));
        }

        // \\.\ and \??\ name devices, not folders in the file system.
        if (expanded.StartsWith(@"\\.\", StringComparison.Ordinal) || expanded.StartsWith(@"\??\", StringComparison.Ordinal))
            throw new ArgumentException("장치 경로는 폴더로 열 수 없습니다.", nameof(input));

        string baseDirectory = currentDirectory ?? Environment.CurrentDirectory;
        string full = Path.IsPathFullyQualified(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(expanded, baseDirectory);
        return Path.TrimEndingDirectorySeparator(full);
    }

    /// <summary>The extended spelling used for Win32 calls, for example \\?\C:\... or \\?\UNC\server\share.</summary>
    public static string ToExtendedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("경로가 비어 있습니다.", nameof(path));
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    /// <summary>The comparable volume identity: a drive root or a UNC share root.</summary>
    public static string? VolumeRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string normalized;
        try
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            normalized = Path.TrimEndingDirectorySeparator(path);
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string[] parts = normalized[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            return @"\\" + parts[0] + "\\" + parts[1];
        }
        return normalized.Length >= 2 && normalized[1] == ':' ? normalized[..2] : null;
    }

    public static bool SameVolume(string first, string second) =>
        VolumeRoot(first) is { } a && VolumeRoot(second) is { } b &&
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when candidate equals root or is inside it; name prefixes alone do not count.</summary>
    public static bool IsUnderOrEqual(string candidate, string root)
    {
        string? c = VolumeAndPath(candidate);
        string? r = VolumeAndPath(root);
        if (c is null || r is null) return false;
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The parent of a normalized path, or null at a drive or share root.</summary>
    public static string? Parent(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath)) return null;
        string trimmed = Path.TrimEndingDirectorySeparator(normalizedPath);
        // Drive or share roots have no parent.
        if (Path.GetPathRoot(trimmed) is { } root &&
            string.Equals(Path.TrimEndingDirectorySeparator(root), trimmed, StringComparison.OrdinalIgnoreCase)) return null;
        string? parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent)) return null;
        return parent;
    }

    private static string? VolumeAndPath(string path)
    {
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // Keep a bare drive or share root's own separator so its prefix stays valid.
            if (full.Length == 2 && full[1] == ':') full += Path.DirectorySeparatorChar;
            return full;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (PathTooLongException)
        {
            return null;
        }
    }
}
