using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using TenantManager.Mcp;

try
{
    bool useBridge = args.Any(a => string.Equals(a, "--bridge", StringComparison.OrdinalIgnoreCase));
    if (useBridge)
    {
        // Bridge mode NEVER opens SQLite and NEVER launches a server: it strictly proxies
        // stdio JSON-RPC to the already-running TenantManager.App loopback MCP server.
        int port = ParseIntArg(args, "--port") ?? LocalMcpHttpServer.DefaultPort;
        string? tokenFile = ParseStringArg(args, "--token-file");
        string? explicitToken = ParseStringArg(args, "--token") ?? Environment.GetEnvironmentVariable("TENANTMANAGER_MCP_TOKEN");
        return await LocalMcpHttpBridge.RunAsync(port, tokenFile, explicitToken);
    }

    var dbPath = ReadOnlyDatabaseFactory.ResolveDatabasePath(args);
    if (string.IsNullOrWhiteSpace(dbPath))
    {
        Console.Error.WriteLine(
            "Error: Missing SQLite database path. Pass --db <path>, set TENANTMANAGER_DB_PATH, or use --bridge to connect to a running TenantManager instance.");
        return 1;
    }

    bool useHttp = args.Any(a => string.Equals(a, "--http", StringComparison.OrdinalIgnoreCase));

    if (useHttp)
    {
        int port = ParseIntArg(args, "--port") ?? LocalMcpHttpServer.DefaultPort;
        string? tokenFile = ParseStringArg(args, "--token-file");
        string? explicitToken = ParseStringArg(args, "--token") ?? Environment.GetEnvironmentVariable("TENANTMANAGER_MCP_TOKEN");
        string token = !string.IsNullOrWhiteSpace(explicitToken)
            ? explicitToken.Trim()
            : McpTokenStore.GetOrCreateToken(tokenFile);

        await using var server = new LocalMcpHttpServer();
        var started = await server.StartAsync(dbPath, port, token);
        if (!started)
        {
            Console.Error.WriteLine($"TenantManager.Mcp HTTP startup failed ({server.Status}): {server.StatusMessage}");
            return 1;
        }

        Console.Error.WriteLine($"TenantManager.Mcp Streamable HTTP listening at {server.EndpointUrl} (persistent OS-protected token active).");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown requested
        }

        await server.StopAsync();
        return 0;
    }

    var dbFactory = new ReadOnlyDatabaseFactory(dbPath);
    dbFactory.ValidateDatabase();

    // Use an empty host builder (no FileSystemWatcher or appsettings.json scanning on CWD)
    // so stdio startup is fast and resilient in restricted sandboxes.
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
    {
        DisableDefaults = true
    });

    // Protect stdout strictly for MCP NDJSON JSON-RPC frames; route all logging to stderr.
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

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
        .WithStdioServerTransport()
        .WithToolsFromAssembly(typeof(TenantManagerMcpTools).Assembly);

    using var host = builder.Build();
    Console.Error.WriteLine("TenantManager.Mcp stdio ready (read-only, NDJSON framing).");
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"TenantManager.Mcp startup failed: {ex.Message}");
    return 1;
}

static string? ParseStringArg(string[] arguments, string name)
{
    for (int i = 0; i < arguments.Length; i++)
    {
        if (string.Equals(arguments[i], name, StringComparison.OrdinalIgnoreCase))
            return i + 1 < arguments.Length ? arguments[i + 1] : null;
        if (arguments[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            return arguments[i].Substring(name.Length + 1);
    }
    return null;
}

static int? ParseIntArg(string[] arguments, string name)
{
    var raw = ParseStringArg(arguments, name);
    return int.TryParse(raw, out var value) ? value : null;
}
