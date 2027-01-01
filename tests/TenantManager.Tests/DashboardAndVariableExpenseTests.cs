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
public class DashboardAndVariableExpenseTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public DashboardAndVariableExpenseTests()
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

    // ─── Issue #4: Dashboard Read-Only Integrity ──────────────────────────────

    [Fact]
    public void DashboardRefresh_RepeatedCalls_PreservePaidPaymentWithZeroAmountAndNullPaidDate()
    {
        var today = DateTime.Today;
        int propertyId;
        int paymentId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Alpha" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propertyId = prop.Id;

            var room = new Room { Name = "Room A1", PropertyId = propertyId, BaseRent = 320m, IsActive = true };
            var tenant = new Tenant { FullName = "Tenant ZeroPaid", PropertyId = propertyId };
            seed.Rooms.Add(room);
            seed.Tenants.Add(tenant);
            seed.SaveChanges();

            var payment = new MonthlyPayment
            {
                PropertyId = propertyId,
                TenantId = tenant.Id,
                Year = today.Year,
                Month = today.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 0m,
                Status = PaymentStatus.Paid,
                PaidDate = null
            };
            seed.MonthlyPayments.Add(payment);
            seed.SaveChanges();
            paymentId = payment.Id;
        }

        using var vmDb = CreateContext();
        var dashboard = new DashboardViewModel(vmDb);

        // Refresh multiple times to verify strict read-only idempotence
        dashboard.Refresh(propertyId);
        dashboard.Refresh(propertyId);

        Assert.Equal(320m, dashboard.ExpectedIncome);
        Assert.Equal(0m, dashboard.CollectedIncome);
        Assert.Equal(1, dashboard.PaidPaymentsCount);
        Assert.Equal(0, dashboard.PartialPaymentsCount);

        using var verifyDb = CreateContext();
        var persisted = verifyDb.MonthlyPayments.AsNoTracking().Single(p => p.Id == paymentId);
        Assert.Equal(0m, persisted.PaidAmount);
        Assert.Null(persisted.PaidDate);
        Assert.Equal(PaymentStatus.Paid, persisted.Status);
    }

    [Fact]
    public void DashboardRefresh_PreservesCreditBalanceConsistencyAndPartialPayments()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var partialPaidDate = currentMonth.AddDays(3);
        int propertyId;
        int tenantCreditId;
        int partialPaymentId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Beta" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propertyId = prop.Id;

            var tenantCredit = new Tenant { FullName = "Tenant Credit", PropertyId = propertyId };
            var tenantPartial = new Tenant { FullName = "Tenant Partial", PropertyId = propertyId };
            seed.Tenants.AddRange(tenantCredit, tenantPartial);
            seed.SaveChanges();
            tenantCreditId = tenantCredit.Id;

            // Prior month overpayment (+400.00 credit)
            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propertyId,
                TenantId = tenantCredit.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 300m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 700m,
                Status = PaymentStatus.Paid,
                PaidDate = prevMonth.AddDays(1)
            });

            // Current month covered by credit (PaidAmount = 0)
            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propertyId,
                TenantId = tenantCredit.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 0m,
                Status = PaymentStatus.Paid,
                PaidDate = null
            });

            // Partial payment for second tenant
            var partial = new MonthlyPayment
            {
                PropertyId = propertyId,
                TenantId = tenantPartial.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                ExpectedRentAmount = 400m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 150m,
                Status = PaymentStatus.Partial,
                PaidDate = partialPaidDate
            };
            seed.MonthlyPayments.Add(partial);
            seed.SaveChanges();
            partialPaymentId = partial.Id;
        }

        using var dashDb = CreateContext();
        var dashboard = new DashboardViewModel(dashDb);
        dashboard.Refresh(propertyId);
        dashboard.Refresh(propertyId);

        Assert.Equal(720m, dashboard.ExpectedIncome);
        Assert.Equal(150m, dashboard.CollectedIncome);
        Assert.Equal(2, dashboard.PaidPaymentsCount);
        Assert.Equal(1, dashboard.PartialPaymentsCount);

        using var paymentsDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(paymentsDb);
        paymentsVm.LoadPayments(propertyId);
        // +400 prior credit - 320 expected (0 paid) = +80 remaining credit
        Assert.Equal(80m, paymentsVm.GetTenantBalance(tenantCreditId));

        using var verifyDb = CreateContext();
        var persistedPartial = verifyDb.MonthlyPayments.AsNoTracking().Single(p => p.Id == partialPaymentId);
        Assert.Equal(150m, persistedPartial.PaidAmount);
        Assert.Equal(partialPaidDate, persistedPartial.PaidDate);
        Assert.Equal(PaymentStatus.Partial, persistedPartial.Status);
    }

    // ─── Issue #2: ExpenseOverrides & Consecutive Extension First Month ───────

    [Fact]
    public void VariableExpenses_WithCategoryOverridesIncludingZeroAndNonChargeableAndOtherProperty_MatchBetweenPaymentsAndDashboard()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int prop1Id;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop1 = new Property { Name = "Property One" };
            var prop2 = new Property { Name = "Property Two" };
            seed.Properties.AddRange(prop1, prop2);
            seed.SaveChanges();
            prop1Id = prop1.Id;

            var room = new Room { Name = "Room 1", PropertyId = prop1.Id, BaseRent = 350m, IsActive = true };
            var tenant = new Tenant { FullName = "Tenant Overrides", PropertyId = prop1.Id };
            seed.Rooms.Add(room);
            seed.Tenants.Add(tenant);

            var catUtilities = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            var catInternet = new ExpenseCategory { Name = "Internet", IsChargeable = true };
            var catTax = new ExpenseCategory { Name = "PropertyTax", IsChargeable = false };
            seed.ExpenseCategories.AddRange(catUtilities, catInternet, catTax);
            seed.SaveChanges();
            tenantId = tenant.Id;

            var contract = new RentalContract
            {
                PropertyId = prop1.Id,
                RoomId = room.Id,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                EndDate = null,
                MonthlyRent = 350m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 33.33m,
                ExpenseOverrides = new List<ContractExpensePercentageOverride>
                {
                    new() { CategoryId = catUtilities.Id, Percentage = 50m },
                    new() { CategoryId = catInternet.Id, Percentage = 0m }
                }
            };
            seed.RentalContracts.Add(contract);

            // Mark previous month as Paid so only current month is pending
            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = prop1.Id,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 350m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 350m,
                Status = PaymentStatus.Paid,
                PaidDate = prevMonth.AddDays(1)
            });

            // Current operational-month invoices in Property One and Property Two
            seed.ExpenseInvoices.AddRange(
                new ExpenseInvoice { PropertyId = prop1.Id, CategoryId = catUtilities.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 100.00m },
                new ExpenseInvoice { PropertyId = prop1.Id, CategoryId = catInternet.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 40.00m },
                new ExpenseInvoice { PropertyId = prop1.Id, CategoryId = catTax.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 200.00m },
                new ExpenseInvoice { PropertyId = prop2.Id, CategoryId = catUtilities.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 300.00m }
            );
            seed.SaveChanges();
        }

        using var paymentsDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(paymentsDb);
        paymentsVm.LoadPayments(prop1Id);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(prop1Id);

        var paymentPending = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        var dashPending = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);

        // 100 * 50% + 40 * 0% = 50.00 (PropertyTax is non-chargeable; Property Two invoice is excluded)
        Assert.Equal(50.00m, paymentPending.ExpectedExpenseAmount);
        Assert.Equal(50.00m, dashPending.ExpectedExpenseAmount);
        Assert.Equal(paymentPending.ExpectedExpenseAmount, dashPending.ExpectedExpenseAmount);
    }

    [Fact]
    public void VariableExpenses_WithoutOverrides_ApplyBasePercentageConsistentlyInPaymentsAndDashboard()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property BasePct" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var room = new Room { Name = "Room B", PropertyId = prop.Id, BaseRent = 300m, IsActive = true };
            var tenant = new Tenant { FullName = "Tenant BasePct", PropertyId = prop.Id };
            var catElectricity = new ExpenseCategory { Name = "Electricity", IsChargeable = true };
            var catWater = new ExpenseCategory { Name = "Water", IsChargeable = true };
            var catInsurance = new ExpenseCategory { Name = "Insurance", IsChargeable = false };
            seed.Rooms.Add(room);
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.AddRange(catElectricity, catWater, catInsurance);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = prop.Id,
                RoomId = room.Id,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 25m
            });

            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = prop.Id,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 300m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 300m,
                Status = PaymentStatus.Paid
            });

            seed.ExpenseInvoices.AddRange(
                new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElectricity.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 100.00m },
                new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catWater.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 60.00m },
                new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catInsurance.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 200.00m }
            );
            seed.SaveChanges();
        }

        using var paymentsDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(paymentsDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        var paymentPending = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        var dashPending = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);

        Assert.Equal(40.00m, paymentPending.ExpectedExpenseAmount);
        Assert.Equal(40.00m, dashPending.ExpectedExpenseAmount);
    }

    [Fact]
    public void VariableExpenses_FirstMonthOfConsecutiveExtensionChargesPreviousMonth_WhileNewContractFirstMonthIsZero()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var baseStart = currentMonth.AddMonths(-11);
        var baseEnd = currentMonth.AddDays(-1);
        var extensionEnd = currentMonth.AddMonths(6).AddDays(-1);
        int propId;
        int extendedTenantId;
        int newTenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Extension" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var room1 = new Room { Name = "Room Ext", PropertyId = prop.Id, BaseRent = 320m, IsActive = true };
            var room2 = new Room { Name = "Room New", PropertyId = prop.Id, BaseRent = 320m, IsActive = true };
            var extendedTenant = new Tenant { FullName = "Tenant Extended", PropertyId = prop.Id };
            var newTenant = new Tenant { FullName = "Tenant BrandNew", PropertyId = prop.Id };
            var catUtilities = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            seed.Rooms.AddRange(room1, room2);
            seed.Tenants.AddRange(extendedTenant, newTenant);
            seed.ExpenseCategories.Add(catUtilities);
            seed.SaveChanges();
            extendedTenantId = extendedTenant.Id;
            newTenantId = newTenant.Id;

            // Base contract (11 months ending last day of prevMonth) + consecutive extension starting currentMonth
            var baseContract = new RentalContract
            {
                PropertyId = prop.Id,
                RoomId = room1.Id,
                TenantId = extendedTenant.Id,
                StartDate = new DateTimeOffset(baseStart),
                EndDate = new DateTimeOffset(baseEnd),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            };
            seed.RentalContracts.Add(baseContract);
            seed.SaveChanges();

            seed.RentalContractExtensions.Add(new RentalContractExtension
            {
                RentalContractId = baseContract.Id,
                StartDate = new DateTimeOffset(currentMonth),
                EndDate = new DateTimeOffset(extensionEnd),
                MonthlyRent = 340m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            // Mark all 11 months of base contract as Paid
            for (int i = 0; i < 11; i++)
            {
                var m = baseStart.AddMonths(i);
                seed.MonthlyPayments.Add(new MonthlyPayment
                {
                    PropertyId = prop.Id,
                    TenantId = extendedTenant.Id,
                    Year = m.Year,
                    Month = m.Month,
                    ExpectedRentAmount = 320m,
                    ExpectedExpenseAmount = 0m,
                    PaidAmount = 320m,
                    Status = PaymentStatus.Paid
                });
            }

            // Brand-new contract starting in currentMonth
            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = prop.Id,
                RoomId = room2.Id,
                TenantId = newTenant.Id,
                StartDate = new DateTimeOffset(currentMonth),
                EndDate = new DateTimeOffset(extensionEnd),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            // Current operational-month chargeable invoice: 111.52 -> 50% = 55.76
            seed.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = prop.Id,
                CategoryId = catUtilities.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                Amount = 111.52m
            });
            seed.SaveChanges();
        }

        using var paymentsDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(paymentsDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        var payExt = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == extendedTenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        var dashExt = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == extendedTenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        Assert.Equal(55.76m, payExt.ExpectedExpenseAmount);
        Assert.Equal(55.76m, dashExt.ExpectedExpenseAmount);
        Assert.Equal(340m, payExt.ExpectedRentAmount);
        Assert.Equal(340m, dashExt.ExpectedRentAmount);

        var payNew = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == newTenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        var dashNew = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == newTenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        Assert.Equal(0.00m, payNew.ExpectedExpenseAmount);
        Assert.Equal(0.00m, dashNew.ExpectedExpenseAmount);
    }

    [Fact]
    public void VariableExpenses_NoChargeableInvoicesInPreviousMonth_ReturnsZeroInPaymentsAndDashboard()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property EmptyInvoices" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var room = new Room { Name = "Room E", PropertyId = prop.Id, BaseRent = 300m, IsActive = true };
            var tenant = new Tenant { FullName = "Tenant NoInv", PropertyId = prop.Id };
            var nonChargeable = new ExpenseCategory { Name = "IBI", IsChargeable = false };
            seed.Rooms.Add(room);
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.Add(nonChargeable);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = prop.Id,
                RoomId = room.Id,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = prop.Id,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 300m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 300m,
                Status = PaymentStatus.Paid
            });

            seed.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = prop.Id,
                CategoryId = nonChargeable.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                Amount = 500m
            });
            seed.SaveChanges();
        }

        using var paymentsDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(paymentsDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        var payPending = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == tenantId);
        var dashPending = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == tenantId);
        Assert.Equal(0.00m, payPending.ExpectedExpenseAmount);
        Assert.Equal(0.00m, dashPending.ExpectedExpenseAmount);
    }

    [Fact]
    public void FixedExpenseContractsAndExtensions_ApplyFixedAmountFromFirstMonth_AndPreserveHistoricalPayments()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int fixedNewTenantId;
        int fixedExtTenantId;
        int historicalPaymentId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Fixed" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var room1 = new Room { Name = "Room F1", PropertyId = prop.Id, BaseRent = 300m, IsActive = true };
            var room2 = new Room { Name = "Room F2", PropertyId = prop.Id, BaseRent = 310m, IsActive = true };
            var fixedNewTenant = new Tenant { FullName = "Tenant FixedNew", PropertyId = prop.Id };
            var fixedExtTenant = new Tenant { FullName = "Tenant FixedExt", PropertyId = prop.Id };
            seed.Rooms.AddRange(room1, room2);
            seed.Tenants.AddRange(fixedNewTenant, fixedExtTenant);
            seed.SaveChanges();
            fixedNewTenantId = fixedNewTenant.Id;
            fixedExtTenantId = fixedExtTenant.Id;

            // New Fixed contract starting this month
            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = prop.Id,
                RoomId = room1.Id,
                TenantId = fixedNewTenant.Id,
                StartDate = new DateTimeOffset(currentMonth),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Fixed,
                FixedExpenseAmount = 65m
            });

            // Base contract + Fixed extension starting this month
            var baseContract = new RentalContract
            {
                PropertyId = prop.Id,
                RoomId = room2.Id,
                TenantId = fixedExtTenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                EndDate = new DateTimeOffset(currentMonth.AddDays(-1)),
                MonthlyRent = 310m,
                ExpensePaymentType = ExpensePaymentType.Fixed,
                FixedExpenseAmount = 50m
            };
            seed.RentalContracts.Add(baseContract);
            seed.SaveChanges();

            seed.RentalContractExtensions.Add(new RentalContractExtension
            {
                RentalContractId = baseContract.Id,
                StartDate = new DateTimeOffset(currentMonth),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Fixed,
                FixedExpenseAmount = 80m
            });

            // Existing historical payment with custom values (must never be overwritten)
            var historical = new MonthlyPayment
            {
                PropertyId = prop.Id,
                TenantId = fixedExtTenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 310m,
                ExpectedExpenseAmount = 12.34m,
                PaidAmount = 312.34m,
                Status = PaymentStatus.Paid,
                PaidDate = prevMonth.AddDays(5)
            };
            seed.MonthlyPayments.Add(historical);
            seed.SaveChanges();
            historicalPaymentId = historical.Id;
        }

        using var paymentsDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(paymentsDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        var payNew = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == fixedNewTenantId);
        var dashNew = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == fixedNewTenantId);
        Assert.Equal(65m, payNew.ExpectedExpenseAmount);
        Assert.Equal(65m, dashNew.ExpectedExpenseAmount);

        var payExt = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == fixedExtTenantId);
        var dashExt = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == fixedExtTenantId);
        Assert.Equal(80m, payExt.ExpectedExpenseAmount);
        Assert.Equal(80m, dashExt.ExpectedExpenseAmount);

        using var verifyDb = CreateContext();
        var persisted = verifyDb.MonthlyPayments.AsNoTracking().Single(p => p.Id == historicalPaymentId);
        Assert.Equal(12.34m, persisted.ExpectedExpenseAmount);
        Assert.Equal(312.34m, persisted.PaidAmount);
    }

    // ─── P-008: Contractual Coverage (M vs M-1), Gaps, Chained Extensions & Manual Review ──

    [Fact]
    public void ContractCoverageEvaluator_Handles28To31DayMonths_LeapYear_NewYear_AndMidMonthContiguousExtensions()
    {
        // 28-day February (2025-02): Full when 1..28, Partial when 1..27
        var cFeb28 = new RentalContract { Id = 1, StartDate = new DateTimeOffset(new DateTime(2025, 2, 1)), EndDate = new DateTimeOffset(new DateTime(2025, 2, 28)) };
        var rFeb28 = ContractCoverageEvaluator.EvaluateMonthCoverage(cFeb28, null, 2025, 2);
        Assert.Equal(MonthCoverageStatus.Full, rFeb28.Status);
        Assert.Equal(28, rFeb28.CoveredDays);
        Assert.Equal(28, rFeb28.TotalDaysInMonth);

        var cFeb28Partial = new RentalContract { Id = 2, StartDate = new DateTimeOffset(new DateTime(2025, 2, 1)), EndDate = new DateTimeOffset(new DateTime(2025, 2, 27)) };
        var rFeb28Partial = ContractCoverageEvaluator.EvaluateMonthCoverage(cFeb28Partial, null, 2025, 2);
        Assert.Equal(MonthCoverageStatus.Partial, rFeb28Partial.Status);
        Assert.Equal(27, rFeb28Partial.CoveredDays);

        // 29-day leap February (2024-02): 1..28 is Partial, 1..29 is Full
        var cLeapPartial = new RentalContract { Id = 3, StartDate = new DateTimeOffset(new DateTime(2024, 2, 1)), EndDate = new DateTimeOffset(new DateTime(2024, 2, 28)) };
        Assert.Equal(MonthCoverageStatus.Partial, ContractCoverageEvaluator.EvaluateMonthCoverage(cLeapPartial, null, 2024, 2).Status);

        var cLeapFull = new RentalContract { Id = 4, StartDate = new DateTimeOffset(new DateTime(2024, 2, 1)), EndDate = new DateTimeOffset(new DateTime(2024, 2, 29)) };
        Assert.Equal(MonthCoverageStatus.Full, ContractCoverageEvaluator.EvaluateMonthCoverage(cLeapFull, null, 2024, 2).Status);

        // 30-day April (2026-04) via contiguous mid-month extension (base 1..15 + ext 16..30 = Full 30/30)
        var cApr = new RentalContract { Id = 5, StartDate = new DateTimeOffset(new DateTime(2026, 4, 1)), EndDate = new DateTimeOffset(new DateTime(2026, 4, 15)) };
        var extApr = new[] { new RentalContractExtension { RentalContractId = 5, StartDate = new DateTimeOffset(new DateTime(2026, 4, 16)), EndDate = new DateTimeOffset(new DateTime(2026, 4, 30)) } };
        var rApr = ContractCoverageEvaluator.EvaluateMonthCoverage(cApr, extApr, 2026, 4);
        Assert.Equal(MonthCoverageStatus.Full, rApr.Status);
        Assert.Equal(30, rApr.CoveredDays);

        // 31-day December & New Year crossover: billing 2026-01 evaluates 2025-12 (31 days)
        var cDec = new RentalContract { Id = 6, StartDate = new DateTimeOffset(new DateTime(2025, 12, 1)), EndDate = new DateTimeOffset(new DateTime(2025, 12, 31)) };
        var rNewYear = ContractCoverageEvaluator.EvaluatePreviousMonthCoverage(cDec, null, 2026, 1);
        Assert.Equal(MonthCoverageStatus.Full, rNewYear.Status);
        Assert.Equal(31, rNewYear.CoveredDays);
        Assert.Equal(31, rNewYear.TotalDaysInMonth);

        // No coverage at all in 2025-11
        var rNone = ContractCoverageEvaluator.EvaluateMonthCoverage(cDec, null, 2025, 11);
        Assert.Equal(MonthCoverageStatus.None, rNone.Status);
        Assert.Equal(0, rNone.CoveredDays);
    }

    [Fact]
    public void MultiMonthGapBeforeExtension_ProducesZeroExpenses_AndNoPhantomPendingPaymentsInDashboardOrPayments()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var baseStart = currentMonth.AddMonths(-6);
        var baseEnd = currentMonth.AddMonths(-3).AddDays(-1); // M-6..M-4 covered; GAP in M-3, M-2, M-1
        var extEnd = currentMonth.AddMonths(6).AddDays(-1);
        int propId;
        int varTenantId;
        int fixedTenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property MultiGap" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var catUtilities = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            var varTenant = new Tenant { FullName = "Tenant VarGap", PropertyId = propId };
            var fixedTenant = new Tenant { FullName = "Tenant FixedGap", PropertyId = propId };
            seed.ExpenseCategories.Add(catUtilities);
            seed.Tenants.AddRange(varTenant, fixedTenant);
            seed.SaveChanges();
            varTenantId = varTenant.Id;
            fixedTenantId = fixedTenant.Id;

            var varContract = new RentalContract
            {
                PropertyId = propId,
                TenantId = varTenant.Id,
                StartDate = new DateTimeOffset(baseStart),
                EndDate = new DateTimeOffset(baseEnd),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            };
            var fixedContract = new RentalContract
            {
                PropertyId = propId,
                TenantId = fixedTenant.Id,
                StartDate = new DateTimeOffset(baseStart),
                EndDate = new DateTimeOffset(baseEnd),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Fixed,
                FixedExpenseAmount = 50m
            };
            seed.RentalContracts.AddRange(varContract, fixedContract);
            seed.SaveChanges();

            seed.RentalContractExtensions.AddRange(
                new RentalContractExtension
                {
                    PropertyId = propId,
                    RentalContractId = varContract.Id,
                    StartDate = new DateTimeOffset(currentMonth),
                    EndDate = new DateTimeOffset(extEnd),
                    MonthlyRent = 320m,
                    ExpensePaymentType = ExpensePaymentType.Variable,
                    VariableExpensePercentage = 50m
                },
                new RentalContractExtension
                {
                    PropertyId = propId,
                    RentalContractId = fixedContract.Id,
                    StartDate = new DateTimeOffset(currentMonth),
                    EndDate = new DateTimeOffset(extEnd),
                    MonthlyRent = 320m,
                    ExpensePaymentType = ExpensePaymentType.Fixed,
                    FixedExpenseAmount = 75m
                });

            // Mark base contract months (M-6..M-4) paid
            for (int i = 0; i < 3; i++)
            {
                var m = baseStart.AddMonths(i);
                seed.MonthlyPayments.AddRange(
                    new MonthlyPayment { PropertyId = propId, TenantId = varTenant.Id, Year = m.Year, Month = m.Month, ExpectedRentAmount = 300m, PaidAmount = 300m, Status = PaymentStatus.Paid },
                    new MonthlyPayment { PropertyId = propId, TenantId = fixedTenant.Id, Year = m.Year, Month = m.Month, ExpectedRentAmount = 300m, PaidAmount = 300m, Status = PaymentStatus.Paid });
            }

            // Invoices during gap months including M-1
            for (int i = 1; i <= 3; i++)
            {
                var m = currentMonth.AddMonths(-i);
                seed.ExpenseInvoices.Add(new ExpenseInvoice { PropertyId = propId, CategoryId = catUtilities.Id, Year = m.Year, Month = m.Month, Amount = 100m });
            }
            seed.SaveChanges();
        }

        using var payDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(payDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        // No phantom pending payments in gap months M-3, M-2, M-1: strictly 1 pending per tenant (currentMonth M)
        var payVar = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == varTenantId);
        var dashVar = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == varTenantId);
        Assert.Equal((currentMonth.Year, currentMonth.Month), (payVar.Year, payVar.Month));
        Assert.Equal((currentMonth.Year, currentMonth.Month), (dashVar.Year, dashVar.Month));
        Assert.Equal(0.00m, payVar.ExpectedExpenseAmount);
        Assert.Equal(0.00m, dashVar.ExpectedExpenseAmount);
        Assert.False(payVar.RequiresExpenseReview);
        Assert.False(dashVar.RequiresExpenseReview);

        var payFixed = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == fixedTenantId);
        var dashFixed = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == fixedTenantId);
        Assert.Equal((currentMonth.Year, currentMonth.Month), (payFixed.Year, payFixed.Month));
        Assert.Equal((currentMonth.Year, currentMonth.Month), (dashFixed.Year, dashFixed.Month));
        Assert.Equal(75.00m, payFixed.ExpectedExpenseAmount);
        Assert.Equal(75.00m, dashFixed.ExpectedExpenseAmount);
        Assert.False(payFixed.RequiresExpenseReview);
        Assert.False(dashFixed.RequiresExpenseReview);
    }

    [Fact]
    public void ChainedConsecutiveExtensions_FullPreviousMonthCoverage_ProposesHabitualVariableExpensesInPaymentsAndDashboard()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var baseStart = currentMonth.AddMonths(-6);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Chained" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var cat = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            var tenant = new Tenant { FullName = "Tenant Chained", PropertyId = propId };
            seed.ExpenseCategories.Add(cat);
            seed.Tenants.Add(tenant);
            seed.SaveChanges();
            tenantId = tenant.Id;

            var baseContract = new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(baseStart),
                EndDate = new DateTimeOffset(currentMonth.AddMonths(-3).AddDays(-1)),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            };
            seed.RentalContracts.Add(baseContract);
            seed.SaveChanges();

            // Ext1 covers M-3..M-1; Ext2 covers M..M+5
            seed.RentalContractExtensions.AddRange(
                new RentalContractExtension
                {
                    PropertyId = propId,
                    RentalContractId = baseContract.Id,
                    StartDate = new DateTimeOffset(currentMonth.AddMonths(-3)),
                    EndDate = new DateTimeOffset(currentMonth.AddDays(-1)),
                    MonthlyRent = 310m,
                    ExpensePaymentType = ExpensePaymentType.Variable,
                    VariableExpensePercentage = 50m
                },
                new RentalContractExtension
                {
                    PropertyId = propId,
                    RentalContractId = baseContract.Id,
                    StartDate = new DateTimeOffset(currentMonth),
                    EndDate = new DateTimeOffset(currentMonth.AddMonths(6).AddDays(-1)),
                    MonthlyRent = 330m,
                    ExpensePaymentType = ExpensePaymentType.Variable,
                    VariableExpensePercentage = 50m
                });

            for (int i = 0; i < 6; i++)
            {
                var m = baseStart.AddMonths(i);
                seed.MonthlyPayments.Add(new MonthlyPayment
                {
                    PropertyId = propId,
                    TenantId = tenant.Id,
                    Year = m.Year,
                    Month = m.Month,
                    ExpectedRentAmount = 300m,
                    PaidAmount = 300m,
                    Status = PaymentStatus.Paid
                });
            }

            seed.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = propId,
                CategoryId = cat.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                Amount = 120.00m
            });
            seed.SaveChanges();
        }

        using var payDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(payDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        var payPending = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == tenantId);
        var dashPending = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == tenantId);

        Assert.Equal(60.00m, payPending.ExpectedExpenseAmount);
        Assert.Equal(60.00m, dashPending.ExpectedExpenseAmount);
        Assert.False(payPending.RequiresExpenseReview);
        Assert.False(dashPending.RequiresExpenseReview);
    }

    [Fact]
    public void PartialPreviousMonthCoverage_FlagsVisibleReviewInPaymentsAndDashboard_AndBlocksSaveUntilManuallyConfirmed()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var prevMonthDays = DateTime.DaysInMonth(prevMonth.Year, prevMonth.Month);
        var baseStart = currentMonth.AddMonths(-3);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property PartialM1" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var cat = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            var tenant = new Tenant { FullName = "Tenant PartialM1", PropertyId = propId };
            seed.ExpenseCategories.Add(cat);
            seed.Tenants.Add(tenant);
            seed.SaveChanges();
            tenantId = tenant.Id;

            // Base contract covers days 1..15 of M-1 (partial coverage), extension starts day 1 of M
            var baseContract = new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(baseStart),
                EndDate = new DateTimeOffset(new DateTime(prevMonth.Year, prevMonth.Month, 15)),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            };
            seed.RentalContracts.Add(baseContract);
            seed.SaveChanges();

            seed.RentalContractExtensions.Add(new RentalContractExtension
            {
                PropertyId = propId,
                RentalContractId = baseContract.Id,
                StartDate = new DateTimeOffset(currentMonth),
                EndDate = new DateTimeOffset(currentMonth.AddMonths(6).AddDays(-1)),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            for (int i = 0; i < 3; i++)
            {
                var m = baseStart.AddMonths(i);
                seed.MonthlyPayments.Add(new MonthlyPayment
                {
                    PropertyId = propId,
                    TenantId = tenant.Id,
                    Year = m.Year,
                    Month = m.Month,
                    ExpectedRentAmount = 300m,
                    PaidAmount = 300m,
                    Status = PaymentStatus.Paid
                });
            }

            seed.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = propId,
                CategoryId = cat.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                Amount = 100.00m
            });
            seed.SaveChanges();
        }

        using var payDb = CreateContext();
        var paymentsVm = new MonthlyPaymentListViewModel(payDb);
        paymentsVm.LoadPayments(propId);

        using var dashDb = CreateContext();
        var dashboardVm = new DashboardViewModel(dashDb);
        dashboardVm.Refresh(propId);

        var payPending = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == tenantId);
        var dashPending = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == tenantId);

        // Both Payments and Dashboard flag manual review, do NOT auto-settle 50.00 or prorate
        Assert.True(payPending.RequiresExpenseReview);
        Assert.True(dashPending.RequiresExpenseReview);
        Assert.Equal(0.00m, payPending.ExpectedExpenseAmount);
        Assert.Equal(0.00m, dashPending.ExpectedExpenseAmount);
        Assert.Equal(50.00m, payPending.ReferenceFullMonthExpenseAmount);
        Assert.Equal(50.00m, dashPending.ReferenceFullMonthExpenseAmount);
        Assert.Equal(15, payPending.PreviousMonthCoveredDays);
        Assert.Equal(prevMonthDays, payPending.PreviousMonthTotalDays);
        Assert.False(string.IsNullOrWhiteSpace(payPending.ExpenseReviewNotice));
        Assert.Equal(payPending.ExpenseReviewNotice, dashPending.ExpenseReviewNotice);

        // Open pending payment in register form: Save is blocked until explicitly confirmed
        paymentsVm.RegisterPendingCommand.Execute(payPending);
        Assert.True(paymentsVm.IsEditing);
        Assert.True(paymentsVm.RequiresExpenseReview);
        Assert.False(paymentsVm.IsExpenseReviewConfirmed);
        Assert.False(paymentsVm.CanSavePayment);
        Assert.Contains("50", paymentsVm.ExpenseReviewWarningText);

        // Attempting to save without confirmation must NOT persist any record
        paymentsVm.SavePaymentCommand.Execute(null);
        Assert.True(paymentsVm.IsEditing);
        using (var checkBlockedDb = CreateContext())
        {
            Assert.False(checkBlockedDb.MonthlyPayments.Any(p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month));
        }

        // User reviews, enters manual expense amount (25.00), confirms, and saves
        paymentsVm.EditExpectedExpenseAmount = 25.00m;
        paymentsVm.EditPaidAmount = 345.00m;
        paymentsVm.IsExpenseReviewConfirmed = true;
        Assert.True(paymentsVm.CanSavePayment);

        paymentsVm.SavePaymentCommand.Execute(null);
        Assert.False(paymentsVm.IsEditing);

        using var verifyDb = CreateContext();
        var saved = verifyDb.MonthlyPayments.AsNoTracking()
            .Single(p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);
        Assert.Equal(25.00m, saved.ExpectedExpenseAmount);
        Assert.Equal(345.00m, saved.PaidAmount);
    }
}
