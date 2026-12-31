using System;
using System.IO;
using System.Text.Json;

namespace TenantManager.App.Data;

public static class SettingsPersistence
{
    public static string? SettingsFilePath { get; set; }

    public static AppSettings LoadSettings()
    {
        try
        {
            var path = SettingsFilePath ?? "settings.json";
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                return settings ?? new AppSettings();
            }
        }
        catch (Exception)
        {
            // Ignored on purpose: an unreadable or corrupt settings file must not close the app; defaults are used.
        }
        return new AppSettings();
    }

    public static void SaveSettings(AppSettings settings)
    {
        try
        {
            var path = SettingsFilePath ?? "settings.json";
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch (Exception)
        {
            // Ignored on purpose: failing to save preferences must not close the app.
        }
    }
}
