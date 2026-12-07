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
    var dbPath = ReadOnlyDatabaseFactory.ResolveDatabasePath(args);
    if (string.IsNullOrWhiteSpace(dbPath))
    {
        Console.Error.WriteLine(
            "Error: Missing SQLite database path. Pass --db <path> or set the TENANTMANAGER_DB_PATH environment variable.");
        return 1;
    }

    bool useHttp = args.Any(a => string.Equals(a, "--http", StringComparison.OrdinalIgnoreCase));

    if (useHttp)
    {
        int port = ParseIntArg(args, "--port") ?? LocalMcpHttpServer.DefaultPort;
        string? token = ParseStringArg(args, "--token") ?? Environment.GetEnvironmentVariable("TENANTMANAGER_MCP_TOKEN");

        await using var server = new LocalMcpHttpServer();
        var started = await server.StartAsync(dbPath, port, token);
        if (!started)
        {
            Console.Error.WriteLine($"TenantManager.Mcp HTTP startup failed ({server.Status}): {server.StatusMessage}");
            return 1;
        }

        Console.Error.WriteLine($"TenantManager.Mcp Streamable HTTP listening at {server.EndpointUrl}");
        Console.Error.WriteLine($"Session Bearer token (in-memory only): {server.AccessToken}");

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
