using System;
using System.Linq;
using System.Text.Json;
using TenantManager.Core.Services.ExpenseRegistration;
using Codes = TenantManager.Core.Services.ExpenseRegistration.ExpenseRegistrationErrorCodes;
using Reasons = TenantManager.Core.Services.ExpenseRegistration.ExpenseReasonCodes;

namespace TenantManager.Tests;

public class ExpenseRegistrationStatementTests : IDisposable
{
    private readonly ExpenseFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static readonly (string, string, string, string)[] TwoCharges =
    {
        ("02/12/2026", "Suministro Nimbo", "-45.13", "EUR"),
        ("03/12/2026", "Fibra Cirro", "-1234.56", "EUR")
    };

    private ExpenseRegistrationResult ProposeAll(string fileName, byte[] content, bool acceptDuplicate = false) =>
        _f.ProposeStatement(fileName, content,
            _f.Preview(fileName, content).Rows.Select(r => _f.Select(r, acceptDuplicate: acceptDuplicate)).ToArray());

    [Theory]
    [InlineData("ficticio.csv")]
    [InlineData("ficticio.xlsx")]
    public void Statement_rows_are_registered_with_positive_amounts_read_from_the_file(string fileName)
    {
        var content = fileName.EndsWith(".csv") ? ExpenseFixture.Csv(TwoCharges) : ExpenseFixture.Xlsx(TwoCharges);
        var rows = _f.Preview(fileName, content).Rows;

        var result = _f.ProposeStatement(fileName, content,
            _f.Select(rows[0]), _f.Select(rows[1], "Concepto elegido", month: 11));

        Assert.True(result.Ok, ExpenseFixture.Describe(result));
        var proposal = _f.Await(result.Status!.Proposal);
        Assert.Equal(ExpenseProposalSource.Statement, proposal.Source);
        Assert.Empty(_f.Expenses());
        var accepted = _f.Coordinator.Accept(proposal.Id);

        var expenses = _f.Expenses();
        Assert.Equal(new[] { 45.13m, 1234.56m }, expenses.Select(e => e.Amount));
        Assert.Equal(new[] { "Suministro Nimbo", "Concepto elegido" }, expenses.Select(e => e.Concept));
        Assert.Equal(new[] { 12, 11 }, expenses.Select(e => e.Month));
        Assert.Equal(expenses.Select(e => (int?)e.Id), accepted.Status!.Rows.Select(r => r.ExpenseInvoiceId));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("repeated")]
    [InlineData("empty")]
    public void Unknown_repeated_or_missing_fingerprint_rejects_the_whole_proposal(string kind)
    {
        var content = ExpenseFixture.Csv(TwoCharges);
        var good = _f.Select(_f.Preview("a.csv", content).Rows[0]);
        var bad = kind switch
        {
            "unknown" => good with { RowFingerprint = "no-existe" },
            "empty" => good with { RowFingerprint = "" },
            _ => good
        };

        var result = _f.ProposeStatement("a.csv", content, good, bad);

        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Null(result.Status);
        Assert.Contains(result.RowIssues, i => i.RowNumber == 2);
    }

    [Fact]
    public void Empty_selection_or_file_is_refused()
    {
        var content = ExpenseFixture.Csv(TwoCharges);
        var row = _f.Preview("a.csv", content).Rows[0];

        Assert.Equal(Codes.InvalidRows, _f.ProposeStatement("a.csv", content).ErrorCode);
        Assert.Equal(Codes.InvalidRows, _f.ProposeStatement("a.csv", Array.Empty<byte>(), _f.Select(row)).ErrorCode);
    }

    [Theory]
    [InlineData("""{"rowFingerprint":"a","categoryId":1,"year":2026,"month":12,"amount":1.00}""")]
    [InlineData("""{"RowFingerprint":"a","CategoryId":1,"Year":2026,"Month":12,"Amount":1.00}""")]
    public void The_client_cannot_send_an_amount_for_a_statement_row(string json)
    {
        Assert.DoesNotContain(typeof(StatementExpenseSelection).GetProperties(), p => p.Name.Contains("Amount"));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<StatementExpenseSelection>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Theory]
    [InlineData("02/12/2026", "Ingreso Nimbo", "310,00", "EUR")]
    [InlineData("02/12/2026", "Traspaso entre cuentas propias", "-300,00", "EUR")]
    [InlineData("02/12/2026", "Devolucion recibo luz", "15,20", "EUR")]
    [InlineData("02/12/2026", "Devolucion recibo luz", "-15,20", "EUR")]
    [InlineData("02/12/2026", "Servicio Nube", "-45,00", "USD")]
    [InlineData("02/12/2026", "Servicio Nube", "-45,00 USD", "")]
    [InlineData("02/12/2026", "Cargo Cero", "0,00", "EUR")]
    [InlineData("02/12/2026", "Cargo Vacio", "", "EUR")]
    [InlineData("", "Traspaso entre cuentas propias", "-300,00", "EUR")]
    [InlineData("", "Devolucion recibo luz", "-15,20", "EUR")]
    [InlineData("", "Ingreso Nimbo", "310,00", "EUR")]
    public void Rows_that_are_not_expenses_are_refused_even_with_category_and_period(
        string date, string concept, string amount, string currency)
    {
        var content = ExpenseFixture.Csv((date, concept, amount, currency));
        var row = Assert.Single(_f.Preview("a.csv", content).Rows);

        var result = _f.ProposeStatement("a.csv", content, _f.Select(row));

        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Null(result.Status);
        Assert.Single(result.RowIssues);
    }

    [Fact]
    public void Row_without_date_needs_explicit_category_and_period()
    {
        var content = ExpenseFixture.Csv(("", "Cargo sin fecha", "-20,00", "EUR"));
        var row = Assert.Single(_f.Preview("a.csv", content).Rows);

        var missing = new[]
        {
            _f.Select(row) with { CategoryId = null },
            _f.Select(row, year: null),
            _f.Select(row, month: null)
        };
        Assert.All(missing, s => Assert.Equal(Codes.InvalidRows, _f.ProposeStatement("a.csv", content, s).ErrorCode));

        var result = _f.ProposeStatement("a.csv", content, _f.Select(row));
        Assert.True(result.Ok, ExpenseFixture.Describe(result));
        _f.Coordinator.Accept(_f.Await(result.Status!.Proposal).Id);
        Assert.Equal(20.00m, Assert.Single(_f.Expenses()).Amount);
    }

    [Theory]
    [InlineData("-45.130000000000003", "45.13")]
    [InlineData("-1234.5599999999999", "1234.56")]
    [InlineData("-0.10000000000000001", "0.10")]
    [InlineData("-45", "45")]
    [InlineData("-45.1", "45.10")]
    public void Excel_stored_doubles_are_read_as_two_decimals(string stored, string expected)
    {
        var content = ExpenseFixture.Xlsx(("02/12/2026", "Cargo Nimbo", stored, "EUR"));

        var result = ProposeAll("a.xlsx", content);

        Assert.True(result.Ok, ExpenseFixture.Describe(result));
        _f.Coordinator.Accept(_f.Await(result.Status!.Proposal).Id);
        Assert.Equal(
            decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            Assert.Single(_f.Expenses()).Amount);
    }

    [Theory]
    [InlineData("xlsx", "-45.135")]
    [InlineData("xlsx", "-45.1301")]
    [InlineData("xlsx", "-45.12999")]
    [InlineData("xlsx", "-45.129999999999995")]
    [InlineData("xlsx", "-99999999999999.123")]
    [InlineData("xlsx", "-4.513E1")]
    [InlineData("csv", "-45,135")]
    [InlineData("csv", "-45,1301")]
    [InlineData("csv", "-12.345")]
    [InlineData("csv", "-1,234")]
    public void Amounts_with_more_decimals_or_ambiguous_separators_are_refused(string format, string amount)
    {
        var data = ("02/12/2026", "Cargo Nimbo", amount, "EUR");
        var content = format == "csv" ? ExpenseFixture.Csv(data) : ExpenseFixture.Xlsx(data);

        var result = ProposeAll("a." + format, content);

        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Null(result.Status);
        Assert.Equal(Reasons.InvalidAmount, Assert.Single(result.RowIssues).Code);
    }

    [Theory]
    [InlineData("-1.234,56", "1234.56")]
    [InlineData("-45,13 €", "45.13")]
    [InlineData("-0,01", "0.01")]
    public void Unambiguous_amounts_with_cents_are_accepted(string amount, string expected)
    {
        var result = ProposeAll("a.csv", ExpenseFixture.Csv(("02/12/2026", "Cargo Nimbo", amount, "EUR")));

        Assert.True(result.Ok, ExpenseFixture.Describe(result));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), result.Status!.Proposal.Total);
    }

    [Fact]
    public void The_period_sent_by_the_client_decides_duplicates_against_the_database()
    {
        _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.13m, 2026, 6);
        var content = ExpenseFixture.Csv(("02/12/2026", "Suministro Nimbo", "-45,13", "EUR"));
        var row = _f.Preview("a.csv", content).Rows.Single();

        var sameAsDate = _f.ProposeStatement("a.csv", content, _f.Select(row, month: 12));
        var sameAsStored = _f.ProposeStatement("a.csv", content, _f.Select(row, month: 6));

        Assert.True(sameAsDate.Ok, ExpenseFixture.Describe(sameAsDate));
        Assert.Equal(Codes.DuplicateNotAccepted, sameAsStored.ErrorCode);
        Assert.Null(sameAsStored.Status);
    }

    [Theory]
    [InlineData("02/12/2026")]
    [InlineData("09/12/2026")]
    public void Two_equal_charges_are_both_registered_only_when_both_are_accepted(string secondDate)
    {
        var content = ExpenseFixture.Csv(
            ("02/12/2026", "Copia Llaves Orion", "-12,50", "EUR"),
            (secondDate, "Copia Llaves Orion", "-12,50", "EUR"));
        var rows = _f.Preview("a.csv", content).Rows;

        var none = _f.ProposeStatement("a.csv", content, _f.Select(rows[0]), _f.Select(rows[1]));
        var one = _f.ProposeStatement("a.csv", content, _f.Select(rows[0], acceptDuplicate: true), _f.Select(rows[1]));
        var both = ProposeAll("a.csv", content, acceptDuplicate: true);

        Assert.Equal(Codes.DuplicateNotAccepted, none.ErrorCode);
        Assert.Equal(Codes.DuplicateNotAccepted, one.ErrorCode);
        Assert.True(both.Ok, ExpenseFixture.Describe(both));
        _f.Coordinator.Accept(_f.Await(both.Status!.Proposal).Id);
        Assert.Equal(new[] { 12.50m, 12.50m }, _f.Expenses().Select(e => e.Amount));
    }

    [Fact]
    public void Same_amount_and_date_with_different_concepts_only_warns()
    {
        var content = ExpenseFixture.Csv(
            ("02/12/2026", "Copia Llaves Orion", "-12,50", "EUR"),
            ("02/12/2026", "Bombilla Vega", "-12,50", "EUR"));

        var result = ProposeAll("a.csv", content);

        Assert.True(result.Ok, ExpenseFixture.Describe(result));
        Assert.All(result.Status!.Proposal.Rows, r => Assert.NotEmpty(r.Duplicates));
    }

    [Fact]
    public void A_changed_concept_does_not_hide_a_duplicate_of_the_bank_text()
    {
        _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.13m, 2026, 12);
        var content = ExpenseFixture.Csv(("02/12/2026", "Suministro Nimbo", "-45,13", "EUR"));
        var row = _f.Preview("a.csv", content).Rows.Single();

        var result = _f.ProposeStatement("a.csv", content, _f.Select(row, "Otro texto Lira"));

        Assert.Equal(Codes.DuplicateNotAccepted, result.ErrorCode);
    }

    [Fact]
    public void A_foreign_currency_written_in_the_amount_cell_is_refused_even_if_the_column_says_EUR()
    {
        var result = ProposeAll("a.csv", ExpenseFixture.Csv(("02/12/2026", "Servicio Nube", "-45,00 USD", "EUR")));

        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Equal(Reasons.OtherCurrency, Assert.Single(result.RowIssues).Code);
    }

    [Fact]
    public void Debit_and_credit_columns_register_the_charge_and_refuse_the_credit()
    {
        var content = System.Text.Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono\n02/12/2026;Suministro Nimbo;45,13;\n03/12/2026;Ingreso Lira;;300,00\n");
        var rows = _f.Preview("a.csv", content).Rows;

        var credit = _f.ProposeStatement("a.csv", content, _f.Select(rows[1]));
        var debit = _f.ProposeStatement("a.csv", content, _f.Select(rows[0]));

        Assert.Equal(Codes.InvalidRows, credit.ErrorCode);
        Assert.True(debit.Ok, ExpenseFixture.Describe(debit));
        Assert.Equal(45.13m, debit.Status!.Proposal.Total);
    }

    [Fact]
    public void Accepting_a_second_proposal_with_the_same_content_is_a_conflict()
    {
        var first = _f.Propose();
        var second = _f.Propose();
        _f.Coordinator.Accept(_f.Await(first).Id);

        var result = _f.Coordinator.Accept(_f.Await(second).Id);

        Assert.Equal(ExpenseProposalState.Conflict, result.Status!.State);
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public void Preview_json_does_not_expose_the_raw_amount()
    {
        var preview = _f.Preview("a.csv", ExpenseFixture.Csv(TwoCharges));

        var json = JsonSerializer.Serialize(preview);
        var web = JsonSerializer.Serialize(preview, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.DoesNotContain("rawAmount", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rawAmount", web, StringComparison.OrdinalIgnoreCase);
    }
}
