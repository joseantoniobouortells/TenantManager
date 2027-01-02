using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;

namespace TenantManager.Mcp;

public enum McpServerStatus
{
    Stopped,
    Starting,
    Running,
    PortInUse,
    Error
}

/// <summary>
/// Loopback-only (127.0.0.1) Streamable HTTP MCP server host with strict read-only SQLite access,
/// persistent/explicit Bearer token authentication, and Host/Origin CSRF & DNS-rebinding protection.
/// Reusable both inside TenantManager.App and via standalone TenantManager.Mcp --http.
/// </summary>
public sealed class LocalMcpHttpServer : IAsyncDisposable
{
    public const int DefaultPort = 5189;
    public const string McpPath = "/mcp";

    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultDisposeTimeout = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _startCancelLock = new();
    private CancellationTokenSource? _activeStartCts;
    private WebApplication? _app;
    private volatile bool _isShuttingDown;

    public McpServerStatus Status { get; private set; } = McpServerStatus.Stopped;
    public int BoundPort { get; private set; }
    public string EndpointUrl => Status == McpServerStatus.Running && BoundPort > 0
        ? $"http://127.0.0.1:{BoundPort}{McpPath}"
        : string.Empty;
    public string AccessToken { get; private set; } = string.Empty;
    public string StatusMessage { get; private set; } = "Stopped";

    public event Action? StateChanged;

    public static string GenerateAccessToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    /// <param name="expenseProposals">
    /// Coordinator of the application that owns the writable database. Without it, the expense registration tools
    /// return write_unavailable. It must be passed again on every start.
    /// </param>
    /// <param name="paymentProposals">The same for the payment registration tools.</param>
    public async Task<bool> StartAsync(
        string databasePath,
        int port = DefaultPort,
        string? explicitAccessToken = null,
        IExpenseProposalCoordinator? expenseProposals = null,
        IPaymentProposalCoordinator? paymentProposals = null,
        CancellationToken cancellationToken = default)
    {
        if (_isShuttingDown || cancellationToken.IsCancellationRequested)
            return false;

        CancellationTokenSource linkedStartCts;
        lock (_startCancelLock)
        {
            if (_isShuttingDown)
                return false;

            _activeStartCts?.Cancel();
            _activeStartCts?.Dispose();
            _activeStartCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedStartCts = _activeStartCts;
        }

        var startToken = linkedStartCts.Token;

        try
        {
            await _lifecycleLock.WaitAsync(startToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            if (_isShuttingDown || startToken.IsCancellationRequested)
            {
                await StopInternalAsync(DefaultStopTimeout).ConfigureAwait(false);
                SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
                return false;
            }

            await StopInternalAsync(DefaultStopTimeout).ConfigureAwait(false);

            if (port < 0 || port > 65535)
            {
                SetState(McpServerStatus.Error, 0, string.Empty, "Invalid port. Must be between 0 and 65535.");
                return false;
            }

            SetState(McpServerStatus.Starting, 0, string.Empty, "Starting local MCP server...");

            ReadOnlyDatabaseFactory dbFactory;
            try
            {
                dbFactory = new ReadOnlyDatabaseFactory(databasePath);
                dbFactory.ValidateDatabase();
            }
            catch (Exception ex)
            {
                SetState(McpServerStatus.Error, 0, string.Empty, $"Database validation failed: {ex.Message}");
                return false;
            }

            if (_isShuttingDown || startToken.IsCancellationRequested)
            {
                SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
                return false;
            }

            var token = string.IsNullOrWhiteSpace(explicitAccessToken)
                ? GenerateAccessToken()
                : explicitAccessToken.Trim();
            var tokenBytes = Encoding.UTF8.GetBytes(token);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            // The generic host logs any startup exception as an error before rethrowing it. A busy port is an
            // expected outcome reported through Status, so mute that category only while starting.
            // Unexpected startup failures are logged explicitly in the catch block below.
            var isHostStarting = true;
            builder.Logging.AddFilter(
                "Microsoft.Extensions.Hosting.Internal.Host",
                level => level >= LogLevel.Warning && !Volatile.Read(ref isHostStarting));

            // Prevent embedded Kestrel host from hooking process-wide SIGINT/SIGTERM/ProcessExit handlers.
            builder.Services.AddSingleton<IHostLifetime, NoOpHostLifetime>();

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                // Strictly bind to IPv4 loopback (127.0.0.1) only — never 0.0.0.0 or external interfaces.
                kestrel.Listen(IPAddress.Loopback, port);
            });

            builder.Services.AddSingleton(dbFactory);
            if (expenseProposals != null)
                builder.Services.AddSingleton(expenseProposals);
            if (paymentProposals != null)
                builder.Services.AddSingleton(paymentProposals);
            builder.Services
                .AddMcpServer(options =>
                {
                    options.ServerInfo = new()
                    {
                        Name = "TenantManager.Mcp",
                        Version = "1.2.0"
                    };
                })
                .WithHttpTransport(options =>
                {
                    options.Stateless = true;
                })
                .WithToolsFromAssembly(typeof(TenantManagerMcpTools).Assembly);

            var app = builder.Build();

            // Security middleware: Host validation, Origin rejection (anti-CSRF), and constant-time Bearer token auth.
            app.Use(async (context, next) =>
            {
                // 1. Reject any browser Origin header to block cross-origin local web pages from calling 127.0.0.1
                if (context.Request.Headers.ContainsKey("Origin"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Cross-origin browser requests are not permitted.").ConfigureAwait(false);
                    return;
                }

                // 2. Validate Host header (DNS rebinding protection)
                var host = context.Request.Host.Host;
                if (!string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Untrusted Host header.").ConfigureAwait(false);
                    return;
                }

                // 3. Require valid Authorization: Bearer <token>
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await context.Response.WriteAsync("Missing Bearer token.").ConfigureAwait(false);
                    return;
                }

                var providedToken = authHeader.Substring("Bearer ".Length).Trim();
                var providedBytes = Encoding.UTF8.GetBytes(providedToken);
                if (providedBytes.Length != tokenBytes.Length ||
                    !CryptographicOperations.FixedTimeEquals(providedBytes, tokenBytes))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await context.Response.WriteAsync("Invalid Bearer token.").ConfigureAwait(false);
                    return;
                }

                await next().ConfigureAwait(false);
            });

            app.MapMcp(McpPath);

            try
            {
                await app.StartAsync(startToken).ConfigureAwait(false);
                Volatile.Write(ref isHostStarting, false);
            }
            catch (OperationCanceledException)
            {
                await DisposeAppBoundedAsync(app, DefaultDisposeTimeout).ConfigureAwait(false);
                SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
                return false;
            }
            catch (Exception ex) when (IsAddressInUseException(ex))
            {
                await DisposeAppBoundedAsync(app, DefaultDisposeTimeout).ConfigureAwait(false);
                SetState(
                    McpServerStatus.PortInUse,
                    0,
                    string.Empty,
                    $"Port {port} on 127.0.0.1 is already in use (another TenantManager instance or local process may already be running).");
                return false;
            }
            catch (Exception ex)
            {
                app.Logger.LogError(ex, "Local MCP HTTP server failed to start.");
                await DisposeAppBoundedAsync(app, DefaultDisposeTimeout).ConfigureAwait(false);
                SetState(McpServerStatus.Error, 0, string.Empty, $"Failed to start MCP HTTP server: {ex.Message}");
                return false;
            }

            // Re-check shutdown after Kestrel start in case ShutdownAsync raced while binding.
            if (_isShuttingDown || startToken.IsCancellationRequested)
            {
                await StopAndDisposeAppBoundedAsync(app, DefaultStopTimeout).ConfigureAwait(false);
                SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
                return false;
            }

            var actualPort = ResolveBoundPort(app, port);
            _app = app;
            SetState(
                McpServerStatus.Running,
                actualPort,
                token,
                $"Running on http://127.0.0.1:{actualPort}{McpPath}");
            return true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancelActiveStart();

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopInternalAsync(DefaultStopTimeout).ConfigureAwait(false);
            SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Permanent, bounded, non-deadlocking shutdown intended for desktop application exit.
    /// Prevents any late/raced StartAsync call from binding after exit begins, cancels any
    /// in-progress startup, stops Kestrel with a strict timeout, and releases the TCP port.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan? timeout = null)
    {
        _isShuttingDown = true;
        CancelActiveStart();

        var totalBudget = timeout ?? TimeSpan.FromSeconds(2);
        var lockAcquired = false;
        try
        {
            lockAcquired = await _lifecycleLock.WaitAsync(totalBudget).ConfigureAwait(false);
            if (!lockAcquired)
            {
                // Fallback: if another call is stalled, stop the current Kestrel instance directly.
                var fallbackApp = Interlocked.Exchange(ref _app, null);
                if (fallbackApp != null)
                {
                    await StopAndDisposeAppBoundedAsync(fallbackApp, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                }
                SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
                return;
            }

            await StopInternalAsync(totalBudget).ConfigureAwait(false);
            SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
        }
        catch
        {
            // Shutdown must never throw or hang the host process.
        }
        finally
        {
            if (lockAcquired)
            {
                _lifecycleLock.Release();
            }
        }
    }

    private void CancelActiveStart()
    {
        lock (_startCancelLock)
        {
            try
            {
                _activeStartCts?.Cancel();
            }
            catch
            {
                // Ignore if already disposed
            }
        }
    }

    private async Task StopInternalAsync(TimeSpan gracefulTimeout)
    {
        var appToStop = Interlocked.Exchange(ref _app, null);
        if (appToStop != null)
        {
            await StopAndDisposeAppBoundedAsync(appToStop, gracefulTimeout).ConfigureAwait(false);
        }
    }

    private static async Task StopAndDisposeAppBoundedAsync(WebApplication appToStop, TimeSpan gracefulTimeout)
    {
        try
        {
            // Signal ApplicationStopping so in-flight requests/streams abort promptly.
            try
            {
                appToStop.Lifetime.StopApplication();
            }
            catch
            {
                // Ignore if lifetime is already stopped
            }

            using var cts = new CancellationTokenSource(gracefulTimeout);
            var stopTask = appToStop.StopAsync(cts.Token);
            await Task.WhenAny(stopTask, Task.Delay(gracefulTimeout + TimeSpan.FromMilliseconds(250))).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort bounded graceful shutdown
        }
        finally
        {
            await DisposeAppBoundedAsync(appToStop, DefaultDisposeTimeout).ConfigureAwait(false);
        }
    }

    private static async Task DisposeAppBoundedAsync(WebApplication appToDispose, TimeSpan timeout)
    {
        try
        {
            var disposeTask = appToDispose.DisposeAsync().AsTask();
            await Task.WhenAny(disposeTask, Task.Delay(timeout)).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort bounded disposal
        }
    }

    private static int ResolveBoundPort(WebApplication app, int fallbackPort)
    {
        var addresses = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()?
            .Addresses;

        var first = addresses?.FirstOrDefault();
        if (first != null && Uri.TryCreate(first, UriKind.Absolute, out var uri))
        {
            return uri.Port;
        }

        return fallbackPort;
    }

    private static bool IsAddressInUseException(Exception ex)
    {
        Exception? current = ex;
        while (current != null)
        {
            if (current is AddressInUseException)
                return true;
            if (current is SocketException sock && sock.SocketErrorCode == SocketError.AddressAlreadyInUse)
                return true;
            if (current is IOException io && io.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
                return true;
            current = current.InnerException;
        }
        return false;
    }

    private void SetState(McpServerStatus status, int boundPort, string token, string message)
    {
        Status = status;
        BoundPort = boundPort;
        AccessToken = token;
        StatusMessage = message;
        try
        {
            StateChanged?.Invoke();
        }
        catch
        {
            // Never let a UI subscriber error break lifecycle transitions or shutdown
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        lock (_startCancelLock)
        {
            _activeStartCts?.Dispose();
            _activeStartCts = null;
        }
        _lifecycleLock.Dispose();
    }

    private sealed class NoOpHostLifetime : IHostLifetime
    {
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
