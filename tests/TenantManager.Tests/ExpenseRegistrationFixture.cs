using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.BankImport;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Tests;

/// <summary>Temporary file database, audit file and coordinator with an injected clock. Everything is fictitious.</summary>
internal sealed class ExpenseFixture : IDisposable
{
    public readonly string Dir;
    public readonly string AuditPath;
    public readonly string MappingsPath;
    public readonly int PropertyId;
    public readonly int OtherPropertyId;
    public readonly int InactivePropertyId;
    public readonly int PowerId;
    public readonly int NetId;

    private readonly string _connectionString;

    public DateTimeOffset Now = new(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
    public bool WriteEnabled = true;
    public int ExpiryMinutes = 15;
    public volatile bool FactoryBroken;

    public Action? OnStarted;
    public Action? OnCommitting;
    public Action? OnCommitted;

    public ExpenseRegistrationCoordinator Coordinator { get; }
    public IExpenseProposalCoordinator Client => Coordinator.Proposals;

    public ExpenseFixture()
    {
        Dir = Path.Combine(Path.GetTempPath(), "tm-expense-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        AuditPath = Path.Combine(Dir, "audit.jsonl");
        MappingsPath = Path.Combine(Dir, "mappings.json");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Dir, "test.db"),
            Pooling = false
        }.ToString();

        using (var db = Open())
        {
            db.Database.EnsureCreated();
            var main = new Property { Name = "Vivienda Ficticia Aurora" };
            var other = new Property { Name = "Vivienda Ficticia Boreal" };
            var inactive = new Property { Name = "Vivienda Ficticia Cerrada", IsActive = false };
            db.Properties.AddRange(main, other, inactive);
            var power = new ExpenseCategory { Name = "Electricidad", IsChargeable = true };
            var net = new ExpenseCategory { Name = "Internet", IsChargeable = true };
            db.ExpenseCategories.AddRange(power, net);
            db.SaveChanges();
            PropertyId = main.Id;
            OtherPropertyId = other.Id;
            InactivePropertyId = inactive.Id;
            PowerId = power.Id;
            NetId = net.Id;
        }

        Coordinator = new ExpenseRegistrationCoordinator(
            () => FactoryBroken ? throw new InvalidOperationException("factory down") : Open(),
            new ExpenseAuditLog(AuditPath),
            () => WriteEnabled,
            () => ExpiryMinutes,
            () => Now,
            MappingsPath);
    }

    public AppDbContext Open() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString)
            .AddInterceptors(new Hooks(this))
            .Options);

    public void Edit(Action<AppDbContext> change)
    {
        using var db = Open();
        change(db);
        db.SaveChanges();
    }

    public void Sql(string sql)
    {
        using var db = Open();
        db.Database.ExecuteSqlRaw(sql);
    }

    public List<ExpenseInvoice> Expenses()
    {
        using var db = Open();
        return db.ExpenseInvoices.AsNoTracking().OrderBy(e => e.Id).ToList();
    }

    public void AddExpense(int propertyId, string concept, decimal amount, int year, int month) =>
        Edit(db => db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = propertyId,
            CategoryId = PowerId,
            Concept = concept,
            Amount = amount,
            Year = year,
            Month = month
        }));

    public SingleExpenseRequest Single(
        decimal amount = 45.00m,
        string concept = "Suministro Nimbo",
        int year = 2026,
        int month = 12,
        string? notes = null,
        bool acceptDuplicate = false) =>
        new(PropertyId, PowerId, year, month, concept, amount, notes, acceptDuplicate);

    public ExpenseProposal Propose(SingleExpenseRequest? request = null)
    {
        var result = Client.ProposeSingle(request ?? Single());
        Assert.True(result.Ok, Describe(result));
        return result.Status!.Proposal;
    }

    public ExpenseProposal Await(SingleExpenseRequest? request = null) => Await(Propose(request));

    public ExpenseProposal Await(ExpenseProposal proposal)
    {
        var result = Client.RequestRegistration(proposal.Id, proposal.Digest, true);
        Assert.True(result.Ok, Describe(result));
        Assert.Equal(ExpenseProposalState.AwaitingConfirmation, result.Status!.State);
        return proposal;
    }

    public static string Describe(ExpenseRegistrationResult r) =>
        $"{r.ErrorCode}: {r.ErrorMessage} {string.Join(" | ", r.RowIssues.Select(i => $"{i.RowNumber} {i.Code} {i.Message}"))} {r.Status?.State} {r.Status?.ReasonCode}";

    /// <summary>Semicolon CSV with Fecha, Concepto, Importe and Divisa.</summary>
    public static byte[] Csv(params (string Date, string Concept, string Amount, string Currency)[] rows) =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Importe;Divisa\n" +
            string.Join("\n", rows.Select(r => $"{r.Date};{r.Concept};{r.Amount};{r.Currency}")) + "\n");

    /// <summary>XLSX with the same columns; the amount is a numeric cell with exactly the given text.</summary>
    public static byte[] Xlsx(params (string Date, string Concept, string Amount, string Currency)[] rows)
    {
        static string Text(string reference, string value) =>
            $"""<c r="{reference}" t="inlineStr"><is><t>{value}</t></is></c>""";

        var sheet = new StringBuilder(
            """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1">""");
        sheet.Append(Text("A1", "Fecha") + Text("B1", "Concepto") + Text("C1", "Importe") + Text("D1", "Divisa") + "</row>");
        for (int i = 0; i < rows.Length; i++)
        {
            int n = i + 2;
            sheet.Append($"""<row r="{n}">""");
            sheet.Append(Text($"A{n}", rows[i].Date) + Text($"B{n}", rows[i].Concept));
            sheet.Append($"""<c r="C{n}"><v>{rows[i].Amount}</v></c>""" + Text($"D{n}", rows[i].Currency) + "</row>");
        }
        sheet.Append("</sheetData></worksheet>");

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }

            Add("[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/></Types>""");
            Add("xl/workbook.xml",
                """<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Movimientos" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Add("xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
            Add("xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return stream.ToArray();
    }

    public BankImportPreviewResult Preview(string fileName, byte[] content)
    {
        using var db = Open();
        var preview = BankImportPreviewService.PreviewFromDb(
            db, fileName, content, new BankImportPreviewOptions { PropertyId = PropertyId }, MappingsPath);
        Assert.True(preview.Ok, preview.ErrorMessage);
        return preview;
    }

    public StatementExpenseSelection Select(BankPreviewRow row, string? concept = null, bool acceptDuplicate = false,
        int? year = 2026, int? month = 12) =>
        new(row.RowFingerprint, PowerId, year, month, concept, acceptDuplicate);

    public ExpenseRegistrationResult ProposeStatement(string fileName, byte[] content, params StatementExpenseSelection[] rows) =>
        Client.ProposeStatement(new StatementExpenseRequest(PropertyId, fileName, content, rows));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
            // Temporary directory; nothing else depends on it.
        }
    }

    private sealed class Hooks(ExpenseFixture fixture) : DbTransactionInterceptor
    {
        public override DbTransaction TransactionStarted(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
        {
            fixture.OnStarted?.Invoke();
            return result;
        }

        public override InterceptionResult TransactionCommitting(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
        {
            fixture.OnCommitting?.Invoke();
            return result;
        }

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
            fixture.OnCommitted?.Invoke();
    }
}
