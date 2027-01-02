using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using TenantManager.App.Domain;
using TenantManager.Core.Services.PaymentRegistration;
using Codes = TenantManager.Core.Services.PaymentRegistration.PaymentRegistrationErrorCodes;
using Status = TenantManager.Core.Services.PaymentRegistration.PaymentMonthStatus;

namespace TenantManager.Tests;

/// <summary>Rules 1 to 6 of P-052: what can be proposed and what the proposal shows.</summary>
public class PaymentRegistrationRulesTests : IDisposable
{
    private readonly PaymentFixture _f = new();

    public void Dispose() => _f.Dispose();

    private void Refused(PaymentRequest request, string code)
    {
        var before = _f.Snapshot();
        var result = _f.Client.Propose(request);
        Assert.False(result.Ok, PaymentFixture.Describe(result));
        Assert.Equal(code, result.ErrorCode);
        Assert.Null(result.Status);
        Assert.Equal(before, _f.Snapshot());
    }

    private static decimal Money(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    // ---- Rule 1: one proposal, one payment ----

    [Theory]
    [InlineData("0", false)]
    [InlineData("-0.01", false)]
    [InlineData("-320", false)]
    [InlineData("10.001", false)]
    [InlineData("319.999", false)]
    [InlineData("0.01", true)]
    [InlineData("10.000", true)]
    [InlineData("319.99", true)]
    public void Amount_limits(string text, bool valid)
    {
        if (!valid)
        {
            Refused(_f.Request(Money(text)), Codes.InvalidAmount);
            return;
        }

        _f.Register(_f.Request(Money(text)));
        var payment = Assert.Single(_f.Payments());
        Assert.Equal((Money(text), PaymentStatus.Partial), (payment.PaidAmount, payment.Status));
    }

    [Theory]
    [InlineData(1999, 12, Codes.InvalidYear)]
    [InlineData(2101, 12, Codes.InvalidYear)]
    [InlineData(2026, 0, Codes.InvalidMonth)]
    [InlineData(2026, 13, Codes.InvalidMonth)]
    [InlineData(2000, 12, Codes.NoContract)]
    [InlineData(2024, 12, Codes.NoContract)]
    public void Period_limits(int year, int month, string code) => Refused(_f.Request(year: year, month: month), code);

    [Fact]
    public void Missing_or_too_old_payment_date_is_invalid()
    {
        Refused(_f.Request(date: default(DateOnly)), Codes.InvalidDate);
        Refused(_f.Request(date: new DateOnly(1999, 12, 31)), Codes.InvalidDate);
        Assert.True(_f.Client.Propose(_f.Request(date: new DateOnly(2000, 1, 1))).Ok);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(12, 0)]
    [InlineData(23, 30)]
    public void Payment_date_cannot_be_after_the_local_day_of_the_clock(int hour, int minute)
    {
        var local = new DateTime(2027, 1, 1, hour, minute, 0);
        _f.Db.Now = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();

        Refused(_f.Request(date: new DateOnly(2027, 1, 2)), Codes.FutureDate);
        _f.Register(_f.Request(date: new DateOnly(2027, 1, 1)));
        Assert.Equal(new DateTime(2027, 1, 1), Assert.Single(_f.Payments()).PaidDate);
    }

    [Fact]
    public void Property_and_tenant_must_exist_and_belong_together()
    {
        var neighbour = _f.AddTenant(_f.Db.OtherPropertyId, "Persona Ficticia Orbe");
        _f.AddContract(neighbour, _f.Db.OtherPropertyId, 400m);

        Refused(_f.Request() with { PropertyId = 9999 }, Codes.PropertyNotFound);
        Refused(_f.Request() with { PropertyId = 0 }, Codes.PropertyNotFound);
        Refused(_f.Request() with { PropertyId = _f.Db.InactivePropertyId }, Codes.PropertyInactive);
        Refused(_f.Request() with { TenantId = 9999 }, Codes.TenantNotFound);
        Refused(_f.Request() with { TenantId = 0 }, Codes.TenantNotFound);
        Refused(_f.Request() with { TenantId = neighbour }, Codes.TenantNotFound);
        Refused(_f.Request() with { PropertyId = _f.Db.OtherPropertyId }, Codes.TenantNotFound);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_notes_store_no_note(string? notes)
    {
        _f.Register(_f.Request(notes: notes));

        Assert.Null(Assert.Single(_f.Payments()).Notes);
    }

    // ---- Rule 2: expected amounts come from the services ----

    [Fact]
    public void Client_cannot_send_expected_amounts()
    {
        var json = """{"PropertyId":1,"TenantId":1,"Year":2026,"Month":12,"Amount":1,"PaidDate":"2026-12-01","ExpectedRentAmount":1}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PaymentRequest>(json));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(31)]
    public void A_contract_covers_its_last_month_even_by_one_day_and_not_the_next(int lastDay)
    {
        _f.Contract(c => c.EndDate = PaymentFixture.Day(2026, 10, lastDay));

        var proposal = _f.Propose(_f.Request(month: 10));

        Assert.Equal(320m, proposal.Details.ExpectedAmount);
        Refused(_f.Request(month: 11), Codes.NoContract);
        // A stored partial payment does not replace the contract.
        _f.AddPayment(11, 100m);
        Refused(_f.Request(100m, month: 11), Codes.NoContract);
    }

    [Fact]
    public void An_extension_gives_the_expected_amounts_of_its_months()
    {
        _f.Contract(c => c.EndDate = PaymentFixture.Day(2026, 6, 30));
        _f.Db.Edit(db => db.RentalContractExtensions.Add(new RentalContractExtension
        {
            RentalContractId = _f.ContractId,
            PropertyId = _f.PropertyId,
            StartDate = PaymentFixture.Day(2026, 7, 1),
            EndDate = PaymentFixture.Day(2026, 9, 30),
            MonthlyRent = 345.55m,
            ExpensePaymentType = ExpensePaymentType.Fixed,
            FixedExpenseAmount = 12.20m
        }));

        var status = _f.Register(_f.Request(357.75m, month: 9));

        Assert.Equal((345.55m, 12.20m, Status.Paid),
            (status.Proposal.Details.ExpectedRentAmount, status.Proposal.Details.ExpectedExpenseAmount, status.Proposal.Details.StatusAfter));
        Refused(_f.Request(month: 10), Codes.NoContract);
    }

    [Fact]
    public void Partial_coverage_of_the_previous_month_needs_review_unless_the_record_keeps_its_amounts()
    {
        _f.Contract(c =>
        {
            c.StartDate = PaymentFixture.Day(2026, 3, 15);
            c.ExpensePaymentType = ExpensePaymentType.Variable;
            c.VariableExpensePercentage = 25m;
        });

        Refused(_f.Request(month: 4), Codes.ExpenseReviewRequired);

        var id = _f.AddPayment(4, 0m, (PaymentStatus)0);
        Refused(_f.Request(month: 4), Codes.ExpenseReviewRequired);

        _f.Db.Edit(db =>
        {
            var stored = db.MonthlyPayments.Find(id)!;
            stored.Status = PaymentStatus.Partial;
            stored.ExpectedExpenseAmount = 18.40m;
            stored.PaidAmount = 100m;
        });
        var status = _f.Register(_f.Request(238.40m, month: 4));
        Assert.Equal((18.40m, Status.Paid), (status.Proposal.Details.ExpectedExpenseAmount, status.Proposal.Details.StatusAfter));
    }

    // ---- Rule 3: stored payment of the same tenant and month ----

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Pending_and_late_records_are_completed_with_recalculated_amounts(int legacyStatus)
    {
        var id = _f.AddPayment(12, 0m, (PaymentStatus)legacyStatus, rent: 250m, expense: 9m);

        var details = _f.Register(_f.Request(320m)).Proposal.Details;

        var payment = Assert.Single(_f.Payments());
        Assert.Equal((id, 320m, 0m, 320m, PaymentStatus.Paid),
            (payment.Id, payment.ExpectedRentAmount, payment.ExpectedExpenseAmount, payment.PaidAmount, payment.Status));
        Assert.Equal((Status.Pending, (int?)id), (details.StatusBefore, details.ExistingPaymentId));
    }

    [Fact]
    public void A_partial_record_without_amount_is_completed_without_creating_another()
    {
        var id = _f.AddPayment(12, 0m, rent: 300m);

        _f.Register(_f.Request(300m));

        var payment = Assert.Single(_f.Payments());
        Assert.Equal((id, 300m, 300m, PaymentStatus.Paid),
            (payment.Id, payment.ExpectedRentAmount, payment.PaidAmount, payment.Status));
    }

    [Fact]
    public void Successive_payments_add_up_keeping_amounts_until_the_month_is_paid()
    {
        var id = _f.AddPayment(12, 100.10m, rent: 300m, expense: 10.55m);

        _f.Register(_f.Request(100.20m));
        var partial = Assert.Single(_f.Payments());
        Assert.Equal((200.30m, PaymentStatus.Partial), (partial.PaidAmount, partial.Status));

        _f.Register(_f.Request(110.24m));
        Assert.Equal(PaymentStatus.Partial, Assert.Single(_f.Payments()).Status);

        var details = _f.Register(_f.Request(0.01m)).Proposal.Details;

        var payment = Assert.Single(_f.Payments());
        Assert.Equal((id, 300m, 10.55m, 310.55m, PaymentStatus.Paid),
            (payment.Id, payment.ExpectedRentAmount, payment.ExpectedExpenseAmount, payment.PaidAmount, payment.Status));
        Assert.Equal((0.01m, 0m, 310.54m, 310.55m),
            (details.PendingBefore, details.PendingAfter, details.PaidBefore, details.PaidAfter));
        Refused(_f.Request(0.01m, allowExcess: true), Codes.AlreadyPaid);
    }

    [Theory]
    [InlineData(1, Codes.AlreadyPaid)]
    [InlineData(4, Codes.Waived)]
    [InlineData(9, Codes.UnsupportedStatus)]
    public void Closed_or_unknown_records_are_refused(int status, string code)
    {
        _f.AddPayment(12, 10m, (PaymentStatus)status);

        Refused(_f.Request(10m), code);
        Refused(_f.Request(10m, allowExcess: true), code);
    }

    [Fact]
    public void Two_records_of_the_same_month_are_ambiguous()
    {
        _f.Db.Sql("DROP INDEX IX_MonthlyPayments_TenantId_Year_Month");
        _f.AddPayment(12, 100m);
        _f.AddPayment(12, 50m);

        Refused(_f.Request(10m), Codes.AmbiguousPayment);
    }

    [Fact]
    public void A_record_of_the_month_in_another_property_is_refused()
    {
        _f.AddPayment(12, 100m, propertyId: _f.Db.OtherPropertyId);

        Refused(_f.Request(10m), Codes.PaymentInAnotherProperty);
    }

    // ---- Rules 4, 5 and 6: excess, status and what is shown ----

    [Fact]
    public void Excess_of_one_cent_needs_the_explicit_indication_and_is_shown()
    {
        Refused(_f.Request(320.01m), Codes.ExceedsPending);

        var status = _f.Register(_f.Request(320.01m, allowExcess: true));

        var d = status.Proposal.Details;
        Assert.Equal((320m, 0m, 0.01m, true, Status.Paid), (d.PendingBefore, d.PendingAfter, d.ExcessAmount, d.AllowExcess, d.StatusAfter));
        Assert.Equal(320.01m, Assert.Single(_f.Payments()).PaidAmount);
        Assert.Equal(0.01m, _f.Balance());
    }

    [Fact]
    public void Exact_payment_has_no_excess_even_with_the_indication()
    {
        var d = _f.Propose(_f.Request(320m, allowExcess: true)).Details;

        Assert.Equal((0m, Status.Paid), (d.ExcessAmount, d.StatusAfter));
    }

    [Theory]
    [InlineData("299.99", Status.Partial)]
    [InlineData("300.00", Status.Paid)]
    public void Credit_of_previous_months_reduces_what_is_pending(string amount, Status expected)
    {
        _f.AddPayment(11, 340m, PaymentStatus.Paid);

        var status = _f.Register(_f.Request(Money(amount)));

        var d = status.Proposal.Details;
        Assert.Equal((20m, 300m, expected), (d.CreditAppliedAmount, d.PendingBefore, d.StatusAfter));
        Assert.Equal(expected == Status.Paid ? PaymentStatus.Paid : PaymentStatus.Partial, _f.Payments().Last().Status);
    }

    [Fact]
    public void Credit_that_covers_the_whole_month_leaves_any_amount_as_excess()
    {
        _f.AddPayment(11, 700m, PaymentStatus.Paid);

        Refused(_f.Request(0.01m), Codes.ExceedsPending);
        var d = _f.Register(_f.Request(0.01m, allowExcess: true)).Proposal.Details;

        Assert.Equal((320m, 0m, 0m, 0.01m, Status.Paid),
            (d.CreditAppliedAmount, d.PendingBefore, d.PendingAfter, d.ExcessAmount, d.StatusAfter));
        Assert.Equal(60.01m, _f.Balance());
    }

    [Fact]
    public void Debt_of_previous_months_does_not_raise_what_is_pending()
    {
        _f.AddPayment(11, 220m);

        Refused(_f.Request(420m), Codes.ExceedsPending);
        var d = _f.Register(_f.Request(420m, allowExcess: true)).Proposal.Details;

        Assert.Equal((0m, 320m, 100m), (d.CreditAppliedAmount, d.PendingBefore, d.ExcessAmount));
        Assert.Equal(0m, _f.Balance());
    }

    [Fact]
    public void Later_months_do_not_count_as_credit()
    {
        _f.AddPayment(12, 400m, PaymentStatus.Paid);

        var d = _f.Propose(_f.Request(100m, month: 11)).Details;

        Assert.Equal((0m, 320m, Status.Partial), (d.CreditAppliedAmount, d.PendingBefore, d.StatusAfter));
    }

    [Fact]
    public void The_proposal_shows_before_and_after_appends_the_note_and_replaces_the_date()
    {
        _f.AddPayment(12, 100m, date: new DateTime(2026, 12, 20), notes: "Primera entrega ficticia");

        var proposal = _f.Await(_f.Request(50.25m, notes: "  Segunda\n entrega  ", date: new DateOnly(2026, 12, 3)));

        var d = proposal.Details;
        Assert.Equal(("Vivienda Ficticia Aurora", "Persona Ficticia Lumen", 2026, 12), (d.PropertyName, d.TenantName, d.Year, d.Month));
        Assert.Equal((320m, 100m, 50.25m, 150.25m, 220m, 169.75m),
            (d.ExpectedAmount, d.PaidBefore, d.Amount, d.PaidAfter, d.PendingBefore, d.PendingAfter));
        Assert.Equal((Status.Partial, Status.Partial), (d.StatusBefore, d.StatusAfter));
        Assert.Equal((new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 3)), (d.PaidDateBefore, d.PaidDate));
        Assert.Equal("Primera entrega ficticia", d.NotesBefore);
        Assert.Equal("Segunda entrega", d.NewNotes);
        Assert.Equal("Primera entrega ficticia\nSegunda entrega", d.NotesAfter);

        _f.Coordinator.Accept(proposal.Id);
        var payment = Assert.Single(_f.Payments());
        Assert.Equal((d.NotesAfter, new DateTime(2026, 12, 3), 150.25m), (payment.Notes, payment.PaidDate!.Value, payment.PaidAmount));
    }

    [Fact]
    public void Without_a_new_note_the_previous_one_is_kept()
    {
        _f.AddPayment(12, 100m, notes: "Nota ficticia\ncon dos lineas");

        _f.Register(_f.Request(10m, notes: " "));

        Assert.Equal("Nota ficticia\ncon dos lineas", Assert.Single(_f.Payments()).Notes);
    }

    // ---- Isolation ----

    [Fact]
    public void Other_properties_and_tenants_neither_add_credit_nor_are_touched()
    {
        var neighbour = _f.AddTenant(_f.PropertyId, "Persona Ficticia Nadir");
        _f.AddContract(neighbour, _f.PropertyId, 500m);
        _f.AddPayment(11, 900m, PaymentStatus.Paid, tenantId: neighbour);
        _f.AddPayment(12, 100m, rent: 500m, tenantId: neighbour);
        _f.AddPayment(10, 900m, PaymentStatus.Paid, propertyId: _f.Db.OtherPropertyId);
        var others = _f.Snapshot();

        var d = _f.Register(_f.Request(320m)).Proposal.Details;

        Assert.Equal((0m, 320m, (int?)null), (d.CreditAppliedAmount, d.PendingBefore, d.ExistingPaymentId));
        Assert.Equal(others, _f.Snapshot().Take(3));
        Assert.Equal(4, _f.Payments().Count);
        Assert.Equal(_f.PropertyId, _f.Payments().Last().PropertyId);
    }
}
