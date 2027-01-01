using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.Payments;

namespace TenantManager.Tests;

[Collection("SettingsFile")]
public class PaymentEditingAndBalanceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public PaymentEditingAndBalanceTests()
    {
        AppDbContext.DefaultConnectionString = "Data Source=:memory:";
        SettingsPersistence.SettingsFilePath = "settings_test.json";
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Close();
        _connection.Dispose();
    }

    private AppDbContext CreateContext() => new AppDbContext(_options);

    private static (Property prop, Room room, Tenant tenant) SeedPropertyAndTenant(AppDbContext db, string tenantName = "Tenant One")
    {
        var prop = new Property { Name = "Property A" };
        db.Properties.Add(prop);
        db.SaveChanges();

        var room = new Room { Name = "Room 1", PropertyId = prop.Id, BaseRent = 320m, IsActive = true };
        var tenant = new Tenant { FullName = tenantName, PropertyId = prop.Id };
        db.Rooms.Add(room);
        db.Tenants.Add(tenant);
        db.SaveChanges();

        return (prop, room, tenant);
    }

    // ─── Core TenantBalanceCalculator Tests ───────────────────────────────────

    [Fact]
    public void TenantBalanceCalculator_ZeroCreditAndDebtBalances_ComputeExpectedSignAndSuggestion()
    {
        var payments = new List<MonthlyPayment>
        {
            // Tenant 1: settled (0.00)
            new() { Id = 1, PropertyId = 1, TenantId = 1, Year = 2026, Month = 11, ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 320m, Status = PaymentStatus.Paid },
            // Tenant 2: +10.00 credit
            new() { Id = 2, PropertyId = 1, TenantId = 2, Year = 2026, Month = 11, ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 330m, Status = PaymentStatus.Paid },
            // Tenant 3: -20.00 debt
            new() { Id = 3, PropertyId = 1, TenantId = 3, Year = 2026, Month = 11, ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 300m, Status = PaymentStatus.Partial },
            // Tenant 2 in another property: must not leak into Property 1
            new() { Id = 4, PropertyId = 2, TenantId = 2, Year = 2026, Month = 11, ExpectedRentAmount = 500m, ExpectedExpenseAmount = 0m, PaidAmount = 900m, Status = PaymentStatus.Paid }
        };

        var zeroBalance = TenantBalanceCalculator.CalculateBalance(payments, tenantId: 1, propertyId: 1);
        var creditBalance = TenantBalanceCalculator.CalculateBalance(payments, tenantId: 2, propertyId: 1);
        var debtBalance = TenantBalanceCalculator.CalculateBalance(payments, tenantId: 3, propertyId: 1);

        Assert.Equal(0m, zeroBalance);
        Assert.Equal(10m, creditBalance);
        Assert.Equal(-20m, debtBalance);

        Assert.Equal(375.76m, TenantBalanceCalculator.CalculateSuggestedPaidAmount(320m, 55.76m, zeroBalance));
        Assert.Equal(365.76m, TenantBalanceCalculator.CalculateSuggestedPaidAmount(320m, 55.76m, creditBalance));
        Assert.Equal(395.76m, TenantBalanceCalculator.CalculateSuggestedPaidAmount(320m, 55.76m, debtBalance));
    }

    [Fact]
    public void TenantBalanceCalculator_ExcludePaymentId_PreventsSelfInclusion()
    {
        var payments = new List<MonthlyPayment>
        {
            new() { Id = 10, PropertyId = 1, TenantId = 1, Year = 2026, Month = 11, ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 330m, Status = PaymentStatus.Paid },
            new() { Id = 11, PropertyId = 1, TenantId = 1, Year = 2026, Month = 12, ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 320m, Status = PaymentStatus.Partial }
        };

        var balanceExcludingCurrent = TenantBalanceCalculator.CalculateBalance(payments, tenantId: 1, propertyId: 1, excludePaymentId: 11);
        Assert.Equal(10m, balanceExcludingCurrent);
        Assert.Equal(365.76m, TenantBalanceCalculator.CalculateSuggestedPaidAmount(320m, 55.76m, balanceExcludingCurrent));

        var singlePaymentOnly = new List<MonthlyPayment> { payments[1] };
        Assert.Equal(0m, TenantBalanceCalculator.CalculateBalance(singlePaymentOnly, tenantId: 1, propertyId: 1, excludePaymentId: 11));
    }

    // ─── Historical Editing & First-Open Integrity Tests ──────────────────────

    [Fact]
    public void EditPayment_FirstOpenOfPaidPaymentWithPriorCredit_PreservesStoredPaidAmountAndDate()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        var decPaidDate = new DateTime(2026, 12, 5);
        db.MonthlyPayments.AddRange(
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 11,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 330m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 11, 5)
            },
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 375.76m,
                Status = PaymentStatus.Paid, PaidDate = decPaidDate, Notes = "Bank transfer"
            }
        );
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        var decItem = vm.Payments.Single(p => p.Payment.Year == 2026 && p.Payment.Month == 12);
        vm.SelectedItem = decItem;

        Assert.Equal(320m, vm.EditExpectedRentAmount);
        Assert.Equal(55.76m, vm.EditExpectedExpenseAmount);
        Assert.Equal(375.76m, vm.EditPaidAmount);
        Assert.Equal(PaymentStatus.Paid, vm.EditStatus);
        Assert.Equal(new DateTimeOffset(decPaidDate), vm.EditPaidDate);
        Assert.Equal("Bank transfer", vm.EditNotes);
    }

    [Fact]
    public void EditPayment_FirstOpenOfOverpaidPaidPayment_PreservesOwnOverpayment()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
            ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 385.76m,
            Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 12, 5)
        });
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        vm.SelectedItem = vm.Payments.Single();

        Assert.Equal(385.76m, vm.EditPaidAmount);
        Assert.Equal(PaymentStatus.Paid, vm.EditStatus);
    }

    [Fact]
    public void EditPayment_OpeningPaidAfterPartial_PreservesPaidAmount()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        db.MonthlyPayments.AddRange(
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 11,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 200m,
                Status = PaymentStatus.Partial, PaidDate = new DateTime(2026, 11, 5)
            },
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 375.76m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 12, 5)
            }
        );
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        var novItem = vm.Payments.Single(p => p.Payment.Month == 11);
        var decItem = vm.Payments.Single(p => p.Payment.Month == 12);

        vm.SelectedItem = novItem;
        Assert.Equal(PaymentStatus.Partial, vm.EditStatus);
        Assert.Equal(200m, vm.EditPaidAmount);

        vm.SelectedItem = decItem;
        Assert.Equal(PaymentStatus.Paid, vm.EditStatus);
        Assert.Equal(375.76m, vm.EditPaidAmount);
    }

    [Fact]
    public void EditPayment_NullPaidDate_PreservesNullOnOpen()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
            ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 320m,
            Status = PaymentStatus.Paid, PaidDate = null
        });
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        vm.SelectedItem = vm.Payments.Single();

        Assert.Null(vm.EditPaidDate);
        Assert.Equal(320m, vm.EditPaidAmount);
    }

    [Fact]
    public void EditPayment_EditingNotesAndSaving_DoesNotAlterStoredPaidAmountOrDate()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        db.MonthlyPayments.AddRange(
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 11,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = 330m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 11, 5)
            },
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 375.76m,
                Status = PaymentStatus.Paid, PaidDate = null, Notes = "Initial"
            }
        );
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Month == 12);
        vm.EditNotes = "Updated note only";
        vm.SavePaymentCommand.Execute(null);

        using var verifyDb = CreateContext();
        var saved = verifyDb.MonthlyPayments.Single(p => p.Year == 2026 && p.Month == 12);
        Assert.Equal(375.76m, saved.PaidAmount);
        Assert.Null(saved.PaidDate);
        Assert.Equal("Updated note only", saved.Notes);
    }

    // ─── Status Transitions & Self-Exclusion Tests ────────────────────────────

    [Fact]
    public void EditPayment_PartialToPaidTransition_DoesNotDoubleCountOrOverwriteReceivedAmount()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        var partialPayment = new MonthlyPayment
        {
            PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
            ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 320m,
            Status = PaymentStatus.Partial, PaidDate = new DateTime(2026, 12, 2)
        };
        db.MonthlyPayments.Add(partialPayment);
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        // Balance excluding the payment itself must be 0.00 (not -55.76)
        Assert.Equal(0m, vm.GetTenantBalance(tenant.Id, excludePaymentId: partialPayment.Id));

        vm.SelectedItem = vm.Payments.Single();
        vm.EditStatus = PaymentStatus.Paid;

        // Must preserve recorded 320.00 and NEVER double-count to 431.52
        Assert.Equal(320m, vm.EditPaidAmount);
        Assert.NotEqual(431.52m, vm.EditPaidAmount);

        // User can explicitly edit PaidAmount and save
        vm.EditPaidAmount = 375.76m;
        vm.SavePaymentCommand.Execute(null);

        using var verifyDb = CreateContext();
        var saved = verifyDb.MonthlyPayments.Single(p => p.Id == partialPayment.Id);
        Assert.Equal(PaymentStatus.Paid, saved.Status);
        Assert.Equal(375.76m, saved.PaidAmount);
    }

    [Fact]
    public void EditPayment_PaidToPartialTransition_PreservesStoredPaidAmount()
    {
        using var db = CreateContext();
        var (prop, _, tenant) = SeedPropertyAndTenant(db);

        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 12,
            ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 375.76m,
            Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 12, 5)
        });
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        vm.SelectedItem = vm.Payments.Single();
        vm.EditStatus = PaymentStatus.Partial;

        Assert.Equal(375.76m, vm.EditPaidAmount);
    }

    // ─── Pending & Manual Payment Status Transitions & Manual Override Tests ──

    [Fact]
    public void RegisterPending_CreditAndDebtBalances_SuggestExpectedAmountsAndRespectManualEdit()
    {
        using var db = CreateContext();
        var (prop, room, creditTenant) = SeedPropertyAndTenant(db, "Credit Tenant");
        var debtTenant = new Tenant { FullName = "Debt Tenant", PropertyId = prop.Id };
        var room2 = new Room { Name = "Room 2", PropertyId = prop.Id, BaseRent = 320m, IsActive = true };
        db.Tenants.Add(debtTenant);
        db.Rooms.Add(room2);
        db.SaveChanges();

        var today = DateTime.Today;
        var prevMonth = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
        var curMonthStart = new DateTime(today.Year, today.Month, 1);

        db.RentalContracts.AddRange(
            new RentalContract
            {
                PropertyId = prop.Id, TenantId = creditTenant.Id, RoomId = room.Id,
                StartDate = new DateTimeOffset(prevMonth),
                EndDate = new DateTimeOffset(curMonthStart.AddMonths(3)),
                MonthlyRent = 320m, ExpensePaymentType = ExpensePaymentType.Fixed, FixedExpenseAmount = 55.76m
            },
            new RentalContract
            {
                PropertyId = prop.Id, TenantId = debtTenant.Id, RoomId = room2.Id,
                StartDate = new DateTimeOffset(prevMonth),
                EndDate = new DateTimeOffset(curMonthStart.AddMonths(3)),
                MonthlyRent = 320m, ExpensePaymentType = ExpensePaymentType.Fixed, FixedExpenseAmount = 55.76m
            }
        );

        // Previous month: creditTenant overpaid by +10.00; debtTenant underpaid by -20.00
        db.MonthlyPayments.AddRange(
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = creditTenant.Id, Year = prevMonth.Year, Month = prevMonth.Month,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 385.76m,
                Status = PaymentStatus.Paid, PaidDate = prevMonth.AddDays(2)
            },
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = debtTenant.Id, Year = prevMonth.Year, Month = prevMonth.Month,
                ExpectedRentAmount = 320m, ExpectedExpenseAmount = 55.76m, PaidAmount = 355.76m,
                Status = PaymentStatus.Partial, PaidDate = prevMonth.AddDays(2)
            }
        );
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        var creditPending = vm.PendingPayments.Single(p => p.TenantId == creditTenant.Id && p.Year == today.Year && p.Month == today.Month);
        vm.RegisterPendingCommand.Execute(creditPending);
        Assert.Equal(365.76m, vm.EditPaidAmount);

        // Manually override PaidAmount and toggle status: manual input must be preserved
        vm.EditPaidAmount = 300m;
        vm.EditStatus = PaymentStatus.Partial;
        Assert.Equal(300m, vm.EditPaidAmount);
        vm.EditStatus = PaymentStatus.Paid;
        Assert.Equal(300m, vm.EditPaidAmount);

        // Debt tenant pending suggestion
        var debtPending = vm.PendingPayments.Single(p => p.TenantId == debtTenant.Id && p.Year == today.Year && p.Month == today.Month);
        vm.RegisterPendingCommand.Execute(debtPending);
        Assert.Equal(395.76m, vm.EditPaidAmount);
    }

    [Fact]
    public void StartNewPayment_ManualPaidAmount_IsPreservedAcrossStatusChanges()
    {
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db);

        var today = DateTime.Today;
        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id, TenantId = tenant.Id, RoomId = room.Id,
            StartDate = new DateTimeOffset(new DateTime(today.Year, today.Month, 1).AddMonths(-2)),
            EndDate = new DateTimeOffset(new DateTime(today.Year, today.Month, 1).AddMonths(4)),
            MonthlyRent = 320m, ExpensePaymentType = ExpensePaymentType.Fixed, FixedExpenseAmount = 0m
        });
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);
        vm.NewPaymentCommand.Execute(null);

        vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == tenant.Id);
        vm.EditExpectedRentAmount = 320m;
        vm.EditExpectedExpenseAmount = 55.76m;
        vm.EditPaidAmount = 350m;

        vm.EditStatus = PaymentStatus.Partial;
        Assert.Equal(350m, vm.EditPaidAmount);

        vm.EditStatus = PaymentStatus.Paid;
        Assert.Equal(350m, vm.EditPaidAmount);
    }
}
