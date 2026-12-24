namespace NKExplorer.UI;

/// <summary>Display formatting shared by the list, the tiles and the status bar.</summary>
internal static class Formatting
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Size(long bytes)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} {SizeUnits[unit]}" : $"{value:N1} {SizeUnits[unit]}";
    }

    public static string Duration(TimeSpan length)
    {
        if (length < TimeSpan.Zero) return string.Empty;
        long hours = (long)length.TotalHours;
        return hours > 0
            ? $"{hours:00}:{length.Minutes:00}:{length.Seconds:00}"
            : $"{length.Minutes:00}:{length.Seconds:00}";
    }

    public static string Resolution(Media.MediaMetadata? metadata) =>
        metadata is { Width: > 0, Height: > 0 } ? $"{metadata.Width} × {metadata.Height}" : string.Empty;

    public static string TypeName(Core.FileEntry entry) =>
        entry.IsDirectory ? "파일 폴더" : string.IsNullOrEmpty(entry.Extension) ? "파일" : $"{entry.Extension} 파일";
}
