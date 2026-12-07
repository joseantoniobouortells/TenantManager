using System;
using System.Threading;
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
    private static readonly TimeSpan McpShutdownTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan McpExitWaitCap = TimeSpan.FromSeconds(2.5);

    private readonly CancellationTokenSource _appShutdownCts = new();
    private readonly object _shutdownSync = new();
    private Task? _mcpShutdownTask;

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
            var startupToken = _appShutdownCts.Token;
            _ = Task.Run(() => McpServer.StartAsync(DatabasePath.FullPath, port, token, startupToken), startupToken);
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => WaitForMcpShutdownBounded();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            desktop.ShutdownRequested += (_, _) => _ = EnsureMcpShutdownStarted();
            desktop.Exit += (_, _) => WaitForMcpShutdownBounded();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private Task EnsureMcpShutdownStarted()
    {
        lock (_shutdownSync)
        {
            if (_mcpShutdownTask == null)
            {
                try
                {
                    _appShutdownCts.Cancel();
                }
                catch
                {
                    // Ignore if already disposed
                }

                // Always execute shutdown on the ThreadPool so it never captures Avalonia's UI SynchronizationContext.
                _mcpShutdownTask = Task.Run(() => McpServer.ShutdownAsync(McpShutdownTimeout));
            }

            return _mcpShutdownTask;
        }
    }

    private void WaitForMcpShutdownBounded()
    {
        try
        {
            var shutdownTask = EnsureMcpShutdownStarted();
            shutdownTask.Wait(McpExitWaitCap);
        }
        catch
        {
            // Best-effort bounded clean shutdown; never block app exit
        }
    }
}
