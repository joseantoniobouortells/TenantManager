using System;
using System.Globalization;
using System.Linq;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;

namespace TenantManager.Tests;

/// <summary>
/// Acceptance criterion 2: the same payment typed in the payment form and registered by the service, on two equal
/// databases, leaves the same fields and the same balance.
/// </summary>
[Collection("SettingsFile")]
public class PaymentRegistrationManualEquivalenceTests : IDisposable
{
    private readonly PaymentFixture _manual = new();
    private readonly PaymentFixture _service = new();
    private static readonly DateOnly Date = new(2026, 12, 28);

    public void Dispose()
    {
        _manual.Dispose();
        _service.Dispose();
    }

    private void Both(Action<PaymentFixture> seed)
    {
        seed(_manual);
        seed(_service);
    }

    /// <summary>Opens the form of a month without payment, as the button of the pending list does.</summary>
    private void TypePending(int month, decimal? amount = null, PaymentStatus? status = null, string? notes = null)
    {
        using var db = _manual.Db.Open();
        var vm = new MonthlyPaymentListViewModel(db, _ => null);
        vm.LoadPayments(_manual.PropertyId);
        vm.RegisterPendingCommand.Execute(vm.PendingPayments.Single(p => p.Year == 2026 && p.Month == month));
        if (amount != null) vm.EditPaidAmount = amount.Value;
        if (status != null) vm.EditStatus = status.Value;
        vm.EditPaidDate = new DateTimeOffset(Date.ToDateTime(TimeOnly.MinValue));
        vm.EditNotes = notes;
        vm.SavePaymentCommand.Execute(null);
        Assert.False(vm.IsEditing);
    }

    private void TypeOverExisting(int month, decimal total, PaymentStatus status)
    {
        using var db = _manual.Db.Open();
        var vm = new MonthlyPaymentListViewModel(db, _ => null);
        vm.LoadPayments(_manual.PropertyId);
        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Year == 2026 && p.Payment.Month == month);
        vm.EditPaidAmount = total;
        vm.EditStatus = status;
        vm.EditPaidDate = new DateTimeOffset(Date.ToDateTime(TimeOnly.MinValue));
        vm.SavePaymentCommand.Execute(null);
        Assert.False(vm.IsEditing);
    }

    private void AssertEquivalent()
    {
        static object Fields(MonthlyPayment p) => (
            p.PropertyId, p.TenantId, p.Year, p.Month, p.ExpectedRentAmount, p.ExpectedExpenseAmount,
            (p.PaidAmount, p.Status, p.PaidDate?.Date, p.Notes));

        Assert.Equal(_manual.Payments().Select(Fields), _service.Payments().Select(Fields));
        Assert.Equal(_manual.Balance(), _service.Balance());
    }

    [Fact]
    public void Fixed_fee_paid_in_full()
    {
        Both(f => f.Contract(c => c.FixedExpenseAmount = 30.45m));

        TypePending(12, notes: "Ingreso ficticio");
        _service.Register(_service.Request(350.45m, notes: "Ingreso ficticio", date: Date));

        AssertEquivalent();
    }

    [Fact]
    public void Fixed_fee_paid_partially()
    {
        TypePending(12, amount: 100.01m, status: PaymentStatus.Partial);
        _service.Register(_service.Request(100.01m, date: Date));

        AssertEquivalent();
    }

    [Fact]
    public void Variable_expenses_from_invoices()
    {
        Both(f =>
        {
            f.Contract(c =>
            {
                c.ExpensePaymentType = ExpensePaymentType.Variable;
                c.VariableExpensePercentage = 25m;
            });
            f.Db.AddExpense(f.PropertyId, "Suministro Nimbo", 100.10m, 2026, 12);
            f.Db.AddExpense(f.PropertyId, "Suministro Cirro", 33.34m, 2026, 12);
        });

        TypePending(12);
        // 320 + round(25.025) + round(8.335) = 353.37
        _service.Register(_service.Request(353.37m, date: Date));

        AssertEquivalent();
        Assert.Equal(PaymentStatus.Paid, _service.Payments().Single().Status);
    }

    [Theory]
    [InlineData("340.00", "300", PaymentStatus.Paid)]
    [InlineData("340.00", "299.99", PaymentStatus.Partial)]
    [InlineData("620.00", "20", PaymentStatus.Paid)]
    public void With_credit_of_the_previous_month(string previous, string amount, PaymentStatus status)
    {
        var paid = decimal.Parse(previous, CultureInfo.InvariantCulture);
        var now = decimal.Parse(amount, CultureInfo.InvariantCulture);
        Both(f => f.AddPayment(11, paid, PaymentStatus.Paid));

        TypePending(12, amount: now, status: status);
        _service.Register(_service.Request(now, date: Date));

        AssertEquivalent();
    }

    [Fact]
    public void Debt_paid_together_with_the_month()
    {
        Both(f => f.AddPayment(11, 220m));

        TypePending(12);
        _service.Register(_service.Request(420m, allowExcess: true, date: Date));

        AssertEquivalent();
        Assert.Equal(0m, _service.Balance());
    }

    [Fact]
    public void Completing_a_partial_payment()
    {
        Both(f => f.AddPayment(12, 200.50m, rent: 310m, expense: 7.25m, notes: "Entrega ficticia", date: new DateTime(2026, 12, 2)));

        TypeOverExisting(12, 317.25m, PaymentStatus.Paid);
        _service.Register(_service.Request(116.75m, date: Date));

        AssertEquivalent();
    }

    [Fact]
    public void Completing_a_partial_payment_with_credit()
    {
        Both(f =>
        {
            f.AddPayment(11, 340m, PaymentStatus.Paid);
            f.AddPayment(12, 100m);
        });

        TypeOverExisting(12, 300m, PaymentStatus.Paid);
        _service.Register(_service.Request(200m, date: Date));

        AssertEquivalent();
    }
}
