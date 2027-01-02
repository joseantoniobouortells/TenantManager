using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.PaymentRegistration;
using TenantManager.Mcp;

namespace TenantManager.Tests;

/// <summary>
/// P-059 rule 4: a contract with variable expenses and a month without chargeable invoices. Rent 320.00, 25 % of the
/// expenses, except Internet, which this contract attributes at 0 %. The clock is 2027-01-01.
/// </summary>
public class PaymentMissingInvoicesTests : IDisposable
{
    private readonly PaymentFixture _f = new();

    public PaymentMissingInvoicesTests() => _f.Contract(c =>
    {
        c.ExpensePaymentType = ExpensePaymentType.Variable;
        c.VariableExpensePercentage = 25m;
        c.ExpenseOverrides.Add(new ContractExpensePercentageOverride { CategoryId = _f.Db.NetId, Percentage = 0m });
    });

    public void Dispose() => _f.Dispose();

    private void Invoice(int categoryId, decimal amount = 100.10m, int month = 12, int year = 2026) =>
        _f.Db.Edit(db => db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = _f.PropertyId,
            CategoryId = categoryId,
            Concept = "Suministro Nimbo",
            Amount = amount,
            Year = year,
            Month = month
        }));

    private void RemoveInvoices() => _f.Db.Edit(db => db.ExpenseInvoices.RemoveRange(db.ExpenseInvoices));

    private string? Notice(int month = 12, int year = 2026)
    {
        var text = new PaymentRegistrationMcpTools(_f.Client)
            .ProposePayment(_f.PropertyId, _f.TenantId, year, month, 10.01m, "2026-12-28");
        var json = JsonDocument.Parse(text).RootElement;
        Assert.True(json.GetProperty("ok").GetBoolean(), text);
        var proposal = json.GetProperty("proposal");
        return proposal.GetProperty("expenseNotice").GetString();
    }

    private PaymentConfirmationViewModel Window(PaymentProposal proposal) =>
        new(proposal, _f.Coordinator, _ => { }, () => _f.Db.Now);

    [Theory]
    [InlineData(2026, 11)]
    [InlineData(2027, 1)]
    [InlineData(2027, 3)]
    public void A_past_current_or_future_month_without_invoices_warns_in_the_answer_and_in_the_window(int year, int month)
    {
        var proposal = _f.Propose(_f.Request(10.01m, month, year));

        Assert.True(proposal.Details.IsMissingInvoices);
        Assert.Equal(0m, proposal.Details.ExpectedExpenseAmount);
        Assert.True(Window(proposal).IsMissingInvoices);
        var notice = Notice(month, year);
        Assert.Contains("0.00 EUR", notice);
        Assert.Matches("(?i)may become paid without them", notice);
    }

    [Fact]
    public void A_chargeable_invoice_of_the_month_removes_the_warning()
    {
        Invoice(_f.Db.PowerId);

        var proposal = _f.Propose();

        Assert.False(proposal.Details.IsMissingInvoices);
        Assert.False(Window(proposal).IsMissingInvoices);
        Assert.Equal(25.03m, proposal.Details.ExpectedExpenseAmount);
        Assert.Null(Notice());
    }

    [Fact]
    public void A_non_chargeable_invoice_or_one_of_another_month_still_warns()
    {
        var other = new ExpenseCategory { Name = "Reforma Ficticia", IsChargeable = false };
        _f.Db.Edit(db => db.ExpenseCategories.Add(other));
        Invoice(other.Id);
        Invoice(_f.Db.PowerId, month: 11);

        Assert.True(_f.Propose().Details.IsMissingInvoices);
        Assert.NotNull(Notice());
    }

    [Fact]
    public void Fixed_expenses_do_not_warn()
    {
        _f.Contract(c => c.ExpensePaymentType = ExpensePaymentType.Fixed);

        Assert.False(_f.Propose().Details.IsMissingInvoices);
        Assert.Null(Notice());
    }

    [Fact]
    public void A_garage_spot_contract_does_not_warn()
    {
        var spot = new GarageSpot { Name = "Plaza Ficticia 1", PropertyId = _f.PropertyId };
        _f.Db.Edit(db => db.GarageSpots.Add(spot));
        // As the application stores it: variable type, no percentage and no overrides.
        _f.Db.Edit(db =>
        {
            db.ContractExpensePercentageOverrides.RemoveRange(db.ContractExpensePercentageOverrides);
            var contract = db.RentalContracts.Single(c => c.Id == _f.ContractId);
            contract.GarageSpotId = spot.Id;
            contract.VariableExpensePercentage = 0m;
        });

        Assert.False(_f.Propose().Details.IsMissingInvoices);
        Assert.Null(Notice());
    }

    [Fact]
    public void The_first_month_without_coverage_of_the_previous_one_does_not_warn()
    {
        _f.Contract(c => c.StartDate = PaymentFixture.Day(2026, 12, 1));

        Assert.False(_f.Propose().Details.IsMissingInvoices);
        Assert.Null(Notice());
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("0.01", false)]
    public void A_partial_payment_warns_only_if_it_keeps_no_expenses(string kept, bool warns)
    {
        _f.AddPayment(12, 100.10m, expense: decimal.Parse(kept, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(warns, _f.Propose(_f.Request(10.01m)).Details.IsMissingInvoices);
        Assert.Equal(warns, Notice() != null);
    }

    [Fact]
    public void The_warning_is_part_of_the_digest()
    {
        var warned = _f.Propose();
        Invoice(_f.Db.NetId);
        var plain = _f.Propose();

        Assert.Equal((true, false), (warned.Details.IsMissingInvoices, plain.Details.IsMissingInvoices));
        Assert.Equal(warned.Details.ExpectedAmount, plain.Details.ExpectedAmount);
        Assert.NotEqual(warned.Digest, plain.Digest);
        Assert.Equal("digest_mismatch", _f.Client.RequestRegistration(plain.Id, warned.Digest, true).ErrorCode);
    }

    private async Task AssertConflict(PaymentProposal proposal, Action change, string reason)
    {
        _f.Await(proposal);
        var window = Window(proposal);
        change();
        var before = _f.Snapshot();

        await window.AcceptAsync();

        var status = _f.Client.GetStatus(proposal.Id).Status!;
        Assert.Equal((PaymentProposalState.Conflict, reason), (status.State, status.ReasonCode));
        Assert.Equal(before, _f.Snapshot());
    }

    [Fact]
    public Task An_invoice_added_at_zero_percent_is_a_conflict_even_with_the_same_amount() =>
        AssertConflict(_f.Propose(), () => Invoice(_f.Db.NetId), "invoices_changed");

    [Fact]
    public Task An_invoice_added_that_raises_the_share_is_a_conflict() =>
        AssertConflict(_f.Propose(), () => Invoice(_f.Db.PowerId), "expected_amount_changed");

    [Fact]
    public Task An_invoice_added_to_a_partial_without_expenses_is_a_conflict()
    {
        _f.AddPayment(12, 100.10m);
        return AssertConflict(_f.Propose(_f.Request(10.01m)), () => Invoice(_f.Db.PowerId), "invoices_changed");
    }

    [Fact]
    public Task A_deleted_invoice_at_zero_percent_is_a_conflict()
    {
        Invoice(_f.Db.NetId);
        return AssertConflict(_f.Propose(), RemoveInvoices, "invoices_changed");
    }

    [Fact]
    public Task A_deleted_invoice_with_share_is_a_conflict()
    {
        Invoice(_f.Db.PowerId);
        return AssertConflict(_f.Propose(), RemoveInvoices, "expected_amount_changed");
    }

    [Fact]
    public void A_warned_proposal_without_changes_is_registered_without_expenses()
    {
        var status = _f.Register(_f.Request(320m));

        Assert.Equal(PaymentProposalState.Registered, status.State);
        var saved = Assert.Single(_f.Payments());
        Assert.Equal((0m, 320m, PaymentStatus.Paid), (saved.ExpectedExpenseAmount, saved.PaidAmount, saved.Status));
    }

    [Fact]
    public void The_window_shows_the_warning_with_a_text_in_both_languages()
    {
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(SourceDir(), "..", "..", "src", "TenantManager.App"));
        var window = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "Views", "PaymentConfirmationWindow.axaml"));

        Assert.Matches("IsVisible=\"\\{Binding IsMissingInvoices\\}\"[^>]*>\\s*<TextBlock Text=\"\\{DynamicResource PaymentConfirmMissingInvoices\\}\"", window);
        foreach (var language in new[] { "es", "en" })
        {
            var texts = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "Assets", "i18n", language + ".axaml"));
            Assert.Matches("x:Key=\"PaymentConfirmMissingInvoices\">[^<]*0 ?€|x:Key=\"PaymentConfirmMissingInvoices\">[^<]*€0", texts);
        }
    }

    private static string SourceDir([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        System.IO.Path.GetDirectoryName(thisFile)!;
}
