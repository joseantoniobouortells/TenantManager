using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.Mcp;

namespace TenantManager.App;

public partial class App : Application
{
    /// <summary>
    /// Shared embedded read-only local MCP server instance managed with the desktop application lifecycle.
    /// </summary>
    public static LocalMcpHttpServer McpServer { get; } = new();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppDbContext.DefaultConnectionString = DatabasePath.ConnectionString;
        SettingsPersistence.SettingsFilePath = DatabasePath.SettingsPath;

        var dbDir = System.IO.Path.GetDirectoryName(DatabasePath.FullPath);
        if (!string.IsNullOrEmpty(dbDir))
        {
            System.IO.Directory.CreateDirectory(dbDir);
        }

        using (var db = new AppDbContext())
        {
            db.Database.Migrate();
        }

        TenantManager.App.Services.NativeNotificationService.Initialize();

        var settings = SettingsPersistence.LoadSettings();
        if (settings.IsMcpEnabled)
        {
            var port = settings.McpPort is > 0 and <= 65535 ? settings.McpPort : LocalMcpHttpServer.DefaultPort;
            var explicitToken = Environment.GetEnvironmentVariable("TENANTMANAGER_MCP_TOKEN");
            var token = !string.IsNullOrWhiteSpace(explicitToken)
                ? explicitToken.Trim()
                : McpTokenStore.GetOrCreateToken();
            _ = Task.Run(() => McpServer.StartAsync(DatabasePath.FullPath, port, token));
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            desktop.Exit += (_, _) =>
            {
                try
                {
                    McpServer.StopAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    // Best-effort clean shutdown
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
