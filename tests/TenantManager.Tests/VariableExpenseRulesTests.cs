using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.AI;
using TenantManager.Core.Services.Payments;

namespace TenantManager.Tests;

/// <summary>
/// P-038: reglas aceptadas de gastos variables que faltaban por comprobar. Datos ficticios e importes
/// esperados calculados a mano.
/// </summary>
public class VariableExpenseRulesTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public VariableExpenseRulesTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;

        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    private AppDbContext CreateContext() => new(_options);

    private T Save<T>(T entity) where T : class
    {
        using var db = CreateContext();
        db.Add(entity);
        db.SaveChanges();
        return entity;
    }

    private Property AddProperty(string name) => Save(new Property { Name = name });

    private Tenant AddTenant(Property property, string name) =>
        Save(new Tenant { PropertyId = property.Id, FullName = name });

    private ExpenseCategory AddCategory(string name, bool chargeable = true) =>
        Save(new ExpenseCategory { Name = name, IsChargeable = chargeable });

    private RentalContract AddContract(
        Tenant tenant,
        DateTime start,
        decimal rent,
        decimal percentage,
        DateTime? end = null,
        params (ExpenseCategory Category, decimal Percentage)[] overrides) =>
        Save(new RentalContract
        {
            PropertyId = tenant.PropertyId,
            TenantId = tenant.Id,
            StartDate = new DateTimeOffset(start, TimeSpan.Zero),
            EndDate = end.HasValue ? new DateTimeOffset(end.Value, TimeSpan.Zero) : null,
            MonthlyRent = rent,
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = percentage,
            ExpenseOverrides = overrides
                .Select(o => new ContractExpensePercentageOverride { CategoryId = o.Category.Id, Percentage = o.Percentage })
                .ToList()
        });

    private void AddInvoice(Property property, ExpenseCategory category, DateTime month, decimal amount) =>
        Save(new ExpenseInvoice
        {
            PropertyId = property.Id,
            CategoryId = category.Id,
            Year = month.Year,
            Month = month.Month,
            Amount = amount
        });

    private void AddPayment(Tenant tenant, DateTime month, decimal rent, decimal expense, decimal paid) =>
        Save(new MonthlyPayment
        {
            PropertyId = tenant.PropertyId,
            TenantId = tenant.Id,
            Year = month.Year,
            Month = month.Month,
            ExpectedRentAmount = rent,
            ExpectedExpenseAmount = expense,
            PaidAmount = paid,
            Status = PaymentStatus.Paid
        });

    private ExpectedChargeResult Charge(Tenant tenant, int year, int month)
    {
        using var db = CreateContext();
        var explanation = ChargeExplanationService.ExplainFromDb(db, tenant.PropertyId, tenant.Id, year, month);
        Assert.NotNull(explanation.Recalculated);
        return explanation.Recalculated!.Charge;
    }

    private static DateTime CurrentMonth() => new(DateTime.Today.Year, DateTime.Today.Month, 1);

    // Caso 1: el porcentaje de la prórroga sustituye al general del contrato; las excepciones se mantienen.
    [Fact]
    public void ExtensionPercentage_ReplacesContractPercentage_AndCategoryExceptionsStillApply()
    {
        var property = AddProperty("Vivienda Prueba Prorroga");
        var tenant = AddTenant(property, "Inquilino Prueba Alfa");
        var power = AddCategory("Luz");
        var water = AddCategory("Agua");
        var internet = AddCategory("Internet");
        var contract = AddContract(tenant, new DateTime(2026, 1, 1), 300m, 20m, new DateTime(2026, 6, 30),
            (water, 10m), (internet, 0m));
        Save(new RentalContractExtension
        {
            PropertyId = property.Id,
            RentalContractId = contract.Id,
            StartDate = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            MonthlyRent = 310m,
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 40m
        });
        foreach (var month in new[] { new DateTime(2026, 6, 1), new DateTime(2026, 7, 1) })
        {
            AddInvoice(property, power, month, 150m);
            AddInvoice(property, water, month, 80m);
            AddInvoice(property, internet, month, 45m);
        }

        // Junio (contrato): 150 x 20 % = 30,00; agua 80 x 10 % = 8,00; internet 45 x 0 % = 0 -> 38,00
        Assert.Equal(38.00m, Charge(tenant, 2026, 6).ExpectedExpenseAmount);
        // Julio (prorroga): 150 x 40 % = 60,00; agua 8,00; internet 0 -> 68,00
        Assert.Equal(68.00m, Charge(tenant, 2026, 7).ExpectedExpenseAmount);
    }

    // Caso 2: cada linea se redondea antes de sumar y los empates se alejan de cero, tambien en abonos.
    // 20,69 x 50 % = 10,345 -> 10,35. Redondear la suma daria 20,69 y el redondeo bancario 20,68.
    // Con abono: 100 x 50 % = 50,00; dos de -10,345 -> -10,35 -> 29,30 (suma sin redondear: 29,31; bancario: 29,32).
    [Theory]
    [InlineData(0.00, 20.69, 20.70)]
    [InlineData(0.00, -20.69, -20.70)]
    [InlineData(100.00, -20.69, 29.30)]
    public void PerLineRounding_WithCreditNotes_RoundsEachShareAwayFromZeroBeforeAdding(
        double positiveInvoice, double repeatedInvoice, double expected)
    {
        var property = AddProperty("Vivienda Prueba Abonos");
        var tenant = AddTenant(property, "Inquilino Prueba Beta");
        var power = AddCategory("Luz");
        AddContract(tenant, new DateTime(2026, 1, 1), 300m, 50m);
        var month = new DateTime(2026, 4, 1);
        if (positiveInvoice != 0)
            AddInvoice(property, power, month, (decimal)positiveInvoice);
        AddInvoice(property, power, month, (decimal)repeatedInvoice);
        AddInvoice(property, power, month, (decimal)repeatedInvoice);

        Assert.Equal((decimal)expected, Charge(tenant, 2026, 4).ExpectedExpenseAmount);
    }

    // Caso 4: solo las facturas del mismo año y mes que la cuota, en los dos sentidos del cambio de año.
    // Al 50 %: nov 2026 200 -> 100,00; dic 2026 90,50 -> 45,25; ene 2027 300 -> 150,00.
    [Theory]
    [InlineData(2026, 11, 100.00)]
    [InlineData(2026, 12, 45.25)]
    [InlineData(2027, 1, 150.00)]
    public void Invoices_OfPreviousNextOrSameMonthOfAnotherYear_AreNotIncluded(int year, int month, double expected)
    {
        var property = AddProperty("Vivienda Prueba Meses");
        var tenant = AddTenant(property, "Inquilino Prueba Gamma");
        var power = AddCategory("Luz");
        AddContract(tenant, new DateTime(2025, 10, 1), 300m, 50m, new DateTime(2027, 6, 30));
        AddInvoice(property, power, new DateTime(2025, 12, 1), 777m);
        AddInvoice(property, power, new DateTime(2026, 11, 1), 200m);
        AddInvoice(property, power, new DateTime(2026, 12, 1), 90.50m);
        AddInvoice(property, power, new DateTime(2027, 1, 1), 300m);

        Assert.Equal((decimal)expected, Charge(tenant, year, month).ExpectedExpenseAmount);
    }

    // Caso 6 con gastos variables y centimos.
    // Saldo previo: cobrados 833,45 de 333,00 -> +500,45.
    // Mes M: 100,01 x 33,33 % = 33,333333 -> 33,33; cuota 333,33; cobro 0,00; sobran 167,12.
    // Mes M+1: 80,00 x 33,33 % = 26,664 -> 26,66; cuota 326,66; se aplican 167,12; se sugieren 159,54.
    [Fact]
    public void CreditAboveVariableCharge_CollectsZero_AndCarriesTheCentsToNextMonth()
    {
        var month = CurrentMonth();
        var property = AddProperty("Vivienda Prueba Saldo");
        var tenant = AddTenant(property, "Inquilino Prueba Delta");
        var power = AddCategory("Luz");
        AddContract(tenant, month.AddMonths(-1), 300m, 33.33m);
        AddPayment(tenant, month.AddMonths(-1), 300m, 33m, 833.45m);
        AddInvoice(property, power, month, 100.01m);
        AddInvoice(property, power, month.AddMonths(1), 80m);

        using (var db = CreateContext())
        {
            var vm = new MonthlyPaymentListViewModel(db);
            vm.LoadPayments(property.Id);
            vm.RegisterPendingCommand.Execute(Assert.Single(vm.PendingPayments));

            Assert.Equal(333.33m, vm.EditSubtotal);
            Assert.Equal(500.45m, vm.EditPriorBalance);
            Assert.Equal(333.33m, vm.EditCreditAppliedAmount);
            Assert.Equal(167.12m, vm.EditRemainingCreditAmount);
            Assert.Equal(0m, vm.EditPaidAmount);
            vm.SavePaymentCommand.Execute(null);
            Assert.False(vm.IsEditing);
        }

        using (var db = CreateContext())
        {
            var saved = db.MonthlyPayments.Single(p => p.Year == month.Year && p.Month == month.Month);
            Assert.Equal(33.33m, saved.ExpectedExpenseAmount);
            Assert.Equal(0m, saved.PaidAmount);

            var next = month.AddMonths(1);
            var vm = new MonthlyPaymentListViewModel(db);
            vm.LoadPayments(property.Id);
            vm.NewPaymentCommand.Execute(null);
            vm.EditYear = next.Year;
            vm.EditMonth = next.Month;
            vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == tenant.Id);

            Assert.Equal(326.66m, vm.EditSubtotal);
            Assert.Equal(167.12m, vm.EditPriorBalance);
            Assert.Equal(167.12m, vm.EditCreditAppliedAmount);
            Assert.Equal(0m, vm.EditRemainingCreditAmount);
            Assert.Equal(159.54m, vm.EditPaidAmount);
        }
    }

    // Caso 7: A = 125 x 40 % = 50,00; B = 360 x 25 % = 90,00. Mezcladas darian 194,00 y 121,25.
    [Fact]
    public void TwoProperties_EachChargeUsesOnlyItsOwnInvoices()
    {
        var month = CurrentMonth();
        var power = AddCategory("Luz");
        var first = AddProperty("Vivienda Prueba Norte");
        var second = AddProperty("Vivienda Prueba Sur");
        var firstTenant = AddTenant(first, "Inquilino Prueba Epsilon");
        var secondTenant = AddTenant(second, "Inquilino Prueba Zeta");
        AddContract(firstTenant, month.AddMonths(-1), 300m, 40m);
        AddContract(secondTenant, month.AddMonths(-1), 280m, 25m);
        AddPayment(firstTenant, month.AddMonths(-1), 300m, 0m, 300m);
        AddPayment(secondTenant, month.AddMonths(-1), 280m, 0m, 280m);
        AddInvoice(first, power, month, 125m);
        AddInvoice(second, power, month, 360m);

        foreach (var (property, tenant, expected) in new[] { (first, firstTenant, 50.00m), (second, secondTenant, 90.00m) })
        {
            using var db = CreateContext();
            var payments = new MonthlyPaymentListViewModel(db);
            payments.LoadPayments(property.Id);
            var dashboard = new DashboardViewModel(db);
            dashboard.Refresh(property.Id);

            var pending = Assert.Single(payments.PendingPayments);
            Assert.Equal(tenant.Id, pending.TenantId);
            Assert.Equal(expected, pending.ExpectedExpenseAmount);
            var onDashboard = Assert.Single(dashboard.PendingPayments);
            Assert.Equal(tenant.Id, onDashboard.TenantId);
            Assert.Equal(expected, onDashboard.ExpectedExpenseAmount);
            Assert.Equal(expected, Charge(tenant, month.Year, month.Month).ExpectedExpenseAmount);
        }
    }

    // Casos 1, 2, 3, 4 y 7 combinados, en todos los lugares que muestran la cuota.
    // Luz (general 33,33 %):  100,01 -> 33,333333 -> 33,33; abono -10,00 -> -3,333 -> -3,33
    // Agua (excepcion 50 %):   45,55 -> 22,775 -> 22,78; 20,69 -> 10,345 -> 10,35
    // Internet (excepcion 0 %): 0,00. IBI no repercutible, aunque tenga excepcion del 100 %.
    // Gastos 33,33 - 3,33 + 22,78 + 10,35 = 63,13 (redondear la suma daria 63,12). Cuota 310 + 63,13 = 373,13.
    [Fact]
    public async Task CombinedRules_GiveTheSameChargeInCalculationPaymentsDashboardExplanationAndAssistant()
    {
        var month = CurrentMonth();
        var property = AddProperty("Vivienda Prueba Combinada");
        var other = AddProperty("Vivienda Prueba Ajena");
        var tenant = AddTenant(property, "Inquilino Prueba Eta");
        var power = AddCategory("Luz");
        var water = AddCategory("Agua");
        var internet = AddCategory("Internet");
        var tax = AddCategory("IBI", chargeable: false);
        AddContract(tenant, month.AddMonths(-1), 310m, 33.33m, null, (water, 50m), (internet, 0m), (tax, 100m));
        AddPayment(tenant, month.AddMonths(-1), 310m, 0m, 310m);

        AddInvoice(property, power, month, 100.01m);
        AddInvoice(property, power, month, -10.00m);
        AddInvoice(property, water, month, 45.55m);
        AddInvoice(property, water, month, 20.69m);
        AddInvoice(property, internet, month, 39.99m);
        AddInvoice(property, tax, month, 250m);
        AddInvoice(property, power, month.AddMonths(-1), 500m);
        AddInvoice(property, power, month.AddMonths(1), 700m);
        AddInvoice(other, power, month, 900m);

        using var db = CreateContext();

        // Calculo y explicacion
        var explanation = ChargeExplanationService.ExplainFromDb(db, property.Id, tenant.Id, month.Year, month.Month);
        Assert.Equal(63.13m, explanation.Recalculated!.Charge.ExpectedExpenseAmount);
        Assert.Equal(373.13m, explanation.Recalculated.Breakdown.Subtotal);
        Assert.Equal(373.13m, explanation.Recalculated.Breakdown.SuggestedPaidAmount);
        Assert.Equal(5, explanation.Recalculated.ExpenseLines.Count);
        Assert.Equal(250m, Assert.Single(explanation.Recalculated.ExcludedInvoices).InvoiceAmount);
        var text = ChargeExplanationFormatter.Format(explanation, isSpanish: true);
        Assert.Contains("63,13 €", text);
        Assert.Contains("373,13 €", text);

        // Pagos: tarjeta pendiente y formulario de cobro
        var payments = new MonthlyPaymentListViewModel(db);
        payments.LoadPayments(property.Id);
        var pending = Assert.Single(payments.PendingPayments);
        Assert.Equal(63.13m, pending.ExpectedExpenseAmount);
        Assert.Equal(373.13m, pending.TotalExpected);
        payments.RegisterPendingCommand.Execute(pending);
        Assert.Equal(63.13m, payments.EditExpectedExpenseAmount);
        Assert.Equal(373.13m, payments.EditPaidAmount);

        // Panel
        var dashboard = new DashboardViewModel(db);
        dashboard.Refresh(property.Id);
        var onDashboard = Assert.Single(dashboard.PendingPayments);
        Assert.Equal(63.13m, onDashboard.ExpectedExpenseAmount);
        Assert.Equal(373.13m, onDashboard.TotalExpected);

        // Asistente: consulta de pendientes
        var result = await new SemanticQueryExecutor(db).ExecuteAsync(new SemanticQueryPlan
        {
            Resource = SemanticQueryResource.Payments,
            Operation = SemanticQueryOperation.List,
            Filters = new List<SemanticQueryFilter>
            {
                new() { Field = "propertyId", Operator = SemanticQueryOperator.Equals, Value = property.Id },
                new() { Field = "status", Operator = SemanticQueryOperator.Equals, Value = "pending" }
            },
            Language = "es"
        });
        var row = Assert.Single(Assert.IsAssignableFrom<IEnumerable<object>>(result).Cast<SemanticPaymentResult>());
        Assert.Equal(373.13m, row.ExpectedAmount);
    }
}
