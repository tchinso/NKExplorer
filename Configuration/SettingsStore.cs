using System.Text.Encodings.Web;
using System.Text.Json;

namespace NKExplorer.Configuration;

/// <summary>Reads and atomically writes the current user's UTF-8 settings file.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly object syncRoot = new();

    public SettingsStore(string? directoryPath = null)
    {
        DirectoryPath = directoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "NyanKatSoft", "NKExplorer");
        FilePath = Path.Combine(DirectoryPath, "settings.json");
    }

    public string DirectoryPath { get; }
    public string FilePath { get; }

    public UserSettings Load()
    {
        lock (syncRoot)
        {
            try
            {
                using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return Normalize(JsonSerializer.Deserialize<UserSettings>(file, JsonOptions));
            }
            catch (FileNotFoundException)
            {
                return new UserSettings();
            }
            catch (DirectoryNotFoundException)
            {
                return new UserSettings();
            }
            catch (UnauthorizedAccessException)
            {
                return new UserSettings();
            }
            catch (IOException)
            {
                return new UserSettings();
            }
            catch (JsonException)
            {
                return new UserSettings();
            }
        }
    }

    /// <remarks>Exceptions are reported to the caller rather than silently losing changes.</remarks>
    public void Save(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (syncRoot)
        {
            Directory.CreateDirectory(DirectoryPath);
            var temporaryPath = Path.Combine(DirectoryPath, $".settings-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, settings, JsonOptions);
                }

                // A same-directory rename avoids leaving a partially written settings file.
                File.Move(temporaryPath, FilePath, overwrite: true);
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
            }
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
            (settings.ContextMenuFavoriteIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        // Keep the selected tab when empty entries before it are discarded.
        var savedTabs = settings.OpenTabs ?? [];
        int savedIndex = Math.Clamp(settings.ActiveTabIndex, 0, Math.Max(0, savedTabs.Count - 1));
        int selectedIndex = savedTabs.Take(savedIndex + 1).Count(path => !string.IsNullOrWhiteSpace(path)) - 1;
        settings.OpenTabs = savedTabs.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        settings.ActiveTabIndex = Math.Clamp(selectedIndex, 0, Math.Max(0, settings.OpenTabs.Count - 1));
        return settings;
    }
}
