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
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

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
/// per-session Bearer token authentication, and Host/Origin CSRF & DNS-rebinding protection.
/// Reusable both inside TenantManager.App and via standalone TenantManager.Mcp --http.
/// </summary>
public sealed class LocalMcpHttpServer : IAsyncDisposable
{
    public const int DefaultPort = 5189;
    public const string McpPath = "/mcp";

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private WebApplication? _app;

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

    public async Task<bool> StartAsync(
        string databasePath,
        int port = DefaultPort,
        string? explicitAccessToken = null,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StopInternalAsync();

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

            var token = string.IsNullOrWhiteSpace(explicitAccessToken)
                ? GenerateAccessToken()
                : explicitAccessToken.Trim();
            var tokenBytes = Encoding.UTF8.GetBytes(token);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                // Strictly bind to IPv4 loopback (127.0.0.1) only — never 0.0.0.0 or external interfaces.
                kestrel.Listen(IPAddress.Loopback, port);
            });

            builder.Services.AddSingleton(dbFactory);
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
                    await context.Response.WriteAsync("Cross-origin browser requests are not permitted.");
                    return;
                }

                // 2. Validate Host header (DNS rebinding protection)
                var host = context.Request.Host.Host;
                if (!string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Untrusted Host header.");
                    return;
                }

                // 3. Require valid Authorization: Bearer <token>
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await context.Response.WriteAsync("Missing Bearer token.");
                    return;
                }

                var providedToken = authHeader.Substring("Bearer ".Length).Trim();
                var providedBytes = Encoding.UTF8.GetBytes(providedToken);
                if (providedBytes.Length != tokenBytes.Length ||
                    !CryptographicOperations.FixedTimeEquals(providedBytes, tokenBytes))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await context.Response.WriteAsync("Invalid Bearer token.");
                    return;
                }

                await next();
            });

            app.MapMcp(McpPath);

            try
            {
                await app.StartAsync(cancellationToken);
            }
            catch (Exception ex) when (IsAddressInUseException(ex))
            {
                await app.DisposeAsync();
                SetState(
                    McpServerStatus.PortInUse,
                    0,
                    string.Empty,
                    $"Port {port} on 127.0.0.1 is already in use (another TenantManager instance or local process may already be running).");
                return false;
            }
            catch (Exception ex)
            {
                await app.DisposeAsync();
                SetState(McpServerStatus.Error, 0, string.Empty, $"Failed to start MCP HTTP server: {ex.Message}");
                return false;
            }

            var actualPort = ResolveBoundPort(app, port);
            _app = app;
            SetState(
                McpServerStatus.Running,
                actualPort,
                token,
                $"Running (read-only) on http://127.0.0.1:{actualPort}{McpPath}");
            return true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StopInternalAsync();
            SetState(McpServerStatus.Stopped, 0, string.Empty, "Stopped");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        if (_app != null)
        {
            var appToStop = _app;
            _app = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await appToStop.StopAsync(cts.Token);
            }
            catch
            {
                // Best-effort graceful shutdown
            }
            finally
            {
                await appToStop.DisposeAsync();
            }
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
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleLock.Dispose();
    }
}
