using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// P-054: un formulario de Pagos pertenece a la vivienda en la que se abrió.
// Este archivo no usa miembros nuevos, para poder compilarlo contra el código anterior.
public class PaymentFormAcrossPropertiesTests : IDisposable
{
    private const string New = "new";
    private const string Pending = "pending";
    private const string Edit = "edit";

    private static readonly DateTime ThisMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private static readonly DateTimeOffset TypedDate = new(new DateTime(2025, 2, 17));

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly List<AppDbContext> _contexts = new();
    private int _a, _b, _both, _onlyA, _onlyB, _partial;

    public PaymentFormAcrossPropertiesTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        Seed();
    }

    public void Dispose()
    {
        foreach (var context in _contexts) context.Dispose();
        _connection.Dispose();
    }

    private static DateTime Period(int offset) => ThisMonth.AddMonths(offset);

    private static decimal InvoiceA(int offset) => 40.10m + offset * 1.01m;

    private void Seed()
    {
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
        var a = new Property { Name = "Vivienda Inventada Norte" };
        var b = new Property { Name = "Vivienda Inventada Sur" };
        var category = new ExpenseCategory { Name = "Suministro Inventado", IsChargeable = true };
        db.AddRange(a, b, category);
        db.SaveChanges();
        _a = a.Id;
        _b = b.Id;

        var both = new Tenant { FullName = "Persona Ficticia Ambas", PropertyId = _a };
        var onlyA = new Tenant { FullName = "Persona Ficticia Norte", PropertyId = _a };
        var onlyB = new Tenant { FullName = "Persona Ficticia Sur", PropertyId = _b };
        var partial = new Tenant { FullName = "Persona Ficticia Parcial", PropertyId = _a };
        db.AddRange(both, onlyA, onlyB, partial);
        db.SaveChanges();
        (_both, _onlyA, _onlyB, _partial) = (both.Id, onlyA.Id, onlyB.Id, partial.Id);

        RentalContract Contract(int property, int tenant, DateTime start, decimal rent) => new()
        {
            PropertyId = property, TenantId = tenant, StartDate = new DateTimeOffset(start), MonthlyRent = rent,
            ExpensePaymentType = ExpensePaymentType.Variable, VariableExpensePercentage = 100m
        };
        db.RentalContracts.AddRange(
            Contract(_a, _both, Period(-6), 300.25m),
            Contract(_b, _both, Period(-6), 500.75m),
            Contract(_a, _onlyA, Period(-6), 210.10m),
            Contract(_b, _onlyB, Period(-6), 410.40m),
            // Mes anterior incompleto en una vivienda y completo en la otra.
            Contract(_a, _partial, Period(-2).AddDays(15), 150.15m),
            Contract(_b, _partial, Period(-6), 250.25m));

        for (var offset = -6; offset <= 2; offset++)
        {
            foreach (var (property, amount) in new[] { (_a, InvoiceA(offset)), (_b, 700.07m + offset * 2.02m) })
            {
                db.ExpenseInvoices.Add(new ExpenseInvoice
                {
                    PropertyId = property, CategoryId = category.Id, Concept = "Recibo inventado",
                    Year = Period(offset).Year, Month = Period(offset).Month, Amount = amount
                });
            }
        }

        MonthlyPayment Payment(int property, int tenant, int offset, decimal rent, decimal expense, decimal paid) => new()
        {
            PropertyId = property, TenantId = tenant, Year = Period(offset).Year, Month = Period(offset).Month,
            ExpectedRentAmount = rent, ExpectedExpenseAmount = expense, PaidAmount = paid,
            Status = paid >= rent + expense ? PaymentStatus.Paid : PaymentStatus.Partial,
            PaidDate = Period(offset).AddDays(4), Notes = "apunte inventado"
        };
        db.MonthlyPayments.AddRange(
            Payment(_a, _both, -5, 300.25m, 20.00m, 330.32m), // saldo a favor: +10,07
            Payment(_a, _both, -3, 300.25m, 30.00m, 300.00m), // deuda: -30,25
            Payment(_b, _both, -4, 500.75m, 70.00m, 520.42m), // deuda: -50,33
            Payment(_b, _both, -2, 500.75m, 70.00m, 999.99m));
        db.SaveChanges();
    }

    private MonthlyPaymentListViewModel NewViewModel(bool controlsClearSelection = false)
    {
        var context = new AppDbContext(_options);
        _contexts.Add(context);
        var vm = new MonthlyPaymentListViewModel(context);
        if (controlsClearSelection)
        {
            // Avalonia pone a null la selección de una lista o desplegable cuando se vacía con Clear().
            OnReset(vm.Payments, () => vm.SelectedItem = null);
            OnReset(vm.AvailableTenants, () => vm.EditSelectedTenant = null);
        }
        vm.LoadPayments(_a);
        return vm;
    }

    private static void OnReset<T>(ObservableCollection<T> list, Action action) =>
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) action();
        };

    private static void SetPeriod(MonthlyPaymentListViewModel vm, int offset)
    {
        vm.EditYear = Period(offset).Year;
        vm.EditMonth = Period(offset).Month;
    }

    private static Tenant TenantOf(MonthlyPaymentListViewModel vm, int id) => vm.AvailableTenants.Single(t => t.Id == id);

    private static void Open(MonthlyPaymentListViewModel vm, string kind, int tenantId, int offset)
    {
        switch (kind)
        {
            case New:
                vm.NewPaymentCommand.Execute(null);
                SetPeriod(vm, offset);
                vm.EditSelectedTenant = TenantOf(vm, tenantId);
                break;
            case Pending:
                vm.RegisterPendingCommand.Execute(vm.PendingPayments.Single(p =>
                    p.TenantId == tenantId && p.Year == Period(offset).Year && p.Month == Period(offset).Month));
                break;
            default:
                vm.SelectedItem = vm.Payments.Single(p =>
                    p.Payment.TenantId == tenantId && p.Payment.Month == Period(offset).Month
                    && p.Payment.Year == Period(offset).Year);
                break;
        }
    }

    private static int OffsetOf(string kind) => kind == Edit ? -3 : -1;

    private static void Type(MonthlyPaymentListViewModel vm)
    {
        vm.EditStatus = PaymentStatus.Partial;
        vm.EditExpectedRentAmount = 321.07m;
        vm.EditExpectedExpenseAmount = 45.03m;
        vm.EditPaidAmount = 123.45m;
        vm.EditPaidDate = TypedDate;
        vm.EditNotes = "nota escrita a mano";
    }

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    // La fecha que pone el formulario es la hora actual: entre dos recorridos solo se puede comparar el día.
    // La escrita a mano se compara entera.
    private static string? DayUnlessTyped(DateTimeOffset? date) =>
        date?.DateTime.ToString(date == TypedDate ? "s" : "yyyy-MM-dd");

    private static string Form(MonthlyPaymentListViewModel vm) => Form(vm, vm.EditPaidDate?.DateTime.ToString("s"));

    private static string Form(MonthlyPaymentListViewModel vm, string? paidDate) => string.Join("|",
        vm.IsEditing, vm.EditSelectedTenant?.Id, vm.EditYear, vm.EditMonth,
        Money(vm.EditExpectedRentAmount), Money(vm.EditExpectedExpenseAmount), Money(vm.EditPaidAmount),
        vm.EditStatus, paidDate, vm.EditNotes,
        Money(vm.EditPriorBalance), Money(vm.EditSuggestedPaidAmount),
        vm.RequiresExpenseReview, vm.IsExpenseReviewConfirmed,
        vm.ReferenceFullMonthExpenseAmount is decimal reference ? Money(reference) : "-",
        vm.ExpenseReviewWarningText, vm.ExpenseProposalInfoText);

    private Dictionary<int, string> Stored()
    {
        using var other = new AppDbContext(_options);
        return other.MonthlyPayments.AsNoTracking().ToList().ToDictionary(p => p.Id, Row);
    }

    private static string Row(MonthlyPayment p) => string.Join("|",
        p.PropertyId, p.TenantId, p.Year, p.Month, Money(p.ExpectedRentAmount), Money(p.ExpectedExpenseAmount),
        Money(p.PaidAmount), p.Status, p.PaidDate?.ToString("s"), p.Notes);

    private static string TypedRow(int property, int tenant, int offset) => string.Join("|",
        property, tenant, Period(offset).Year, Period(offset).Month, "321.07", "45.03", "123.45",
        PaymentStatus.Partial, TypedDate.DateTime.ToString("s"), "nota escrita a mano");

    // Exactamente un registro nuevo o cambiado; el resto queda como estaba.
    private void AssertOnlyWrite(Dictionary<int, string> before, string kind, string expectedRow)
    {
        var after = Stored();
        Assert.Equal(before.Count + (kind == Edit ? 0 : 1), after.Count);
        var written = after.Where(r => !before.TryGetValue(r.Key, out var old) || old != r.Value).ToList();
        Assert.Equal(expectedRow, Assert.Single(written).Value);
    }

    public static IEnumerable<object[]> KindsTargetsAndControls() =>
        from kind in new[] { New, Pending, Edit }
        from otherIsEmpty in new[] { false, true }
        from clear in new[] { false, true }
        select new object[] { kind, otherIsEmpty, clear };

    // Criterio 1
    [Theory]
    [MemberData(nameof(KindsTargetsAndControls))]
    public void SavingWithAnotherPropertyLoadedWritesNothingAndLaterSavesInTheOriginal(
        string kind, bool noProperty, bool controlsClearSelection)
    {
        var vm = NewViewModel(controlsClearSelection);
        Open(vm, kind, _both, OffsetOf(kind));
        Type(vm);
        var form = Form(vm);
        var before = Stored();

        vm.LoadPayments(noProperty ? 0 : _b);
        vm.SavePaymentCommand.Execute(null);

        Assert.Equal(before, Stored());
        Assert.True(vm.IsEditing);
        Assert.Equal(form, Form(vm));

        vm.LoadPayments(_a);
        Assert.Equal(form, Form(vm));
        vm.SavePaymentCommand.Execute(null);
        vm.SavePaymentCommand.Execute(null);

        Assert.False(vm.IsEditing);
        Assert.False(vm.HasSaveError);
        AssertOnlyWrite(before, kind, TypedRow(_a, _both, OffsetOf(kind)));
    }

    // Criterio 1 con mes anterior incompleto: la confirmación de gastos se conserva.
    [Theory]
    [InlineData(New)]
    [InlineData(Pending)]
    public void ConfirmedPartialMonthIsKeptAndSavedInTheOriginal(string kind)
    {
        var vm = NewViewModel();
        Open(vm, kind, _partial, -1);
        Assert.True(vm.RequiresExpenseReview);
        Type(vm);
        vm.IsExpenseReviewConfirmed = true;
        var before = Stored();

        vm.LoadPayments(_b);
        vm.SavePaymentCommand.Execute(null);

        Assert.Equal(before, Stored());
        Assert.True(vm.RequiresExpenseReview);
        Assert.True(vm.IsExpenseReviewConfirmed);
        vm.LoadPayments(_a);
        vm.SavePaymentCommand.Execute(null);
        AssertOnlyWrite(before, kind, TypedRow(_a, _partial, -1));
    }

    private List<string> Recalculate(string kind, int? loaded, bool typeAmount)
    {
        var vm = NewViewModel();
        Open(vm, kind, _both, OffsetOf(kind));
        if (typeAmount) vm.EditPaidAmount = 123.45m;
        if (loaded is int property) vm.LoadPayments(property);

        string Snapshot() => Form(vm, DayUnlessTyped(vm.EditPaidDate));
        var trace = new List<string> { Snapshot() };
        void Step(Action action)
        {
            action();
            trace.Add(Snapshot());
        }

        Step(() => vm.EditStatus = PaymentStatus.Partial);
        Step(() => vm.EditStatus = PaymentStatus.Paid);
        Step(() => vm.ProposeExpensesCommand.Execute(null));
        Step(() => vm.ApplySuggestedPaidAmountCommand.Execute(null));
        if (typeAmount) Step(() => vm.EditPaidAmount = 123.45m);
        Step(() => SetPeriod(vm, -2));
        Step(() => SetPeriod(vm, 1));
        Step(() => vm.EditYear -= 2);
        Step(() => vm.EditYear += 2);
        if (kind == New)
        {
            SetPeriod(vm, -1);
            Step(() => vm.EditSelectedTenant = TenantOf(vm, _onlyA));
            Step(() => vm.EditSelectedTenant = TenantOf(vm, _partial));
            Step(() => vm.ProposeExpensesCommand.Execute(null));
            Step(() => vm.EditStatus = PaymentStatus.Partial);
            Step(() => vm.EditSelectedTenant = TenantOf(vm, _both));
        }
        Step(() => vm.ApplySuggestedPaidAmountCommand.Execute(null));
        return trace;
    }

    // Criterio 2
    [Theory]
    [InlineData(New, false, false)]
    [InlineData(New, false, true)]
    [InlineData(New, true, false)]
    [InlineData(New, true, true)]
    [InlineData(Pending, false, false)]
    [InlineData(Pending, false, true)]
    [InlineData(Pending, true, false)]
    [InlineData(Pending, true, true)]
    [InlineData(Edit, false, false)]
    [InlineData(Edit, false, true)]
    [InlineData(Edit, true, false)]
    [InlineData(Edit, true, true)]
    public void RecalculationsMatchThoseOfTheOriginalProperty(string kind, bool noProperty, bool typeAmount)
    {
        var expected = Recalculate(kind, null, typeAmount);

        var actual = Recalculate(kind, noProperty ? 0 : _b, typeAmount);

        Assert.Equal(expected, actual);
    }

    // Criterio 2, valores concretos: rentas, facturas y saldo de la vivienda del formulario.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewFormOpenInOneUsesItsInvoicesAndBalanceWithAnotherLoaded(bool noProperty)
    {
        var vm = NewViewModel();
        vm.NewPaymentCommand.Execute(null);
        vm.LoadPayments(noProperty ? 0 : _b);

        SetPeriod(vm, -1);
        vm.EditSelectedTenant = TenantOf(vm, _both);

        Assert.Equal(300.25m, vm.EditExpectedRentAmount);
        Assert.Equal(InvoiceA(-1), vm.EditExpectedExpenseAmount);
        Assert.Equal(-20.18m, vm.EditPriorBalance);
        Assert.Equal(300.25m + InvoiceA(-1) + 20.18m, vm.EditPaidAmount);
        Assert.DoesNotContain(vm.AvailableTenants, t => t.Id == _onlyB);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditFormKeepsStoredAmountAndAppliesCreditOfItsProperty(bool noProperty)
    {
        var vm = NewViewModel();
        Open(vm, Edit, _both, -3);
        vm.LoadPayments(noProperty ? 0 : _b);

        vm.ProposeExpensesCommand.Execute(null);

        Assert.Equal(InvoiceA(-3), vm.EditExpectedExpenseAmount);
        Assert.Equal(300.00m, vm.EditPaidAmount);
        vm.ApplySuggestedPaidAmountCommand.Execute(null);
        Assert.Equal(300.25m + InvoiceA(-3) - 10.07m, vm.EditPaidAmount);
    }

    [Theory]
    [MemberData(nameof(KindsTargetsAndControls))]
    public void ChangingPropertyAloneChangesNoValue(string kind, bool noProperty, bool controlsClearSelection)
    {
        var vm = NewViewModel(controlsClearSelection);
        Open(vm, kind, _both, OffsetOf(kind));
        var form = Form(vm);
        var before = Stored();

        vm.LoadPayments(noProperty ? 0 : _b);
        Assert.Equal(form, Form(vm));
        vm.LoadPayments(_a);

        Assert.Equal(form, Form(vm));
        Assert.Equal(before, Stored());
    }

    public static IEnumerable<object[]> FirstAndSecondKind() =>
        from first in new[] { New, Pending, Edit }
        from second in new[] { New, Pending, Edit }
        from clear in new[] { false, true }
        select new object[] { first, second, clear };

    // Criterio 4
    [Theory]
    [MemberData(nameof(FirstAndSecondKind))]
    public void FormOpenedInTheSecondPropertyBelongsToIt(string first, string second, bool controlsClearSelection)
    {
        var vm = NewViewModel(controlsClearSelection);
        Open(vm, first, _both, OffsetOf(first));
        Type(vm);
        var before = Stored();

        vm.LoadPayments(_b);
        if (second == Edit)
        {
            Open(vm, Edit, _both, -4);
            vm.EditSelectedTenant = TenantOf(vm, _onlyB);
        }
        else
        {
            Open(vm, second, _onlyB, -1);
        }
        Assert.DoesNotContain(vm.AvailableTenants, t => t.Id == _onlyA);
        Type(vm);
        vm.SavePaymentCommand.Execute(null);

        Assert.False(vm.IsEditing);
        AssertOnlyWrite(before, second, TypedRow(_b, _onlyB, second == Edit ? -4 : -1));
    }

    // Criterio 5
    [Theory]
    [InlineData(New, false)]
    [InlineData(New, true)]
    [InlineData(Pending, false)]
    [InlineData(Pending, true)]
    [InlineData(Edit, false)]
    [InlineData(Edit, true)]
    public void ReloadingTheSamePropertyKeepsTheFormAndSaves(string kind, bool controlsClearSelection)
    {
        var vm = NewViewModel(controlsClearSelection);
        Open(vm, kind, _both, OffsetOf(kind));
        Type(vm);
        var form = Form(vm);
        var before = Stored();

        vm.LoadPayments(_a);
        Assert.Equal(form, Form(vm));
        vm.SavePaymentCommand.Execute(null);

        Assert.False(vm.IsEditing);
        AssertOnlyWrite(before, kind, TypedRow(_a, _both, OffsetOf(kind)));
    }

    [Theory]
    [InlineData(New)]
    [InlineData(Pending)]
    [InlineData(Edit)]
    public void CancellingWritesNothingEvenAfterVisitingAnotherProperty(string kind)
    {
        var vm = NewViewModel();
        Open(vm, kind, _both, OffsetOf(kind));
        Type(vm);
        var before = Stored();

        vm.LoadPayments(_b);
        vm.CancelEditCommand.Execute(null);
        vm.SavePaymentCommand.Execute(null);
        vm.LoadPayments(_a);
        vm.SavePaymentCommand.Execute(null);

        Assert.False(vm.IsEditing);
        Assert.Equal(before, Stored());
    }
}
