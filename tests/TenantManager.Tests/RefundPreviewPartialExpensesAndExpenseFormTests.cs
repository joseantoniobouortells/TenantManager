using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.BankImport;
using TenantManager.Core.Services.PaymentRegistration;
using TenantManager.Mcp;
using Reasons = TenantManager.Core.Services.ExpenseRegistration.ExpenseReasonCodes;
using Kind = TenantManager.Core.Services.BankImport.BankMovementClassification;

namespace TenantManager.Tests;

/// <summary>P-063, rule 1: the preview applies the same sign rule as the proposal to a charge column.</summary>
public class ChargeColumnPreviewTests : IDisposable
{
    private const string TieMessage =
        "The charge column has as many positive as negative amounts, so it is not possible to know which ones are charges " +
        "and none can be registered from the file. Use propose_single_expense for the charges that the user confirms.";

    private readonly ExpenseFixture _f = new();

    public void Dispose() => _f.Dispose();

    /// <summary>One row per charge cell and a last row that only has a credit.</summary>
    private static byte[] File(params string[] charges) =>
        Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo;Abono;Divisa\n" +
            string.Concat(charges.Select((c, i) => $"{i + 1:00}/12/2026;Movimiento Lira {i};{c};;EUR\n")) +
            "20/12/2026;Movimiento Nimbo;;300,00;EUR\n");

    private BankImportPreviewResult Preview(byte[] content, BankColumnMapping? mapping = null, string? filter = null)
    {
        using var db = _f.Open();
        var preview = BankImportPreviewService.PreviewFromDb(db, "a.csv", content,
            new BankImportPreviewOptions { PropertyId = _f.PropertyId, MappingOverride = mapping, RelevanceFilter = filter },
            _f.MappingsPath);
        Assert.True(preview.Ok, preview.ErrorMessage);
        return preview;
    }

    /// <summary>Every row, proposed alone: a row refused by the proposal is never a candidate of the preview.</summary>
    private void AssertAgreement(byte[] content, BankColumnMapping? mapping = null)
    {
        foreach (var row in Preview(content, mapping).Rows)
        {
            var result = _f.Client.ProposeStatement(new Core.Services.ExpenseRegistration.StatementExpenseRequest(
                _f.PropertyId, "a.csv", content, new[] { _f.Select(row) }, MappingOverride: mapping));

            Assert.Equal(row.Classification == Kind.CandidateExpense, result.Ok);
            if (result.Ok) continue;
            var issue = Assert.Single(result.RowIssues);
            if (row.Classification == Kind.RefundOrReversal)
            {
                Assert.Equal(Reasons.Refund, issue.Code);
                Assert.Contains(issue.Message, row.ReviewReasons);
            }
        }
    }

    [Theory]
    [InlineData("-45,13", "-30,00", "12,00", "Most amounts of the charge column are negative, so this positive amount is a refund and cannot be registered as an expense.")]
    [InlineData("45,13", "30,00", "-12,00", "Most amounts of the charge column are positive, so this negative amount is a refund and cannot be registered as an expense.")]
    public void The_minority_sign_is_a_refund_outside_the_expenses(string first, string second, string refund, string message)
    {
        var content = File(first, second, refund);

        var preview = Preview(content);

        Assert.Equal(
            new[] { Kind.CandidateExpense, Kind.CandidateExpense, Kind.RefundOrReversal, Kind.IncomeOrCredit },
            preview.Rows.Select(r => r.Classification));
        var summary = preview.Summary!;
        Assert.Equal((2, 1, 0), (summary.CandidateExpenses, summary.RefundsOrReversals, summary.AmbiguousRows));
        Assert.Equal(2, summary.LikelyPropertyExpenses + summary.UncertainRelevanceExpenses);
        Assert.Equal(BankPropertyRelevance.NotAnExpense, preview.Rows[2].PropertyRelevance);
        Assert.Equal(12.00m, preview.Rows[2].AbsoluteAmount);
        Assert.Contains(message, preview.Rows[2].ReviewReasons);

        var filtered = Preview(content, filter: "CandidateExpensesOnly");
        Assert.Equal(preview.Rows.Take(2).Select(r => r.RowFingerprint), filtered.Rows.Select(r => r.RowFingerprint));

        var refused = _f.ProposeStatement("a.csv", content, _f.Select(preview.Rows[2]));
        var issue = Assert.Single(refused.RowIssues);
        Assert.Equal((Reasons.Refund, message), (issue.Code, issue.Message));
        AssertAgreement(content);
    }

    [Theory]
    [InlineData("-45,13", "12,00")]
    [InlineData("45,13", "-12,00")]
    public void With_a_tie_the_rows_of_the_column_are_ambiguous_with_their_reason(string first, string second)
    {
        var content = File(first, second, "0,00");

        var preview = Preview(content);

        Assert.All(preview.Rows.Take(2), r =>
        {
            Assert.Equal(Kind.Ambiguous, r.Classification);
            Assert.True(r.NeedsReview);
            Assert.Contains(TieMessage, r.ReviewReasons);
        });
        Assert.Equal((0, 0), (preview.Summary!.CandidateExpenses, preview.Summary.RefundsOrReversals));
        Assert.Empty(Preview(content, filter: "CandidateExpensesOnly").Rows);
        foreach (var row in preview.Rows.Take(2))
        {
            var issue = Assert.Single(_f.ProposeStatement("a.csv", content, _f.Select(row)).RowIssues);
            Assert.Equal((Reasons.Refund, TieMessage), (issue.Code, issue.Message));
        }
    }

    [Fact]
    public void A_truncated_file_has_only_ambiguous_charges()
    {
        var content = Encoding.UTF8.GetBytes(
            "Fecha;Concepto;Cargo\n" +
            string.Concat(Enumerable.Range(0, 10_005).Select(i => $"02/12/2026;Movimiento Lira {i % 7};-{i + 1},13\n")));

        var preview = Preview(content);

        Assert.Equal(0, preview.Summary!.CandidateExpenses);
        Assert.Equal(preview.Rows.Count, preview.Summary.AmbiguousRows);
        Assert.Contains(preview.Rows[0].ReviewReasons, r => r.Contains("rows that can be read"));
        var issue = Assert.Single(_f.ProposeStatement("a.csv", content, _f.Select(preview.Rows[0])).RowIssues);
        Assert.Contains(issue.Message, preview.Rows[0].ReviewReasons);
    }

    [Theory]
    [InlineData("-")]
    [InlineData("")]
    public void With_a_single_sign_every_charge_is_still_a_candidate(string sign)
    {
        var content = File($"{sign}45,13", $"{sign}30,07", $"{sign}1.234,56");

        Assert.Equal(3, Preview(content).Summary!.CandidateExpenses);
        AssertAgreement(content);
    }

    [Theory]
    [InlineData("-45,13", "-30,00", "12,00")]
    [InlineData("45,13", "30,00", "-12,00")]
    [InlineData("45,13", "-12,00", "0,00")]
    public void Preview_and_proposal_agree_with_a_charge_column_mapped_as_the_amount(string first, string second, string third)
    {
        var content = Encoding.UTF8.GetBytes(
            $"Fecha;Concepto;Cargo\n02/12/2026;Movimiento Lira;{first}\n03/12/2026;Movimiento Nimbo;{second}\n" +
            $"04/12/2026;Movimiento Orion;{third}\n");

        AssertAgreement(content, new BankColumnMapping
        {
            OperationDateColumnIndex = 0,
            ConceptColumnIndex = 1,
            AmountColumnIndex = 2,
            DebitIsNegative = true
        });
    }

    [Fact]
    public void The_fingerprint_of_a_row_does_not_depend_on_the_rule()
    {
        // The same last charge row, in a file where it is a refund and in one where it is a charge.
        var mixed = Preview(File("-45,13", "-30,00", "12,00")).Rows[2];
        var single = Preview(File("45,13", "30,00", "12,00")).Rows[2];

        Assert.Equal((Kind.RefundOrReversal, Kind.CandidateExpense), (mixed.Classification, single.Classification));
        Assert.Equal(single.RowFingerprint, mixed.RowFingerprint);
    }

    [Theory]
    [InlineData("-45,13", "-30,00", "30,00")]
    [InlineData("45,13", "30,00", "-30,00")]
    [InlineData("0,00", "30,00", "-30,00")]
    public void A_charge_and_its_refund_are_not_duplicates(string other, string charge, string refund)
    {
        var content = Encoding.UTF8.GetBytes(
            $"Fecha;Concepto;Cargo\n01/12/2026;Movimiento Orion;{other}\n" +
            $"02/12/2026;Compra Lira;{charge}\n02/12/2026;Compra Lira;{refund}\n");

        var rows = Preview(content).Rows;

        Assert.All(rows.Skip(1), r =>
        {
            Assert.Empty(r.ProbableDuplicates);
            Assert.Single(r.PotentialReversalPairs);
        });
    }
}

/// <summary>
/// P-063, rule 2: completing a partial payment warns if the expenses calculated now are not the stored ones. Rent 320.00
/// and 25 % of the expenses, except Internet, attributed at 0 %.
/// </summary>
public class PartialPaymentExpenseDifferenceTests : IDisposable
{
    private readonly PaymentFixture _f = new();

    public PartialPaymentExpenseDifferenceTests() => _f.Contract(c =>
    {
        c.ExpensePaymentType = ExpensePaymentType.Variable;
        c.VariableExpensePercentage = 25m;
        c.ExpenseOverrides.Add(new ContractExpensePercentageOverride { CategoryId = _f.Db.NetId, Percentage = 0m });
    });

    public void Dispose() => _f.Dispose();

    private static decimal Money(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private void Invoice(int categoryId, string amount) => _f.Db.Edit(db => db.ExpenseInvoices.Add(new ExpenseInvoice
    {
        PropertyId = _f.PropertyId,
        CategoryId = categoryId,
        Concept = "Suministro Nimbo",
        Amount = Money(amount),
        Year = 2026,
        Month = 12
    }));

    private void RemoveInvoices() => _f.Db.Edit(db => db.ExpenseInvoices.RemoveRange(db.ExpenseInvoices));

    private void Partial(string expense) => _f.AddPayment(12, 100.10m, expense: Money(expense));

    private PaymentConfirmationViewModel Window(PaymentProposal proposal) =>
        new(proposal, _f.Coordinator, _ => { }, () => _f.Db.Now);

    private JsonElement Answer()
    {
        var text = new PaymentRegistrationMcpTools(_f.Client)
            .ProposePayment(_f.PropertyId, _f.TenantId, 2026, 12, 10.01m, "2026-12-28");
        var json = JsonDocument.Parse(text).RootElement.Clone();
        Assert.True(json.GetProperty("ok").GetBoolean(), text);
        return json.GetProperty("proposal");
    }

    private static decimal? Calculated(JsonElement proposal)
    {
        var value = proposal.GetProperty("calculatedExpenseAmount");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetDecimal();
    }

    [Theory]
    [InlineData("10.00", "100.10", "25.03")]
    [InlineData("40.15", "100.10", "25.03")]
    [InlineData("12.34", null, "0.00")]
    [InlineData("0.00", "100.10", "25.03")]
    public async Task A_difference_warns_with_both_amounts_and_keeps_the_stored_one(string stored, string? invoice, string calculated)
    {
        Partial(stored);
        if (invoice != null) Invoice(_f.Db.PowerId, invoice);

        var answer = Answer();

        Assert.Equal(Money(calculated), Calculated(answer));
        var notice = answer.GetProperty("expenseDifferenceNotice").GetString();
        Assert.Contains(stored + " EUR", notice);
        Assert.Contains(calculated + " EUR", notice);

        var proposal = _f.Await(_f.Request(10.01m));
        var window = Window(proposal);
        Assert.True(window.HasExpenseDifference);
        Assert.Matches(calculated.Replace(".", "[.,]"), window.CalculatedExpenseText);
        Assert.Matches(stored.Replace(".", "[.,]"), window.ExpectedExpenseText);

        await window.AcceptAsync();

        Assert.Equal(PaymentProposalState.Registered, _f.Client.GetStatus(proposal.Id).Status!.State);
        var saved = Assert.Single(_f.Payments());
        Assert.Equal((Money(stored), 110.11m), (saved.ExpectedExpenseAmount, saved.PaidAmount));
    }

    [Fact]
    public void Without_a_difference_there_is_no_warning()
    {
        Partial("25.03");
        Invoice(_f.Db.PowerId, "100.10");

        var answer = Answer();

        Assert.Equal(25.03m, Calculated(answer));
        Assert.Null(answer.GetProperty("expenseDifferenceNotice").GetString());
        Assert.False(Window(_f.Propose(_f.Request(10.01m))).HasExpenseDifference);
    }

    [Fact]
    public void A_new_payment_has_no_calculated_amount_apart_nor_warning()
    {
        Invoice(_f.Db.PowerId, "100.10");

        var answer = Answer();

        Assert.Null(Calculated(answer));
        Assert.Null(answer.GetProperty("expenseDifferenceNotice").GetString());
        var window = Window(_f.Propose(_f.Request(10.01m)));
        Assert.False(window.HasExpenseDifference);
        Assert.Equal(string.Empty, window.CalculatedExpenseText);
    }

    [Theory]
    [InlineData("100.10", "40.00", false)] // it matched and now differs
    [InlineData("50.00", "50.10", false)]  // it differed and now matches
    [InlineData("50.00", "10.00", false)]  // it differed before and after, with another amount
    [InlineData("100.10", null, true)]     // it matched and the invoices are deleted
    public async Task A_change_of_the_calculated_expenses_is_a_conflict_that_writes_nothing(string first, string? added, bool remove)
    {
        Partial("25.03");
        Invoice(_f.Db.PowerId, first);
        var proposal = _f.Await(_f.Request(10.01m));
        var window = Window(proposal);
        if (added != null) Invoice(_f.Db.PowerId, added);
        if (remove) RemoveInvoices();
        var before = _f.Snapshot();

        await window.AcceptAsync();

        var status = _f.Client.GetStatus(proposal.Id).Status!;
        Assert.Equal((PaymentProposalState.Conflict, "invoices_changed"), (status.State, status.ReasonCode));
        Assert.Equal(before, _f.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_invoice_that_does_not_change_the_calculation_is_not_a_conflict(bool chargeable)
    {
        Partial("10.00");
        Invoice(_f.Db.PowerId, "100.10");
        var proposal = _f.Await(_f.Request(10.01m));
        var category = _f.Db.NetId;
        if (!chargeable)
        {
            var other = new ExpenseCategory { Name = "Reforma Ficticia", IsChargeable = false };
            _f.Db.Edit(db => db.ExpenseCategories.Add(other));
            category = other.Id;
        }
        Invoice(category, "77.77");

        var accepted = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(PaymentProposalState.Registered, accepted.Status!.State);
        Assert.Equal(10.00m, Assert.Single(_f.Payments()).ExpectedExpenseAmount);
    }

    [Fact]
    public void With_partial_coverage_of_the_previous_month_nothing_is_calculated_and_it_can_be_completed()
    {
        _f.Contract(c => c.StartDate = PaymentFixture.Day(2026, 11, 15));
        Partial("10.00");
        Invoice(_f.Db.PowerId, "100.10");

        var answer = Answer();

        Assert.Null(Calculated(answer));
        Assert.Null(answer.GetProperty("expenseDifferenceNotice").GetString());
        var proposal = _f.Await(_f.Request(10.01m));
        Assert.False(Window(proposal).HasExpenseDifference);
        Assert.Equal(PaymentProposalState.Registered, _f.Coordinator.Accept(proposal.Id).Status!.State);
    }

    [Fact]
    public void The_window_binds_the_warning_and_both_texts_exist_in_both_languages()
    {
        var window = File.ReadAllText(AppPath("Views", "PaymentConfirmationWindow.axaml"));
        Assert.Contains("IsVisible=\"{Binding HasExpenseDifference}\"", window);
        Assert.Contains("{Binding CalculatedExpenseText}", window);

        foreach (var key in new[] { "PaymentConfirmExpenseDifference", "PaymentConfirmStoredExpense", "PaymentConfirmCalculatedExpense" })
        {
            Assert.Contains($"{{DynamicResource {key}}}", window);
            var texts = new[] { "es", "en" }.Select(language => Assert.Single(
                XDocument.Load(AppPath("Assets", "i18n", language + ".axaml")).Root!.Elements(),
                e => e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == key)).Value).ToList();
            Assert.All(texts, t => Assert.False(string.IsNullOrWhiteSpace(t)));
            Assert.NotEqual(texts[0], texts[1]);
        }
    }

    private static string AppPath(params string[] parts) => Path.GetFullPath(Path.Combine(
        new[] { Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "TenantManager.App" }.Concat(parts).ToArray()));

    private static string ThisFile([CallerFilePath] string path = "") => path;
}

/// <summary>P-063, rules 3 and 4: the form of Expenses.</summary>
public class ExpenseFormAfterDeletionTests : IDisposable
{
    private readonly InvoiceSection _s = new();
    private ExpenseInvoiceListViewModel Vm => _s.As<ExpenseInvoiceListViewModel>();

    public void Dispose() => _s.Dispose();

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Deleting_another_expense_keeps_the_form_and_saving_goes_to_the_right_one(bool isNew, bool listClears)
    {
        if (listClears) _s.SimulateListClear();
        var before = _s.Rows();
        if (isNew) _s.StartNew();
        else _s.StartEdit();
        _s.Type();

        _s.OtherAction();

        Assert.Equal(new[] { _s.TargetId }, _s.Rows().Keys);
        _s.AssertFormKept();
        Assert.Equal(!isNew, Vm.IsEditingExistingInvoice);

        _s.Save();

        var after = _s.Rows();
        Assert.False(Vm.IsEditing);
        Assert.False(Vm.IsEditingExistingInvoice);
        if (isNew)
        {
            Assert.Equal(2, after.Count);
            Assert.Equal(before[_s.TargetId], after[_s.TargetId]);
            Assert.Contains("Gasto Cambiado", after.Single(r => r.Key != _s.TargetId).Value);
        }
        else
        {
            Assert.Equal(_s.TargetId, Assert.Single(after).Key);
            Assert.Contains("Gasto Cambiado", after[_s.TargetId]);
        }
    }

    [Fact]
    public void Deleting_the_open_expense_closes_the_form()
    {
        _s.StartEdit();

        _s.Delete();
        _s.Confirm();

        Assert.False(Vm.IsEditing);
        Assert.False(Vm.IsEditingExistingInvoice);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_deletion_keeps_the_form(bool ofTheOpenOne)
    {
        _s.StartEdit();
        _s.Type();
        _s.Sql("CREATE TRIGGER p063 BEFORE DELETE ON ExpenseInvoices BEGIN SELECT RAISE(ABORT, 'p063'); END");

        if (ofTheOpenOne) _s.Delete();
        else Vm.DeleteInvoiceCommand.Execute(Vm.Invoices.Single(i => i.Id == _s.OtherId));
        _s.Confirm();

        _s.AssertFormKept();
        Assert.True(Vm.IsEditingExistingInvoice);
        Assert.Equal(2, _s.Rows().Count);
    }

    [Fact]
    public void IsEditingExistingInvoice_follows_the_form_and_notifies()
    {
        var changes = 0;
        ((INotifyPropertyChanged)Vm).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Vm.IsEditingExistingInvoice)) changes++;
        };
        void Step(Action action, bool expected)
        {
            var seen = changes;
            var old = Vm.IsEditingExistingInvoice;
            action();
            Assert.Equal(expected, Vm.IsEditingExistingInvoice);
            if (old != expected) Assert.True(changes > seen, "the change was not notified");
        }

        Step(_s.StartNew, false);
        Step(_s.CancelForm, false);
        Step(_s.StartEdit, true);
        Step(_s.StartNew, false);
        Step(_s.CancelForm, false);
        Step(() => Vm.SelectedInvoice = Vm.Invoices.Single(i => i.Id == _s.OtherId), true);
        Step(_s.CancelForm, false);
    }

    [Fact]
    public void The_delete_button_of_the_form_is_bound_to_the_indicator()
    {
        var view = XDocument.Load(Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "TenantManager.App", "Views", "ExpensesView.axaml")));

        var button = Assert.Single(view.Descendants(),
            e => (string?)e.Attribute("Command") == "{Binding ExpenseList.DeleteInvoiceCommand}" &&
                 (string?)e.Attribute("Content") == "{DynamicResource DeleteInvoiceButton}" &&
                 e.Attribute("CommandParameter") == null);

        Assert.Equal("{Binding ExpenseList.IsEditingExistingInvoice}", (string?)button.Attribute("IsVisible"));
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
