namespace NKExplorer.UI;

/// <summary>
/// Window-scoped, memory-only most-recently-used list of directories.
/// Nothing here is written to the settings file.
/// </summary>
internal sealed class RecentDirectories
{
    public const int Capacity = 20;
    private readonly List<string> items = [];

    /// <summary>Records a visited directory at the front, newest first.</summary>
    public void Record(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string normalized;
        try { normalized = ExplorerTab.NormalizePath(path); }
        catch (ArgumentException) { return; }
        items.RemoveAll(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
        items.Insert(0, normalized);
        if (items.Count > Capacity) items.RemoveRange(Capacity, items.Count - Capacity);
    }

    public IReadOnlyList<string> Items => items;

    public void Clear() => items.Clear();
}
