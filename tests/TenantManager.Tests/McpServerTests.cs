using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Mcp;

namespace TenantManager.Tests;

public class McpServerTests : IDisposable
{
    private readonly string _tempDir;

    // Every other tool must be declared read-only.
    private static readonly string[] WritingTools =
    {
        "save_bank_column_mapping", "propose_single_expense", "propose_statement_expenses", "request_expense_registration",
        "propose_payment", "request_payment_registration"
    };

    public McpServerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TenantManager_McpTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient file lock cleanup issues in temp directory
        }
    }

    private sealed record SeededFixture(
        string DbPath,
        int PropAId,
        int PropBId,
        int TenantPendingId,
        int TenantHistoricalId,
        int TenantPartialId,
        int TenantOtherPropId);

    private SeededFixture CreateFictitiousDatabase()
    {
        var dbPath = Path.Combine(_tempDir, "fictitious_" + Guid.NewGuid().ToString("N") + ".db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connStr)
            .Options;

        using (var db = new AppDbContext(options))
        {
            db.Database.EnsureCreated();

            var propA = new Property { Name = "Demo Property A", Notes = "Private Note 1" };
            var propB = new Property { Name = "Demo Property B", Notes = "Private Note 2" };
            db.Properties.AddRange(propA, propB);
            db.SaveChanges();

            var roomA1 = new Room { PropertyId = propA.Id, Name = "Room A1", BaseRent = 310m, IsActive = true };
            var roomA2 = new Room { PropertyId = propA.Id, Name = "Room A2", BaseRent = 300m, IsActive = true };
            var roomA3 = new Room { PropertyId = propA.Id, Name = "Room A3", BaseRent = 350m, IsActive = true };
            var roomB1 = new Room { PropertyId = propB.Id, Name = "Room B1", BaseRent = 400m, IsActive = true };
            db.Rooms.AddRange(roomA1, roomA2, roomA3, roomB1);
            db.SaveChanges();

            var tenantPending = new Tenant { PropertyId = propA.Id, FullName = "Demo Tenant Pending", Email = "demo1@example.test" };
            var tenantHistorical = new Tenant { PropertyId = propA.Id, FullName = "Demo Tenant Historical", Email = "demo2@example.test" };
            var tenantPartial = new Tenant { PropertyId = propA.Id, FullName = "Demo Tenant Partial", Email = "demo3@example.test" };
            var tenantOtherProp = new Tenant { PropertyId = propB.Id, FullName = "Demo Tenant OtherProp", Email = "demo4@example.test" };
            db.Tenants.AddRange(tenantPending, tenantHistorical, tenantPartial, tenantOtherProp);
            db.SaveChanges();

            var catElec = new ExpenseCategory { Name = "Electricity", IsChargeable = true };
            var catNet = new ExpenseCategory { Name = "Internet", IsChargeable = true };
            var catIbi = new ExpenseCategory { Name = "IBI", IsChargeable = false };
            db.ExpenseCategories.AddRange(catElec, catNet, catIbi);
            db.SaveChanges();

            // 1. Tenant Pending: Variable 30% base, Internet 33.33% override, rent 310€, active Oct-Dec 2026
            db.RentalContracts.Add(new RentalContract
            {
                PropertyId = propA.Id,
                TenantId = tenantPending.Id,
                RoomId = roomA1.Id,
                MonthlyRent = 310m,
                StartDate = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
                EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 30m,
                ExpenseOverrides = new List<ContractExpensePercentageOverride>
                {
                    new() { CategoryId = catNet.Id, Percentage = 33.33m }
                }
            });

            // Prior credit +0.76€ in October (375 expected, 375.76 paid) and exact November
            db.MonthlyPayments.AddRange(
                new MonthlyPayment
                {
                    PropertyId = propA.Id, TenantId = tenantPending.Id, Year = 2026, Month = 10,
                    ExpectedRentAmount = 310m, ExpectedExpenseAmount = 65m, PaidAmount = 375.76m,
                    Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 10, 4)
                },
                new MonthlyPayment
                {
                    PropertyId = propA.Id, TenantId = tenantPending.Id, Year = 2026, Month = 11,
                    ExpectedRentAmount = 310m, ExpectedExpenseAmount = 0m, PaidAmount = 310m,
                    Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 11, 4)
                });

            // 2. Tenant Historical: persisted December payment with manually confirmed 42€ expenses
            db.RentalContracts.Add(new RentalContract
            {
                PropertyId = propA.Id,
                TenantId = tenantHistorical.Id,
                RoomId = roomA2.Id,
                MonthlyRent = 300m,
                StartDate = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
                EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });
            db.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propA.Id, TenantId = tenantHistorical.Id, Year = 2026, Month = 12,
                ExpectedRentAmount = 300m, ExpectedExpenseAmount = 42m, PaidAmount = 342m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 12, 5), Notes = "Historical manual"
            });

            // 3. Tenant Partial: enters 2026-11-16 (15/30 days covered in Nov -> Dec requires manual review)
            db.RentalContracts.Add(new RentalContract
            {
                PropertyId = propA.Id,
                TenantId = tenantPartial.Id,
                RoomId = roomA3.Id,
                MonthlyRent = 350m,
                StartDate = new DateTimeOffset(2026, 11, 16, 0, 0, 0, TimeSpan.Zero),
                EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            // Operational month December 2026 invoices in Property A + November invoice (must be excluded in Dec!)
            db.ExpenseInvoices.AddRange(
                new ExpenseInvoice { PropertyId = propA.Id, CategoryId = catElec.Id, Year = 2026, Month = 12, Amount = 174.77m, Concept = "Electricity Dec" },
                new ExpenseInvoice { PropertyId = propA.Id, CategoryId = catNet.Id, Year = 2026, Month = 12, Amount = 10.00m, Concept = "Internet Dec" },
                new ExpenseInvoice { PropertyId = propA.Id, CategoryId = catIbi.Id, Year = 2026, Month = 12, Amount = 200.00m, Concept = "IBI Non-Chargeable" },
                new ExpenseInvoice { PropertyId = propA.Id, CategoryId = catElec.Id, Year = 2026, Month = 11, Amount = 159.54m, Concept = "Electricity Nov (excluded in Dec)" },
                // Property B invoice must never leak into Property A
                new ExpenseInvoice { PropertyId = propB.Id, CategoryId = catElec.Id, Year = 2026, Month = 12, Amount = 999.00m, Concept = "Property B Invoice" });

            db.SaveChanges();

            SqliteConnection.ClearAllPools();

            return new SeededFixture(
                dbPath,
                propA.Id,
                propB.Id,
                tenantPending.Id,
                tenantHistorical.Id,
                tenantPartial.Id,
                tenantOtherProp.Id);
        }
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    [Fact]
    public void ReadOnlyDatabaseFactory_RejectsMissingOrIncompatibleDatabase_AndBlocksAllWrites()
    {
        // 1. Missing file: throws FileNotFoundException and NEVER creates the file
        var missingPath = Path.Combine(_tempDir, "does_not_exist.db");
        Assert.Throws<FileNotFoundException>(() => new ReadOnlyDatabaseFactory(missingPath));
        Assert.False(File.Exists(missingPath));

        // 2. Empty/incompatible SQLite file: throws InvalidOperationException and does NOT migrate/create tables
        var emptyDbPath = Path.Combine(_tempDir, "empty_incompatible.db");
        using (var conn = new SqliteConnection($"Data Source={emptyDbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Unrelated (Id INTEGER PRIMARY KEY);";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var emptyFactory = new ReadOnlyDatabaseFactory(emptyDbPath);
        var ex = Assert.Throws<InvalidOperationException>(() => emptyFactory.ValidateDatabase());
        Assert.Contains("Missing required table", ex.Message);

        // 3. Valid DB opened read-only rejects INSERT/CREATE TABLE at the SQLite engine level
        var fixture = CreateFictitiousDatabase();
        var factory = new ReadOnlyDatabaseFactory(fixture.DbPath);
        factory.ValidateDatabase();

        var hashBefore = ComputeSha256(fixture.DbPath);
        using (var scope = factory.OpenReadOnly())
        {
            using var insertCmd = scope.Connection.CreateCommand();
            insertCmd.CommandText = "INSERT INTO Properties (Name) VALUES ('ShouldFail');";
            Assert.Throws<SqliteException>(() => insertCmd.ExecuteNonQuery());

            using var ddlCmd = scope.Connection.CreateCommand();
            ddlCmd.CommandText = "CREATE TABLE ShouldFail (Id INTEGER);";
            Assert.Throws<SqliteException>(() => ddlCmd.ExecuteNonQuery());
        }
        SqliteConnection.ClearAllPools();

        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public void McpTools_ExplainCharge_CoversOperationalMonth_HistoricalVsOptIn_PartialCoverage_Isolation_AndValidation()
    {
        var fixture = CreateFictitiousDatabase();
        var factory = new ReadOnlyDatabaseFactory(fixture.DbPath);
        var tools = new TenantManagerMcpTools(factory);

        // 1. list_properties returns minimal fields only (no notes)
        var propsJson = JsonDocument.Parse(tools.ListProperties()).RootElement;
        Assert.True(propsJson.GetProperty("ok").GetBoolean());
        Assert.Equal(2, propsJson.GetProperty("count").GetInt32());
        Assert.False(propsJson.GetProperty("properties")[0].TryGetProperty("notes", out _));

        // 2. list_tenants strictly scoped by propertyId (no email)
        var tenantsA = JsonDocument.Parse(tools.ListTenants(fixture.PropAId)).RootElement;
        Assert.True(tenantsA.GetProperty("ok").GetBoolean());
        Assert.Equal(3, tenantsA.GetProperty("count").GetInt32());
        Assert.False(tenantsA.GetProperty("tenants")[0].TryGetProperty("email", out _));

        var badProp = JsonDocument.Parse(tools.ListTenants(9999)).RootElement;
        Assert.False(badProp.GetProperty("ok").GetBoolean());
        Assert.Equal("property_not_found", badProp.GetProperty("errorCode").GetString());

        // 3. Pending December operational-month scenario (310 + 52.43 + 3.33 = 365.76; +0.76 credit -> 365.00; excludes Nov 159.54 & IBI)
        var pendingDoc = JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantPendingId, 2026, 12, false, "es")).RootElement;
        Assert.True(pendingDoc.GetProperty("ok").GetBoolean());
        Assert.Equal("pending_proposal", pendingDoc.GetProperty("mode").GetString());
        Assert.Equal(0.76m, pendingDoc.GetProperty("priorBalanceBeforePeriod").GetDecimal());
        var rec = pendingDoc.GetProperty("recalculated");
        Assert.Equal(2026, rec.GetProperty("invoiceOperationalYear").GetInt32());
        Assert.Equal(12, rec.GetProperty("invoiceOperationalMonth").GetInt32());
        Assert.Equal(310.00m, rec.GetProperty("expectedRentAmount").GetDecimal());
        Assert.Equal(55.76m, rec.GetProperty("expectedExpenseAmount").GetDecimal());
        Assert.Equal(365.76m, rec.GetProperty("subtotal").GetDecimal());
        Assert.Equal(0.76m, rec.GetProperty("creditAppliedAmount").GetDecimal());
        Assert.Equal(365.00m, rec.GetProperty("suggestedPaidAmount").GetDecimal());
        Assert.Equal(2, rec.GetProperty("expenseLines").GetArrayLength());
        Assert.Equal(1, rec.GetProperty("excludedInvoices").GetArrayLength());

        // 4. Historical payment default (stored only) vs opt-in recalculation
        var histDefault = JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantHistoricalId, 2026, 12, false, "en")).RootElement;
        Assert.True(histDefault.GetProperty("ok").GetBoolean());
        Assert.Equal("historical_stored_only", histDefault.GetProperty("mode").GetString());
        Assert.Equal(42.00m, histDefault.GetProperty("persistedPayment").GetProperty("expectedExpenseAmount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, histDefault.GetProperty("recalculated").ValueKind);

        var histOptIn = JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantHistoricalId, 2026, 12, true, "en")).RootElement;
        Assert.True(histOptIn.GetProperty("ok").GetBoolean());
        Assert.Equal("historical_with_opt_in_recalculation", histOptIn.GetProperty("mode").GetString());
        Assert.True(histOptIn.GetProperty("recalculated").GetProperty("isReferenceRecalculationForHistoricalPayment").GetBoolean());
        Assert.Equal(92.39m, histOptIn.GetProperty("recalculated").GetProperty("expectedExpenseAmount").GetDecimal()); // 174.77*50%=87.39 + 10*50%=5.00

        // 5. Partial M-1 coverage (15/30 days)
        var partialDoc = JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantPartialId, 2026, 12, false, "es")).RootElement;
        Assert.True(partialDoc.GetProperty("ok").GetBoolean());
        Assert.True(partialDoc.GetProperty("recalculated").GetProperty("requiresExpenseReview").GetBoolean());
        Assert.Equal(0.00m, partialDoc.GetProperty("recalculated").GetProperty("expectedExpenseAmount").GetDecimal());
        Assert.Equal(15, partialDoc.GetProperty("recalculated").GetProperty("previousMonthCoveredDays").GetInt32());

        // 6. No active contract in 2027-02
        var noContract = JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantPendingId, 2027, 2, false, "es")).RootElement;
        Assert.True(noContract.GetProperty("ok").GetBoolean());
        Assert.Equal("no_active_contract", noContract.GetProperty("mode").GetString());
        Assert.False(noContract.GetProperty("hasActiveContract").GetBoolean());

        // 7. Cross-property isolation & parameter validation
        var crossProp = JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantOtherPropId, 2026, 12)).RootElement;
        Assert.False(crossProp.GetProperty("ok").GetBoolean());
        Assert.Equal("tenant_not_in_property", crossProp.GetProperty("errorCode").GetString());

        Assert.Equal("invalid_month", JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantPendingId, 2026, 13)).RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("invalid_year", JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantPendingId, 1999, 12)).RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("invalid_tenant_id", JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, 0, 2026, 12)).RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("invalid_language", JsonDocument.Parse(tools.ExplainCharge(fixture.PropAId, fixture.TenantPendingId, 2026, 12, false, "fr")).RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task EndToEnd_StdioMcpServer_Initializes_DiscoversReadOnlyTools_ExecutesExplainCharge_AndNeverModifiesDatabase()
    {
        var fixture = CreateFictitiousDatabase();
        var hashBefore = ComputeSha256(fixture.DbPath);

        var mcpDllPath = typeof(TenantManagerMcpTools).Assembly.Location;
        Assert.True(File.Exists(mcpDllPath), $"Expected TenantManager.Mcp assembly at {mcpDllPath}");

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "TenantManager.Mcp.TestClient",
            Command = "dotnet",
            Arguments = new[] { mcpDllPath, "--db", fixture.DbPath }
        });

        await using var client = await McpClient.CreateAsync(transport);

        // 1. Discover tools and assert strictly read-only surface (no write, SQL, or shell tools)
        var tools = await client.ListToolsAsync();
        var toolNames = tools.Select(t => t.Name).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "explain_charge", "get_expense_registration_status", "get_payment_registration_status", "list_bank_column_mappings", "list_expense_categories", "list_expenses", "list_properties", "list_tenants", "preview_bank_statement_import", "propose_payment", "propose_single_expense", "propose_statement_expenses", "request_expense_registration", "request_payment_registration", "save_bank_column_mapping" }, toolNames);
        foreach (var tool in tools)
        {
            bool expectedReadOnly = !WritingTools.Contains(tool.Name);
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint == expectedReadOnly, $"Tool {tool.Name} must have ReadOnlyHint={expectedReadOnly}");
            Assert.True(tool.ProtocolTool.Annotations?.DestructiveHint == false, $"Tool {tool.Name} must be marked DestructiveHint=false");
        }

        // 2. Call list_properties over real stdio JSON-RPC
        var propsResult = await client.CallToolAsync("list_properties", new Dictionary<string, object?>());
        var propsText = Assert.IsType<TextContentBlock>(propsResult.Content[0]).Text;
        var propsJson = JsonDocument.Parse(propsText).RootElement;
        Assert.True(propsJson.GetProperty("ok").GetBoolean());
        Assert.Equal(2, propsJson.GetProperty("count").GetInt32());

        // 3. Call explain_charge over real stdio JSON-RPC (pending operational month December)
        var explainResult = await client.CallToolAsync("explain_charge", new Dictionary<string, object?>
        {
            ["propertyId"] = fixture.PropAId,
            ["tenantId"] = fixture.TenantPendingId,
            ["year"] = 2026,
            ["month"] = 12,
            ["includeCurrentRecalculation"] = false,
            ["language"] = "es"
        });
        var explainText = Assert.IsType<TextContentBlock>(explainResult.Content[0]).Text;
        var explainJson = JsonDocument.Parse(explainText).RootElement;
        Assert.True(explainJson.GetProperty("ok").GetBoolean());
        Assert.Equal("pending_proposal", explainJson.GetProperty("mode").GetString());
        Assert.Equal(365.76m, explainJson.GetProperty("recalculated").GetProperty("subtotal").GetDecimal());
        Assert.Equal(365.00m, explainJson.GetProperty("recalculated").GetProperty("suggestedPaidAmount").GetDecimal());

        // 4. Call explain_charge on historical payment (default stored-only)
        var histResult = await client.CallToolAsync("explain_charge", new Dictionary<string, object?>
        {
            ["propertyId"] = fixture.PropAId,
            ["tenantId"] = fixture.TenantHistoricalId,
            ["year"] = 2026,
            ["month"] = 12
        });
        var histJson = JsonDocument.Parse(Assert.IsType<TextContentBlock>(histResult.Content[0]).Text).RootElement;
        Assert.Equal("historical_stored_only", histJson.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, histJson.GetProperty("recalculated").ValueKind);

        // 5. Verify temporary SQLite DB file is byte-for-byte unchanged after full E2E session
        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public async Task EndToEnd_StdioMcpServer_FailsCleanlyOnStderrWhenDatabaseMissing_WithEmptyStdout()
    {
        var missingPath = Path.Combine(_tempDir, "missing_startup.db");
        var mcpDllPath = typeof(TenantManagerMcpTools).Assembly.Location;

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { mcpDllPath, "--db", missingPath },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.NotEqual(0, proc.ExitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("does not exist", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(missingPath));
    }

    [Fact]
    public async Task LocalMcpHttpServer_EnforcesBearerOriginHostSecurity_ServesRealStreamableHttpMcp_AndNeverModifiesDatabase()
    {
        var fixture = CreateFictitiousDatabase();
        var hashBefore = ComputeSha256(fixture.DbPath);

        await using var server = new LocalMcpHttpServer();
        var started = await server.StartAsync(fixture.DbPath, port: 0);

        Assert.True(started, server.StatusMessage);
        Assert.Equal(McpServerStatus.Running, server.Status);
        Assert.True(server.BoundPort > 0);
        Assert.StartsWith("http://127.0.0.1:", server.EndpointUrl);
        Assert.EndsWith("/mcp", server.EndpointUrl);
        Assert.False(string.IsNullOrWhiteSpace(server.AccessToken));

        using var rawHttp = new HttpClient();

        // 1. Missing Bearer token -> 401 Unauthorized
        using (var resp = await rawHttp.PostAsync(server.EndpointUrl, new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 2. Wrong Bearer token -> 401 Unauthorized
        using (var req = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await rawHttp.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 3. Browser Origin header -> 403 Forbidden (CSRF protection)
        using (var req = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.AccessToken);
            req.Headers.Add("Origin", "http://evil.local");
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await rawHttp.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 4. Untrusted Host header -> 403 Forbidden (DNS rebinding protection)
        using (var req = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.AccessToken);
            req.Headers.Host = "evil.example.com";
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await rawHttp.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 5. Real MCP client over Streamable HTTP with valid Bearer token
        var httpTransport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(server.EndpointUrl),
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = $"Bearer {server.AccessToken}"
            }
        });

        await using var client = await McpClient.CreateAsync(httpTransport);

        var tools = await client.ListToolsAsync();
        var toolNames = tools.Select(t => t.Name).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "explain_charge", "get_expense_registration_status", "get_payment_registration_status", "list_bank_column_mappings", "list_expense_categories", "list_expenses", "list_properties", "list_tenants", "preview_bank_statement_import", "propose_payment", "propose_single_expense", "propose_statement_expenses", "request_expense_registration", "request_payment_registration", "save_bank_column_mapping" }, toolNames);
        foreach (var tool in tools)
        {
            bool expectedReadOnly = !WritingTools.Contains(tool.Name);
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint == expectedReadOnly, $"Tool {tool.Name} must have ReadOnlyHint={expectedReadOnly}");
            Assert.True(tool.ProtocolTool.Annotations?.DestructiveHint == false);
        }

        var explainResult = await client.CallToolAsync("explain_charge", new Dictionary<string, object?>
        {
            ["propertyId"] = fixture.PropAId,
            ["tenantId"] = fixture.TenantPendingId,
            ["year"] = 2026,
            ["month"] = 12,
            ["includeCurrentRecalculation"] = false,
            ["language"] = "es"
        });
        var explainJson = JsonDocument.Parse(Assert.IsType<TextContentBlock>(explainResult.Content[0]).Text).RootElement;
        Assert.True(explainJson.GetProperty("ok").GetBoolean());
        Assert.Equal("pending_proposal", explainJson.GetProperty("mode").GetString());
        Assert.Equal(365.76m, explainJson.GetProperty("recalculated").GetProperty("subtotal").GetDecimal());
        Assert.Equal(365.00m, explainJson.GetProperty("recalculated").GetProperty("suggestedPaidAmount").GetDecimal());

        await server.StopAsync();
        Assert.Equal(McpServerStatus.Stopped, server.Status);

        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public async Task LocalMcpHttpServer_HandlesDuplicateInstanceBusyPortGracefully_AndRecoversAfterStop()
    {
        var fixture = CreateFictitiousDatabase();

        await using var server1 = new LocalMcpHttpServer();
        Assert.True(await server1.StartAsync(fixture.DbPath, port: 0));
        int sharedPort = server1.BoundPort;

        // Second instance on same port must NOT crash; transitions cleanly to PortInUse
        await using var server2 = new LocalMcpHttpServer();
        var secondStarted = await server2.StartAsync(fixture.DbPath, port: sharedPort);
        Assert.False(secondStarted);
        Assert.Equal(McpServerStatus.PortInUse, server2.Status);
        Assert.Contains("already in use", server2.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(McpServerStatus.Running, server1.Status);

        // Once server1 stops, port is released and server2 starts cleanly
        await server1.StopAsync();
        Assert.True(await server2.StartAsync(fixture.DbPath, port: sharedPort));
        Assert.Equal(McpServerStatus.Running, server2.Status);
        Assert.Equal(sharedPort, server2.BoundPort);

        // Missing database transitions cleanly to Error without creating a file
        var missingPath = Path.Combine(_tempDir, "missing_http.db");
        Assert.False(await server2.StartAsync(missingPath, port: 0));
        Assert.Equal(McpServerStatus.Error, server2.Status);
        Assert.False(File.Exists(missingPath));
    }

    [Fact]
    public async Task EndToEnd_RawNdjsonStdio_EmitsReadyDiagnosticOnStderr_AndRespondsToInitializeAndToolsList()
    {
        var fixture = CreateFictitiousDatabase();
        var hashBefore = ComputeSha256(fixture.DbPath);
        var mcpDllPath = typeof(TenantManagerMcpTools).Assembly.Location;

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { mcpDllPath, "--db", fixture.DbPath },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();

        // 1. Wait for startup ready line on stderr (stdout must stay untouched for MCP frames)
        var readyLine = await proc.StandardError.ReadLineAsync();
        Assert.NotNull(readyLine);
        Assert.Contains("TenantManager.Mcp stdio ready", readyLine);

        // 2. Send NDJSON initialize while keeping stdin open until response is read
        await proc.StandardInput.WriteLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"raw-ndjson-test","version":"1.0"}}}""");
        await proc.StandardInput.FlushAsync();

        var initResponse = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(initResponse);
        var initJson = JsonDocument.Parse(initResponse!).RootElement;
        Assert.Equal(1, initJson.GetProperty("id").GetInt32());
        Assert.Equal("TenantManager.Mcp", initJson.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        // 3. Send notifications/initialized + tools/list
        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        await proc.StandardInput.FlushAsync();

        var listResponse = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(listResponse);
        var listJson = JsonDocument.Parse(listResponse!).RootElement;
        var names = listJson.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .OrderBy(n => n)
            .ToList();
        Assert.Equal(new[] { "explain_charge", "get_expense_registration_status", "get_payment_registration_status", "list_bank_column_mappings", "list_expense_categories", "list_expenses", "list_properties", "list_tenants", "preview_bank_statement_import", "propose_payment", "propose_single_expense", "propose_statement_expenses", "request_expense_registration", "request_payment_registration", "save_bank_column_mapping" }, names);

        // 4. Close stdin cleanly and verify exit + DB immutability
        proc.StandardInput.Close();
        await proc.WaitForExitAsync();

        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public void McpTokenStore_PersistsWithOwnerOnlyPermissions_RotatesAtomically_AndTryReadNeverCreatesFile()
    {
        var tokenPath = Path.Combine(_tempDir, "nested", "mcp-token");

        // TryReadToken never creates the file or directory
        Assert.Null(McpTokenStore.TryReadToken(tokenPath));
        Assert.False(File.Exists(tokenPath));

        // GetOrCreateToken creates and persists the token across calls
        var first = McpTokenStore.GetOrCreateToken(tokenPath);
        Assert.False(string.IsNullOrWhiteSpace(first));
        Assert.True(File.Exists(tokenPath));
        Assert.Equal(first, McpTokenStore.GetOrCreateToken(tokenPath));
        Assert.Equal(first, McpTokenStore.TryReadToken(tokenPath));

        // On macOS/Linux, permissions must be strictly owner read/write (0600)
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(tokenPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        // RotateToken replaces the token and persists the new value
        var rotated = McpTokenStore.RotateToken(tokenPath);
        Assert.False(string.IsNullOrWhiteSpace(rotated));
        Assert.NotEqual(first, rotated);
        Assert.Equal(rotated, McpTokenStore.GetOrCreateToken(tokenPath));
        Assert.Equal(rotated, McpTokenStore.TryReadToken(tokenPath));

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(tokenPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Fact]
    public async Task LocalMcpHttpBridge_SucceedsWhileAppRunning_FailsWhenClosed_ReconnectsOnRestartWithoutCopyingToken_AndRevokesOldTokenOnRotation()
    {
        var fixture = CreateFictitiousDatabase();
        var hashBefore = ComputeSha256(fixture.DbPath);
        var tokenPath = Path.Combine(_tempDir, "bridge-mcp-token");
        var token1 = McpTokenStore.GetOrCreateToken(tokenPath);

        // 1. Start the app-embedded local HTTP server (simulating TenantManager.App open)
        await using var server = new LocalMcpHttpServer();
        var started = await server.StartAsync(fixture.DbPath, port: 0, explicitAccessToken: token1);
        Assert.True(started, server.StatusMessage);
        var boundPort = server.BoundPort;
        Assert.True(boundPort > 0);

        // 2. Spawn the thin stdio-to-HTTP bridge (client-only: no --db, no standalone server)
        var mcpDllPath = typeof(TenantManagerMcpTools).Assembly.Location;
        using var bridge = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { mcpDllPath, "--bridge", "--port", boundPort.ToString(), "--token-file", tokenPath },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        bridge.Start();

        var readyLine = await bridge.StandardError.ReadLineAsync();
        Assert.NotNull(readyLine);
        Assert.Contains("TenantManager.Mcp bridge ready", readyLine);

        // 3. While TenantManager.App is open: initialize, tools/list, and explain_charge succeed
        await bridge.StandardInput.WriteLineAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"bridge-test","version":"1.0"}}}""");
        await bridge.StandardInput.FlushAsync();

        var initLine = await bridge.StandardOutput.ReadLineAsync();
        Assert.NotNull(initLine);
        var initJson = JsonDocument.Parse(initLine!).RootElement;
        Assert.Equal(1, initJson.GetProperty("id").GetInt32());
        Assert.Equal("TenantManager.Mcp", initJson.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        await bridge.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await bridge.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        await bridge.StandardInput.FlushAsync();

        var listLine = await bridge.StandardOutput.ReadLineAsync();
        Assert.NotNull(listLine);
        var toolNames = JsonDocument.Parse(listLine!).RootElement
            .GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .OrderBy(n => n)
            .ToList();
        Assert.Equal(new[] { "explain_charge", "get_expense_registration_status", "get_payment_registration_status", "list_bank_column_mappings", "list_expense_categories", "list_expenses", "list_properties", "list_tenants", "preview_bank_statement_import", "propose_payment", "propose_single_expense", "propose_statement_expenses", "request_expense_registration", "request_payment_registration", "save_bank_column_mapping" }, toolNames);

        string BuildExplainCall(int id) => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new
            {
                name = "explain_charge",
                arguments = new
                {
                    propertyId = fixture.PropAId,
                    tenantId = fixture.TenantPendingId,
                    year = 2026,
                    month = 12,
                    includeCurrentRecalculation = false,
                    language = "es"
                }
            }
        });

        await bridge.StandardInput.WriteLineAsync(BuildExplainCall(3));
        await bridge.StandardInput.FlushAsync();

        var callLine1 = await bridge.StandardOutput.ReadLineAsync();
        Assert.NotNull(callLine1);
        var callText1 = JsonDocument.Parse(callLine1!).RootElement
            .GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        var charge1 = JsonDocument.Parse(callText1).RootElement;
        Assert.True(charge1.GetProperty("ok").GetBoolean());
        Assert.Equal(365.76m, charge1.GetProperty("recalculated").GetProperty("subtotal").GetDecimal());
        Assert.Equal(365.00m, charge1.GetProperty("recalculated").GetProperty("suggestedPaidAmount").GetDecimal());

        // 4. Simulate closing TenantManager.App -> bridge must fail explicitly with -32001 (no data accessible)
        await server.StopAsync();
        Assert.Equal(McpServerStatus.Stopped, server.Status);

        await bridge.StandardInput.WriteLineAsync(BuildExplainCall(4));
        await bridge.StandardInput.FlushAsync();

        var closedLine = await bridge.StandardOutput.ReadLineAsync();
        Assert.NotNull(closedLine);
        var closedJson = JsonDocument.Parse(closedLine!).RootElement;
        Assert.Equal(4, closedJson.GetProperty("id").GetInt32());
        Assert.Equal(-32001, closedJson.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("TenantManager is not running", closedJson.GetProperty("error").GetProperty("message").GetString());

        // 5. Reopen TenantManager.App on the same port using the persisted token -> same bridge succeeds without reconfiguration
        var persistedToken = McpTokenStore.GetOrCreateToken(tokenPath);
        Assert.Equal(token1, persistedToken);
        Assert.True(await server.StartAsync(fixture.DbPath, port: boundPort, explicitAccessToken: persistedToken), server.StatusMessage);

        await bridge.StandardInput.WriteLineAsync(BuildExplainCall(5));
        await bridge.StandardInput.FlushAsync();

        var callLine2 = await bridge.StandardOutput.ReadLineAsync();
        Assert.NotNull(callLine2);
        var callText2 = JsonDocument.Parse(callLine2!).RootElement
            .GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        var charge2 = JsonDocument.Parse(callText2).RootElement;
        Assert.True(charge2.GetProperty("ok").GetBoolean());
        Assert.Equal(365.76m, charge2.GetProperty("recalculated").GetProperty("subtotal").GetDecimal());
        Assert.Equal(365.00m, charge2.GetProperty("recalculated").GetProperty("suggestedPaidAmount").GetDecimal());

        // 6. Rotate token and restart server -> old token is immediately rejected (401), while the bridge picks up the new token
        var token2 = McpTokenStore.RotateToken(tokenPath);
        Assert.NotEqual(token1, token2);
        Assert.True(await server.StartAsync(fixture.DbPath, port: boundPort, explicitAccessToken: token2), server.StatusMessage);

        using (var rawClient = new HttpClient())
        {
            using var revokedReq = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":99,"method":"tools/list","params":{}}""", System.Text.Encoding.UTF8, "application/json")
            };
            revokedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            using var revokedResp = await rawClient.SendAsync(revokedReq);
            Assert.Equal(HttpStatusCode.Unauthorized, revokedResp.StatusCode);
        }

        await bridge.StandardInput.WriteLineAsync(BuildExplainCall(6));
        await bridge.StandardInput.FlushAsync();

        var callLine3 = await bridge.StandardOutput.ReadLineAsync();
        Assert.NotNull(callLine3);
        var callText3 = JsonDocument.Parse(callLine3!).RootElement
            .GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        var charge3 = JsonDocument.Parse(callText3).RootElement;
        Assert.True(charge3.GetProperty("ok").GetBoolean());
        Assert.Equal(365.76m, charge3.GetProperty("recalculated").GetProperty("subtotal").GetDecimal());
        Assert.Equal(365.00m, charge3.GetProperty("recalculated").GetProperty("suggestedPaidAmount").GetDecimal());

        // 7. Close bridge stdin cleanly and confirm DB file was never modified
        bridge.StandardInput.Close();
        await bridge.WaitForExitAsync();
        await server.StopAsync();

        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public async Task LocalMcpHttpServer_StopAndShutdown_DoNotDeadlockOnSingleThreadedSynchronizationContext()
    {
        var fixture = CreateFictitiousDatabase();
        var token = McpTokenStore.GetOrCreateToken(Path.Combine(_tempDir, "syncctx-token"));

        await using var server = new LocalMcpHttpServer();
        Assert.True(await server.StartAsync(fixture.DbPath, port: 0, explicitAccessToken: token), server.StatusMessage);
        var boundPort = server.BoundPort;

        // Simulate a UI thread with a single-threaded SynchronizationContext that is blocked
        // waiting synchronously on StopAsync().GetAwaiter().GetResult() (exact Avalonia desktop.Exit pattern).
        var stopCompleted = Task.Run(() =>
        {
            var prev = SynchronizationContext.Current;
            var blockingCtx = new NonPumpingSingleThreadSyncContext();
            SynchronizationContext.SetSynchronizationContext(blockingCtx);
            try
            {
                server.StopAsync().GetAwaiter().GetResult();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prev);
            }
        });

        var finishedInTime = await Task.WhenAny(stopCompleted, Task.Delay(TimeSpan.FromSeconds(4))) == stopCompleted;
        Assert.True(finishedInTime, "StopAsync().GetAwaiter().GetResult() deadlocked on a single-threaded SynchronizationContext!");
        await stopCompleted;
        Assert.Equal(McpServerStatus.Stopped, server.Status);

        // Restart on the same port to confirm the socket was cleanly released, then verify ShutdownAsync similarly.
        Assert.True(await server.StartAsync(fixture.DbPath, port: boundPort, explicitAccessToken: token), server.StatusMessage);

        var shutdownCompleted = Task.Run(() =>
        {
            var prev = SynchronizationContext.Current;
            var blockingCtx = new NonPumpingSingleThreadSyncContext();
            SynchronizationContext.SetSynchronizationContext(blockingCtx);
            try
            {
                server.ShutdownAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prev);
            }
        });

        var shutdownInTime = await Task.WhenAny(shutdownCompleted, Task.Delay(TimeSpan.FromSeconds(4))) == shutdownCompleted;
        Assert.True(shutdownInTime, "ShutdownAsync().GetAwaiter().GetResult() deadlocked on a single-threaded SynchronizationContext!");
        await shutdownCompleted;
        Assert.Equal(McpServerStatus.Stopped, server.Status);

        // Port must be immediately reusable by a new instance
        await using var replacement = new LocalMcpHttpServer();
        Assert.True(await replacement.StartAsync(fixture.DbPath, port: boundPort, explicitAccessToken: token), replacement.StatusMessage);
        await replacement.ShutdownAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task LocalMcpHttpServer_ShutdownAsync_HandlesKeepAliveClient_StartupRace_AndPreventsLateBind()
    {
        var fixture = CreateFictitiousDatabase();
        var token = McpTokenStore.GetOrCreateToken(Path.Combine(_tempDir, "race-token"));

        // 1. Idempotent shutdown when never started (MCP disabled)
        await using (var disabledServer = new LocalMcpHttpServer())
        {
            await disabledServer.ShutdownAsync(TimeSpan.FromSeconds(1));
            await disabledServer.ShutdownAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(McpServerStatus.Stopped, disabledServer.Status);
            // Late StartAsync after ShutdownAsync must be rejected and never bind
            Assert.False(await disabledServer.StartAsync(fixture.DbPath, port: 0, explicitAccessToken: token));
            Assert.Equal(McpServerStatus.Stopped, disabledServer.Status);
        }

        // 2. Active HTTP keep-alive client connected -> ShutdownAsync finishes promptly and releases port
        int port;
        await using (var server = new LocalMcpHttpServer())
        {
            Assert.True(await server.StartAsync(fixture.DbPath, port: 0, explicitAccessToken: token), server.StatusMessage);
            port = server.BoundPort;

            using var keepAliveClient = new HttpClient();
            keepAliveClient.DefaultRequestHeaders.ConnectionClose = false;
            using var req = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var resp = await keepAliveClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var sw = Stopwatch.StartNew();
            await server.ShutdownAsync(TimeSpan.FromSeconds(2));
            sw.Stop();

            Assert.Equal(McpServerStatus.Stopped, server.Status);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"ShutdownAsync took too long with keep-alive client: {sw.Elapsed}");
        }

        // 3. Startup/shutdown race: concurrent StartAsync + immediate ShutdownAsync leaves server stopped and port free
        await using (var racingServer = new LocalMcpHttpServer())
        {
            var startTask = Task.Run(() => racingServer.StartAsync(fixture.DbPath, port: port, explicitAccessToken: token));
            var shutdownTask = Task.Run(() => racingServer.ShutdownAsync(TimeSpan.FromSeconds(2)));
            await Task.WhenAll(startTask, shutdownTask);

            Assert.Equal(McpServerStatus.Stopped, racingServer.Status);
        }

        // Confirm port is free after race
        await using var verifyServer = new LocalMcpHttpServer();
        Assert.True(await verifyServer.StartAsync(fixture.DbPath, port: port, explicitAccessToken: token), verifyServer.StatusMessage);
        await verifyServer.ShutdownAsync(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Simulates a blocked UI-thread SynchronizationContext: any continuation posted back to it
    /// will never run while the thread is synchronously blocked, reliably exposing sync-over-async deadlocks.
    /// </summary>
    private sealed class NonPumpingSingleThreadSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Intentionally never pumps while the calling thread is blocked.
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            throw new InvalidOperationException("Synchronous send to blocked UI SynchronizationContext.");
        }
    }
}
