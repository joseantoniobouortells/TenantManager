using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.BankImport;
using TenantManager.Mcp;

namespace TenantManager.Tests;

public class BankStatementImportPreviewTests : IDisposable
{
    private readonly string _tempDir;

    public BankStatementImportPreviewTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TenantManager_BankImportTests_" + Guid.NewGuid().ToString("N"));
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
            // Ignore transient cleanup lock
        }
    }

    private sealed record SeededExpenseDb(
        string DbPath,
        int PropAId,
        int PropBId,
        int CatElecId,
        int CatNetId,
        int CatIbiId,
        int ExistingElecInvoiceId);

    private SeededExpenseDb CreateFictitiousExpenseDb()
    {
        var dbPath = Path.Combine(_tempDir, "bank_preview_" + Guid.NewGuid().ToString("N") + ".db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;

        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();

        var propA = new Property { Name = "Synthetic Flat A" };
        var propB = new Property { Name = "Synthetic Flat B" };
        db.Properties.AddRange(propA, propB);
        db.SaveChanges();

        var catElec = new ExpenseCategory { Name = "Electricity", IsChargeable = true };
        var catNet = new ExpenseCategory { Name = "Internet", IsChargeable = true };
        var catIbi = new ExpenseCategory { Name = "IBI", IsChargeable = false };
        db.ExpenseCategories.AddRange(catElec, catNet, catIbi);
        db.SaveChanges();

        var existingA = new ExpenseInvoice
        {
            PropertyId = propA.Id,
            CategoryId = catElec.Id,
            Year = 2026,
            Month = 12,
            Concept = "Iberdrola Luz Dic",
            Amount = 52.43m
        };
        // Same amount in Property B to verify strict PropertyId isolation
        var existingB = new ExpenseInvoice
        {
            PropertyId = propB.Id,
            CategoryId = catNet.Id,
            Year = 2026,
            Month = 12,
            Concept = "Digi Fibra Flat B",
            Amount = 25.00m
        };
        db.ExpenseInvoices.AddRange(existingA, existingB);
        db.SaveChanges();

        return new SeededExpenseDb(dbPath, propA.Id, propB.Id, catElec.Id, catNet.Id, catIbi.Id, existingA.Id);
    }

    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// Builds a valid multi-sheet OpenXML .xlsx in memory with zero third-party dependencies.
    /// </summary>
    internal static byte[] BuildSyntheticXlsx(params (string SheetName, List<(int RowIndex, string[] Cells)> Rows)[] sheets)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void AddEntry(string path, string content)
            {
                var entry = zip.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }

            AddEntry("[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/></Types>""");

            var wbSheets = new StringBuilder();
            var wbRels = new StringBuilder();
            for (int i = 0; i < sheets.Length; i++)
            {
                int id = i + 1;
                wbSheets.Append($"""<sheet name="{EscapeXml(sheets[i].SheetName)}" sheetId="{id}" r:id="rId{id}"/>""");
                wbRels.Append($"""<Relationship Id="rId{id}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{id}.xml"/>""");

                var sheetXml = new StringBuilder();
                sheetXml.Append("""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
                foreach (var (rowIndex, cells) in sheets[i].Rows)
                {
                    sheetXml.Append($"""<row r="{rowIndex}">""");
                    for (int c = 0; c < cells.Length; c++)
                    {
                        var colLetter = ((char)('A' + c)).ToString();
                        sheetXml.Append($"""<c r="{colLetter}{rowIndex}" t="inlineStr"><is><t>{EscapeXml(cells[c])}</t></is></c>""");
                    }
                    sheetXml.Append("</row>");
                }
                sheetXml.Append("</sheetData></worksheet>");
                AddEntry($"xl/worksheets/sheet{id}.xml", sheetXml.ToString());
            }

            AddEntry("xl/workbook.xml",
                $"""<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>{wbSheets}</sheets></workbook>""");
            AddEntry("xl/_rels/workbook.xml.rels",
                $"""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{wbRels}</Relationships>""");
        }

        return ms.ToArray();
    }

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    [Fact]
    public void Preview_SyntheticXlsx_WithRow5Headers_DuplicateCurrency_Classifications_NonEur_Overrides_AndDuplicates()
    {
        var fixture = CreateFictitiousExpenseDb();
        SqliteConnection.ClearAllPools();
        var hashBefore = ComputeSha256(fixture.DbPath);
        var mappingsPath = Path.Combine(_tempDir, "mappings.json");

        // Synthetic BBVA-like layout (headers on row 5, two Divisa columns, completely fictitious movements)
        var xlsxBytes = BuildSyntheticXlsx(
            ("Resumen", new List<(int, string[])>
            {
                (1, new[] { "Synthetic Bank Summary" }),
                (2, new[] { "Generated for test only" })
            }),
            ("Movimientos", new List<(int, string[])>
            {
                (1, new[] { "Synthetic Bank Statement Export" }),
                (2, new[] { "Period: Dec 2026" }),
                (5, new[] { "F.Valor", "Fecha", "Concepto", "Movimiento", "Importe", "Divisa", "Disponible", "Divisa", "Observaciones" }),
                // Row 6: Candidate expense matching existing DB expense (52.43 EUR) -> probable DB duplicate, NOT discarded
                (6, new[] { "02/12/2026", "01/12/2026", "Recibo Iberdrola Electricidad", "Recibo", "-52,43", "EUR", "1.400,00", "EUR", "Suministro" }),
                // Row 7: Candidate expense (Internet 25.00 EUR) -> exists only in Property B, so MUST NOT flag DB duplicate in Property A
                (7, new[] { "05/12/2026", "04/12/2026", "Digi Fibra Internet", "Recibo", "-25,00", "EUR", "1.375,00", "EUR", "" }),
                // Row 8 & Row 9: Two legitimate identical charges on same day -> within-file probable duplicate, BOTH preserved
                (8, new[] { "06/12/2026", "06/12/2026", "Ferreteria Llave Copia", "Tarjeta", "-12,50", "EUR", "1.362,50", "EUR", "" }),
                (9, new[] { "06/12/2026", "06/12/2026", "Ferreteria Llave Copia", "Tarjeta", "-12,50", "EUR", "1.350,00", "EUR", "" }),
                // Row 10: Non-EUR charge (-45.00 USD) -> preserved in USD, NeedsReview=true, never converted
                (10, new[] { "08/12/2026", "07/12/2026", "Cloud Tool Subscription", "Tarjeta", "-45.00", "USD", "1.305,00", "EUR", "FX" }),
                // Row 11: Internal transfer -> excluded from expense candidates
                (11, new[] { "09/12/2026", "09/12/2026", "Traspaso entre cuentas propias", "Traspaso", "-300,00", "EUR", "1.005,00", "EUR", "" }),
                // Row 12: Income / rent inflow -> IncomeOrCredit
                (12, new[] { "10/12/2026", "10/12/2026", "Transferencia alquiler habitacion", "Abono", "310,00", "EUR", "1.315,00", "EUR", "" }),
                // Row 13: Refund -> RefundOrReversal
                (13, new[] { "11/12/2026", "11/12/2026", "Devolucion recibo luz", "Abono", "15,20", "EUR", "1.330,20", "EUR", "" }),
                // Row 14: Cross-month op date (30/11/2026) vs value date (01/12/2026) -> operation date wins (2026-11) unless overridden
                (14, new[] { "01/12/2026", "30/11/2026", "Ayuntamiento IBI", "Recibo", "-120,00", "EUR", "1.210,20", "EUR", "" })
            }));

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = fixture.DbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        var dbOpts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        using var db = new AppDbContext(dbOpts);

        var preview = BankImportPreviewService.PreviewFromDb(
            db,
            "synthetic_bank_a.xlsx",
            xlsxBytes,
            new BankImportPreviewOptions
            {
                PropertyId = fixture.PropAId,
                // Override row 14 operational period from 2026-11 to 2026-12 in preview
                RowPeriodOverrides = new[] { new RowOperationalPeriodOverride(14, 2026, 12) }
            },
            mappingsPath);

        Assert.True(preview.Ok, preview.ErrorMessage);
        Assert.Equal("Movimientos", preview.SelectedSheet);
        Assert.Equal(5, preview.HeaderRowIndex);
        Assert.Equal(1, preview.AppliedMapping!.OperationDateColumnIndex); // Fecha
        Assert.Equal(0, preview.AppliedMapping.ValueDateColumnIndex);      // F.Valor
        Assert.Equal(4, preview.AppliedMapping.AmountColumnIndex);         // Importe
        Assert.Equal(5, preview.AppliedMapping.CurrencyColumnIndex);       // First Divisa (adjacent to Importe)
        Assert.True(preview.MappingNeedsReview);                           // Duplicate Divisa header flagged for initial review

        Assert.Equal(9, preview.Rows.Count);

        // Row 6: DB probable duplicate detected, operation date 2026-12-01, value date 2026-12-02, Electricity matched
        var row6 = preview.Rows.Single(r => r.SourceRowIndex == 6);
        Assert.Equal("2026-12-01", row6.OperationDate);
        Assert.Equal("2026-12-02", row6.ValueDate);
        Assert.Equal(2026, row6.ProposedOperationalYear);
        Assert.Equal(12, row6.ProposedOperationalMonth);
        Assert.Equal(BankMovementClassification.CandidateExpense, row6.Classification);
        Assert.Equal(fixture.CatElecId, row6.SuggestedCategoryId);
        Assert.Contains(row6.ProbableDuplicates, d => d.Kind == BankDuplicateKind.ExistingDatabaseExpense && d.ExistingExpenseId == fixture.ExistingElecInvoiceId);
        Assert.True(row6.NeedsReview);

        // Row 7: Property isolation — 25.00 EUR exists only in Property B, so NO DB duplicate in Property A
        var row7 = preview.Rows.Single(r => r.SourceRowIndex == 7);
        Assert.Equal(BankMovementClassification.CandidateExpense, row7.Classification);
        Assert.Equal(fixture.CatNetId, row7.SuggestedCategoryId);
        Assert.Empty(row7.ProbableDuplicates);

        // Row 8 & Row 9: Within-file probable duplicates — BOTH preserved and flagged
        var row8 = preview.Rows.Single(r => r.SourceRowIndex == 8);
        var row9 = preview.Rows.Single(r => r.SourceRowIndex == 9);
        Assert.Contains(row8.ProbableDuplicates, d => d.Kind == BankDuplicateKind.WithinFileDuplicate && d.OtherSourceRowIndex == 9);
        Assert.Contains(row9.ProbableDuplicates, d => d.Kind == BankDuplicateKind.WithinFileDuplicate && d.OtherSourceRowIndex == 8);

        // Row 10: Non-EUR preserved without conversion
        var row10 = preview.Rows.Single(r => r.SourceRowIndex == 10);
        Assert.True(row10.IsNonEur);
        Assert.Equal("USD", row10.Currency);
        Assert.Equal(45.00m, row10.AbsoluteAmount);
        Assert.Equal(BankMovementClassification.Ambiguous, row10.Classification);
        Assert.True(row10.NeedsReview);

        // Row 11: Internal transfer
        Assert.Equal(BankMovementClassification.InternalTransfer, preview.Rows.Single(r => r.SourceRowIndex == 11).Classification);
        // Row 12: Income
        Assert.Equal(BankMovementClassification.IncomeOrCredit, preview.Rows.Single(r => r.SourceRowIndex == 12).Classification);
        // Row 13: Refund
        Assert.Equal(BankMovementClassification.RefundOrReversal, preview.Rows.Single(r => r.SourceRowIndex == 13).Classification);

        // Row 14: Operation date 2026-11-30, Value date 2026-12-01, overridden in preview to 2026-12
        var row14 = preview.Rows.Single(r => r.SourceRowIndex == 14);
        Assert.Equal("2026-11-30", row14.OperationDate);
        Assert.Equal("2026-12-01", row14.ValueDate);
        Assert.Equal(2026, row14.ProposedOperationalYear);
        Assert.Equal(12, row14.ProposedOperationalMonth);
        Assert.True(row14.IsOperationalPeriodOverridden);
        Assert.Equal(fixture.CatIbiId, row14.SuggestedCategoryId);

        // Preview MUST NOT create mapping file and MUST NOT mutate SQLite DB
        Assert.False(File.Exists(mappingsPath));
        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public void Preview_SecondBankCsvFormat_SplitDebitCredit_MultiAccount_AndExplicitSavedMappingReuseAndDrift()
    {
        var fixture = CreateFictitiousExpenseDb();
        var mappingsPath = Path.Combine(_tempDir, "bank-mappings.json");

        // Second completely different bank format: CSV with ';', split Debit/Credit, Account column, US decimal
        var csvBankB = string.Join("\n", new[]
        {
            "Account;Operation Date;Description;Debit;Credit;Currency",
            "ACC-DEMO-0001;2026-12-03;Endesa Electricity Bill;64.80;;EUR",
            "ACC-DEMO-0002;2026-12-05;Tenant Rent Deposit;;350.00;EUR",
            "ACC-DEMO-0001;2026-12-07;Unrecognized Local Vendor;19.99;;EUR"
        });
        var csvBytes = Encoding.UTF8.GetBytes(csvBankB);

        var connStr = new SqliteConnectionStringBuilder { DataSource = fixture.DbPath }.ToString();
        var dbOpts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        using var db = new AppDbContext(dbOpts);

        var firstPreview = BankImportPreviewService.PreviewFromDb(
            db,
            "synthetic_bank_b.csv",
            csvBytes,
            new BankImportPreviewOptions { PropertyId = fixture.PropAId },
            mappingsPath);

        Assert.True(firstPreview.Ok, firstPreview.ErrorMessage);
        Assert.Equal("csv", firstPreview.Format);
        Assert.True(firstPreview.HasMultipleAccounts);
        Assert.Equal(2, firstPreview.DetectedAccountLabels.Count);
        Assert.All(firstPreview.Rows, r => Assert.True(r.NeedsReview)); // Multiple accounts -> every row flagged for property review

        var r1 = firstPreview.Rows.Single(r => r.SourceRowIndex == 2);
        Assert.Equal(-64.80m, r1.SignedAmount);
        Assert.Equal(64.80m, r1.AbsoluteAmount);
        Assert.Equal(BankMovementClassification.CandidateExpense, r1.Classification);
        Assert.Equal(fixture.CatElecId, r1.SuggestedCategoryId);

        var r2 = firstPreview.Rows.Single(r => r.SourceRowIndex == 3);
        Assert.Equal(350.00m, r2.SignedAmount);
        Assert.Equal(BankMovementClassification.IncomeOrCredit, r2.Classification);

        var r3 = firstPreview.Rows.Single(r => r.SourceRowIndex == 4);
        Assert.Null(r3.SuggestedCategoryId);
        Assert.Contains(r3.ReviewReasons, reason => reason.Contains("category", StringComparison.OrdinalIgnoreCase));

        // Explicit save rejects sensitive IBANs
        Assert.Throws<ArgumentException>(() =>
            BankColumnMappingStore.SaveMapping(
                "ES9121000418450200051332",
                firstPreview.DetectedColumns.Select(c => c.NormalizedHeader).ToList(),
                firstPreview.AppliedMapping!,
                mappingsPath));

        // Explicit save succeeds with safe profile name and 0600 permissions on macOS/Linux
        var saved = BankColumnMappingStore.SaveMapping(
            "Synthetic Bank B CSV",
            firstPreview.DetectedColumns.Select(c => c.NormalizedHeader).ToList(),
            firstPreview.AppliedMapping!,
            mappingsPath);
        Assert.True(File.Exists(mappingsPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(mappingsPath));
        }

        // Subsequent preview with identical headers reuses saved mapping cleanly
        var secondPreview = BankImportPreviewService.PreviewFromDb(
            db,
            "synthetic_bank_b.csv",
            csvBytes,
            new BankImportPreviewOptions { PropertyId = fixture.PropAId },
            mappingsPath);
        Assert.Equal(saved.ProfileId, secondPreview.MatchedSavedMappingId);
        Assert.Equal("Synthetic Bank B CSV", secondPreview.MatchedSavedMappingName);
        Assert.False(secondPreview.MappingNeedsReview);

        // When bank headers drift / missing essential columns -> saved mapping is NOT silently applied and review is requested
        var driftedCsv = Encoding.UTF8.GetBytes("ColX;ColY;ColZ\nfoo;bar;baz");
        var driftedPreview = BankImportPreviewService.PreviewFromDb(
            db,
            "drifted_bank.csv",
            driftedCsv,
            new BankImportPreviewOptions { PropertyId = fixture.PropAId },
            mappingsPath);
        Assert.True(driftedPreview.Ok);
        Assert.Null(driftedPreview.MatchedSavedMappingId);
        Assert.True(driftedPreview.MappingNeedsReview);
    }

    [Fact]
    public void FileAccessGuard_EnforcesExtension_AllowedDirectories_SensitiveBlocks_AndBase64Limits()
    {
        // Relative path rejected
        var rel = BankImportFileAccessGuard.LoadFromLocalPath("relative.csv");
        Assert.False(rel.Ok);
        Assert.Equal("relative_path_not_allowed", rel.ErrorCode);

        // Unsupported extension rejected
        var dbFile = Path.Combine(_tempDir, "secret.db");
        File.WriteAllText(dbFile, "not-a-statement");
        var badExt = BankImportFileAccessGuard.LoadFromLocalPath(dbFile);
        Assert.False(badExt.Ok);
        Assert.Equal("unsupported_file_extension", badExt.ErrorCode);

        // Path outside explicit allowed directory rejected
        var validCsv = Path.Combine(_tempDir, "outside.csv");
        File.WriteAllText(validCsv, "Date,Amount\n2026-12-01,-10.00");
        var otherDir = Path.Combine(_tempDir, "allowed_only");
        Directory.CreateDirectory(otherDir);
        var outside = BankImportFileAccessGuard.LoadFromLocalPath(validCsv, new[] { otherDir });
        Assert.False(outside.Ok);
        Assert.Equal("path_outside_allowed_directories", outside.ErrorCode);

        // Valid path inside allowed directory succeeds
        var insideCsv = Path.Combine(otherDir, "inside.csv");
        File.WriteAllText(insideCsv, "Date,Amount\n2026-12-01,-10.00");
        var inside = BankImportFileAccessGuard.LoadFromLocalPath(insideCsv, new[] { otherDir });
        Assert.True(inside.Ok);
        Assert.Equal("inside.csv", inside.FileName);

        // Invalid Base64 rejected
        var badB64 = BankImportFileAccessGuard.LoadFromBase64("statement.csv", "!!!not-base64!!!");
        Assert.False(badB64.Ok);
        Assert.Equal("invalid_base64", badB64.ErrorCode);

        // Valid Base64 succeeds
        var goodB64 = BankImportFileAccessGuard.LoadFromBase64(
            "statement.csv",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("Date,Amount\n2026-12-01,-10.00")));
        Assert.True(goodB64.Ok);
        Assert.Equal("statement.csv", goodB64.FileName);
    }

    [Fact]
    public async Task EndToEnd_McpBridge_BankPreview_ListCategoriesAndExpenses_PathErrors_AppClosed_AndZeroWrites()
    {
        var fixture = CreateFictitiousExpenseDb();
        SqliteConnection.ClearAllPools();
        var hashBefore = ComputeSha256(fixture.DbPath);
        var tokenPath = Path.Combine(_tempDir, "mcp-token");
        var token = McpTokenStore.GetOrCreateToken(tokenPath);

        var statementPath = Path.Combine(_tempDir, "synthetic_e2e.csv");
        var csvContent = "Fecha;Concepto;Importe;Divisa\n03/12/2026;Iberdrola Electricidad;-52,43;EUR\n04/12/2026;Water Supply;-18,20;USD";
        File.WriteAllText(statementPath, csvContent);
        var base64Content = Convert.ToBase64String(Encoding.UTF8.GetBytes(csvContent));

        await using var server = new LocalMcpHttpServer();
        Assert.True(await server.StartAsync(fixture.DbPath, port: 0, explicitAccessToken: token), server.StatusMessage);
        var port = server.BoundPort;

        var mcpDllPath = typeof(TenantManagerMcpTools).Assembly.Location;
        using var bridge = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { mcpDllPath, "--bridge", "--port", port.ToString(), "--token-file", tokenPath },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        bridge.Start();
        var ready = await bridge.StandardError.ReadLineAsync();
        Assert.NotNull(ready);
        Assert.Contains("TenantManager.Mcp bridge ready", ready);

        async Task<JsonElement> SendRpcAsync(object payload)
        {
            await bridge.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload));
            await bridge.StandardInput.FlushAsync();
            var line = await bridge.StandardOutput.ReadLineAsync();
            Assert.NotNull(line);
            return JsonDocument.Parse(line!).RootElement;
        }

        // 1. list_expense_categories
        var catsResp = await SendRpcAsync(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "list_expense_categories", arguments = new { } }
        });
        var catsJson = JsonDocument.Parse(catsResp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(catsJson.GetProperty("ok").GetBoolean());
        Assert.Equal(3, catsJson.GetProperty("count").GetInt32());

        // 2. list_expenses (strictly scoped to Property A)
        var expResp = await SendRpcAsync(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name = "list_expenses", arguments = new { propertyId = fixture.PropAId, year = 2026, month = 12 } }
        });
        var expJson = JsonDocument.Parse(expResp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(expJson.GetProperty("ok").GetBoolean());
        Assert.Equal(1, expJson.GetProperty("count").GetInt32());
        Assert.Equal(52.43m, expJson.GetProperty("expenses")[0].GetProperty("amount").GetDecimal());

        // 3. preview_bank_statement_import via filePath (inside temp dir, allowed)
        var pathPreviewResp = await SendRpcAsync(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new
            {
                name = "preview_bank_statement_import",
                arguments = new { propertyId = fixture.PropAId, filePath = statementPath }
            }
        });
        var pathPreviewJson = JsonDocument.Parse(pathPreviewResp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(pathPreviewJson.GetProperty("ok").GetBoolean());
        Assert.Equal(2, pathPreviewJson.GetProperty("rows").GetArrayLength());
        Assert.Equal(1, pathPreviewJson.GetProperty("summary").GetProperty("nonEurRows").GetInt32());
        Assert.Equal(1, pathPreviewJson.GetProperty("summary").GetProperty("rowsWithProbableDuplicates").GetInt32());

        // 4. preview_bank_statement_import via portable fileContentBase64 + fileName
        var b64PreviewResp = await SendRpcAsync(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "tools/call",
            @params = new
            {
                name = "preview_bank_statement_import",
                arguments = new { propertyId = fixture.PropAId, fileContentBase64 = base64Content, fileName = "portable.csv" }
            }
        });
        var b64PreviewJson = JsonDocument.Parse(b64PreviewResp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(b64PreviewJson.GetProperty("ok").GetBoolean());
        Assert.Equal("portable.csv", b64PreviewJson.GetProperty("sourceFileName").GetString());

        // 5. Blocked path error (attempting to read SQLite DB file via preview tool)
        var blockedResp = await SendRpcAsync(new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "tools/call",
            @params = new
            {
                name = "preview_bank_statement_import",
                arguments = new { propertyId = fixture.PropAId, filePath = fixture.DbPath }
            }
        });
        var blockedJson = JsonDocument.Parse(blockedResp.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.False(blockedJson.GetProperty("ok").GetBoolean());
        Assert.Equal("unsupported_file_extension", blockedJson.GetProperty("errorCode").GetString());

        // 6. Close app -> bridge must fail with -32001 (app-open-only preserved)
        await server.ShutdownAsync(TimeSpan.FromSeconds(2));
        var closedResp = await SendRpcAsync(new
        {
            jsonrpc = "2.0",
            id = 6,
            method = "tools/call",
            @params = new
            {
                name = "preview_bank_statement_import",
                arguments = new { propertyId = fixture.PropAId, fileContentBase64 = base64Content, fileName = "portable.csv" }
            }
        });
        Assert.Equal(-32001, closedResp.GetProperty("error").GetProperty("code").GetInt32());

        bridge.StandardInput.Close();
        await bridge.WaitForExitAsync();

        // 7. Strict zero-write proof: SQLite DB SHA-256 unchanged
        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public async Task EndToEnd_McpBridge_SaveAndReuseBankColumnMapping_ValidatesInput_HandlesDrift_AndNeverWritesSqlite()
    {
        var fixture = CreateFictitiousExpenseDb();
        SqliteConnection.ClearAllPools();
        var hashBefore = ComputeSha256(fixture.DbPath);
        var tokenPath = Path.Combine(_tempDir, "mcp-mapping-token");
        var mappingsPath = Path.Combine(_tempDir, "mcp-saved-mappings.json");
        var token = McpTokenStore.GetOrCreateToken(tokenPath);

        var prevMappingsEnv = Environment.GetEnvironmentVariable(BankColumnMappingStore.MappingsFileEnvVar);
        Environment.SetEnvironmentVariable(BankColumnMappingStore.MappingsFileEnvVar, mappingsPath);

        try
        {
            // Two compatible files (duplicate Divisa headers on row 1) + one drifted file
            var file1Path = Path.Combine(_tempDir, "bank_month1.csv");
            var file2Path = Path.Combine(_tempDir, "bank_month2.csv");
            var driftedPath = Path.Combine(_tempDir, "bank_drifted.csv");

            File.WriteAllText(file1Path, "F.Valor;Fecha;Concepto;Importe;Divisa;Disponible;Divisa\n02/12/2026;01/12/2026;Iberdrola Luz;-52,43;EUR;1000,00;EUR");
            File.WriteAllText(file2Path, "F.Valor;Fecha;Concepto;Importe;Divisa;Disponible;Divisa\n05/01/2027;04/01/2027;Digi Internet;-25,00;EUR;975,00;EUR");
            File.WriteAllText(driftedPath, "DateCol;MemoCol;ValueCol\n05/01/2027;Unknown;-10,00");

            await using var server = new LocalMcpHttpServer();
            Assert.True(await server.StartAsync(fixture.DbPath, port: 0, explicitAccessToken: token), server.StatusMessage);
            var port = server.BoundPort;

            var mcpDllPath = typeof(TenantManagerMcpTools).Assembly.Location;
            using var bridge = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    ArgumentList = { mcpDllPath, "--bridge", "--port", port.ToString(), "--token-file", tokenPath },
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            bridge.Start();
            Assert.Contains("TenantManager.Mcp bridge ready", (await bridge.StandardError.ReadLineAsync()) ?? string.Empty);

            async Task<JsonElement> CallToolAsync(int id, string toolName, object arguments)
            {
                var req = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    method = "tools/call",
                    @params = new { name = toolName, arguments }
                });
                await bridge.StandardInput.WriteLineAsync(req);
                await bridge.StandardInput.FlushAsync();
                var line = await bridge.StandardOutput.ReadLineAsync();
                Assert.NotNull(line);
                var root = JsonDocument.Parse(line!).RootElement;
                if (root.TryGetProperty("error", out _))
                    return root;
                return JsonDocument.Parse(root.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
            }

            // 1. Tilde path rejected with clear absolute-path error
            var tildeResp = await CallToolAsync(1, "preview_bank_statement_import", new
            {
                propertyId = fixture.PropAId,
                filePath = "~/Downloads/not-expanded.xlsx"
            });
            Assert.False(tildeResp.GetProperty("ok").GetBoolean());
            Assert.Equal("relative_path_not_allowed", tildeResp.GetProperty("errorCode").GetString());
            Assert.Contains("absolute path", tildeResp.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

            // 2. First preview detects duplicate Divisa -> MappingNeedsReview = true, and does NOT create mappings file
            var preview1 = await CallToolAsync(2, "preview_bank_statement_import", new
            {
                propertyId = fixture.PropAId,
                filePath = file1Path
            });
            Assert.True(preview1.GetProperty("ok").GetBoolean());
            Assert.True(preview1.GetProperty("mappingNeedsReview").GetBoolean());
            Assert.False(File.Exists(mappingsPath));

            var headersJson = JsonSerializer.Serialize(
                preview1.GetProperty("detectedColumns").EnumerateArray().Select(c => c.GetProperty("normalizedHeader").GetString()!).ToList());
            var mappingJson = preview1.GetProperty("appliedMapping").GetRawText();

            // 3. Save without confirmSave=true is rejected and creates NO file
            var unconfirmed = await CallToolAsync(3, "save_bank_column_mapping", new
            {
                profileName = "Synthetic Bank A",
                normalizedHeadersJson = headersJson,
                mappingJson,
                confirmSave = false
            });
            Assert.False(unconfirmed.GetProperty("ok").GetBoolean());
            Assert.Equal("confirmation_required", unconfirmed.GetProperty("errorCode").GetString());
            Assert.False(File.Exists(mappingsPath));

            // 4. Save with IBAN in profileName is rejected
            var ibanRejected = await CallToolAsync(4, "save_bank_column_mapping", new
            {
                profileName = "Account ES9121000418450200051332",
                normalizedHeadersJson = headersJson,
                mappingJson,
                confirmSave = true
            });
            Assert.False(ibanRejected.GetProperty("ok").GetBoolean());
            Assert.Equal("invalid_mapping_profile", ibanRejected.GetProperty("errorCode").GetString());
            Assert.False(File.Exists(mappingsPath));

            // 5. Save with explicit confirmSave=true succeeds, creates 0600 local config file, and does NOT touch SQLite
            var saved = await CallToolAsync(5, "save_bank_column_mapping", new
            {
                profileName = "Synthetic Bank A Format",
                normalizedHeadersJson = headersJson,
                mappingJson,
                confirmSave = true
            });
            Assert.True(saved.GetProperty("ok").GetBoolean());
            Assert.True(saved.GetProperty("storedOutsideDatabase").GetBoolean());
            Assert.False(saved.GetProperty("sqliteModified").GetBoolean());
            Assert.True(File.Exists(mappingsPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(mappingsPath));
            }

            // 6. list_bank_column_mappings returns the saved profile
            var listResp = await CallToolAsync(6, "list_bank_column_mappings", new { });
            Assert.True(listResp.GetProperty("ok").GetBoolean());
            Assert.Equal(1, listResp.GetProperty("count").GetInt32());
            Assert.Equal("Synthetic Bank A Format", listResp.GetProperty("mappings")[0].GetProperty("profileName").GetString());

            // 7. Second compatible file automatically reuses saved mapping with MappingNeedsReview = false
            var preview2 = await CallToolAsync(7, "preview_bank_statement_import", new
            {
                propertyId = fixture.PropAId,
                filePath = file2Path
            });
            Assert.True(preview2.GetProperty("ok").GetBoolean());
            Assert.Equal("Synthetic Bank A Format", preview2.GetProperty("matchedSavedMappingName").GetString());
            Assert.False(preview2.GetProperty("mappingNeedsReview").GetBoolean());

            // 8. Drifted headers do NOT reuse saved mapping and trigger MappingNeedsReview = true
            var previewDrift = await CallToolAsync(8, "preview_bank_statement_import", new
            {
                propertyId = fixture.PropAId,
                filePath = driftedPath
            });
            Assert.True(previewDrift.GetProperty("ok").GetBoolean());
            Assert.Equal(JsonValueKind.Null, previewDrift.GetProperty("matchedSavedMappingId").ValueKind);
            Assert.True(previewDrift.GetProperty("mappingNeedsReview").GetBoolean());

            // 9. App closed -> save_bank_column_mapping fails with -32001
            await server.ShutdownAsync(TimeSpan.FromSeconds(2));
            var closedResp = await CallToolAsync(9, "save_bank_column_mapping", new
            {
                profileName = "Should Fail Closed",
                normalizedHeadersJson = headersJson,
                mappingJson,
                confirmSave = true
            });
            Assert.Equal(-32001, closedResp.GetProperty("error").GetProperty("code").GetInt32());

            bridge.StandardInput.Close();
            await bridge.WaitForExitAsync();

            // 10. Strict zero-SQLite-write proof across entire flow
            SqliteConnection.ClearAllPools();
            Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BankColumnMappingStore.MappingsFileEnvVar, prevMappingsEnv);
        }
    }

    [Fact]
    public void Preview_P028_RealWorldFindings_NoWeakCategoryFalsePositives_ReversalPairs_DuplicateStrength_DateWarning_AndPropertyRelevance()
    {
        var fixture = CreateFictitiousExpenseDb();
        var connStr = new SqliteConnectionStringBuilder { DataSource = fixture.DbPath }.ToString();
        var dbOpts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;

        int catStaircaseId;
        using (var seedDb = new AppDbContext(dbOpts))
        {
            var catStaircase = new ExpenseCategory { Name = "Gastos de escalera", IsChargeable = true };
            seedDb.ExpenseCategories.Add(catStaircase);
            seedDb.SaveChanges();
            catStaircaseId = catStaircase.Id;
        }

        SqliteConnection.ClearAllPools();
        var hashBefore = ComputeSha256(fixture.DbPath);

        // Synthetic BBVA-like workbook reproducing all 5 P-028 findings with 100% fictitious data
        var xlsxBytes = BuildSyntheticXlsx(
            ("Informe Sintetico", new List<(int, string[])>
            {
                (1, new[] { "Informe de movimientos" }),
                (2, new[] { "Fecha de generacion: 06/12/2026" }),
                (5, new[] { "F.Valor", "Fecha", "Concepto", "Movimiento", "Importe", "Divisa", "Disponible", "Divisa", "Observaciones" }),
                // Finding #1: Hospitality & card fee containing "gas"/"gastos" MUST NOT match "Gastos de escalera"
                (6, new[] { "02/12/2026", "02/12/2026", "Gastropub Demo Centro", "Tarjeta", "-18,50", "EUR", "1.500,00", "EUR", "Restauracion" }),
                (7, new[] { "03/12/2026", "03/12/2026", "Comision gastos tarjeta", "Comision", "-3,00", "EUR", "1.497,00", "EUR", "Banco" }),
                // Legitimate staircase/community charge SHOULD match "Gastos de escalera"
                (8, new[] { "04/12/2026", "04/12/2026", "Cuota Comunidad Escalera", "Recibo", "-42,00", "EUR", "1.455,00", "EUR", "Fincas" }),
                // Finding #2: Opposite-sign charge + credit pair at same merchant (1 day apart) -> flagged as PotentialReversalPairs
                (9, new[] { "04/12/2026", "04/12/2026", "Cafeteria Demo Plaza", "Tarjeta", "-1,80", "EUR", "1.453,20", "EUR", "" }),
                (10, new[] { "05/12/2026", "05/12/2026", "Cafeteria Demo Plaza", "Abono", "1,80", "EUR", "1.455,00", "EUR", "" }),
                // Finding #3: Same 52.43 EUR amount as existing Electricity invoice, but unrelated hospitality concept -> WeakAmountOnly (NOT Strong)
                (11, new[] { "05/12/2026", "05/12/2026", "Restaurante Demo Norte", "Tarjeta", "-52,43", "EUR", "1.402,57", "EUR", "" }),
                // Adjacent month (Nov) unrelated 52.43 EUR -> MUST NOT be flagged against Dec Electricity invoice
                (12, new[] { "25/11/2026", "25/11/2026", "Restaurante Demo Sur", "Tarjeta", "-52,43", "EUR", "1.455,00", "EUR", "" }),
                // Finding #4: Operation date 07/12/2026 > generated date 06/12/2026 -> preserved unaltered + explicit warning
                (13, new[] { "07/12/2026", "07/12/2026", "Iberdrola Electricidad", "Recibo", "-52,43", "EUR", "1.350,14", "EUR", "" })
            }));

        var roConnStr = new SqliteConnectionStringBuilder { DataSource = fixture.DbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        using var roDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(roConnStr).Options);

        var previewAll = BankImportPreviewService.PreviewFromDb(
            roDb,
            "synthetic_p028.xlsx",
            xlsxBytes,
            new BankImportPreviewOptions { PropertyId = fixture.PropAId });

        Assert.True(previewAll.Ok, previewAll.ErrorMessage);
        Assert.Equal("2026-12-06", previewAll.StatementGeneratedDate);
        Assert.Equal("All", previewAll.AppliedRelevanceFilter);
        Assert.Equal(8, previewAll.Summary!.TotalDataRows);
        Assert.Equal(8, previewAll.Rows.Count); // Nothing silently filtered

        // Finding #1 verified: hospitality and card fee are NOT assigned "Gastos de escalera"
        var row6 = previewAll.Rows.Single(r => r.SourceRowIndex == 6);
        var row7 = previewAll.Rows.Single(r => r.SourceRowIndex == 7);
        var row8 = previewAll.Rows.Single(r => r.SourceRowIndex == 8);
        Assert.Null(row6.SuggestedCategoryId);
        Assert.Equal(BankPropertyRelevance.UncertainRequiresReview, row6.PropertyRelevance);
        Assert.True(row6.NeedsReview);
        Assert.Null(row7.SuggestedCategoryId);
        Assert.Equal(BankPropertyRelevance.UncertainRequiresReview, row7.PropertyRelevance);
        Assert.True(row7.NeedsReview);
        Assert.Equal(catStaircaseId, row8.SuggestedCategoryId);
        Assert.Equal(BankPropertyRelevance.LikelyPropertyExpense, row8.PropertyRelevance);
        Assert.False(string.IsNullOrWhiteSpace(row8.CategoryMatchReason));

        // Finding #2 verified: opposite-sign pair flagged on BOTH rows without forcing reclassification
        var row9 = previewAll.Rows.Single(r => r.SourceRowIndex == 9);
        var row10 = previewAll.Rows.Single(r => r.SourceRowIndex == 10);
        Assert.Equal(BankMovementClassification.CandidateExpense, row9.Classification);
        Assert.Equal(BankMovementClassification.IncomeOrCredit, row10.Classification);
        Assert.Contains(row9.PotentialReversalPairs, p => p.PairedSourceRowIndex == 10 && p.DaysApart == 1);
        Assert.Contains(row10.PotentialReversalPairs, p => p.PairedSourceRowIndex == 9 && p.DaysApart == 1);
        Assert.True(row9.NeedsReview);
        Assert.True(row10.NeedsReview);

        // Finding #3 verified: WeakAmountOnly vs Strong vs unrelated adjacent month excluded
        var row11 = previewAll.Rows.Single(r => r.SourceRowIndex == 11);
        var row12 = previewAll.Rows.Single(r => r.SourceRowIndex == 12);
        var row13 = previewAll.Rows.Single(r => r.SourceRowIndex == 13);

        var row11DbDupe = Assert.Single(row11.ProbableDuplicates, d => d.Kind == BankDuplicateKind.ExistingDatabaseExpense);
        Assert.Equal(BankDuplicateMatchStrength.WeakAmountOnly, row11DbDupe.MatchStrength);
        Assert.False(row11DbDupe.ConceptOverlap);

        Assert.DoesNotContain(row12.ProbableDuplicates, d => d.Kind == BankDuplicateKind.ExistingDatabaseExpense);

        var row13DbDupe = Assert.Single(row13.ProbableDuplicates, d => d.Kind == BankDuplicateKind.ExistingDatabaseExpense);
        Assert.Equal(BankDuplicateMatchStrength.Strong, row13DbDupe.MatchStrength);
        Assert.True(row13DbDupe.ConceptOverlap);

        // Finding #4 verified: future date 2026-12-07 vs generated 2026-12-06 NOT altered, flagged with raw date
        Assert.Equal("2026-12-07", row13.OperationDate);
        Assert.Equal("07/12/2026", row13.RawOperationDate);
        Assert.Contains(row13.ReviewReasons, r => r.Contains("2026-12-07") && r.Contains("2026-12-06") && r.Contains("not altered"));

        // Finding #5 verified: explicit RelevanceFilter filters view cleanly while preserving TotalDataRows
        var previewLikely = BankImportPreviewService.PreviewFromDb(
            roDb,
            "synthetic_p028.xlsx",
            xlsxBytes,
            new BankImportPreviewOptions
            {
                PropertyId = fixture.PropAId,
                RelevanceFilter = "LikelyPropertyExpense"
            });
        Assert.True(previewLikely.Ok);
        Assert.Equal("LikelyPropertyExpense", previewLikely.AppliedRelevanceFilter);
        Assert.Equal(8, previewLikely.Summary!.TotalDataRows);
        Assert.Equal(2, previewLikely.Summary.ReturnedRows); // Row 8 (Escalera) + Row 13 (Iberdrola)
        Assert.All(previewLikely.Rows, r => Assert.Equal(BankPropertyRelevance.LikelyPropertyExpense, r.PropertyRelevance));

        SqliteConnection.ClearAllPools();
        Assert.Equal(hashBefore, ComputeSha256(fixture.DbPath));
    }

    [Fact]
    public void FileAccessGuard_DistinguishesOsPermissionDenied_FromFileNotFound()
    {
        if (OperatingSystem.IsWindows())
            return;

        // 1. Unreadable file -> os_permission_denied (not generic file_read_error)
        var lockedFile = Path.Combine(_tempDir, "locked_statement.csv");
        File.WriteAllText(lockedFile, "Fecha;Concepto;Importe\n01/12/2026;Test;-10,00");
        File.SetUnixFileMode(lockedFile, UnixFileMode.None);
        try
        {
            var res = BankImportFileAccessGuard.LoadFromLocalPath(lockedFile, new[] { _tempDir });
            Assert.False(res.Ok);
            Assert.Equal("os_permission_denied", res.ErrorCode);
        }
        finally
        {
            File.SetUnixFileMode(lockedFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // 2. Unreadable directory (simulates macOS TCC denying ~/Downloads where File.Exists returns false) -> os_permission_denied
        var lockedDir = Path.Combine(_tempDir, "locked_downloads");
        Directory.CreateDirectory(lockedDir);
        var insideLocked = Path.Combine(lockedDir, "statement.xlsx");
        File.WriteAllText(insideLocked, "placeholder");
        File.SetUnixFileMode(lockedDir, UnixFileMode.None);
        try
        {
            var res = BankImportFileAccessGuard.LoadFromLocalPath(insideLocked, new[] { _tempDir });
            Assert.False(res.Ok);
            Assert.Equal("os_permission_denied", res.ErrorCode);
        }
        finally
        {
            File.SetUnixFileMode(lockedDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Preview_DuplicateCurrencyClarification_AndExplicitGenerationDateCueOnly_NeverUsesFilenameOrFilterRange()
    {
        var fixture = CreateFictitiousExpenseDb();
        SqliteConnection.ClearAllPools();
        var mappingsPath = Path.Combine(_tempDir, "dup-divisa-mappings.json");

        // File whose name has a date AND whose pre-header has a filter range (NOT an explicit generation cue)
        var xlsxNoCue = BuildSyntheticXlsx(
            ("Movimientos", new List<(int, string[])>
            {
                (1, new[] { "Extracto bancario" }),
                (2, new[] { "Periodo seleccionado: 01/11/2026 a 06/12/2026" }),
                (5, new[] { "F.Valor", "Fecha", "Concepto", "Movimiento", "Importe", "Divisa", "Disponible", "Divisa", "Observaciones" }),
                (6, new[] { "07/12/2026", "07/12/2026", "Iberdrola Electricidad", "Recibo", "-52,43", "EUR", "1.350,14", "EUR", "" })
            }));

        var roConnStr = new SqliteConnectionStringBuilder { DataSource = fixture.DbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
        using var roDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(roConnStr).Options);

        var preview1 = BankImportPreviewService.PreviewFromDb(
            roDb,
            "extracto_2026-12-06.xlsx",
            xlsxNoCue,
            new BankImportPreviewOptions { PropertyId = fixture.PropAId },
            mappingsPath);

        Assert.True(preview1.Ok);
        // Neither filename nor filter range may be treated as StatementGeneratedDate
        Assert.Null(preview1.StatementGeneratedDate);
        Assert.Null(preview1.StatementGeneratedDateSource);
        var row6 = Assert.Single(preview1.Rows);
        Assert.DoesNotContain(row6.ReviewReasons, r => r.Contains("pre-header reference date", StringComparison.OrdinalIgnoreCase));

        // Duplicate Divisa columns clearly distinguish mapped transaction currency (col 5) vs balance currency (col 7)
        var divisa1 = preview1.DetectedColumns[5];
        var divisa2 = preview1.DetectedColumns[7];
        Assert.Contains("transaction currency", divisa1.AmbiguityReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("balance column", divisa2.AmbiguityReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(divisa2.IsAmbiguous);

        // After explicitly saving the mapping, duplicate Divisa ambiguity is resolved cleanly
        BankColumnMappingStore.SaveMapping(
            "Confirmed Dual Divisa Profile",
            preview1.DetectedColumns.Select(c => c.NormalizedHeader).ToList(),
            preview1.AppliedMapping!,
            mappingsPath);

        var preview2 = BankImportPreviewService.PreviewFromDb(
            roDb,
            "extracto_2026-12-06.xlsx",
            xlsxNoCue,
            new BankImportPreviewOptions { PropertyId = fixture.PropAId },
            mappingsPath);

        Assert.True(preview2.Ok);
        Assert.False(preview2.MappingNeedsReview);
        Assert.False(preview2.DetectedColumns[5].IsAmbiguous);
        Assert.Contains("Confirmed as transaction currency", preview2.DetectedColumns[5].AmbiguityReason, StringComparison.OrdinalIgnoreCase);
    }

    private static BankImportPreviewResult PreviewWithoutDb(string fileName, byte[] content) =>
        BankImportPreviewService.Preview(fileName, content, new BankImportPreviewOptions { PropertyId = 1 },
            "Synthetic Flat A", Array.Empty<ExpenseCategory>(), Array.Empty<ExpenseInvoice>());

    private static byte[] ZipWith(string entryName, string text)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(entryName).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Preview_ReadErrors_GiveOneFixedMessage_WithoutExceptionTextPathsOrTypeNames()
    {
        const string folder = "/ficticio/carpeta-nimbo/";
        var cases = new (string FileName, byte[] Content)[]
        {
            (folder + "corrupt.xlsx", Encoding.UTF8.GetBytes("not a zip archive")),
            (folder + "empty.csv", Array.Empty<byte>()),
            (folder + "no-workbook.xlsx", ZipWith("other.xml", "<a/>")),
            (folder + "bad-xml.xlsx", ZipWith("xl/workbook.xml", "<workbook><sheets>")),
            (folder + "dtd.xlsx", ZipWith("xl/workbook.xml", "<!DOCTYPE a [<!ENTITY b \"c\">]><a>&b;</a>")),
            (folder + "statement.pdf", Encoding.UTF8.GetBytes("text"))
        };

        var messages = cases.Select(c =>
        {
            var exception = Assert.ThrowsAny<Exception>(() => BankSpreadsheetReader.Read(c.FileName, c.Content));
            var result = PreviewWithoutDb(c.FileName, c.Content);

            Assert.False(result.Ok);
            Assert.Equal("spreadsheet_parse_error", result.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
            Assert.Contains("too large", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(exception.Message, result.ErrorMessage);
            foreach (var leak in new[] { "Exception", "System.", "xl/", "/Users", "/private", "\\", c.FileName, "ficticio", "carpeta-nimbo" })
                Assert.DoesNotContain(leak, result.ErrorMessage);
            return result.ErrorMessage;
        }).ToList();

        Assert.Single(messages.Distinct());
    }

    [Fact]
    public void Preview_AmountAndCreditWrittenWithEuros_AreReadAndClassified()
    {
        var signed = Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Importe\n02/12/2026;Cargo Lira;-1.234,56 euros\n03/12/2026;Movimiento Nimbo;49,07 euros\n");
        var split = Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono\n02/12/2026;Cargo Lira;1.234,56 euros;\n03/12/2026;Movimiento Nimbo;;49,07 euros\n");

        foreach (var content in new[] { signed, split })
        {
            var rows = PreviewWithoutDb("a.csv", content).Rows;

            Assert.Equal(2, rows.Count);
            Assert.Equal(BankMovementClassification.CandidateExpense, rows[0].Classification);
            Assert.Equal(-1234.56m, rows[0].SignedAmount);
            Assert.Equal("EUR", rows[0].Currency);
            Assert.False(rows[0].IsNonEur);
            Assert.Equal(BankMovementClassification.IncomeOrCredit, rows[1].Classification);
            Assert.Equal(49.07m, rows[1].SignedAmount);
            Assert.Equal("EUR", rows[1].Currency);
            Assert.False(rows[1].IsNonEur);
        }
    }

    [Fact]
    public void Preview_EurosBetweenDigits_GivesNoAmount()
    {
        var content = Encoding.UTF8.GetBytes("Fecha;Concepto;Importe\n02/12/2026;Cargo Lira;-12 euros 50\n");

        var row = Assert.Single(PreviewWithoutDb("a.csv", content).Rows);

        Assert.Null(row.SignedAmount);
        Assert.Null(row.AbsoluteAmount);
    }

    // The tolerant preview joins the digits around the symbol; only the expense proposal refuses this cell.
    [Fact]
    public void Preview_EuroSymbolBetweenDigits_JoinsTheDigits()
    {
        var content = Encoding.UTF8.GetBytes("Fecha;Concepto;Importe\n02/12/2026;Cargo Lira;-12 € 50\n");

        var row = Assert.Single(PreviewWithoutDb("a.csv", content).Rows);

        Assert.Equal(-1250m, row.SignedAmount);
        Assert.Equal("EUR", row.Currency);
    }

    [Theory]
    [InlineData("49,07-", "-49.07")]
    [InlineData("49.07-", "-49.07")]
    [InlineData("49,07 -", "-49.07")]
    [InlineData("49,07+", "49.07")]
    [InlineData("1.234,56-", "-1234.56")]
    public void Preview_SignAfterTheNumber_GivesTheWrittenSignedAmount(string amount, string expected)
    {
        var content = Encoding.UTF8.GetBytes($"Fecha;Concepto;Importe\n02/12/2026;Movimiento Lira;{amount}\n");
        var value = decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture);

        var row = Assert.Single(PreviewWithoutDb("a.csv", content).Rows);

        Assert.Equal(value, row.SignedAmount);
        Assert.Equal(Math.Abs(value), row.AbsoluteAmount);
    }

    /// <summary>A cell with text that is not a known currency gives no amount and keeps its raw text.</summary>
    [Fact]
    public void Preview_AmountWithUnknownCurrencyText_IsAmbiguousWithoutAmount()
    {
        var content = Encoding.UTF8.GetBytes("Fecha;Concepto;Importe\n02/12/2026;Cargo Lira;-49,07 rublos rusos\n");

        var row = Assert.Single(PreviewWithoutDb("a.csv", content).Rows);

        Assert.Equal(BankMovementClassification.Ambiguous, row.Classification);
        Assert.Equal("EUR", row.Currency);
        Assert.False(row.IsNonEur);
        Assert.Null(row.SignedAmount);
        Assert.Null(row.AbsoluteAmount);
        Assert.Equal("-49,07 rublos rusos", row.RawAmount);
    }
}
