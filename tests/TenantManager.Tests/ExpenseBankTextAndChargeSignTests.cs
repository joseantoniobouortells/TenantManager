using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.BankImport;
using TenantManager.Core.Services.ExpenseRegistration;
using Codes = TenantManager.Core.Services.ExpenseRegistration.ExpenseRegistrationErrorCodes;
using Reasons = TenantManager.Core.Services.ExpenseRegistration.ExpenseReasonCodes;

namespace TenantManager.Tests;

/// <summary>
/// P-056: the bank text of a row registered with another concept is kept in the notes, and a separate charge column with
/// both signs refuses the negative rows as refunds.
/// </summary>
public class ExpenseBankTextAndChargeSignTests : IDisposable
{
    private const string BankText = "Compañía Ficticia SA";
    private const string NewConcept = "Luz de diciembre";

    private readonly ExpenseFixture _f = new();

    public void Dispose() => _f.Dispose();

    // ---- Rule 1: the bank text is kept in the notes ----

    private static byte[] BankFile(string concept = BankText) =>
        ExpenseFixture.Csv(("02/12/2026", concept, "-45,13", "EUR"));

    private ExpenseRegistrationResult ProposeOne(
        byte[] content, string? concept, bool acceptDuplicate = false, int year = 2026, int month = 12)
    {
        var row = Assert.Single(_f.Preview("a.csv", content).Rows);
        return _f.ProposeStatement("a.csv", content, _f.Select(row, concept, acceptDuplicate, year, month));
    }

    private static ExpenseProposal Proposed(ExpenseRegistrationResult result)
    {
        Assert.True(result.Ok, ExpenseFixture.Describe(result));
        return result.Status!.Proposal;
    }

    private void Register(ExpenseProposal proposal)
    {
        var accepted = _f.Coordinator.Accept(_f.Await(proposal).Id);
        Assert.Equal(ExpenseProposalState.Registered, accepted.Status!.State);
    }

    [Fact]
    public void A_changed_concept_keeps_the_bank_text_in_the_notes_of_the_proposal_and_of_the_expense()
    {
        var proposal = Proposed(ProposeOne(BankFile(), NewConcept));

        var row = Assert.Single(proposal.Rows);
        Assert.Equal(NewConcept, row.Concept);
        Assert.Equal(BankText, row.Notes);

        Register(proposal);
        var saved = Assert.Single(_f.Expenses());
        Assert.Equal((NewConcept, BankText), (saved.Concept, saved.Notes));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(BankText)]
    [InlineData("  Compañía   Ficticia SA\t")]
    [InlineData("Compañía\u00A0Ficticia\r\nSA")]
    public void An_unchanged_or_missing_concept_leaves_the_notes_empty(string? concept)
    {
        var content = Encoding.UTF8.GetBytes(
            $"Fecha;Concepto;Importe;Divisa;Observaciones\n02/12/2026;{BankText};-45,13;EUR;Nota ficticia del banco\n");

        var proposal = Proposed(ProposeOne(content, concept));

        Assert.Null(Assert.Single(proposal.Rows).Notes);
        Register(proposal);
        Assert.Null(Assert.Single(_f.Expenses()).Notes);
    }

    [Fact]
    public void A_row_without_bank_text_leaves_the_notes_empty()
    {
        var proposal = Proposed(ProposeOne(BankFile(string.Empty), NewConcept));

        Assert.Null(Assert.Single(proposal.Rows).Notes);
    }

    [Theory]
    [InlineData(null, 2026, 12)]
    [InlineData(null, 2026, 11)]
    [InlineData(null, 2027, 1)]
    [InlineData("Recibo Lira", 2026, 12)]
    [InlineData("Recibo Lira", 2026, 11)]
    [InlineData("Recibo Lira", 2027, 1)]
    public void The_same_file_is_a_probable_duplicate_in_the_same_or_an_adjacent_month(string? concept, int year, int month)
    {
        Register(Proposed(ProposeOne(BankFile(), NewConcept)));

        var refused = ProposeOne(BankFile(), concept, year: year, month: month);
        var accepted = ProposeOne(BankFile(), concept, acceptDuplicate: true, year: year, month: month);

        Assert.Equal(Codes.DuplicateNotAccepted, refused.ErrorCode);
        Assert.Null(refused.Status);
        Assert.Equal(Codes.DuplicateNotAccepted, Assert.Single(refused.RowIssues).Code);
        Register(Proposed(accepted));
        Assert.Equal(2, _f.Expenses().Count);
    }

    [Fact]
    public void A_proposal_made_before_the_same_row_was_registered_with_another_concept_ends_in_conflict()
    {
        var renamed = Proposed(ProposeOne(BankFile(), NewConcept));
        var original = Proposed(ProposeOne(BankFile(), null));
        Register(renamed);

        var result = _f.Coordinator.Accept(_f.Await(original).Id);

        Assert.Equal(ExpenseProposalState.Conflict, result.Status!.State);
        Assert.Equal(Reasons.NewDuplicate, result.Status.ReasonCode);
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public void The_digest_covers_the_bank_text_kept_in_the_notes()
    {
        var first = Proposed(ProposeOne(BankFile(), NewConcept));
        var second = Proposed(ProposeOne(BankFile("Gestora Ficticia Orion"), NewConcept));

        Assert.NotEqual(first.Digest, second.Digest);
        Assert.Equal(BankText, Assert.Single(first.Rows).Notes);
        Assert.Equal(first.Digest, Digest(first, first.Rows));
        Assert.NotEqual(first.Digest, Digest(first, new[] { first.Rows[0] with { Notes = null } }));
    }

    // The builder is internal to Core.
    private static string Digest(ExpenseProposal proposal, IReadOnlyList<ExpenseProposalRow> rows) =>
        (string)typeof(ExpenseProposal).Assembly
            .GetType("TenantManager.Core.Services.ExpenseRegistration.ExpenseProposalBuilder", throwOnError: true)!
            .GetMethod("ComputeDigest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object[] { proposal.PropertyId, proposal.PropertyName, proposal.Source, rows })!;

    [Fact]
    public void The_audit_file_never_contains_the_bank_text()
    {
        Register(Proposed(ProposeOne(BankFile(), NewConcept)));

        var audit = File.ReadAllText(_f.AuditPath);
        Assert.NotEmpty(audit);
        Assert.DoesNotContain("Ficticia SA", audit);
        Assert.DoesNotContain("Compa", audit);
        Assert.Equal(BankText, Assert.Single(_f.Expenses()).Notes);
    }

    [Fact]
    public void The_confirmation_window_shows_the_bank_text_before_accepting()
    {
        var proposal = _f.Await(Proposed(ProposeOne(BankFile(), NewConcept)));

        var window = new ExpenseConfirmationViewModel(proposal, _f.Coordinator, _ => { }, () => _f.Now);

        Assert.Empty(_f.Expenses());
        var shown = Assert.Single(window.Rows);
        Assert.Equal((NewConcept, BankText), (shown.Concept, shown.Notes));
    }

    [Fact]
    public void A_long_bank_text_with_line_breaks_is_proposed_saved_and_shown_whole()
    {
        var filler = new string('a', 600);
        var content = BankFile($"\"Compañía Ficticia\r\nSA\n\nreferencia {filler} fin\"");

        var proposal = _f.Await(Proposed(ProposeOne(content, NewConcept)));

        var expected = $"{BankText} referencia {filler} fin";
        Assert.Equal(expected, Assert.Single(proposal.Rows).Notes);
        var window = new ExpenseConfirmationViewModel(proposal, _f.Coordinator, _ => { }, () => _f.Now);
        Assert.Equal(expected, Assert.Single(window.Rows).Notes);
        _f.Coordinator.Accept(proposal.Id);
        Assert.Equal(expected, Assert.Single(_f.Expenses()).Notes);
        Assert.Equal(Codes.DuplicateNotAccepted, ProposeOne(content, "Recibo Lira", month: 11).ErrorCode);
    }

    [Fact]
    public void A_bank_text_with_line_breaks_sent_back_in_one_line_is_not_a_change()
    {
        var content = BankFile("\"Compañía Ficticia\nSA\"");

        var proposal = Proposed(ProposeOne(content, BankText));

        Assert.Null(Assert.Single(proposal.Rows).Notes);
        Register(proposal);
        Assert.Equal(BankText, Assert.Single(_f.Expenses()).Concept);
    }

    // ---- Rule 2: the sign in a separate charge column ----

    /// <summary>One row per charge cell, plus a last row that only has a credit.</summary>
    private static byte[] ChargeFile(string charge, string credit, string creditCell, params string[] charges) =>
        Encoding.UTF8.GetBytes(
            $"Fecha;Concepto;{charge};{credit};Divisa\n" +
            string.Concat(charges.Select((c, i) => $"0{i + 1}/12/2026;Movimiento Lira {i};{c};;EUR\n")) +
            $"20/12/2026;Movimiento Nimbo;;{creditCell};EUR\n");

    private static BankColumnMapping Sent() => new()
    {
        OperationDateColumnIndex = 0,
        ConceptColumnIndex = 1,
        DebitColumnIndex = 2,
        CreditColumnIndex = 3,
        CurrencyColumnIndex = 4
    };

    private ExpenseRegistrationResult ProposeRows(byte[] content, bool sent, params int[] indexes)
    {
        var mapping = sent ? Sent() : null;
        using var db = _f.Open();
        var preview = BankImportPreviewService.PreviewFromDb(db, "a.csv", content,
            new BankImportPreviewOptions { PropertyId = _f.PropertyId, MappingOverride = mapping }, _f.MappingsPath);
        Assert.True(preview.Ok, preview.ErrorMessage);
        return _f.Client.ProposeStatement(new StatementExpenseRequest(
            _f.PropertyId, "a.csv", content,
            indexes.Select(i => _f.Select(preview.Rows[i])).ToArray(),
            MappingOverride: mapping));
    }

    public static IEnumerable<object[]> MixedColumns()
    {
        foreach (var (charge, credit) in new[] { ("Cargo", "Abono"), ("Debe", "Haber"), ("Debit", "Credit") })
        {
            foreach (var sent in new[] { false, true })
            {
                foreach (var negative in new[] { "-15,20", "(15,20)", "15,20-", "-15,20 €" })
                    yield return new object[] { charge, credit, sent, negative };
            }
        }
    }

    [Theory]
    [MemberData(nameof(MixedColumns))]
    public void A_negative_in_a_column_with_both_signs_is_refused_as_a_refund(
        string charge, string credit, bool sent, string negative)
    {
        var content = ChargeFile(charge, credit, "300,00", "45,13", negative, "60,07");

        var alone = ProposeRows(content, sent, 1);
        var both = ProposeRows(content, sent, 0, 1);

        Assert.Equal(Codes.InvalidRows, alone.ErrorCode);
        Assert.Null(alone.Status);
        Assert.Equal(Reasons.Refund, Assert.Single(alone.RowIssues).Code);
        var issue = Assert.Single(both.RowIssues);
        Assert.Equal((2, Reasons.Refund), (issue.RowNumber, issue.Code));
        Assert.Null(both.Status);
    }

    [Theory]
    [InlineData("Cargo", "Abono", false)]
    [InlineData("Cargo", "Abono", true)]
    [InlineData("Debit", "Credit", false)]
    [InlineData("Debit", "Credit", true)]
    public void A_positive_of_a_column_with_both_signs_is_accepted(string charge, string credit, bool sent)
    {
        var result = ProposeRows(ChargeFile(charge, credit, "300,00", "45,13", "-15,20", "60,07"), sent, 0);

        Assert.Equal(45.13m, Proposed(result).Total);
    }

    [Theory]
    [InlineData("Cargo", "Abono", false)]
    [InlineData("Cargo", "Abono", true)]
    [InlineData("Debit", "Credit", false)]
    [InlineData("Debit", "Credit", true)]
    public void A_column_with_only_negatives_still_holds_charges(string charge, string credit, bool sent)
    {
        // Zeros, empty and unreadable cells do not count, and neither does the sign of the credit column.
        var content = ChargeFile(charge, credit, "300,00", "-45,13", "-1.234,56", "0,00", "texto ficticio", "");

        var result = ProposeRows(content, sent, 0, 1);

        Assert.Equal(1279.69m,Proposed(result).Total);
        Register(result.Status!.Proposal);
        Assert.Equal(new[] { 45.13m, 1234.56m }, _f.Expenses().Select(e => e.Amount));
    }

    [Theory]
    [InlineData("Cargo", "Abono", false)]
    [InlineData("Cargo", "Abono", true)]
    [InlineData("Debit", "Credit", false)]
    [InlineData("Debit", "Credit", true)]
    public void A_column_with_only_positives_holds_charges(string charge, string credit, bool sent)
    {
        // A negative in the credit column and a negative zero in the charge column do not make it mixed.
        var content = ChargeFile(charge, credit, "-300,00", "45,13", "1.234,56", "-0,00", "0,00", "texto ficticio");

        var result = ProposeRows(content, sent, 0, 1);

        Assert.Equal(1279.69m, Proposed(result).Total);
    }

    // ---- A charge column mapped as the amount, or next to an amount column ----

    private ExpenseRegistrationResult ProposeMapped(byte[] content, BankColumnMapping? mapping, int index)
    {
        using var db = _f.Open();
        var preview = BankImportPreviewService.PreviewFromDb(db, "a.csv", content,
            new BankImportPreviewOptions { PropertyId = _f.PropertyId, MappingOverride = mapping }, _f.MappingsPath);
        Assert.True(preview.Ok, preview.ErrorMessage);
        return _f.Client.ProposeStatement(new StatementExpenseRequest(
            _f.PropertyId, "a.csv", content, new[] { _f.Select(preview.Rows[index]) }, MappingOverride: mapping));
    }

    private static void AssertRefused(string reason, ExpenseRegistrationResult result)
    {
        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Null(result.Status);
        Assert.Equal(reason, Assert.Single(result.RowIssues).Code);
    }

    [Fact]
    public void A_charge_column_mapped_as_the_amount_refuses_the_negative_as_refund_and_the_positive_as_income()
    {
        var content = Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo\n02/12/2026;Movimiento Lira;45,13\n03/12/2026;Movimiento Nimbo;-15,20\n");
        var mapping = new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            AmountColumnIndex = 2,
            DebitIsNegative = true
        };

        AssertRefused(Reasons.Income, ProposeMapped(content, mapping, 0));
        AssertRefused(Reasons.Refund, ProposeMapped(content, mapping, 1));
    }

    private static byte[] ChargeAndAmountFile(params (string Charge, string Amount)[] rows) =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Importe\n" +
            string.Concat(rows.Select((r, i) => $"0{i + 1}/12/2026;Movimiento Lira {i};{r.Charge};{r.Amount}\n")));

    private static BankColumnMapping? ChargeAndAmount(bool sent) => sent
        ? new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            DebitColumnIndex = 2,
            AmountColumnIndex = 3,
            DebitIsNegative = true
        }
        : null;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_both_signs_in_each_column_an_empty_charge_cell_takes_the_amount_cell(bool sent)
    {
        var content = ChargeAndAmountFile(("45,13", ""), ("-15,20", ""), ("", "-30,07"), ("", "12,50"), ("60,07", ""));
        var mapping = ChargeAndAmount(sent);

        Assert.Equal(45.13m, Proposed(ProposeMapped(content, mapping, 0)).Total);
        AssertRefused(Reasons.Refund, ProposeMapped(content, mapping, 1));
        // The mixed signs of the charge column do not turn a charge of the amount column into a refund.
        Assert.Equal(30.07m, Proposed(ProposeMapped(content, mapping, 2)).Total);
        AssertRefused(Reasons.Income, ProposeMapped(content, mapping, 3));
    }

    [Theory]
    [InlineData(false, "45,13")]
    [InlineData(true, "45,13")]
    [InlineData(false, "-45,13")]
    [InlineData(true, "-45,13")]
    public void A_charge_column_with_one_sign_stays_charges_whatever_the_signs_of_the_amount_column(bool sent, string charge)
    {
        var content = ChargeAndAmountFile((charge, ""), ("", "-30,07"), ("", "12,50"));
        var mapping = ChargeAndAmount(sent);

        Assert.Equal(45.13m, Proposed(ProposeMapped(content, mapping, 0)).Total);
        Assert.Equal(30.07m, Proposed(ProposeMapped(content, mapping, 1)).Total);
        AssertRefused(Reasons.Income, ProposeMapped(content, mapping, 2));
    }

    [Theory]
    [InlineData("Cargo")]
    [InlineData("Debit")]
    public void A_charge_column_without_a_credit_column_follows_the_same_rule(string charge)
    {
        var mixed = Encoding.UTF8.GetBytes(
            $"Fecha;Concepto;{charge}\n02/12/2026;Movimiento Lira;45,13\n03/12/2026;Movimiento Nimbo;-15,20\n");
        var rows = _f.Preview("a.csv", mixed).Rows;

        var result = _f.ProposeStatement("a.csv", mixed, _f.Select(rows[1]));

        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Equal(Reasons.Refund, Assert.Single(result.RowIssues).Code);
    }

    // ---- The bank text joins concept, movement and notes ----

    private static byte[] ThreeColumnFile(params (string Concept, string Movement, string Notes)[] rows) =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Movimiento;Importe;Divisa;Observaciones\n" +
            string.Concat(rows.Select((r, i) => $"0{i + 2}/12/2026;{r.Concept};{r.Movement};-45,13;EUR;{r.Notes}\n")));

    [Theory]
    [InlineData("Recibo", "", BankText, "Recibo | Compañía Ficticia SA")]
    [InlineData("Recibo", BankText, "", "Recibo | Compañía Ficticia SA")]
    [InlineData("Recibo", "Adeudo", BankText, "Recibo | Adeudo | Compañía Ficticia SA")]
    [InlineData("Recibo", "RECIBO", BankText, "Recibo | Compañía Ficticia SA")]
    [InlineData("Recibo", BankText, "compañía  ficticia sa", "Recibo | Compañía Ficticia SA")]
    [InlineData(BankText, BankText, BankText, BankText)]
    [InlineData("", "Adeudo", BankText, "Adeudo | Compañía Ficticia SA")]
    [InlineData("   ", BankText, "COMPAÑÍA FICTICIA SA", BankText)]
    [InlineData("", "", BankText, BankText)]
    [InlineData("", BankText, "", BankText)]
    public void The_notes_join_the_bank_columns_without_empty_or_repeated_texts(
        string concept, string movement, string notes, string expected)
    {
        var proposal = Proposed(ProposeOne(ThreeColumnFile((concept, movement, notes)), NewConcept));

        Assert.Equal(expected, Assert.Single(proposal.Rows).Notes);
        Register(proposal);
        Assert.Equal(expected, Assert.Single(_f.Expenses()).Notes);
    }

    [Theory]
    [InlineData("Recibo", "", BankText)]
    [InlineData("Recibo", BankText, "")]
    [InlineData("", "Adeudo", BankText)]
    public void With_an_unchanged_concept_the_joined_text_is_not_saved(string concept, string movement, string notes)
    {
        var content = ThreeColumnFile((concept, movement, notes));

        var proposal = Proposed(ProposeOne(content, null));

        Assert.Null(Assert.Single(proposal.Rows).Notes);
    }

    public static IEnumerable<object?[]> GenericConceptRows()
    {
        foreach (var (concept, movement, notes) in new[]
                 { ("Recibo", "", BankText), ("Recibo", BankText, ""), ("", "Recibo", BankText) })
        {
            foreach (var (year, month) in new[] { (2026, 11), (2026, 12), (2027, 1) })
            {
                foreach (var sent in new[] { null, "Recibo Lira" })
                    yield return new object?[] { concept, movement, notes, sent, year, month };
            }
        }
    }

    [Theory]
    [MemberData(nameof(GenericConceptRows))]
    public void A_generic_concept_row_registered_with_another_concept_is_a_duplicate(
        string concept, string movement, string notes, string? sent, int year, int month)
    {
        var content = ThreeColumnFile((concept, movement, notes));
        var first = Proposed(ProposeOne(content, NewConcept));
        Assert.Equal($"Recibo | {BankText}", Assert.Single(first.Rows).Notes);
        Register(first);

        var refused = ProposeOne(content, sent, year: year, month: month);

        Assert.Equal(Codes.DuplicateNotAccepted, refused.ErrorCode);
        Assert.Null(refused.Status);
        Register(Proposed(ProposeOne(content, sent, acceptDuplicate: true, year: year, month: month)));
        Assert.Equal(2, _f.Expenses().Count);
    }

    // ---- Charge headers that the detector does not know, mapped as the amount ----

    private static byte[] AmountFile(string header, params string[] amounts) =>
        Encoding.UTF8.GetBytes(
            $"Fecha;Concepto;{header}\n" +
            string.Concat(amounts.Select((a, i) => $"0{i + 1}/12/2026;Movimiento Lira {i};{a}\n")));

    private static BankColumnMapping AsAmount() => new()
    {
        OperationDateColumnIndex = 0,
        ConceptColumnIndex = 1,
        AmountColumnIndex = 2,
        DebitIsNegative = true
    };

    [Theory]
    [InlineData("Cargo (EUR)")]
    [InlineData("Cargo EUR")]
    [InlineData("Débito")]
    [InlineData("Adeudos")]
    public void An_unknown_charge_header_with_both_signs_refuses_every_amount(string header)
    {
        var content = AmountFile(header, "45,13", "-15,20");

        AssertRefused(Reasons.Income, ProposeMapped(content, AsAmount(), 0));
        AssertRefused(Reasons.Refund, ProposeMapped(content, AsAmount(), 1));
    }

    [Theory]
    [InlineData("Cargo (EUR)")]
    [InlineData("Cargo EUR")]
    [InlineData("Débito")]
    [InlineData("Adeudos")]
    public void An_unknown_charge_header_with_only_negatives_holds_charges(string header)
    {
        var content = AmountFile(header, "-45,13", "-1.234,56", "0,00", "");

        Assert.Equal(45.13m, Proposed(ProposeMapped(content, AsAmount(), 0)).Total);
        Assert.Equal(1234.56m, Proposed(ProposeMapped(content, AsAmount(), 1)).Total);
    }

    [Fact]
    public void A_charge_and_credit_column_keeps_its_negatives_as_charges()
    {
        var content = AmountFile("Cargo/Abono", "-45,13", "15,20");

        Assert.Equal(45.13m, Proposed(ProposeMapped(content, AsAmount(), 0)).Total);
        AssertRefused(Reasons.Income, ProposeMapped(content, AsAmount(), 1));
    }

    [Fact]
    public void A_charge_and_credit_column_without_negatives_is_still_refused()
    {
        var result = ProposeMapped(AmountFile("Cargo/Abono", "45,13", "15,20"), AsAmount(), 0);

        Assert.Equal(Codes.InvalidRows, result.ErrorCode);
        Assert.Null(result.Status);
    }

    // ---- "Cargo" mapped as the amount with positive charges, next to a credit column ----

    [Theory]
    [InlineData(false, "45,13")]
    [InlineData(true, "45,13")]
    [InlineData(false, "-30,07")]
    [InlineData(true, "-30,07")]
    public void With_positive_charges_the_negatives_of_the_charge_column_are_refused_as_income(bool mapCredit, string other)
    {
        var content = Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono\n02/12/2026;Movimiento Lira;-15,20;\n" +
            $"03/12/2026;Movimiento Nimbo;{other};\n04/12/2026;Movimiento Orion;;300,00\n" +
            // A second positive keeps the positives as the majority; with two negatives there is no tie to break.
            (other.StartsWith('-') ? string.Empty : "05/12/2026;Movimiento Vega;60,07;\n"));
        var mapping = new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            AmountColumnIndex = 2,
            CreditColumnIndex = mapCredit ? 3 : null,
            DebitIsNegative = false
        };

        AssertRefused(Reasons.Income, ProposeMapped(content, mapping, 0));
        if (other.StartsWith('-'))
            AssertRefused(Reasons.Income, ProposeMapped(content, mapping, 1));
        else
            Assert.Equal(45.13m, Proposed(ProposeMapped(content, mapping, 1)).Total);
    }

    // ---- Two different charges of the same amount ----

    private static byte[] TwoCharges(string movement) =>
        ThreeColumnFile(("Comercio Lira", movement, ""), ("Gestora Nimbo", movement, ""));

    [Theory]
    [InlineData("Domiciliación", true)]
    [InlineData("Compra", false)]
    public void A_charge_registered_with_another_concept_compares_its_movement(string movement, bool isDuplicate)
    {
        var content = TwoCharges(movement);
        var rows = _f.Preview("a.csv", content).Rows;
        Register(Proposed(_f.ProposeStatement("a.csv", content, _f.Select(rows[0], NewConcept))));

        var second = _f.ProposeStatement("a.csv", content, _f.Select(rows[1]));

        if (!isDuplicate)
        {
            Assert.Equal(45.13m, Proposed(second).Total);
            return;
        }
        Assert.Equal(Codes.DuplicateNotAccepted, second.ErrorCode);
        Assert.Null(second.Status);
        Proposed(_f.ProposeStatement("a.csv", content, _f.Select(rows[1], acceptDuplicate: true)));
    }

    [Theory]
    [InlineData("Domiciliación", true)]
    [InlineData("Compra", false)]
    public void Two_charges_of_the_same_proposal_compare_their_movement(string movement, bool isDuplicate)
    {
        var content = TwoCharges(movement);
        var rows = _f.Preview("a.csv", content).Rows;

        var result = _f.ProposeStatement("a.csv", content, _f.Select(rows[0]), _f.Select(rows[1]));

        if (!isDuplicate)
        {
            Assert.Equal(90.26m, Proposed(result).Total);
            return;
        }
        Assert.Equal(Codes.DuplicateNotAccepted, result.ErrorCode);
        Assert.Null(result.Status);
        var accepted = _f.ProposeStatement("a.csv", content,
            _f.Select(rows[0], acceptDuplicate: true), _f.Select(rows[1], acceptDuplicate: true));
        Assert.Equal(90.26m, Proposed(accepted).Total);
    }

    // ---- P-058: the majority sign of the whole file holds the charges ----

    private static void AssertNotProposed(ExpenseRegistrationResult result)
    {
        Assert.False(result.Ok, ExpenseFixture.Describe(result));
        Assert.Null(result.Status);
    }

    private static void AssertTie(ExpenseRegistrationResult result)
    {
        AssertNotProposed(result);
        Assert.Contains("propose_single_expense",
            string.Join("\n", result.RowIssues.Select(i => i.Message).Prepend(result.ErrorMessage)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_a_positive_majority_only_the_positives_are_admitted(bool sent)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00", "45,13", "-15,20", "60,07");

        Assert.Equal(45.13m, Proposed(ProposeRows(content, sent, 0)).Total);
        AssertRefused(Reasons.Refund, ProposeRows(content, sent, 1));
        Assert.Equal(60.07m, Proposed(ProposeRows(content, sent, 2)).Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_a_negative_majority_only_the_negatives_are_admitted(bool sent)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00", "-45,13", "15,20", "-1.234,56");

        AssertRefused(Reasons.Refund, ProposeRows(content, sent, 1));
        Assert.Equal(1279.69m, Proposed(ProposeRows(content, sent, 0, 2)).Total);
    }

    [Theory]
    [InlineData(false, "45,13", "-15,20")]
    [InlineData(true, "45,13", "-15,20")]
    [InlineData(false, "-45,13", "15,20")]
    [InlineData(true, "-45,13", "15,20")]
    public void With_a_tie_no_row_of_the_column_is_admitted(bool sent, string first, string second)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00", first, second);

        AssertTie(ProposeRows(content, sent, 0));
        AssertTie(ProposeRows(content, sent, 1));
        AssertTie(ProposeRows(content, sent, 0, 1));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "-")]
    [InlineData(true, "-")]
    public void A_column_with_one_sign_and_several_rows_admits_all_of_them(bool sent, string sign)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00", $"{sign}45,13", $"{sign}15,20", $"{sign}60,07");

        Assert.Equal(120.40m, Proposed(ProposeRows(content, sent, 0, 1, 2)).Total);
    }

    [Theory]
    [InlineData(false, "-45,13", "-60,07", "15,20", "0,00", "+0,00")]
    [InlineData(true, "-45,13", "-60,07", "15,20", "0,00", "+0,00")]
    [InlineData(false, "45,13", "60,07", "-15,20", "-0,00", "(0,00)")]
    [InlineData(true, "45,13", "60,07", "-15,20", "-0,00", "(0,00)")]
    public void Zeros_and_unreadable_cells_do_not_change_the_majority(
        bool sent, string first, string second, string minority, string zero, string otherZero)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00",
            first, second, minority, zero, zero, otherZero, "texto ficticio 9", "");

        AssertRefused(Reasons.Refund, ProposeRows(content, sent, 2));
        Assert.Equal(105.20m, Proposed(ProposeRows(content, sent, 0, 1)).Total);
    }

    [Theory]
    [InlineData(false, "0,00")]
    [InlineData(true, "0,00")]
    [InlineData(false, "-0,00")]
    [InlineData(true, "-0,00")]
    public void Zeros_and_unreadable_cells_do_not_break_a_tie(bool sent, string zero)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00",
            "45,13", "-15,20", zero, zero, zero, "texto ficticio 9", "");

        AssertTie(ProposeRows(content, sent, 0));
        AssertTie(ProposeRows(content, sent, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_majority_counts_the_rows_of_the_file_that_are_not_selected(bool sent)
    {
        var content = ChargeFile("Cargo", "Abono", "300,00", "15,20", "-45,13", "-60,07", "-30,07");

        AssertRefused(Reasons.Refund, ProposeRows(content, sent, 0));
        // Rows 0 and 1 alone would be a tie, but the file has one positive and three negatives.
        var issue = Assert.Single(ProposeRows(content, sent, 0, 1).RowIssues);
        Assert.Equal((1, Reasons.Refund), (issue.RowNumber, issue.Code));
        Assert.Equal(45.13m, Proposed(ProposeRows(content, sent, 1)).Total);
    }

    [Theory]
    [InlineData("Cargo (EUR)")]
    [InlineData("Débito")]
    public void A_column_mapped_as_the_amount_with_a_negative_majority_admits_the_negatives(string header)
    {
        var content = AmountFile(header, "15,20", "-45,13", "-60,07", "0,00", "0,00", "texto ficticio", "");

        // The positive is income for the sign of the mapping and a refund for the majority: no reason code is fixed.
        AssertNotProposed(ProposeMapped(content, AsAmount(), 0));
        Assert.Equal(45.13m, Proposed(ProposeMapped(content, AsAmount(), 1)).Total);
        Assert.Equal(60.07m, Proposed(ProposeMapped(content, AsAmount(), 2)).Total);
    }

    [Theory]
    [InlineData("Cargo (EUR)")]
    [InlineData("Débito")]
    public void A_column_mapped_as_the_amount_with_a_positive_majority_admits_no_row(string header)
    {
        var content = AmountFile(header, "45,13", "60,07", "-15,20");

        AssertRefused(Reasons.Income, ProposeMapped(content, AsAmount(), 0));
        AssertRefused(Reasons.Income, ProposeMapped(content, AsAmount(), 1));
        AssertRefused(Reasons.Refund, ProposeMapped(content, AsAmount(), 2));
    }

    [Theory]
    [InlineData("Cargo (EUR)")]
    [InlineData("Débito")]
    public void A_column_mapped_as_the_amount_with_a_tie_admits_no_row(string header)
    {
        var content = AmountFile(header, "45,13", "-15,20", "0,00", "texto ficticio");

        AssertNotProposed(ProposeMapped(content, AsAmount(), 0));
        AssertTie(ProposeMapped(content, AsAmount(), 1));
    }

    [Theory]
    [InlineData("Cargo (EUR)")]
    [InlineData("Débito")]
    public void A_tie_in_a_column_mapped_as_the_amount_also_explains_itself_on_the_positive_row(string header)
    {
        var content = AmountFile(header, "45,13", "-15,20", "0,00", "texto ficticio");

        AssertTie(ProposeMapped(content, AsAmount(), 0));
    }

    /// <summary>All the positives come first, so only a count of every row finds that the negatives are more.</summary>
    private static byte[] LongChargeFile(int positives, int negatives) =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono;Divisa\n" +
            string.Concat(Enumerable.Range(0, positives + negatives).Select(i =>
                $"02/12/2026;Movimiento Lira {i};{(i < positives ? string.Empty : "-")}{10 + i},13;;EUR\n")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_majority_of_a_long_file_is_decided_with_all_its_rows(bool sent)
    {
        var content = LongChargeFile(positives: 1500, negatives: 1501);

        AssertRefused(Reasons.Refund, ProposeRows(content, sent, 0));
        Assert.Equal(1510.13m, Proposed(ProposeRows(content, sent, 1500)).Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_longer_than_the_rows_read_does_not_admit_the_minority_sign_of_the_whole_file(bool sent)
    {
        // The reader stops at MaxRowsPerSheet, where the positives are still the majority of what it has read.
        int positives = BankSpreadsheetReader.MaxRowsPerSheet / 2 + 100;
        var content = LongChargeFile(positives, positives + 1);

        // A positive row is a refund in the whole file. Refusing the whole file would also be right.
        AssertNotProposed(ProposeRows(content, sent, 0));
    }

    /// <summary>Header plus <paramref name="dataRows"/> charges, all with the same sign, then the given tail.</summary>
    private static byte[] OneSignFile(int dataRows, string sign, string tail = "") =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono;Divisa\n" +
            string.Concat(Enumerable.Range(0, dataRows).Select(i =>
                $"02/12/2026;Movimiento Lira {i};{sign}{10 + i},13;;EUR\n")) +
            tail);

    /// <summary>Like <see cref="OneSignFile"/>, with negative charges and no currency column, for <see cref="AsAmount"/>.</summary>
    private static byte[] NegativeAmountFile(int dataRows, string tail = "") =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo\n" +
            string.Concat(Enumerable.Range(0, dataRows).Select(i =>
                $"02/12/2026;Movimiento Lira {i};-{10 + i},13\n")) +
            tail);

    private static void AssertTooLong(ExpenseRegistrationResult result)
    {
        AssertNotProposed(result);
        var message = Assert.Single(result.RowIssues).Message;
        Assert.Contains("shorter statement", message);
        Assert.Contains("propose_single_expense", message);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "-")]
    [InlineData(true, "-")]
    public void A_long_file_admits_no_charge_row_even_if_what_is_read_has_one_sign(bool sent, string sign)
    {
        // With the header, these data rows are one more than the reader reads.
        var content = OneSignFile(BankSpreadsheetReader.MaxRowsPerSheet, sign);

        var first = ProposeRows(content, sent, 0);
        AssertTooLong(first);
        Assert.Equal(Reasons.Refund, Assert.Single(first.RowIssues).Code);
        AssertTooLong(ProposeRows(content, sent, BankSpreadsheetReader.MaxRowsPerSheet - 2));
    }

    [Fact]
    public void A_long_file_admits_no_row_of_a_charge_column_mapped_as_the_amount()
    {
        var content = NegativeAmountFile(BankSpreadsheetReader.MaxRowsPerSheet);

        AssertTooLong(ProposeMapped(content, AsAmount(), 0));
    }

    [Theory]
    [InlineData(false, "", "")]
    [InlineData(true, "", "")]
    [InlineData(false, "-", "\n\n;;;;\n   \n ; ; ; ; \n")]
    [InlineData(true, "-", "\n\n;;;;\n   \n ; ; ; ; \n")]
    public void A_file_with_exactly_the_rows_read_still_admits_its_charges(bool sent, string sign, string tail)
    {
        // The header counts as one of the rows read, and the empty rows after the limit do not count.
        int dataRows = BankSpreadsheetReader.MaxRowsPerSheet - 1;
        var content = OneSignFile(dataRows, sign, tail);

        Assert.Equal(10.13m, Proposed(ProposeRows(content, sent, 0)).Total);
        Assert.Equal(10 + dataRows - 1 + 0.13m, Proposed(ProposeRows(content, sent, dataRows - 1)).Total);
    }

    [Fact]
    public void A_file_with_exactly_the_rows_read_still_admits_a_charge_column_mapped_as_the_amount()
    {
        var content = NegativeAmountFile(BankSpreadsheetReader.MaxRowsPerSheet - 1, ";;\n");

        Assert.Equal(10.13m, Proposed(ProposeMapped(content, AsAmount(), 0)).Total);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void An_xlsx_admits_charges_only_if_no_row_with_content_is_left_unread(int extraRows, bool truncated)
    {
        int dataRows = BankSpreadsheetReader.MaxRowsPerSheet - 1 + extraRows;
        var rows = new List<(int, string[])> { (1, new[] { "Fecha", "Concepto", "Cargo", "Divisa" }) };
        rows.AddRange(Enumerable.Range(0, dataRows).Select(i =>
            (i + 2, new[] { "02/12/2026", $"Movimiento Lira {i}", $"{10 + i},13", "EUR" })));
        rows.Add((dataRows + 2, new[] { "", "", "", "" }));
        var content = BankStatementImportPreviewTests.BuildSyntheticXlsx(("Movimientos", rows));

        var row = _f.Preview("a.xlsx", content).Rows[0];
        var result = _f.ProposeStatement("a.xlsx", content, _f.Select(row));

        if (truncated)
            AssertTooLong(result);
        else
            Assert.Equal(10.13m, Proposed(result).Total);
    }

    [Fact]
    public void With_positive_charges_mapped_and_a_negative_majority_the_minority_positive_is_not_admitted()
    {
        var content = Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono\n02/12/2026;Movimiento Lira;-15,20;\n03/12/2026;Movimiento Nimbo;-30,07;\n" +
            "04/12/2026;Movimiento Orion;45,13;\n05/12/2026;Movimiento Vega;;300,00\n");
        var mapping = new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            AmountColumnIndex = 2,
            CreditColumnIndex = 3,
            DebitIsNegative = false
        };

        for (int i = 0; i < 3; i++)
            AssertNotProposed(ProposeMapped(content, mapping, i));
    }
}
