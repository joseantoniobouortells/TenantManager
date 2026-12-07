using System;
using System.IO;

namespace TenantManager.App.Data;

public static class DatabasePath
{
    public const string DbPathEnvVar = "TENANTMANAGER_DB_PATH";

    private static readonly string BaseDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TenantManager");

    public static string FullPath
    {
        get
        {
            var envOverride = Environment.GetEnvironmentVariable(DbPathEnvVar);
            if (!string.IsNullOrWhiteSpace(envOverride))
                return Path.GetFullPath(envOverride.Trim());

            return Path.Combine(BaseDirectory, "tenantmanager.db");
        }
    }

    public static string SettingsPath => Path.Combine(BaseDirectory, "settings.json");

    public static string ConnectionString => $"Data Source={FullPath}";
}
