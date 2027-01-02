using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Services;
using TenantManager.App.ViewModels;
using TenantManager.App.Views;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;
using TenantManager.Mcp;

namespace TenantManager.App;

public partial class App : Application
{
    private static readonly TimeSpan McpShutdownTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan McpExitWaitCap = TimeSpan.FromSeconds(2.5);

    private readonly CancellationTokenSource _appShutdownCts = new();
    private readonly object _shutdownSync = new();
    private Task? _mcpShutdownTask;
    private static ExpenseRegistrationCoordinator? _expenseCoordinator;
    private static PaymentRegistrationCoordinator? _paymentCoordinator;
    // Expenses and payments share it, so there is only one confirmation window to answer at a time.
    private readonly ConfirmationSlot _confirmationSlot = new();

    /// <summary>
    /// Shared embedded local MCP server instance managed with the desktop application lifecycle.
    /// It opens the database read-only.
    /// </summary>
    public static LocalMcpHttpServer McpServer { get; } = new();

    /// <summary>Permission and expiry for registering expenses through MCP, as set in Settings.</summary>
    public static ExpenseRegistrationOptions ExpenseOptions { get; } = new();

    /// <summary>The same for payments, with its own permission.</summary>
    public static PaymentRegistrationOptions PaymentOptions { get; } = new();

    /// <summary>The only part of the expense coordinator meant for the MCP server; it cannot accept proposals.</summary>
    public static IExpenseProposalCoordinator? ExpenseProposals => _expenseCoordinator?.Proposals;

    /// <summary>The same for payments.</summary>
    public static IPaymentProposalCoordinator? PaymentProposals => _paymentCoordinator?.Proposals;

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
        CreateExpenseCoordinator(settings);
        CreatePaymentCoordinator(settings);
        if (settings.IsMcpEnabled)
        {
            var port = settings.McpPort is > 0 and <= 65535 ? settings.McpPort : LocalMcpHttpServer.DefaultPort;
            var explicitToken = Environment.GetEnvironmentVariable("TENANTMANAGER_MCP_TOKEN");
            var token = !string.IsNullOrWhiteSpace(explicitToken)
                ? explicitToken.Trim()
                : McpTokenStore.GetOrCreateToken();
            var startupToken = _appShutdownCts.Token;
            _ = Task.Run(() => McpServer.StartAsync(DatabasePath.FullPath, port, token, ExpenseProposals, PaymentProposals, startupToken), startupToken);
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

    private void CreateExpenseCoordinator(AppSettings settings)
    {
        ExpenseOptions.IsWriteEnabled = settings.IsMcpExpenseWriteEnabled;
        ExpenseOptions.ExpiryMinutes = settings.McpExpenseExpiryMinutes;

        var connectionString = DatabasePath.ConnectionString;
        _expenseCoordinator = new ExpenseRegistrationCoordinator(
            () => new AppDbContext(connectionString),
            new ExpenseAuditLog(ExpenseAuditLog.GetDefaultFilePath()),
            () => ExpenseOptions.IsWriteEnabled,
            () => ExpenseOptions.ExpiryMinutes,
            confirmationSlot: _confirmationSlot);

        _ = new ExpenseConfirmationPresenter(
            _expenseCoordinator,
            action => Dispatcher.UIThread.Post(action),
            viewModel => ShowConfirmation(new ExpenseConfirmationWindow(viewModel)),
            propertyId => (GetMainWindow()?.DataContext as MainViewModel)?.RefreshExpenses(propertyId));
    }

    private void CreatePaymentCoordinator(AppSettings settings)
    {
        PaymentOptions.IsWriteEnabled = settings.IsMcpPaymentWriteEnabled;
        PaymentOptions.ExpiryMinutes = settings.McpExpenseExpiryMinutes;

        var connectionString = DatabasePath.ConnectionString;
        _paymentCoordinator = new PaymentRegistrationCoordinator(
            () => new AppDbContext(connectionString),
            new PaymentAuditLog(PaymentAuditLog.GetDefaultFilePath()),
            PaymentOptions,
            confirmationSlot: _confirmationSlot);

        _ = new PaymentConfirmationPresenter(
            _paymentCoordinator,
            action => Dispatcher.UIThread.Post(action),
            viewModel => ShowConfirmation(new PaymentConfirmationWindow(viewModel)),
            propertyId => (GetMainWindow()?.DataContext as MainViewModel)?.RefreshPayments(propertyId));
    }

    private Window? GetMainWindow() => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    private void ShowConfirmation(Window window)
    {
        var owner = GetMainWindow() ?? throw new InvalidOperationException("There is no main window.");
        if (owner.WindowState == WindowState.Minimized)
            owner.WindowState = WindowState.Normal;

        // Not modal: the user can look at the data, or disable the permission, before answering.
        window.Show(owner);
        window.Activate();
    }

    private Task EnsureMcpShutdownStarted()
    {
        // From here on nothing else can be proposed or registered; a save past its checks ends or is undone.
        ExpenseOptions.Close();
        PaymentOptions.Close();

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
                // DiscardAll may wait longer for a save than the exit does; SQLite undoes a save cut by the exit.
                _mcpShutdownTask = Task.WhenAll(
                    Task.Run(() => McpServer.ShutdownAsync(McpShutdownTimeout)),
                    Task.Run(() => _expenseCoordinator?.DiscardAll()),
                    Task.Run(() => _paymentCoordinator?.DiscardAll()));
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
