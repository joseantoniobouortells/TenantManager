using System;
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

    var dbFactory = new ReadOnlyDatabaseFactory(dbPath);
    dbFactory.ValidateDatabase();

    var builder = Host.CreateApplicationBuilder(args);

    // Protect stdout strictly for MCP JSON-RPC frames; route all logging to stderr.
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
    await host.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"TenantManager.Mcp startup failed: {ex.Message}");
    return 1;
}
