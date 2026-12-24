namespace NKExplorer.Core;

public enum DirectorySortColumn
{
    Name,
    Extension,
    Size,
    Modified
}

/// <summary>Controls the entries returned by a directory listing.</summary>
public sealed record DirectoryQuery
{
    /// <summary>Case-insensitive substring of a file or folder name.</summary>
    public string Filter { get; init; } = string.Empty;

    /// <summary>Includes dot-prefixed entries and entries with the Windows Hidden or System attribute.</summary>
    public bool ShowHidden { get; init; }

    public DirectorySortColumn SortBy { get; init; } = DirectorySortColumn.Name;

    public bool Descending { get; init; }

    /// <summary>Skips sorting during directory enumeration; cached filtering always sorts its output.</summary>
    public bool SkipSort { get; init; }
}
