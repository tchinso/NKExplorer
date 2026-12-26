using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NKExplorer.Configuration;

/// <summary>Reads and atomically writes the current user's UTF-8 settings and recent-history files.</summary>
/// <remarks>
/// Without an explicit directory the store prefers the roaming profile, then the local profile,
/// then a dot folder in the user profile, then a per-user dot folder beside the executable.
/// A denied location never loses the change while another candidate is writable; only when every
/// candidate fails is the failure reported to the caller.
/// </remarks>
public sealed class SettingsStore
{
    private const string FileName = "settings.json";
    private const string RecentFileName = "recent.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly object syncRoot = new();
    private readonly string[] candidates;
    private string? selectedDirectory;
    private string? selectedRecentDirectory;

    public SettingsStore(string? directoryPath = null)
        : this(directoryPath is null ? GetDefaultDirectories() : [directoryPath])
    {
    }

    private SettingsStore(IReadOnlyList<string> directories)
    {
        candidates = RemoveDuplicates(directories);
        selectedDirectory = candidates.Length == 0 ? null : candidates[0];
        selectedRecentDirectory = selectedDirectory;
    }

    /// <summary>Creates a store over an explicit, ordered candidate list. Used by tests.</summary>
    internal static SettingsStore CreateForDirectories(IReadOnlyList<string> directories) => new(directories);

    /// <summary>The location that was read or written most recently, or the first candidate.</summary>
    public string DirectoryPath => selectedDirectory ?? string.Empty;

    public string FilePath => DirectoryPath.Length == 0 ? string.Empty : Path.Combine(DirectoryPath, FileName);

    /// <summary>The location of the recent-history file, tracked independently from settings.json.</summary>
    public string RecentFilePath => RecentDirectoryPath.Length == 0 ? string.Empty : Path.Combine(RecentDirectoryPath, RecentFileName);

    private string RecentDirectoryPath => selectedRecentDirectory ?? candidates.FirstOrDefault() ?? string.Empty;

    public UserSettings Load()
    {
        lock (syncRoot)
        {
            UserSettings? newest = ReadNewest<UserSettings>(FileName, out string? newestDirectory);
            if (newestDirectory is not null) selectedDirectory = newestDirectory;
            if (newest is null) return new UserSettings();
            return Normalize(newest);
        }
    }

    /// <remarks>Exceptions are reported to the caller rather than silently losing changes.</remarks>
    public void Save(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (syncRoot)
        {
            string directory = SaveToCandidates(FileName, settings, selectedDirectory, "settings");
            selectedDirectory = directory;
        }
    }

    /// <summary>Reads the saved recent-folder list; a missing or corrupt file yields an empty list.</summary>
    public IReadOnlyList<string> LoadRecent()
    {
        lock (syncRoot)
        {
            RecentFile? newest = ReadNewest<RecentFile>(RecentFileName, out string? newestDirectory);
            if (newestDirectory is not null) selectedRecentDirectory = newestDirectory;
            if (newest?.Items is not { } items) return [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (string item in items)
            {
                if (string.IsNullOrWhiteSpace(item)) continue;
                string normalized;
                try { normalized = Path.TrimEndingDirectorySeparator(item.Trim()); }
                catch (ArgumentException) { continue; }
                if (normalized.Length == 0 || !seen.Add(normalized)) continue;
                result.Add(normalized);
            }
            return result;
        }
    }

    /// <summary>Atomically writes the recent-folder list. An empty list explicitly clears the history.</summary>
    public void SaveRecent(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        lock (syncRoot)
        {
            var payload = new RecentFile { Items = paths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList() };
            string directory = SaveToCandidates(RecentFileName, payload, selectedRecentDirectory, "recent history");
            selectedRecentDirectory = directory;
        }
    }

    private T? ReadNewest<T>(string fileName, out string? newestDirectory) where T : class
    {
        T? newest = null;
        newestDirectory = null;
        DateTime newestWriteTime = DateTime.MinValue;
        foreach (string directory in candidates)
        {
            string path = Path.Combine(directory, fileName);
            // A newer but corrupt file must not hide an older valid one.
            if (!TryRead<T>(path, out T? value, out DateTime writeTime)) continue;
            if (newest is not null && writeTime <= newestWriteTime) continue;
            newest = value;
            newestDirectory = directory;
            newestWriteTime = writeTime;
        }
        return newest;
    }

    private string SaveToCandidates<T>(string fileName, T value, string? selected, string label)
    {
        List<string> attempts = AttemptOrder(selected);
        if (attempts.Count == 0)
            throw new IOException("설정을 저장할 위치를 찾을 수 없습니다. 사용자 프로필 폴더를 확인하세요.");

        List<(string Directory, Exception Error)> failures = [];
        foreach (string directory in attempts)
        {
            try
            {
                SaveAtomic(directory, fileName, value);
                return directory;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                failures.Add((directory, error));
            }
        }

        throw new IOException(
            $"{(label == "settings" ? "설정" : "최근 기록")}을 저장할 수 없습니다: " + string.Join(" | ", failures.Select(failure => failure.Directory)),
            new AggregateException(failures.Select(failure => failure.Error)));
    }

    private List<string> AttemptOrder(string? selected)
    {
        var order = new List<string>(candidates.Length + 1);
        if (selected is not null) order.Add(selected);
        foreach (string directory in candidates)
        {
            if (!order.Contains(directory, StringComparer.OrdinalIgnoreCase)) order.Add(directory);
        }
        return order;
    }

    private static void SaveAtomic<T>(string directory, string fileName, T value)
    {
        Directory.CreateDirectory(directory);
        string prefix = fileName.StartsWith("recent", StringComparison.Ordinal) ? ".recent-" : ".settings-";
        string temporaryPath = Path.Combine(directory, $"{prefix}{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value, JsonOptions);
            }

            // A same-directory rename avoids leaving a partially written file.
            File.Move(temporaryPath, Path.Combine(directory, fileName), overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
                // The original save exception, if any, is more useful than cleanup errors.
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (SecurityException)
            {
                // The temporary file is already being abandoned; cleanup must
                // never mask a successful replacement or the original error.
            }
        }
    }

    private static bool TryRead<T>(string path, out T? value, out DateTime writeTime) where T : class
    {
        value = null;
        writeTime = DateTime.MinValue;
        try
        {
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            T? parsed = JsonSerializer.Deserialize<T>(file, JsonOptions);
            if (parsed is null) return false;
            value = parsed;
            writeTime = stamp;
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
            or IOException or SecurityException or JsonException)
        {
            return false;
        }
    }

    private static string[] RemoveDuplicates(IReadOnlyList<string> directories)
    {
        var unique = new List<string>(directories.Count);
        foreach (string directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            if (!Path.IsPathRooted(directory)) continue;
            if (unique.Contains(directory, StringComparer.OrdinalIgnoreCase)) continue;
            unique.Add(directory);
        }
        return [.. unique];
    }

    private static IReadOnlyList<string> GetDefaultDirectories() =>
        BuildDefaultDirectories(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppContext.BaseDirectory,
            CurrentUserSid());

    /// <summary>
    /// Builds the ordered default candidates. Roots and the user SID are supplied so
    /// the same construction can be verified without touching the real profile.
    /// </summary>
    internal static IReadOnlyList<string> BuildDefaultDirectories(string roamingRoot, string localRoot,
        string profileRoot, string baseDirectory, string? userSid)
    {
        var directories = new List<string>(4);
        Add(directories, roamingRoot, Path.Combine("NyanKatSoft", "NKExplorer"));
        Add(directories, localRoot, Path.Combine("NyanKatSoft", "NKExplorer"));
        Add(directories, profileRoot, ".NKExplorer");
        // A shared or otherwise unwritable profile still leaves the executable's own
        // folder; the SID keeps the users of one installation apart.
        if (IsUsableSegment(userSid) && IsLocalAbsoluteDirectory(baseDirectory))
            directories.Add(Path.Combine(baseDirectory, ".NKExplorer", userSid!));
        return directories;

        static void Add(List<string> target, string root, string relative)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root)) return;
            target.Add(Path.Combine(root, relative));
        }
    }

    /// <summary>A single folder name that cannot escape the directory it is joined to.</summary>
    private static bool IsUsableSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value is not "." and not ".." &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>Accepts a local, fully qualified executable folder; share roots are skipped.</summary>
    private static bool IsLocalAbsoluteDirectory(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length >= 2 && path[1] == ':' &&
        Path.IsPathFullyQualified(path);

    /// <summary>The current Windows user's SID, or null when it cannot be read.</summary>
    private static string? CurrentUserSid()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException
            or InvalidOperationException or PlatformNotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static UserSettings Normalize(UserSettings? settings)
    {
        settings ??= new UserSettings();
        settings.LastLocation = string.IsNullOrWhiteSpace(settings.LastLocation) ? null : settings.LastLocation;
        settings.FavoriteFolders = (settings.FavoriteFolders ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings.ContextMenuFavoriteIds = new HashSet<string>(
            (settings.ContextMenuFavoriteIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id) && !ContextMenuFavorites.IsBuiltIn(id)),
            StringComparer.OrdinalIgnoreCase);
        settings.ContextMenuFavoriteOrder = (settings.ContextMenuFavoriteOrder ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id) &&
                (ContextMenuFavorites.IsBuiltInId(id) || settings.ContextMenuFavoriteIds.Contains(id)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in settings.ContextMenuFavoriteLabels ?? [])
            if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value) &&
                settings.ContextMenuFavoriteIds.Contains(entry.Key))
                labels[entry.Key] = entry.Value;
        settings.ContextMenuFavoriteLabels = labels;

        // Keep the selected tab when empty entries before it are discarded.
        var savedTabs = settings.OpenTabs ?? [];
        int savedIndex = Math.Clamp(settings.ActiveTabIndex, 0, Math.Max(0, savedTabs.Count - 1));
        int selectedIndex = savedTabs.Take(savedIndex + 1).Count(path => !string.IsNullOrWhiteSpace(path)) - 1;
        settings.OpenTabs = savedTabs.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        settings.ActiveTabIndex = Math.Clamp(selectedIndex, 0, Math.Max(0, settings.OpenTabs.Count - 1));

        settings.PreviewCacheSizeMB = Math.Clamp(settings.PreviewCacheSizeMB, 32, 2048);
        settings.RecentLimit = Math.Clamp(settings.RecentLimit, 5, 50);
        settings.FontSize = Math.Clamp(settings.FontSize, 10, 24);
        settings.ListItemSpacing = Math.Clamp(settings.ListItemSpacing, 0, 24);
        settings.TileItemSpacing = Math.Clamp(settings.TileItemSpacing, 0, 24);
        settings.TileSize = Math.Clamp(settings.TileSize, 76, 244);
        settings.SidebarItemSpacing = Math.Clamp(settings.SidebarItemSpacing, 0, 24);
        settings.TabSpacing = Math.Clamp(settings.TabSpacing, 0, 24);
        settings.FontFamilyName = string.IsNullOrWhiteSpace(settings.FontFamilyName) ? null : settings.FontFamilyName.Trim();
        settings.TabBackground = NormalizeColor(settings.TabBackground);
        settings.SidebarBackground = NormalizeColor(settings.SidebarBackground);
        settings.ExplorerBackground = NormalizeColor(settings.ExplorerBackground);
        settings.NavigationBackground = NormalizeColor(settings.NavigationBackground);
        settings.StatusBackground = NormalizeColor(settings.StatusBackground);
        settings.RecentFolderBackground = NormalizeColor(settings.RecentFolderBackground);

        var layouts = new List<TabLayoutSettings>();
        foreach (TabLayoutSettings? layout in settings.TabLayouts ?? [])
        {
            TabLayoutSettings? normalized = TabLayoutSettings.Normalize(layout);
            if (normalized is not null) layouts.Add(normalized);
        }
        settings.TabLayouts = layouts;
        return settings;
    }

    /// <summary>Accepts an opaque #RRGGBB color; anything else falls back to the theme default.</summary>
    internal static string? NormalizeColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        if (trimmed.Length != 7 || trimmed[0] != '#') return null;
        for (int index = 1; index < trimmed.Length; index++)
        {
            if (!Uri.IsHexDigit(trimmed[index])) return null;
        }
        return "#" + trimmed[1..].ToUpperInvariant();
    }

    private sealed class RecentFile
    {
        public List<string>? Items { get; set; }
    }
}
