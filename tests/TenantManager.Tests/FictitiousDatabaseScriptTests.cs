using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Tests;

/// <summary>
/// scripts/create-fictitious-mcp-db.py without running Python: its SQL is read from the file and executed in an
/// in-memory database, which is then used like the application does.
/// </summary>
public class FictitiousDatabaseScriptTests
{
    private static string ReadScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "scripts", "create-fictitious-mcp-db.py");
            if (File.Exists(path))
                return File.ReadAllText(path);
        }
        throw new FileNotFoundException("create-fictitious-mcp-db.py");
    }

    private static string[] ScriptMigrations(string script)
    {
        var block = Regex.Match(script, @"INCLUDED_MIGRATIONS = \((.*?)\n\)", RegexOptions.Singleline).Groups[1].Value;
        return Regex.Matches(block, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
    }

    [Fact]
    public void Script_database_migrates_without_errors_and_accepts_an_expense_without_file()
    {
        var script = ReadScript();
        var migrations = ScriptMigrations(script);
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        void Execute(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        Execute(Regex.Match(script, "executescript\\(\"\"\"(.*?)\"\"\"\\)", RegexOptions.Singleline).Groups[1].Value);
        foreach (var migration in migrations)
            Execute($"INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('{migration}', '10.0.9')");

        var seeds = Regex.Matches(script,
            "cur\\.execute\\(\\s*(?:\"\"\"(?<sql>.*?)\"\"\"|\"(?<sql>[^\"\\n]*)\")\\s*\\)", RegexOptions.Singleline);
        Assert.NotEmpty(seeds);
        foreach (Match seed in seeds)
            Execute(seed.Groups["sql"].Value);

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        using (var db = new AppDbContext(options))
        {
            Assert.Equal(db.Database.GetMigrations(), migrations);
            db.Database.Migrate();
            Assert.Empty(db.Database.GetPendingMigrations());
        }

        var audit = Path.Combine(Path.GetTempPath(), "tm-script-audit-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var coordinator = new ExpenseRegistrationCoordinator(
                () => new AppDbContext(options), new ExpenseAuditLog(audit), () => true, () => 15);
            var proposal = coordinator.Proposals
                .ProposeSingle(new SingleExpenseRequest(1, 1, 2027, 3, "Suministro Nimbo", 45.13m)).Status!.Proposal;
            coordinator.Proposals.RequestRegistration(proposal.Id, proposal.Digest, true);

            var result = coordinator.Accept(proposal.Id);

            Assert.Equal(ExpenseProposalState.Registered, result.Status!.State);
            using var db = new AppDbContext(options);
            var saved = db.ExpenseInvoices.AsNoTracking().Single(e => e.Concept == "Suministro Nimbo");
            Assert.Equal(45.13m, saved.Amount);
            Assert.Null(saved.FileContent);
            Assert.True(string.IsNullOrEmpty(saved.FilePath));
        }
        finally
        {
            File.Delete(audit);
        }
    }
}
