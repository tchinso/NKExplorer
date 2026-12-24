namespace NKExplorer.Core;

public enum DirectorySortColumn
{
    Name,
    Extension,
    Size,
    Modified,
    Resolution,
    Duration
}

/// <summary>Media values used to order the resolution and duration columns.</summary>
internal readonly record struct MediaSortKey(int? Width, int? Height, long? DurationTicks)
{
    internal bool HasResolution => Width is > 0 && Height is > 0;

    internal bool HasDuration => DurationTicks is not null;

    internal long PixelCount => (long)Width!.Value * Height!.Value;
}

/// <summary>
/// Optional values supplied by the view for sorting. The comparer reads only
/// this snapshot, so ordering never touches the disk or a shell property store.
/// </summary>
internal sealed class DirectorySortContext
{
    public IReadOnlyDictionary<string, MediaSortKey>? MediaKeys { get; init; }

    public Func<string, long?>? FolderSize { get; init; }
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

    /// <summary>Per-view media values and known folder totals for the comparer.</summary>
    internal DirectorySortContext? SortContext { get; init; }
}
