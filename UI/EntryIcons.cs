using Avalonia.Media;

namespace NKExplorer.UI;

/// <summary>Immediate category icon shown until the real Windows shell icon arrives.</summary>
internal static class EntryIcons
{
    private static readonly Geometry Folder = Geometry.Parse(
        "M2.5 7A2.5 2.5 0 0 1 5 4.5h4.2c.7 0 1.3.3 1.8.8l1.1 1.2H19A2.5 2.5 0 0 1 21.5 9v9A2.5 2.5 0 0 1 19 20.5H5A2.5 2.5 0 0 1 2.5 18Z");

    private static readonly Geometry File = Geometry.Parse(
        "M6.5 2.5h7.3l4.7 4.7v13.3a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V3.5a1 1 0 0 1 1-1Zm7 1.2v4.1h4.1");

    private static readonly Geometry Text = Geometry.Parse(
        "M6.5 2.5h7.3l4.7 4.7v13.3a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V3.5a1 1 0 0 1 1-1Zm7 1.2v4.1h4.1M8.6 12.5h6.8M8.6 16h6.8");

    private static readonly Geometry Image = Geometry.Parse(
        "M3.5 5.5h17v13h-17Zm2 10.5 3.9-4.3 2.9 3.1 2-2.2 3.7 3.4a1.6 1.6 0 0 1-1.2.5ZM8 11.4a1.4 1.4 0 1 0 0-2.8 1.4 1.4 0 0 0 0 2.8Z");

    private static readonly Geometry Video = Geometry.Parse(
        "M3.5 5.5h17v13h-17Zm6.4 3.4 5.4 3.1-5.4 3.1Z");

    private static readonly Geometry Audio = Geometry.Parse(
        "M9 17.6V5.4l9.4-1.9v12.2M9 17.6a2.4 2.4 0 1 1-4.8 0 2.4 2.4 0 0 1 4.8 0Zm9.4-1.9a2.4 2.4 0 1 1-4.8 0 2.4 2.4 0 0 1 4.8 0Z");

    private static readonly Geometry Archive = Geometry.Parse(
        "M4.5 4.5h15v15h-15Zm0 4.4h15M10 4.5v2.2h4V4.5M11 11.5h2v2h-2Zm0 4h2v4h-2Z");

    private static readonly Geometry App = Geometry.Parse(
        "M13.2 2.5 5.6 13.7h4.9L10.4 21.5 18.4 9.9h-5Z");

    private static readonly Geometry Code = Geometry.Parse(
        "M9.2 7.4 4.3 12l4.9 4.6M14.8 7.4 19.7 12l-4.9 4.6M12.8 5.4l-1.6 13.2");

    private static readonly Geometry Sheet = Geometry.Parse(
        "M3.5 4.5h17v15h-17Zm0 5h17M3.5 14.5h17M9 9.5v10M15 9.5v10");

    private static readonly Geometry Slides = Geometry.Parse(
        "M3.5 4.5h17v11h-17ZM12 15.5v3.4M8 21.2l4-2.3 4 2.3");

    private static readonly Geometry Document = Geometry.Parse(
        "M6.5 2.5h7.3l4.7 4.7v13.3a1 1 0 0 1-1 1h-11a1 1 0 0 1-1-1V3.5a1 1 0 0 1 1-1Zm7 1.2v4.1h4.1M8.8 12h6.4M8.8 15.4h6.4M8.8 18.6h3.6");

    private static readonly Geometry Font = Geometry.Parse(
        "M7.4 19.5 12 4.5l4.6 15M9.1 14.4h5.8");

    private static readonly Geometry Drive = Geometry.Parse(
        "M3.5 6.5h17v11h-17Zm2.6 3v5h11.8v-5M7 14.8h.1");

    public static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#9AA6B8"));

    private static readonly IBrush FolderBrush = new SolidColorBrush(Color.Parse("#E0A126"));
    private static readonly IBrush FileBrush = new SolidColorBrush(Color.Parse("#9AA6B8"));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#7F93AB"));
    private static readonly IBrush ImageBrush = new SolidColorBrush(Color.Parse("#3FA97B"));
    private static readonly IBrush VideoBrush = new SolidColorBrush(Color.Parse("#C8679B"));
    private static readonly IBrush AudioBrush = new SolidColorBrush(Color.Parse("#C87C4B"));
    private static readonly IBrush ArchiveBrush = new SolidColorBrush(Color.Parse("#C4A45A"));
    private static readonly IBrush AppBrush = new SolidColorBrush(Color.Parse("#4C8FD6"));
    private static readonly IBrush CodeBrush = new SolidColorBrush(Color.Parse("#5B9BD5"));
    private static readonly IBrush SheetBrush = new SolidColorBrush(Color.Parse("#4E9E63"));
    private static readonly IBrush SlidesBrush = new SolidColorBrush(Color.Parse("#D0764A"));
    private static readonly IBrush DocumentBrush = new SolidColorBrush(Color.Parse("#5C7FBF"));
    private static readonly IBrush FontBrush = new SolidColorBrush(Color.Parse("#8D7BC0"));

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".dib", ".gif", ".tif", ".tiff", ".webp",
        ".avif", ".heic", ".heif", ".ico", ".svg", ".jxl", ".psd", ".tga", ".raw", ".dng", ".nef", ".cr2", ".arw"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".asf", ".mpg", ".mpeg", ".mpe",
        ".m2v", ".m2ts", ".mts", ".ts", ".3gp", ".3g2", ".flv", ".vob", ".ogv"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".oga", ".opus", ".wma", ".aiff", ".mid", ".midi", ".amr"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".iso", ".cab", ".jar", ".whl", ".nupkg"
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".py", ".java", ".c", ".cc", ".cpp", ".h",
        ".hpp", ".json", ".xml", ".yml", ".yaml", ".ps1", ".sh", ".bat", ".cmd", ".html", ".htm", ".css",
        ".scss", ".sql", ".go", ".rs", ".rb", ".php", ".kt", ".swift", ".toml", ".ini", ".cfg", ".props",
        ".csproj", ".sln", ".gradle", ".dockerfile", ".gitignore"
    };

    private static readonly HashSet<string> SheetExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".xls", ".xlsx", ".xlsm", ".xlsb", ".csv", ".tsv", ".ods", ".numbers" };

    private static readonly HashSet<string> SlidesExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".ppt", ".pptx", ".pptm", ".odp", ".key" };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".doc", ".docx", ".docm", ".rtf", ".odt", ".pdf", ".hwp", ".hwpx", ".epub" };

    private static readonly HashSet<string> FontExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".ttf", ".otf", ".ttc", ".woff", ".woff2", ".eot", ".fon" };

    private static readonly HashSet<string> AppExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".exe", ".msi", ".appx", ".msix", ".com", ".lnk", ".appref-ms", ".scr", ".cpl", ".dll", ".sys" };

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".txt", ".log", ".md", ".ini", ".cfg", ".text", ".nfo" };

    public static (Geometry Geometry, IBrush Brush) For(bool isDirectory, string extension)
    {
        if (isDirectory) return (Folder, FolderBrush);
        if (PlainTextExtensions.Contains(extension)) return (Text, TextBrush);
        if (AppExtensions.Contains(extension)) return (App, AppBrush);
        if (ImageExtensions.Contains(extension)) return (Image, ImageBrush);
        if (VideoExtensions.Contains(extension)) return (Video, VideoBrush);
        if (AudioExtensions.Contains(extension)) return (Audio, AudioBrush);
        if (ArchiveExtensions.Contains(extension)) return (Archive, ArchiveBrush);
        if (FontExtensions.Contains(extension)) return (Font, FontBrush);
        if (SlidesExtensions.Contains(extension)) return (Slides, SlidesBrush);
        if (SheetExtensions.Contains(extension)) return (Sheet, SheetBrush);
        if (CodeExtensions.Contains(extension)) return (Code, CodeBrush);
        if (DocumentExtensions.Contains(extension)) return (Document, DocumentBrush);
        return (File, FileBrush);
    }
}
