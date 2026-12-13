using System.Text.Json;

namespace Workmate;

internal sealed record LauncherSettings(string StorageRoot);

internal static class LauncherSettingsStore
{

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Workmate");

    private static string SettingsPath => Path.Combine(DefaultRoot, "launcher-settings.json");

    public static LauncherSettings? Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            var settings = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(SettingsPath));
            return settings is not null && !string.IsNullOrWhiteSpace(settings.StorageRoot)
                ? settings with { StorageRoot = Path.GetFullPath(settings.StorageRoot) }
                : null;
        }
        catch { return null; }
    }

    public static void Save(string storageRoot)
    {
        Directory.CreateDirectory(DefaultRoot);
        var settings = new LauncherSettings(Path.GetFullPath(storageRoot));
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

