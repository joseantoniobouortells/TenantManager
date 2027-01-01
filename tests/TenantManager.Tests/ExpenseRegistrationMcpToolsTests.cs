using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.BankImport;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Mcp;

namespace TenantManager.Tests;

/// <summary>
/// The four expense registration tools, called directly, without any server. It shares the collection that runs
/// alone because the preview tool reads the mappings file from an environment variable.
/// </summary>
[Collection("SettingsFile")]
public class ExpenseRegistrationMcpToolsTests : IDisposable
{
    private const string Header = "Fecha;Concepto;Importe;Divisa";

    private readonly ExpenseFixture _f = new();
    private readonly ExpenseRegistrationMcpTools _tools;
    private readonly string? _previousMappings;

    public ExpenseRegistrationMcpToolsTests()
    {
        _previousMappings = Environment.GetEnvironmentVariable(BankColumnMappingStore.MappingsFileEnvVar);
        Environment.SetEnvironmentVariable(BankColumnMappingStore.MappingsFileEnvVar, _f.MappingsPath);
        _tools = new ExpenseRegistrationMcpTools(_f.Client);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(BankColumnMappingStore.MappingsFileEnvVar, _previousMappings);
        _f.Dispose();
    }

    private string DbPath => Path.Combine(_f.Dir, "test.db");

    private string DbHash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(DbPath)));

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static JsonElement Ok(string text)
    {
        var json = Json(text);
        Assert.True(json.GetProperty("ok").GetBoolean(), text);
        return json.GetProperty("proposal");
    }

    private static JsonElement Error(string text, string code)
    {
        var json = Json(text);
        Assert.False(json.GetProperty("ok").GetBoolean(), text);
        Assert.Equal(code, json.GetProperty("errorCode").GetString());
        return json;
    }

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    private string Single(decimal amount = 45.13m, string concept = "Suministro Nimbo", string? notes = null,
        bool acceptDuplicate = false) =>
        _tools.ProposeSingleExpense(_f.PropertyId, _f.PowerId, 2026, 12, concept, amount, notes, acceptDuplicate);

    private string Request(JsonElement proposal, bool userConfirmed = true) =>
        _tools.RequestExpenseRegistration(Str(proposal, "proposalId"), Str(proposal, "digest"), userConfirmed);

    private string Status(JsonElement proposal) => _tools.GetExpenseRegistrationStatus(Str(proposal, "proposalId"));

    private static byte[] Utf8(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");

    private static string B64(byte[] content) => Convert.ToBase64String(content);

    private string Preview(byte[] content, string fileName = "a.csv", string? sheetName = null, int? headerRowIndex = null,
        string? mapping = null) =>
        new TenantManagerMcpTools(new ReadOnlyDatabaseFactory(DbPath)).PreviewBankStatementImport(
            _f.PropertyId, fileContentBase64: B64(content), fileName: fileName, sheetName: sheetName,
            headerRowIndex: headerRowIndex, mappingOverrideJson: mapping);

    private static List<string> Fingerprints(string preview)
    {
        var json = Json(preview);
        Assert.True(json.GetProperty("ok").GetBoolean(), preview);
        return json.GetProperty("rows").EnumerateArray().Select(r => Str(r, "rowFingerprint")).ToList();
    }

    private string Rows(params string[] fingerprints) => JsonSerializer.Serialize(
        fingerprints.Select(f => new { rowFingerprint = f, categoryId = _f.PowerId, year = 2026, month = 12 }));

    private string Statement(byte[] content, string rowsJson, string fileName = "a.csv", string? sheetName = null,
        int? headerRowIndex = null, string? mapping = null) =>
        _tools.ProposeStatementExpenses(_f.PropertyId, rowsJson, fileContentBase64: B64(content), fileName: fileName,
            sheetName: sheetName, headerRowIndex: headerRowIndex, mappingOverrideJson: mapping);

    // ---- Complete flow ----

    [Fact]
    public void Single_expense_is_saved_only_after_the_coordinator_accepts_and_status_gives_its_identifier()
    {
        var before = DbHash();

        var proposed = Ok(Single(notes: "Nota ficticia"));
        Assert.Equal("proposed", Str(proposed, "state"));
        Assert.Equal("single", Str(proposed, "source"));
        Assert.Equal(before, DbHash());

        var awaiting = Ok(Request(proposed));
        Assert.Equal("awaiting_confirmation", Str(awaiting, "state"));
        Assert.Equal(JsonValueKind.Null, awaiting.GetProperty("rows")[0].GetProperty("expenseInvoiceId").ValueKind);
        Assert.Equal("awaiting_confirmation", Str(Ok(Status(proposed)), "state"));
        Assert.Equal(before, DbHash());

        _f.Coordinator.Accept(Str(proposed, "proposalId"));

        var done = Ok(Status(proposed));
        Assert.Equal("registered", Str(done, "state"));
        var row = done.GetProperty("rows")[0];
        var saved = Assert.Single(_f.Expenses());
        Assert.Equal("created", Str(row, "outcome"));
        Assert.Equal(saved.Id, row.GetProperty("expenseInvoiceId").GetInt32());
        Assert.Equal(45.13m, saved.Amount);

        // Repeating the request never inserts again.
        var repeated = Ok(Request(proposed));
        Assert.Equal("registered", Str(repeated, "state"));
        Assert.Equal(saved.Id, repeated.GetProperty("rows")[0].GetProperty("expenseInvoiceId").GetInt32());
        Assert.Single(_f.Expenses());
    }

    [Theory]
    [InlineData("a.csv", true)]
    [InlineData("a.csv", false)]
    [InlineData("a.xlsx", true)]
    [InlineData("a.xlsx", false)]
    public void Statement_flow_by_path_and_by_base64_takes_exact_amounts_from_the_file(string fileName, bool byPath)
    {
        var data = new[]
        {
            ("02/12/2026", "Suministro Nimbo", "-45.13", "EUR"),
            ("03/12/2026", "Fibra Cirro", fileName.EndsWith(".xlsx") ? "-0.29999999999999999" : "-0.30", "EUR")
        };
        var content = fileName.EndsWith(".csv") ? ExpenseFixture.Csv(data) : ExpenseFixture.Xlsx(data);
        var path = Path.Combine(_f.Dir, fileName);
        File.WriteAllBytes(path, content);
        var rows = Rows(Fingerprints(Preview(content, fileName)).ToArray());
        var before = DbHash();

        var text = byPath
            ? _tools.ProposeStatementExpenses(_f.PropertyId, rows, filePath: path)
            : Statement(content, rows, fileName);
        var proposed = Ok(text);

        Assert.DoesNotContain(_f.Dir, text);
        Assert.Equal("statement", Str(proposed, "source"));
        Assert.Equal(45.43m, proposed.GetProperty("total").GetDecimal());
        Assert.Equal(new[] { 45.13m, 0.30m },
            proposed.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("amount").GetDecimal()));
        Assert.Equal("45.13", proposed.GetProperty("rows")[0].GetProperty("amount").GetRawText());
        Assert.Equal(before, DbHash());

        Ok(Request(proposed));
        _f.Coordinator.Accept(Str(proposed, "proposalId"));

        var done = Ok(Status(proposed));
        Assert.Equal("registered", Str(done, "state"));
        Assert.Equal(_f.Expenses().Select(e => e.Id),
            done.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("expenseInvoiceId").GetInt32()));
        Assert.Equal(new[] { 45.13m, 0.30m }, _f.Expenses().Select(e => e.Amount));
    }

    [Fact]
    public void Decimal_sum_survives_the_json_round_trip_exactly()
    {
        var proposed = Ok(Single(0.1m + 0.2m));

        Assert.Equal(0.3m, proposed.GetProperty("total").GetDecimal());
        Assert.Equal(0.3m, proposed.GetProperty("rows")[0].GetProperty("amount").GetDecimal());
        Assert.DoesNotContain("0.30000000000000004", proposed.GetRawText());

        Ok(Request(proposed));
        _f.Coordinator.Accept(Str(proposed, "proposalId"));
        Assert.Equal(0.3m, Assert.Single(_f.Expenses()).Amount);
    }

    // ---- Error codes: nothing is written ----

    [Fact]
    public void Without_coordinator_every_tool_answers_write_unavailable()
    {
        var before = DbHash();
        var tools = new ExpenseRegistrationMcpTools();

        Error(tools.ProposeSingleExpense(_f.PropertyId, _f.PowerId, 2026, 12, "Cargo Lira", 1.01m), "write_unavailable");
        Error(tools.ProposeStatementExpenses(_f.PropertyId, Rows("x"), fileContentBase64: "eA==", fileName: "a.csv"), "write_unavailable");
        Error(tools.ProposeStatementExpenses(_f.PropertyId, "", filePath: "/no/existe/a.csv"), "write_unavailable");
        Error(tools.RequestExpenseRegistration("x", "y", true), "write_unavailable");
        Error(tools.GetExpenseRegistrationStatus("x"), "write_unavailable");

        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void Disabled_permission_refuses_proposals_and_requests()
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var rows = Rows(Fingerprints(Preview(content)).ToArray());
        var proposed = Ok(Single());
        var before = DbHash();
        _f.WriteEnabled = false;

        Error(Single(2.02m, "Cargo Vega"), "write_disabled");
        Error(Statement(content, rows), "write_disabled");
        Error(Request(proposed), "write_disabled");

        Assert.Equal("proposed", Str(Ok(Status(proposed)), "state"));
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void Disabling_the_permission_after_the_request_writes_nothing()
    {
        var proposed = Ok(Single());
        Ok(Request(proposed));
        var before = DbHash();
        _f.WriteEnabled = false;

        _f.Coordinator.Accept(Str(proposed, "proposalId"));

        var done = Ok(Status(proposed));
        Assert.Equal("conflict", Str(done, "state"));
        Assert.Equal("write_disabled", Str(done, "reasonCode"));
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void Confirmation_is_required_when_userConfirmed_is_absent_or_false()
    {
        var proposed = Ok(Single());
        var before = DbHash();

        Error(_tools.RequestExpenseRegistration(Str(proposed, "proposalId"), Str(proposed, "digest")), "confirmation_required");
        Error(Request(proposed, userConfirmed: false), "confirmation_required");

        Assert.Equal("proposed", Str(Ok(Status(proposed)), "state"));
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void A_second_request_while_one_awaits_gives_confirmation_in_progress()
    {
        var first = Ok(Single());
        var second = Ok(Single(2.02m, "Cargo Vega"));
        var before = DbHash();
        Ok(Request(first));

        var error = Error(Request(second), "confirmation_in_progress");

        Assert.Equal("proposed", Str(error.GetProperty("proposal"), "state"));
        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData("no-existe")]
    [InlineData("")]
    [InlineData("   ")]
    public void Unknown_or_empty_identifier_gives_proposal_not_found(string id)
    {
        var before = DbHash();

        Error(_tools.RequestExpenseRegistration(id, "", true), "proposal_not_found");
        Error(_tools.GetExpenseRegistrationStatus(id), "proposal_not_found");

        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData("")]
    [InlineData("0000")]
    [InlineData("upper")]
    public void Wrong_digest_gives_digest_mismatch(string digest)
    {
        var proposed = Ok(Single());
        var before = DbHash();
        var sent = digest == "upper" ? Str(proposed, "digest").ToUpperInvariant() : digest;

        Error(_tools.RequestExpenseRegistration(Str(proposed, "proposalId"), sent, true), "digest_mismatch");

        Assert.Equal("proposed", Str(Ok(Status(proposed)), "state"));
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void An_expired_proposal_gives_proposal_expired_and_is_never_saved()
    {
        var proposed = Ok(Single());
        var before = DbHash();
        _f.Now = _f.Now.AddMinutes(15);

        Error(Request(proposed), "proposal_expired");
        _f.Coordinator.Accept(Str(proposed, "proposalId"));

        Assert.Equal("expired", Str(Ok(Status(proposed)), "state"));
        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.01")]
    [InlineData("45.135")]
    public void Invalid_single_amount_gives_invalid_rows(string amount)
    {
        var before = DbHash();

        var error = Error(Single(decimal.Parse(amount, CultureInfo.InvariantCulture)), "invalid_rows");

        Assert.Equal("invalid_amount", Str(error.GetProperty("rowIssues")[0], "code"));
        Assert.Equal(JsonValueKind.Null, error.GetProperty("proposal").ValueKind);
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void A_probable_duplicate_needs_acceptDuplicate()
    {
        _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.13m, 2026, 12);
        var content = Utf8(Header, "02/12/2026;Suministro Nimbo;-45,13;EUR");
        var rows = Rows(Fingerprints(Preview(content)).ToArray());
        var before = DbHash();

        Error(Single(), "duplicate_not_accepted");
        Error(Statement(content, rows), "duplicate_not_accepted");
        var accepted = Ok(Single(acceptDuplicate: true));

        Assert.NotEqual(0, accepted.GetProperty("rows")[0].GetProperty("duplicates").GetArrayLength());
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void A_new_duplicate_after_accepting_another_one_ends_in_conflict()
    {
        _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.13m, 2026, 12);
        var proposed = Ok(Single(acceptDuplicate: true));
        Ok(Request(proposed));
        _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.13m, 2026, 12);
        var before = DbHash();

        _f.Coordinator.Accept(Str(proposed, "proposalId"));

        var done = Ok(Status(proposed));
        Assert.Equal("conflict", Str(done, "state"));
        Assert.Equal("conflict", Str(done.GetProperty("rows")[0], "outcome"));
        Assert.Equal("new_duplicate", Str(done.GetProperty("rows")[0], "reasonCode"));
        Assert.Equal(before, DbHash());
    }

    // ---- Statement input ----

    [Theory]
    [InlineData("amount")]
    [InlineData("Amount")]
    [InlineData("AMOUNT")]
    [InlineData("aMoUnT")]
    [InlineData("\\u0061mount")]
    public void An_amount_sent_by_the_client_is_refused_with_any_casing(string property)
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var fingerprint = Fingerprints(Preview(content)).Single();
        var before = DbHash();
        var rows = $$"""[{"rowFingerprint":"{{fingerprint}}","categoryId":{{_f.PowerId}},"year":2026,"month":12,"{{property}}":999.99}]""";

        var error = Error(Statement(content, rows), "invalid_rows");

        Assert.Contains("amount", Str(error, "message"));
        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no es json")]
    [InlineData("{}")]
    [InlineData("\"texto\"")]
    [InlineData("null")]
    [InlineData("12")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("[1]")]
    [InlineData("[[]]")]
    [InlineData("[{}]")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":{C},"year":2026,"month":12},null]""")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":{C},"year":2026,"month":12,"propertyId":1}]""")]
    [InlineData("""[{"RowFingerprint":"{F}","CategoryId":{C},"Year":2026,"Month":12}]""")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":"{C}","year":2026,"month":12}]""")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":{C},"year":"2026","month":12}]""")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":{C},"year":2026,"month":12.5}]""")]
    [InlineData("""[{"rowFingerprint":5,"categoryId":{C},"year":2026,"month":12}]""")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":{C},"year":2026,"month":12,"acceptDuplicate":"yes"}]""")]
    [InlineData("""[{"rowFingerprint":"no-existe","categoryId":{C},"year":2026,"month":12}]""")]
    [InlineData("""[{"rowFingerprint":"{F}","categoryId":{C},"year":2026,"month":12},{"rowFingerprint":"{F}","categoryId":{C},"year":2026,"month":12}]""")]
    public void Bad_rowsJson_gives_invalid_rows(string? rowsJson)
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var fingerprint = Fingerprints(Preview(content)).Single();
        var before = DbHash();

        var text = Statement(content, rowsJson?.Replace("{F}", fingerprint).Replace("{C}", _f.PowerId.ToString())!);

        var error = Error(text, "invalid_rows");
        Assert.DoesNotContain("Exception", text);
        Assert.DoesNotContain("BytePosition", Str(error, "message"));
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void Sheet_name_works_as_in_the_preview()
    {
        var content = TwoSheets();
        var fingerprint = Fingerprints(Preview(content, "a.xlsx", sheetName: "Segunda")).Single();
        var before = DbHash();

        var proposed = Ok(Statement(content, Rows(fingerprint), "a.xlsx", sheetName: "Segunda"));

        Assert.Equal(2.02m, proposed.GetProperty("total").GetDecimal());
        Error(Statement(content, Rows(fingerprint), "a.xlsx", sheetName: "Primera"), "invalid_rows");
        Error(Statement(content, Rows(fingerprint), "a.xlsx", sheetName: "No existe"), "invalid_rows");
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void Header_row_and_mapping_work_as_in_the_preview()
    {
        var content = Utf8("Banco Ficticio;;;", "C1;C2;C3;C4", "02/12/2026;Cargo Lira;-1,01;EUR");
        const string mapping =
            """{"operationDateColumnIndex":0,"conceptColumnIndex":1,"amountColumnIndex":2,"currencyColumnIndex":3}""";
        var preview = Preview(content, headerRowIndex: 2, mapping: mapping);
        var fingerprint = Fingerprints(preview).Single();

        var proposed = Ok(Statement(content, Rows(fingerprint), headerRowIndex: 2, mapping: mapping));
        // The mapping returned by the preview can be sent back as it is.
        var applied = Json(preview).GetProperty("appliedMapping").GetRawText();
        var again = Ok(Statement(content, Rows(fingerprint), headerRowIndex: 2, mapping: applied));

        Assert.Equal(1.01m, proposed.GetProperty("total").GetDecimal());
        Assert.Equal(1.01m, again.GetProperty("total").GetDecimal());
        Error(Statement(content, Rows(fingerprint), headerRowIndex: 2), "invalid_rows");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"operationDateColumnIndex":0,"conceptColumnIndex":1,"amountColumnIndex":99}""")]
    [InlineData("""{"operationDateColumnIndex":0,"conceptColumnIndex":1,"amountColumnIndex":-1}""")]
    [InlineData("""{"operationDateColumnIndex":0,"conceptColumnIndex":1,"amountColumnIndex":1}""")]
    public void A_mapping_without_a_usable_amount_gives_invalid_rows(string mapping)
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var fingerprint = Fingerprints(Preview(content)).Single();
        var before = DbHash();

        Error(Statement(content, Rows(fingerprint), mapping: mapping), "invalid_rows");

        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData("{no")]
    [InlineData("[1]")]
    [InlineData("""{"amountColumnIndex":"dos"}""")]
    public void An_unreadable_mapping_is_refused_without_exception_text(string mapping)
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var before = DbHash();

        var text = Statement(content, Rows("x"), mapping: mapping);

        var json = Json(text);
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal(before, DbHash());
        // Task criterion: no answer contains exception text.
        Assert.DoesNotContain("BytePositionInLine", Str(json, "message"));
        Assert.DoesNotContain("System.", Str(json, "message"));
    }

    // ---- MappingOverride against section 4 of the specification ----

    [Fact]
    public void Mapping_without_the_currency_column_must_not_register_a_USD_row_as_EUR()
    {
        var content = Utf8(Header, "02/12/2026;Servicio Nube;-45,00;USD");

        AssertMappingRejected(content, Mapping(amount: 2));
    }

    [Fact]
    public void Inverting_the_sign_must_not_register_an_income_as_an_expense()
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-45,13;EUR", "05/12/2026;Ingreso Nimbo;310,00;EUR");
        const string mapping =
            """{"operationDateColumnIndex":0,"conceptColumnIndex":1,"amountColumnIndex":2,"currencyColumnIndex":3,"debitIsNegative":false}""";
        var income = Fingerprints(Preview(content, mapping: mapping))[1];

        var text = Statement(content, Rows(income), mapping: mapping);

        Error(text, "invalid_rows");
    }

    [Theory]
    [InlineData("1500,00", true)]
    [InlineData("1500,00", false)]
    [InlineData("-20,00", true)]
    public void Pointing_the_amount_at_the_balance_column_is_rejected(string balance, bool debitIsNegative)
    {
        var content = Utf8(Header + ";Saldo", $"02/12/2026;Cargo Lira;-45,13;EUR;{balance}");

        AssertMappingRejected(content, Mapping(amount: 4, currency: 3, debitIsNegative: debitIsNegative));
    }

    // ---- A mapping may complete the headers, not contradict them ----

    private const string SplitHeader = "Fecha;Concepto;Cargo;Abono;Divisa";

    private static string Mapping(int? amount = null, int? debit = null, int? credit = null, int? currency = null,
        bool? debitIsNegative = null)
    {
        var map = new Dictionary<string, object> { ["operationDateColumnIndex"] = 0, ["conceptColumnIndex"] = 1 };
        if (amount != null) map["amountColumnIndex"] = amount;
        if (debit != null) map["debitColumnIndex"] = debit;
        if (credit != null) map["creditColumnIndex"] = credit;
        if (currency != null) map["currencyColumnIndex"] = currency;
        if (debitIsNegative != null) map["debitIsNegative"] = debitIsNegative;
        return JsonSerializer.Serialize(map);
    }

    /// <summary>The preview still accepts the mapping; only the proposal refuses it.</summary>
    private void AssertMappingRejected(byte[] content, string mapping)
    {
        var fingerprint = Fingerprints(Preview(content, mapping: mapping)).Single();
        var before = DbHash();

        var error = Error(Statement(content, Rows(fingerprint), mapping: mapping), "invalid_rows");

        Assert.Equal(JsonValueKind.Null, error.GetProperty("proposal").ValueKind);
        Assert.Equal(before, DbHash());
    }

    private void SaveProfile(string[] headers, BankColumnMapping mapping) =>
        BankColumnMappingStore.SaveMapping("Perfil Ficticio", headers, mapping, _f.MappingsPath);

    [Theory]
    [InlineData(4, 3, true)] // balance as the amount
    [InlineData(2, null, true)] // currency omitted
    [InlineData(2, 3, false)] // inverted sign
    public void A_saved_mapping_that_contradicts_the_detection_is_rejected(int amount, int? currency, bool debitIsNegative)
    {
        SaveProfile(new[] { "Fecha", "Concepto", "Importe", "Divisa", "Saldo" }, new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            AmountColumnIndex = amount,
            CurrencyColumnIndex = currency,
            DebitIsNegative = debitIsNegative
        });
        var content = Utf8(Header + ";Saldo", "02/12/2026;Cargo Lira;-45,13;EUR;1500,00");
        var preview = Preview(content);
        Assert.NotEqual(JsonValueKind.Null, Json(preview).GetProperty("matchedSavedMappingId").ValueKind);
        var fingerprint = Fingerprints(preview).Single();
        var before = DbHash();

        Error(Statement(content, Rows(fingerprint)), "invalid_rows");

        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void A_saved_mapping_equal_to_the_detection_works()
    {
        SaveProfile(new[] { "Fecha", "Concepto", "Importe", "Divisa" }, new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            AmountColumnIndex = 2,
            CurrencyColumnIndex = 3
        });
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-45,13;EUR");
        var preview = Preview(content);
        Assert.NotEqual(JsonValueKind.Null, Json(preview).GetProperty("matchedSavedMappingId").ValueKind);

        var proposed = Ok(Statement(content, Rows(Fingerprints(preview).Single())));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("detected")]
    [InlineData("charge-as-amount")]
    public void Separate_charge_and_credit_columns_register_the_charge(string kind)
    {
        var content = Utf8(SplitHeader, "02/12/2026;Cargo Lira;45,13;;EUR");
        var mapping = kind switch
        {
            "detected" => Mapping(debit: 2, credit: 3, currency: 4, debitIsNegative: false),
            "charge-as-amount" => Mapping(amount: 2, currency: 4, debitIsNegative: false),
            _ => null
        };
        var fingerprint = Fingerprints(Preview(content, mapping: mapping)).Single();

        var proposed = Ok(Statement(content, Rows(fingerprint), mapping: mapping));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(3, null)]
    public void The_credit_column_used_as_the_charge_is_rejected(int? amount, int? debit)
    {
        var content = Utf8(SplitHeader, "05/12/2026;Ingreso Nimbo;;310,07;EUR");

        AssertMappingRejected(content, Mapping(amount: amount, debit: debit, currency: 4, debitIsNegative: false));
    }

    [Fact]
    public void The_signed_amount_column_used_as_the_charge_is_rejected()
    {
        var content = Utf8(Header, "05/12/2026;Ingreso Nimbo;310,07;EUR");

        AssertMappingRejected(content, Mapping(debit: 2, currency: 3));
    }

    [Theory]
    [InlineData(Header)]
    [InlineData("C1;C2;C3;C4")]
    public void A_valid_mapping_over_known_or_unknown_headers_works(string header)
    {
        var content = Utf8(header, "02/12/2026;Cargo Lira;-45,13;EUR");
        var mapping = Mapping(amount: 2, currency: 3, debitIsNegative: true);
        var fingerprint = Fingerprints(Preview(content, mapping: mapping)).Single();

        var proposed = Ok(Statement(content, Rows(fingerprint), mapping: mapping));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData(Header, 2, null, 3, null)]
    [InlineData(Header, 2, null, null, null)]
    [InlineData(Header, 2, null, 3, false)]
    [InlineData(Header, null, 2, 3, null)]
    [InlineData(Header + ";Saldo", 4, null, 3, true)]
    [InlineData(SplitHeader, null, 3, 4, false)]
    public void The_preview_tool_does_not_apply_the_proposal_mapping_rules(
        string header, int? amount, int? debit, int? currency, bool? debitIsNegative)
    {
        var content = Utf8(header, "02/12/2026;Cargo Lira;-45,13;12,07;EUR;1500,00");
        var mapping = Mapping(amount: amount, debit: debit, currency: currency, debitIsNegative: debitIsNegative);
        using var db = _f.Open();
        var core = BankImportPreviewService.PreviewFromDb(db, "a.csv", content, new BankImportPreviewOptions
        {
            PropertyId = _f.PropertyId,
            MappingOverride = JsonSerializer.Deserialize<BankColumnMapping>(
                mapping, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        }, _f.MappingsPath);

        var json = Json(Preview(content, mapping: mapping));

        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal(core.Rows.Select(r => (r.RowFingerprint, r.SignedAmount, r.Currency)),
            json.GetProperty("rows").EnumerateArray().Select(r => (Str(r, "rowFingerprint"),
                r.GetProperty("signedAmount").ValueKind == JsonValueKind.Null ? (decimal?)null : r.GetProperty("signedAmount").GetDecimal(),
                Str(r, "currency"))));
    }

    [Fact]
    public void The_message_of_an_unreadable_mapping_is_fixed()
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");

        var messages = new[] { "{no", "[1]", """{"amountColumnIndex":"dos"}""" }
            .Select(m => Str(Json(Statement(content, Rows("x"), mapping: m)), "message"))
            .ToList();

        Assert.Single(messages.Distinct());
    }

    // ---- Section 4: rows that stay rejected whatever the client says about the columns ----

    /// <summary>The preview returns the last row, but proposing it is refused and nothing is written.</summary>
    private void AssertLastRowRefused(byte[] content, string? mapping, int? headerRowIndex, string? rowCode)
    {
        var fingerprint = Fingerprints(Preview(content, headerRowIndex: headerRowIndex, mapping: mapping)).Last();
        var before = DbHash();

        // The client writes its own concept, which says nothing about the kind of movement.
        var rows = JsonSerializer.Serialize(new[]
        {
            new { rowFingerprint = fingerprint, categoryId = _f.PowerId, year = 2026, month = 12, concept = "Suministro Nimbo" }
        });
        var error = Error(Statement(content, rows, headerRowIndex: headerRowIndex, mapping: mapping), "invalid_rows");

        Assert.Equal(JsonValueKind.Null, error.GetProperty("proposal").ValueKind);
        if (rowCode != null)
            Assert.Equal(rowCode, Str(Assert.Single(error.GetProperty("rowIssues").EnumerateArray()), "code"));
        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData("-45,07;USD")]
    [InlineData("-45,07 USD;")]
    [InlineData("-45,07;$")]
    public void A_header_row_moved_to_the_data_cannot_hide_another_currency(string amountAndCurrency)
    {
        var content = Utf8(Header, "01/12/2026;Cargo Lira;-1,01;EUR", $"02/12/2026;Servicio Nube;{amountAndCurrency}");

        AssertLastRowRefused(content, Mapping(amount: 2), headerRowIndex: 2, "other_currency");
    }

    [Fact]
    public void A_header_row_moved_to_the_data_cannot_turn_an_income_into_a_charge_with_a_debit_column()
    {
        var content = Utf8(Header, "01/12/2026;Cargo Lira;-1,01;EUR", "05/12/2026;Ingreso Nimbo;310,07;EUR");

        AssertLastRowRefused(content, Mapping(debit: 2, currency: 3), headerRowIndex: 2, rowCode: null);
    }

    [Theory]
    [InlineData("Traspaso interno", "internal_transfer")]
    [InlineData("TRASPASO INTERNO", "internal_transfer")]
    [InlineData("Devolucion recibo", "refund")]
    [InlineData("Devolución recibo", "refund")]
    public void A_mapping_without_text_columns_cannot_hide_a_transfer_or_a_refund(string fileConcept, string code)
    {
        var content = Utf8(Header, $"02/12/2026;{fileConcept};-45,13;EUR");
        const string mapping = """{"operationDateColumnIndex":0,"amountColumnIndex":2,"currencyColumnIndex":3}""";

        AssertLastRowRefused(content, mapping, headerRowIndex: null, code);
    }

    [Theory]
    [InlineData("310,07")]
    [InlineData("-45,13")]
    public void An_unrecognised_signed_column_cannot_be_used_as_the_debit_column(string amount)
    {
        var content = Utf8("Fecha;Concepto;Columna X;Divisa", $"05/12/2026;Movimiento Lira;{amount};EUR");

        AssertLastRowRefused(content, Mapping(debit: 2, currency: 3), headerRowIndex: null, rowCode: null);
    }

    [Fact]
    public void An_unrecognised_column_cannot_read_an_income_as_a_charge_by_inverting_the_sign()
    {
        var content = Utf8("Fecha;Concepto;Columna X;Divisa", "05/12/2026;Movimiento Lira;310,07;EUR");

        AssertLastRowRefused(content, Mapping(amount: 2, currency: 3, debitIsNegative: false), headerRowIndex: null,
            rowCode: null);
    }

    // ---- Section 4: cells that the automatic mapping does not use ----

    /// <summary>The automatic mapping of the preview reads some columns, and none of them is the given one.</summary>
    private void AssertColumnNotMapped(byte[] content, int columnIndex)
    {
        var mapped = Json(Preview(content)).GetProperty("appliedMapping").EnumerateObject()
            .Where(p => p.Name.EndsWith("ColumnIndex", StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.Number)
            .Select(p => p.Value.GetInt32())
            .ToList();

        Assert.NotEmpty(mapped);
        Assert.DoesNotContain(columnIndex, mapped);
    }

    [Theory]
    [InlineData(Header + ";Columna X", "Traspaso interno", "internal_transfer")]
    [InlineData(Header + ";Columna X", "Devolución recibo", "refund")]
    [InlineData(Header + ";Columna X", "USD", "other_currency")]
    [InlineData(Header + ";Columna X", "12,07 £", "other_currency")]
    [InlineData(Header, "Traspaso interno", "internal_transfer")] // a cell beyond the last header
    public void An_unmapped_cell_that_reveals_the_movement_refuses_the_row(string header, string cell, string code)
    {
        var content = Utf8(header, $"02/12/2026;Cargo Lira;-45,13;EUR;{cell}");
        AssertColumnNotMapped(content, 4);

        AssertLastRowRefused(content, mapping: null, headerRowIndex: null, code);
    }

    [Fact]
    public void A_EUR_charge_showing_its_original_amount_is_refused_as_a_row_and_proposed_as_a_single_expense()
    {
        var content = Utf8(Header + ";Columna X", "02/12/2026;Servicio Nube;-45,13;EUR;-49,07 USD");
        AssertColumnNotMapped(content, 4);

        AssertLastRowRefused(content, mapping: null, headerRowIndex: null, "other_currency");

        var before = DbHash();
        var proposed = Ok(Single(45.13m, "Servicio Nube"));
        Assert.Equal("single", Str(proposed, "source"));
        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
        Assert.Equal(before, DbHash());
    }

    // ---- Section 4: ordinary charges are not refused ----

    [Theory]
    [InlineData(Header, "02/12/2026;Cargo Lira;-45,13;EUR")]
    [InlineData(Header, "02/12/2026;Cargo Lira;-45,13 €;EUR")]
    [InlineData(Header, "02/12/2026;Cargo Lira;-45,13€;€")]
    [InlineData(Header, "02/12/2026;Cargo Lira;-45,13 EUR;")]
    [InlineData("Fecha;Concepto;Importe", "02/12/2026;Cargo Lira;-45,13 €")]
    [InlineData(Header, "02/12/2026;Curso USD avanzado;-45,13;EUR")]
    [InlineData(Header + ";Observaciones", "02/12/2026;Cargo Lira;-45,13;EUR;Curso USD avanzado")]
    [InlineData(Header + ";Saldo;Divisa", "02/12/2026;Cargo Lira;-45,13;EUR;1500,09 €;EUR")]
    public void An_ordinary_charge_in_euros_is_proposed(string header, string line)
    {
        var content = Utf8(header, line);
        var rows = Rows(Fingerprints(Preview(content)).Single());
        var before = DbHash();

        var proposed = Ok(Statement(content, rows));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void An_ordinary_xlsx_statement_is_proposed()
    {
        var content = ExpenseFixture.Xlsx(
            ("02/12/2026", "Curso USD avanzado", "-45.13", "EUR"),
            ("03/12/2026", "Fibra Cirro", "-0.07", "€"));
        var rows = Rows(Fingerprints(Preview(content, "a.xlsx")).ToArray());

        var proposed = Ok(Statement(content, rows, "a.xlsx"));

        Assert.Equal(45.20m, proposed.GetProperty("total").GetDecimal());
    }

    // ---- Section 4: longer balance and credit headers ----

    [Theory]
    [InlineData("Saldo contable")]
    [InlineData("SALDO CONTABLE")]
    [InlineData("Saldo disponible")] // already a recognised balance header
    [InlineData("Saldo al final del día")]
    [InlineData("Accounting balance")]
    [InlineData("Abono en cuenta")]
    [InlineData("Abonos del periodo")]
    [InlineData("Total abonos")]
    [InlineData("Credit amount")]
    public void A_longer_balance_or_credit_header_cannot_be_used_as_the_amount(string columnHeader)
    {
        // A negative value reads as a charge, so only the header tells that it is not one.
        var content = Utf8($"{Header};{columnHeader}", "02/12/2026;Cargo Lira;-45,13;EUR;-1500,07");

        AssertMappingRejected(content, Mapping(amount: 4, currency: 3, debitIsNegative: true));
    }

    [Theory]
    [InlineData("Saldo contable")]
    [InlineData("Saldo disponible")]
    [InlineData("Abono en cuenta")]
    [InlineData("Total abonos")]
    public void A_longer_balance_or_credit_header_cannot_be_used_as_the_debit(string columnHeader)
    {
        var content = Utf8($"Fecha;Concepto;{columnHeader};Divisa", "02/12/2026;Cargo Lira;1500,07;EUR");

        AssertMappingRejected(content, Mapping(debit: 2, currency: 3, debitIsNegative: false));
    }

    [Theory]
    [InlineData("Importe", "-45,13", false)]
    [InlineData("Importe operación", "-45,13", false)]
    [InlineData("Cargo", "45,13", true)]
    public void A_legitimate_charge_column_next_to_a_Saldo_contable_column_can_still_be_mapped(
        string columnHeader, string amount, bool asDebit)
    {
        var content = Utf8($"Fecha;Concepto;{columnHeader};Divisa;Saldo contable",
            $"02/12/2026;Cargo Lira;{amount};EUR;1500,07");
        var mapping = asDebit
            ? Mapping(debit: 2, currency: 3, debitIsNegative: false)
            : Mapping(amount: 2, currency: 3, debitIsNegative: true);
        var fingerprint = Fingerprints(Preview(content, mapping: mapping)).Single();

        var proposed = Ok(Statement(content, Rows(fingerprint), mapping: mapping));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    /// <summary>Fixes what the preview says today about such a file: the stricter check belongs to the proposal.</summary>
    [Fact]
    public void The_preview_of_a_file_with_a_Saldo_contable_column_does_not_change()
    {
        var content = Utf8(Header + ";Saldo contable", "02/12/2026;Cargo Lira;-45,13;EUR;-1500,07");

        var preview = _f.Preview("a.csv", content);

        Assert.Equal(
            new[]
            {
                BankColumnRole.OperationDate, BankColumnRole.Concept, BankColumnRole.Amount, BankColumnRole.Currency,
                BankColumnRole.Unknown
            },
            preview.DetectedColumns.Select(c => c.SuggestedRole));
        Assert.Equal("saldo contable", preview.DetectedColumns[4].NormalizedHeader);
        Assert.Null(preview.AppliedMapping!.BalanceColumnIndex);
        var row = Assert.Single(preview.Rows);
        Assert.Equal(BankMovementClassification.CandidateExpense, row.Classification);
        Assert.Equal(-45.13m, row.SignedAmount);
    }

    // ---- Section 4: other ways to write a transfer, a refund or a currency ----

    [Theory]
    [InlineData("Transferencia  entre cuentas", "internal_transfer")]
    [InlineData("TRANSFERENCIA   ENTRE   CUENTAS", "internal_transfer")]
    [InlineData("Transferencias entre cuentas", "internal_transfer")]
    [InlineData("Traspasos", "internal_transfer")]
    [InlineData("TRÁSPASOS internos", "internal_transfer")]
    [InlineData("Cuentas propias", "internal_transfer")]
    [InlineData("Internal transfers", "internal_transfer")]
    [InlineData("Own account  transfers", "internal_transfer")]
    [InlineData("Transfers between accounts", "internal_transfer")]
    [InlineData("Devoluciones", "refund")]
    [InlineData("DEVOLUCIONES recibos", "refund")]
    [InlineData("Reembolsos", "refund")]
    [InlineData("Retrocesiones", "refund")]
    [InlineData("Anulaciónes", "refund")]
    [InlineData("Abonos recibos", "refund")]
    [InlineData("Refunds", "refund")]
    [InlineData("REVERSALS", "refund")]
    [InlineData("Chargebacks", "refund")]
    public void A_keyword_with_repeated_spaces_plural_case_or_accents_refuses_the_row(string text, string code)
    {
        var content = Utf8(Header, $"02/12/2026;{text};-45,13;EUR");

        AssertLastRowRefused(content, mapping: null, headerRowIndex: null, code);
    }

    [Theory]
    [InlineData("49,07 dólares")]
    [InlineData("49,07 DOLARES")]
    [InlineData("1,00 dólar")]
    [InlineData("-49,07 dollars")]
    [InlineData("1.00 dollar")]
    [InlineData("49,07 US $")]
    [InlineData("US $ 49,07")]
    [InlineData("49,07 libras")]
    [InlineData("1,00 libra")]
    [InlineData("49,07 libras esterlinas")]
    [InlineData("49.07 pounds")]
    [InlineData("1.00 pound")]
    [InlineData("49,07 francos suizos")]
    [InlineData("1,00 franco suizo")]
    [InlineData("49.07 Swiss francs")]
    [InlineData("4907 yenes")]
    [InlineData("1 yen")]
    [InlineData("49,07 pesos")]
    [InlineData("49,07 coronas")]
    [InlineData("Dólares")]
    public void A_currency_written_with_words_or_a_separated_symbol_refuses_the_row(string cell)
    {
        var content = Utf8(Header + ";Columna X", $"02/12/2026;Cargo Lira;-45,13;EUR;{cell}");
        AssertColumnNotMapped(content, 4);

        AssertLastRowRefused(content, mapping: null, headerRowIndex: null, "other_currency");
    }

    [Theory]
    [InlineData("49,07 dólares")]
    [InlineData("49,07 US $")]
    public void A_concept_that_is_only_an_amount_in_another_currency_refuses_the_row(string concept)
    {
        var content = Utf8(Header, $"02/12/2026;{concept};-45,13;EUR");

        AssertLastRowRefused(content, mapping: null, headerRowIndex: null, "other_currency");
    }

    [Theory]
    [InlineData("49,07 euros")]
    [InlineData("49,07 Euros")]
    [InlineData("1,00 euro")]
    [InlineData("49,07 EUR")]
    [InlineData("49,07 €")]
    [InlineData("Ferretería Libra")]
    [InlineData("Calle Corona 12")]
    [InlineData("Trasteros del Norte")]
    [InlineData("Papelería El Dólar 3")]
    [InlineData("Reparación 2 francos del portal")]
    [InlineData("Cambio de 3 libras de yeso")]
    [InlineData("Bar Los Pesos")]
    [InlineData("Transferencia a Fontanería Lira")]
    [InlineData("Devolved Cirro SL")]
    [InlineData("Roble")]
    [InlineData("Robles")]
    [InlineData("Robles 12")]
    public void A_text_that_only_looks_like_a_currency_or_a_keyword_is_proposed(string text)
    {
        foreach (var content in new[]
        {
            Utf8(Header, $"02/12/2026;{text};-45,13;EUR"),
            Utf8(Header + ";Columna X", $"02/12/2026;Cargo Lira;-45,13;EUR;{text}")
        })
        {
            var proposed = Ok(Statement(content, Rows(Fingerprints(Preview(content)).Single())));

            Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
        }
    }

    // ---- Section 4: punctuation in headers, more currencies and near misses ----

    [Theory]
    [InlineData("Saldo(EUR)")]
    [InlineData("Saldo (EUR)")]
    [InlineData("Saldo_contable")]
    [InlineData("Saldo/Disponible")]
    [InlineData("Balance(EUR)")]
    [InlineData("Abono(EUR)")]
    [InlineData("Abonos.periodo")]
    [InlineData("Crédito (EUR)")]
    public void A_balance_or_credit_header_with_punctuation_cannot_be_used_as_the_amount(string columnHeader)
    {
        var content = Utf8($"{Header};{columnHeader}", "02/12/2026;Cargo Lira;-45,13;EUR;-1500,07");

        AssertMappingRejected(content, Mapping(amount: 4, currency: 3, debitIsNegative: true));
    }

    [Theory]
    [InlineData("Tarjeta de crédito")]
    [InlineData("Tarjeta crédito")]
    [InlineData("Importe tarjeta de crédito")]
    [InlineData("Importe (tarjetas de crédito)")]
    [InlineData("Credit card")]
    [InlineData("Credit cards amount")]
    public void An_unrecognised_credit_card_header_can_still_be_mapped_as_the_amount(string columnHeader)
    {
        var content = Utf8($"Fecha;Concepto;{columnHeader};Divisa", "02/12/2026;Cargo Lira;-45,13;EUR");
        var mapping = Mapping(amount: 2, currency: 3, debitIsNegative: true);

        var proposed = Ok(Statement(content, Rows(Fingerprints(Preview(content, mapping: mapping)).Single()),
            mapping: mapping));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData("Corona 49,07")]
    [InlineData("49,07 pesos mexicanos")]
    [InlineData("A $ 49,07")]
    public void Another_currency_before_or_after_the_amount_refuses_the_row(string cell)
    {
        var content = Utf8(Header + ";Columna X", $"02/12/2026;Cargo Lira;-45,13;EUR;{cell}");
        AssertColumnNotMapped(content, 4);

        AssertLastRowRefused(content, mapping: null, headerRowIndex: null, "other_currency");
    }

    [Theory]
    [InlineData("Corona 12")]
    [InlineData("02/12/2026 libra")]
    [InlineData("02.12.2026 libra")]
    [InlineData("02-12-2026 corona")]
    [InlineData("Corona 02.12.2026")]
    [InlineData("Libra 02/12/2026")]
    [InlineData("4907")]
    [InlineData("-45,13")]
    [InlineData("12/2026 #07 (+3)")]
    public void A_concept_with_a_number_a_date_or_only_signs_is_not_another_currency(string concept)
    {
        var content = Utf8(Header, $"02/12/2026;{concept};-45,13;EUR");

        var proposed = Ok(Statement(content, Rows(Fingerprints(Preview(content)).Single())));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData("Traspasosur SL")]
    [InlineData("Refundsa")]
    [InlineData("Reembolsosa")]
    [InlineData("Devolucionesur")]
    [InlineData("Reversalsoft")]
    [InlineData("Cuentas propiasa")]
    public void A_word_that_only_starts_like_a_plural_keyword_is_proposed(string concept)
    {
        var content = Utf8(Header, $"02/12/2026;{concept};-45,13;EUR");

        var proposed = Ok(Statement(content, Rows(Fingerprints(Preview(content)).Single())));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData("Traspasos", BankMovementClassification.InternalTransfer)]
    [InlineData("Devoluciones", BankMovementClassification.RefundOrReversal)]
    public void The_preview_classifies_a_plural_keyword(string concept, BankMovementClassification expected)
    {
        var preview = _f.Preview("a.csv", Utf8(Header, $"02/12/2026;{concept};-45,13;EUR"));

        Assert.Equal(expected, Assert.Single(preview.Rows).Classification);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no es json")]
    [InlineData("""[{"rowFingerprint":"x","propertyId":1}]""")]
    [InlineData("""[{"rowFingerprint":"x","amount":1.01}]""")]
    public void Bad_rowsJson_with_the_permission_disabled_gives_invalid_rows_and_writes_nothing(string rowsJson)
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var before = DbHash();
        _f.WriteEnabled = false;

        var error = Error(Statement(content, rowsJson), "invalid_rows");

        // The rows are refused while they are read, so the answer carries no proposal at all.
        Assert.False(error.TryGetProperty("proposal", out _));
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void An_empty_row_list_with_the_permission_disabled_gives_write_disabled_and_writes_nothing()
    {
        var content = Utf8(Header, "02/12/2026;Cargo Lira;-1,01;EUR");
        var before = DbHash();
        _f.WriteEnabled = false;

        var error = Error(Statement(content, "[]"), "write_disabled");

        Assert.Equal(JsonValueKind.Null, error.GetProperty("proposal").ValueKind);
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Equal(before, DbHash());
    }

    [Theory]
    [InlineData("49,07 libra")]
    [InlineData("1.234,56 libra")]
    [InlineData("1.234.567 libra")]
    [InlineData("02.12.2026 49,07 libra")]
    public void An_amount_in_pounds_in_an_unmapped_cell_or_the_concept_refuses_the_row(string text)
    {
        var unmapped = Utf8(Header + ";Columna X", $"02/12/2026;Cargo Lira;-45,13;EUR;{text}");
        AssertColumnNotMapped(unmapped, 4);

        AssertLastRowRefused(unmapped, mapping: null, headerRowIndex: null, "other_currency");
        AssertLastRowRefused(Utf8(Header, $"02/12/2026;{text};-45,13;EUR"), mapping: null, headerRowIndex: null,
            "other_currency");
    }

    [Theory]
    [InlineData("2.1.26 libra")]
    [InlineData("libra 02.12.26")]
    public void A_short_date_next_to_libra_in_an_unmapped_cell_or_the_concept_is_proposed(string text)
    {
        var unmapped = Utf8(Header + ";Columna X", $"02/12/2026;Cargo Lira;-45,13;EUR;{text}");
        AssertColumnNotMapped(unmapped, 4);

        foreach (var content in new[] { unmapped, Utf8(Header, $"02/12/2026;{text};-45,13;EUR") })
        {
            var proposed = Ok(Statement(content, Rows(Fingerprints(Preview(content)).Single())));

            Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
        }
    }

    [Theory]
    [InlineData("49,07 rubles")]
    [InlineData("1.00 ruble")]
    [InlineData("49,07 roubles")]
    [InlineData("49,07 rublos")]
    [InlineData("4907 yenes japoneses")]
    [InlineData("4907 Japanese yen")]
    [InlineData("49,07 yuanes chinos")]
    [InlineData("49,07 rupias indias")]
    [InlineData("49,07 dírhams marroquíes")]
    [InlineData("49,07 dólares EE.UU.")]
    [InlineData("49,07 dólares EE. UU.")]
    [InlineData("49,07 U.S. dollars")]
    public void A_currency_with_its_country_or_another_name_in_a_cell_or_the_concept_refuses_the_row(string text)
    {
        var unmapped = Utf8(Header + ";Columna X", $"02/12/2026;Cargo Lira;-45,13;EUR;{text}");
        AssertColumnNotMapped(unmapped, 4);

        AssertLastRowRefused(unmapped, mapping: null, headerRowIndex: null, "other_currency");
        AssertLastRowRefused(Utf8(Header, $"02/12/2026;{text};-45,13;EUR"), mapping: null, headerRowIndex: null,
            "other_currency");
    }

    // ---- Section 4: headers with line breaks, tabs or hard spaces ----

    /// <summary>The preview reads the header with its separator, so the answer does not come from another cause.</summary>
    private void AssertRawHeader(byte[] content, string mapping, int columnIndex, string expected)
    {
        var column = Json(Preview(content, mapping: mapping)).GetProperty("detectedColumns")[columnIndex];

        Assert.Equal(expected, Str(column, "rawHeader"));
    }

    [Theory]
    [InlineData("Saldo\ncontable")]
    [InlineData("Saldo\tcontable")]
    [InlineData("Saldo\u00A0contable")]
    [InlineData("Abono\nen cuenta")]
    [InlineData("Abono\ten\tcuenta")]
    [InlineData("Abono\u00A0en\u00A0cuenta")]
    public void A_balance_or_credit_header_split_by_other_blanks_cannot_be_used_as_the_amount(string columnHeader)
    {
        var content = Utf8($"{Header};\"{columnHeader}\"", "02/12/2026;Cargo Lira;-45,13;EUR;-1500,07");
        var mapping = Mapping(amount: 4, currency: 3, debitIsNegative: true);
        AssertRawHeader(content, mapping, 4, columnHeader);

        AssertMappingRejected(content, mapping);
    }

    [Theory]
    [InlineData("Cifra\npagada")]
    [InlineData("Cifra de la\noperación")]
    public void An_unrecognised_header_with_a_line_break_can_still_be_mapped_as_the_amount(string columnHeader)
    {
        var content = Utf8($"Fecha;Concepto;\"{columnHeader}\";Divisa", "02/12/2026;Cargo Lira;-45,13;EUR");
        var mapping = Mapping(amount: 2, currency: 3, debitIsNegative: true);
        AssertRawHeader(content, mapping, 2, columnHeader);

        var proposed = Ok(Statement(content, Rows(Fingerprints(Preview(content, mapping: mapping)).Single()),
            mapping: mapping));

        Assert.Equal(45.13m, proposed.GetProperty("total").GetDecimal());
    }

    [Theory]
    [InlineData("-45,13")]
    [InlineData("45,13")]
    public void A_signed_Cargo_Abono_column_cannot_be_used_as_the_amount(string amount)
    {
        var content = Utf8("Fecha;Concepto;Cargo/Abono;Divisa", $"02/12/2026;Cargo Lira;{amount};EUR");

        AssertMappingRejected(content,
            Mapping(amount: 2, currency: 3, debitIsNegative: amount.StartsWith('-')));
    }

    [Fact]
    public void Neither_the_preview_nor_the_proposal_returns_the_raw_cells()
    {
        var content = Utf8(Header + ";Columna X", "02/12/2026;Cargo Lira;-45,13;EUR;MARCA-OCULTA-7");

        var preview = Preview(content);
        var proposal = Statement(content, Rows(Fingerprints(preview).Single()));

        Ok(proposal);
        Assert.All(new[] { preview, proposal }, text =>
        {
            Assert.DoesNotContain("rawCells", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("MARCA-OCULTA-7", text);
        });
    }

    // ---- Concept and notes ----

    [Fact]
    public void Concept_and_notes_are_identical_in_the_answer_the_window_and_the_database()
    {
        var concept = "  Suministro\u200B\tNimbo\r\n\u202Ecentro\uFEFF  ";
        var notes = "Primera línea\n\u2066segunda\u0007 " + new string('a', 600) + " fin";

        var proposed = Ok(Single(concept: concept, notes: notes));
        var returnedConcept = Str(proposed.GetProperty("rows")[0], "concept");
        var returnedNotes = Str(proposed.GetProperty("rows")[0], "notes");
        Assert.Equal("Suministro Nimbo centro", returnedConcept);
        Assert.Equal("Primera línea segunda " + new string('a', 600) + " fin", returnedNotes);

        Ok(Request(proposed));
        var pending = _f.Coordinator.GetPendingConfirmation()!;
        var window = new ExpenseConfirmationViewModel(pending.Proposal, _f.Coordinator, _ => { }, () => _f.Now);
        var shown = Assert.Single(window.Rows);
        Assert.Equal(returnedConcept, shown.Concept);
        Assert.Equal(returnedNotes, shown.Notes);

        _f.Coordinator.Accept(pending.Proposal.Id);
        var saved = Assert.Single(_f.Expenses());
        Assert.Equal(returnedConcept, saved.Concept);
        Assert.Equal(returnedNotes, saved.Notes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B\u202E\uFEFF")]
    [InlineData(" \u2066 \u00AD\t\u200F ")]
    public void A_concept_with_only_invisible_marks_is_refused(string concept)
    {
        var before = DbHash();

        var error = Error(Single(concept: concept), "invalid_rows");

        Assert.Equal("invalid_concept", Str(error.GetProperty("rowIssues")[0], "code"));
        Assert.Equal(before, DbHash());
    }

    [Fact]
    public void Notes_with_only_invisible_marks_are_saved_as_no_notes()
    {
        var proposed = Ok(Single(notes: "\u200B \u202E"));

        Assert.Equal(JsonValueKind.Null, proposed.GetProperty("rows")[0].GetProperty("notes").ValueKind);
    }

    // ---- No exception text or paths ----

    private sealed class ThrowingCoordinator : IExpenseProposalCoordinator
    {
        private static Exception Boom() => new InvalidOperationException("Cannot open /carpeta/secreta/datos.db");

        public ExpenseRegistrationResult ProposeStatement(StatementExpenseRequest request) => throw Boom();
        public ExpenseRegistrationResult ProposeSingle(SingleExpenseRequest request) => throw Boom();
        public ExpenseRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed) => throw Boom();
        public ExpenseRegistrationResult GetStatus(string proposalId) => throw Boom();
    }

    [Fact]
    public void A_coordinator_that_throws_gives_unexpected_error_without_details()
    {
        var tools = new ExpenseRegistrationMcpTools(new ThrowingCoordinator());
        var answers = new[]
        {
            tools.ProposeSingleExpense(1, 1, 2026, 12, "Cargo Lira", 1m),
            tools.ProposeStatementExpenses(1, Rows("x"), fileContentBase64: "eA==", fileName: "a.csv"),
            tools.RequestExpenseRegistration("x", "y", true),
            tools.GetExpenseRegistrationStatus("x")
        };

        Assert.All(answers, text =>
        {
            Error(text, "unexpected_error");
            Assert.DoesNotContain("secreta", text);
            Assert.DoesNotContain("Cannot open", text);
        });
    }

    [Fact]
    public void Unreadable_database_and_files_do_not_leak_paths()
    {
        var missing = Path.Combine(_f.Dir, "carpeta-reservada", "no-existe.csv");
        var corrupt = Path.Combine(_f.Dir, "roto.xlsx");
        File.WriteAllText(corrupt, "esto no es un libro");

        var answers = new List<string>
        {
            _tools.ProposeStatementExpenses(_f.PropertyId, Rows("x"), filePath: missing),
            _tools.ProposeStatementExpenses(_f.PropertyId, Rows("x"), filePath: corrupt),
            _tools.ProposeStatementExpenses(_f.PropertyId, Rows("x"), filePath: "relativo.csv")
        };
        _f.FactoryBroken = true;
        answers.Add(Single());

        Assert.All(answers, text =>
        {
            Assert.False(Json(text).GetProperty("ok").GetBoolean());
            Assert.DoesNotContain(_f.Dir, text);
            Assert.DoesNotContain("carpeta-reservada", text);
            Assert.DoesNotContain("factory down", text);
            Assert.DoesNotContain("Exception", text);
        });
    }

    // ---- The tools cannot accept; annotations ----

    [Fact]
    public void What_the_tools_receive_cannot_accept_a_proposal()
    {
        Assert.False(_f.Client is IExpenseConfirmationCoordinator);
        var constructor = Assert.Single(typeof(ExpenseRegistrationMcpTools).GetConstructors());
        Assert.Equal(typeof(IExpenseProposalCoordinator), Assert.Single(constructor.GetParameters()).ParameterType);
        Assert.DoesNotContain(typeof(IExpenseProposalCoordinator).GetMethods(), m => m.Name is "Accept" or "Reject");
    }

    [Fact]
    public void Only_the_status_tool_is_declared_read_only()
    {
        var declared = typeof(ExpenseRegistrationMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a != null)
            .ToDictionary(a => a!.Name!, a => (a!.ReadOnly, a.Destructive));

        Assert.Equal(
            new[] { "get_expense_registration_status", "propose_single_expense", "propose_statement_expenses", "request_expense_registration" },
            declared.Keys.OrderBy(n => n, StringComparer.Ordinal));
        Assert.All(declared, t => Assert.Equal(t.Key == "get_expense_registration_status", t.Value.ReadOnly));
        Assert.All(declared.Values, v => Assert.False(v.Destructive));
    }

    // ---- The preview gives the same result after sharing code ----

    [Fact]
    public void Preview_tool_answers_the_same_as_the_core_service()
    {
        var content = Utf8(Header, "02/12/2026;Suministro Nimbo;-45,13;EUR");
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Converters = { new JsonStringEnumConverter() }
        };

        var expected = JsonSerializer.Serialize(_f.Preview("a.csv", content), options);

        Assert.Equal(expected, Preview(content));
    }

    [Theory]
    [InlineData(null, null, null, "invalid_file_input")]
    [InlineData("/ficticio/a.csv", "eA==", null, "invalid_file_input")]
    [InlineData(null, "no-base64!", null, "invalid_base64")]
    [InlineData(null, "eA==", "{no", "invalid_mapping_override")]
    public void Preview_and_proposal_keep_the_same_file_errors(string? path, string? base64, string? mapping, string code)
    {
        var preview = new TenantManagerMcpTools(new ReadOnlyDatabaseFactory(DbPath)).PreviewBankStatementImport(
            _f.PropertyId, path, base64, "a.csv", mappingOverrideJson: mapping);
        var proposal = _tools.ProposeStatementExpenses(
            _f.PropertyId, Rows("x"), path, base64, "a.csv", mappingOverrideJson: mapping);

        Error(preview, code);
        Assert.Equal(preview, proposal);
    }

    // ---- Standalone server: real stdio process without coordinator ----

    [Fact]
    public async Task Standalone_stdio_server_answers_write_unavailable_and_writes_nothing()
    {
        var before = DbHash();
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "TenantManager.Mcp.ExpenseTestClient",
            Command = "dotnet",
            Arguments = new[] { typeof(TenantManagerMcpTools).Assembly.Location, "--db", DbPath }
        }));

        var result = await client.CallToolAsync("propose_single_expense", new Dictionary<string, object?>
        {
            ["propertyId"] = _f.PropertyId,
            ["categoryId"] = _f.PowerId,
            ["year"] = 2026,
            ["month"] = 12,
            ["concept"] = "Cargo Lira",
            ["amount"] = 1.01m
        });

        Error(Assert.IsType<TextContentBlock>(result.Content[0]).Text, "write_unavailable");
        Assert.Equal(before, DbHash());
    }

    private static byte[] TwoSheets()
    {
        static string Cell(string reference, string value) =>
            $"""<c r="{reference}" t="inlineStr"><is><t>{value}</t></is></c>""";

        static string Sheet(string concept, string amount) =>
            """<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1">""" +
            Cell("A1", "Fecha") + Cell("B1", "Concepto") + Cell("C1", "Importe") + """</row><row r="2">""" +
            Cell("A2", "02/12/2026") + Cell("B2", concept) + $"""<c r="C2"><v>{amount}</v></c></row></sheetData></worksheet>""";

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
                """<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Primera" sheetId="1" r:id="rId1"/><sheet name="Segunda" sheetId="2" r:id="rId2"/></sheets></workbook>""");
            Add("xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/></Relationships>""");
            Add("xl/worksheets/sheet1.xml", Sheet("Cargo Lira", "-1.01"));
            Add("xl/worksheets/sheet2.xml", Sheet("Cargo Vega", "-2.02"));
        }
        return stream.ToArray();
    }
}
