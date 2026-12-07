using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;

namespace TenantManager.Mcp;

public sealed class ReadOnlyDbScope : IDisposable
{
    public SqliteConnection Connection { get; }
    public AppDbContext Context { get; }

    public ReadOnlyDbScope(SqliteConnection connection, AppDbContext context)
    {
        Connection = connection;
        Context = context;
    }

    public void Dispose()
    {
        Context.Dispose();
        Connection.Close();
        Connection.Dispose();
    }
}

/// <summary>
/// Opens an existing TenantManager SQLite database strictly in read-only mode.
/// Never creates, migrates, repairs, or writes to the database.
/// </summary>
public sealed class ReadOnlyDatabaseFactory
{
    public const string DbPathEnvVar = "TENANTMANAGER_DB_PATH";

    private static readonly string[] RequiredTables =
    {
        "Properties",
        "Tenants",
        "RentalContracts",
        "RentalContractExtensions",
        "MonthlyPayments",
        "ExpenseInvoices",
        "ExpenseCategories",
        "ContractExpensePercentageOverrides"
    };

    public string DatabasePath { get; }

    public ReadOnlyDatabaseFactory(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("A database path must be provided via --db <path> or TENANTMANAGER_DB_PATH.", nameof(databasePath));

        var fullPath = Path.GetFullPath(databasePath.Trim());
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"SQLite database file does not exist: '{fullPath}'. The MCP server will not create a new database.", fullPath);

        DatabasePath = fullPath;
    }

    public static string? ResolveDatabasePath(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--db", StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Length ? args[i + 1] : null;
            }
            if (args[i].StartsWith("--db=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i].Substring("--db=".Length);
            }
        }

        return Environment.GetEnvironmentVariable(DbPathEnvVar);
    }

    /// <summary>
    /// Validates that the existing SQLite database can be opened read-only and contains the required TenantManager schema.
    /// </summary>
    public void ValidateDatabase()
    {
        using var scope = OpenReadOnly();

        var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = scope.Connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                existingTables.Add(reader.GetString(0));
            }
        }

        var missing = new List<string>();
        foreach (var table in RequiredTables)
        {
            if (!existingTables.Contains(table))
                missing.Add(table);
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Incompatible SQLite database schema at '{DatabasePath}'. Missing required table(s): {string.Join(", ", missing)}. " +
                "The read-only MCP server will not run migrations or repair the database.");
        }
    }

    /// <summary>
    /// Opens a fresh read-only SQLite connection (Mode=ReadOnly + PRAGMA query_only=ON) and no-tracking EF Core context.
    /// </summary>
    public ReadOnlyDbScope OpenReadOnly()
    {
        if (!File.Exists(DatabasePath))
            throw new FileNotFoundException($"SQLite database file does not exist: '{DatabasePath}'.", DatabasePath);

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString();

        var connection = new SqliteConnection(connStr);
        try
        {
            connection.Open();

            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA query_only = ON;";
                pragma.ExecuteNonQuery();
            }

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                .Options;

            var context = new AppDbContext(options);
            return new ReadOnlyDbScope(connection, context);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
