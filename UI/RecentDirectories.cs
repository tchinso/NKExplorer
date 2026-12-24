namespace NKExplorer.UI;

/// <summary>
/// Window-scoped, most-recently-used list of directories. It is only persisted
/// when the user enables saving on exit.
/// </summary>
internal sealed class RecentDirectories
{
    public const int DefaultCapacity = 20;
    public const int MinimumCapacity = 5;
    public const int MaximumCapacity = 50;

    private readonly List<string> items = [];
    private readonly HashSet<string> membership = new(StringComparer.OrdinalIgnoreCase);
    private int limit = DefaultCapacity;

    public RecentDirectories(int limit = DefaultCapacity) => SetLimit(limit);

    /// <summary>The current maximum number of remembered folders.</summary>
    public int Limit => limit;

    public IReadOnlyList<string> Items => items;

    /// <summary>Changes the limit and trims the oldest entries beyond it.</summary>
    public void SetLimit(int value)
    {
        limit = Math.Clamp(value, MinimumCapacity, MaximumCapacity);
        if (items.Count > limit)
        {
            foreach (string removed in items.GetRange(limit, items.Count - limit)) membership.Remove(removed);
            items.RemoveRange(limit, items.Count - limit);
        }
    }

    /// <summary>Replaces the list with saved paths in their saved order, newest first.</summary>
    public void Restore(IEnumerable<string> paths)
    {
        items.Clear();
        membership.Clear();
        foreach (string path in paths)
        {
            if (items.Count >= limit) break;
            string? normalized = Normalize(path);
            if (normalized is null || !membership.Add(normalized)) continue;
            items.Add(normalized);
        }
    }

    /// <summary>True when the exact folder path is in the recent list.</summary>
    public bool Contains(string path)
    {
        string? normalized = Normalize(path);
        return normalized is not null && membership.Contains(normalized);
    }

    /// <summary>Records a visited directory at the front, newest first.</summary>
    public void Record(string path)
    {
        string? normalized = Normalize(path);
        if (normalized is null) return;
        if (membership.Remove(normalized)) items.RemoveAll(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
        items.Insert(0, normalized);
        membership.Add(normalized);
        if (items.Count > limit)
        {
            foreach (string removed in items.GetRange(limit, items.Count - limit)) membership.Remove(removed);
            items.RemoveRange(limit, items.Count - limit);
        }
    }

    public void Clear()
    {
        items.Clear();
        membership.Clear();
    }

    private static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string normalized = ExplorerTab.NormalizePath(path);
            return normalized.Length == 0 ? null : normalized;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
