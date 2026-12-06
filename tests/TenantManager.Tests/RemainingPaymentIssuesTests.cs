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

public class RemainingPaymentIssuesTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public RemainingPaymentIssuesTests()
    {
        AppDbContext.DefaultConnectionString = "Data Source=:memory:";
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

    // ─── Issue #5: Centralized Core Calculation & Cross-Layer Parity ─────────

    [Fact]
    public async Task ExpectedChargeCalculator_PaymentsDashboardAndAiAssistant_ProduceExactParityWithoutResidualFixedExpense()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Parity" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var room = new Room { Name = "Room P1", PropertyId = propId, BaseRent = 320m, IsActive = true };
            var tenant = new Tenant { FullName = "Tenant Parity", PropertyId = propId };
            var catUtil = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            var catNet = new ExpenseCategory { Name = "Internet", IsChargeable = true };
            var catTax = new ExpenseCategory { Name = "IBI", IsChargeable = false };
            seed.Rooms.Add(room);
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.AddRange(catUtil, catNet, catTax);
            seed.SaveChanges();
            tenantId = tenant.Id;

            // Variable contract with residual FixedExpenseAmount = 99m (must NOT be added in Variable mode)
            var contract = new RentalContract
            {
                PropertyId = propId,
                RoomId = room.Id,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth, TimeSpan.Zero),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                FixedExpenseAmount = 99m,
                VariableExpensePercentage = 33.33m,
                ExpenseOverrides = new List<ContractExpensePercentageOverride>
                {
                    new() { CategoryId = catUtil.Id, Percentage = 50m },
                    new() { CategoryId = catNet.Id, Percentage = 0m }
                }
            };
            seed.RentalContracts.Add(contract);

            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 320m,
                Status = PaymentStatus.Paid
            });

            seed.ExpenseInvoices.AddRange(
                new ExpenseInvoice { PropertyId = propId, CategoryId = catUtil.Id, Year = prevMonth.Year, Month = prevMonth.Month, Amount = 100m },
                new ExpenseInvoice { PropertyId = propId, CategoryId = catNet.Id, Year = prevMonth.Year, Month = prevMonth.Month, Amount = 40m },
                new ExpenseInvoice { PropertyId = propId, CategoryId = catTax.Id, Year = prevMonth.Year, Month = prevMonth.Month, Amount = 200m }
            );
            seed.SaveChanges();
        }

        using var payDb = CreateContext();
        var payVm = new MonthlyPaymentListViewModel(payDb);
        payVm.LoadPayments(propId);
        var payPending = Assert.Single(payVm.PendingPayments, p => p.TenantId == tenantId);

        using var dashDb = CreateContext();
        var dashVm = new DashboardViewModel(dashDb);
        dashVm.Refresh(propId);
        var dashPending = Assert.Single(dashVm.PendingPayments, p => p.TenantId == tenantId);

        using var aiDb = CreateContext();
        var executor = new SemanticQueryExecutor(aiDb);
        var plan = new SemanticQueryPlan
        {
            Resource = SemanticQueryResource.Payments,
            Operation = SemanticQueryOperation.List,
            Filters = new List<SemanticQueryFilter>
            {
                new() { Field = "propertyId", Operator = SemanticQueryOperator.Equals, Value = propId },
                new() { Field = "status", Operator = SemanticQueryOperator.Equals, Value = "pending" }
            },
            Language = "en"
        };
        var aiResultObj = await executor.ExecuteAsync(plan);
        var aiRows = Assert.IsAssignableFrom<IEnumerable<object>>(aiResultObj).Cast<SemanticPaymentResult>().ToList();
        var aiPending = Assert.Single(aiRows, r => r.TenantName == "Tenant Parity" && r.Year == currentMonth.Year && r.Month == currentMonth.Month);

        // Expected: rent 320.00 + variable expense 50.00 (100 * 50% + 40 * 0%), NO residual 99m
        Assert.Equal(50.00m, payPending.ExpectedExpenseAmount);
        Assert.Equal(50.00m, dashPending.ExpectedExpenseAmount);
        Assert.Equal(370.00m, payPending.TotalExpected);
        Assert.Equal(370.00m, dashPending.TotalExpected);
        Assert.Equal(370.00m, aiPending.ExpectedAmount);
    }

    [Fact]
    public void ExpectedChargeCalculator_PreservesExactDecimalPrecisionWithoutUnapprovedRounding_AndHandlesUtcOffsets()
    {
        var contract = new RentalContract
        {
            Id = 1,
            PropertyId = 1,
            TenantId = 1,
            // Stored with +02:00 / UTC offset on month boundary
            StartDate = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.FromHours(2)),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            MonthlyRent = 320m,
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 33.33m
        };
        var categories = new List<ExpenseCategory> { new() { Id = 1, Name = "Electricity", IsChargeable = true } };
        var invoices = new List<ExpenseInvoice>
        {
            new() { PropertyId = 1, CategoryId = 1, Year = 2026, Month = 11, Amount = 55.77m }
        };

        var result = ExpectedChargeCalculator.CalculateForContractMonth(contract, null, 2026, 12, invoices, categories);
        Assert.NotNull(result);
        // 55.77 * 33.33% = 18.588141 (no arbitrary rounding imposed while policy is pending)
        Assert.Equal(18.588141m, result.ExpectedExpenseAmount);
        Assert.False(result.RequiresExpenseReview);
    }

    [Fact]
    public async Task SemanticQueryExecutor_MultiMonthGapBeforeExtension_EmitsNoPhantomPendingRows()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var baseStart = currentMonth.AddMonths(-5);
        var baseEnd = currentMonth.AddMonths(-3).AddDays(-1); // M-5..M-4 covered; GAP M-3..M-1
        int propId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property AI Gap" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant AIGap", PropertyId = propId };
            var cat = new ExpenseCategory { Name = "Water", IsChargeable = true };
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.Add(cat);
            seed.SaveChanges();

            var contract = new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(baseStart),
                EndDate = new DateTimeOffset(baseEnd),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            };
            seed.RentalContracts.Add(contract);
            seed.SaveChanges();

            seed.RentalContractExtensions.Add(new RentalContractExtension
            {
                PropertyId = propId,
                RentalContractId = contract.Id,
                StartDate = new DateTimeOffset(currentMonth),
                EndDate = new DateTimeOffset(currentMonth.AddMonths(3).AddDays(-1)),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            for (int i = 0; i < 2; i++)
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
                Year = currentMonth.AddMonths(-1).Year,
                Month = currentMonth.AddMonths(-1).Month,
                Amount = 100m
            });
            seed.SaveChanges();
        }

        using var aiDb = CreateContext();
        var executor = new SemanticQueryExecutor(aiDb);
        var resultObj = await executor.ExecuteAsync(new SemanticQueryPlan
        {
            Resource = SemanticQueryResource.Payments,
            Operation = SemanticQueryOperation.List,
            Filters = new List<SemanticQueryFilter>
            {
                new() { Field = "propertyId", Operator = SemanticQueryOperator.Equals, Value = propId },
                new() { Field = "status", Operator = SemanticQueryOperator.Equals, Value = "pending" }
            },
            Language = "en"
        });

        var rows = Assert.IsAssignableFrom<IEnumerable<object>>(resultObj).Cast<SemanticPaymentResult>().ToList();
        var onlyRow = Assert.Single(rows);
        Assert.Equal((currentMonth.Year, currentMonth.Month), (onlyRow.Year, onlyRow.Month));
        Assert.Equal(320m, onlyRow.ExpectedAmount); // 0.00 variable expense due to gap in M-1
    }

    // ─── Issue #3: New Payment Proposal, Breakdown, Explicit Actions & Duplicate Warning ──

    [Fact]
    public void NewPayment_ProposesRentExpensesAndSuggestedAmount_UpdatesBeforeManualEdit_AndRespectsManualEdit()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property NewPay" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant NewPay", PropertyId = propId };
            var cat = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.Add(cat);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 320m,
                Status = PaymentStatus.Paid
            });

            seed.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = propId,
                CategoryId = cat.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                Amount = 111.52m
            });
            seed.SaveChanges();
        }

        using var vmDb = CreateContext();
        var vm = new MonthlyPaymentListViewModel(vmDb);
        vm.LoadPayments(propId);

        vm.NewPaymentCommand.Execute(null);
        Assert.True(vm.IsNewManualPayment);
        Assert.False(vm.IsRegisteringPending);
        Assert.False(vm.IsEditingExisting);
        Assert.Equal(currentMonth.Year, vm.EditYear);
        Assert.Equal(currentMonth.Month, vm.EditMonth);

        vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == tenantId);
        Assert.Equal(320.00m, vm.EditExpectedRentAmount);
        Assert.Equal(55.76m, vm.EditExpectedExpenseAmount);
        Assert.Equal(375.76m, vm.EditSubtotal);
        Assert.Equal(0.00m, vm.EditPriorBalance);
        Assert.Equal(375.76m, vm.EditSuggestedPaidAmount);
        Assert.Equal(375.76m, vm.EditPaidAmount);

        // Changing expected expense before manual edit auto-updates EditPaidAmount
        vm.EditExpectedExpenseAmount = 70.00m;
        Assert.Equal(390.00m, vm.EditSubtotal);
        Assert.Equal(390.00m, vm.EditSuggestedPaidAmount);
        Assert.Equal(390.00m, vm.EditPaidAmount);

        // Once user manually edits EditPaidAmount, subsequent expense edits must NOT overwrite it
        vm.EditPaidAmount = 300.00m;
        vm.EditExpectedExpenseAmount = 80.00m;
        Assert.Equal(400.00m, vm.EditSubtotal);
        Assert.Equal(400.00m, vm.EditSuggestedPaidAmount);
        Assert.Equal(300.00m, vm.EditPaidAmount);
    }

    [Fact]
    public void NewPayment_ExcessCreditNeverProposesNegative_AndFuturePeriodShowsInfoNoticeWithoutInventingExpenses()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var futureMonth = currentMonth.AddMonths(2);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property CreditFuture" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant ExcessCredit", PropertyId = propId };
            seed.Tenants.Add(tenant);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            // +500 credit from prior overpayment
            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 820m,
                Status = PaymentStatus.Paid
            });
            seed.SaveChanges();
        }

        using var vmDb = CreateContext();
        var vm = new MonthlyPaymentListViewModel(vmDb);
        vm.LoadPayments(propId);

        vm.NewPaymentCommand.Execute(null);
        vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == tenantId);

        Assert.Equal(500.00m, vm.EditPriorBalance);
        Assert.Equal(0.00m, vm.EditSuggestedPaidAmount); // Never negative!
        Assert.Equal(0.00m, vm.EditPaidAmount);

        // Switch to future month without previous-month invoices
        vm.EditYear = futureMonth.Year;
        vm.EditMonth = futureMonth.Month;
        Assert.Equal(0.00m, vm.EditExpectedExpenseAmount);
        Assert.True(vm.HasExpenseProposalInfo);
    }

    [Fact]
    public void HistoricalPayment_ExplicitProposeExpensesAndApplySuggested_NeverOverwriteSilently()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int paymentId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property ExplicitActions" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant Historical", PropertyId = propId };
            var cat = new ExpenseCategory { Name = "Utilities", IsChargeable = true };
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.Add(cat);
            seed.SaveChanges();

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            var hist = new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 320m,
                Status = PaymentStatus.Paid
            };
            seed.MonthlyPayments.Add(hist);
            seed.ExpenseInvoices.Add(new ExpenseInvoice
            {
                PropertyId = propId,
                CategoryId = cat.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                Amount = 111.52m
            });
            seed.SaveChanges();
            paymentId = hist.Id;
        }

        using var vmDb = CreateContext();
        var vm = new MonthlyPaymentListViewModel(vmDb);
        vm.LoadPayments(propId);

        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Id == paymentId);
        Assert.True(vm.IsEditingExisting);
        Assert.Equal(0.00m, vm.EditExpectedExpenseAmount);
        Assert.Equal(320.00m, vm.EditPaidAmount);

        // Explicit ProposeExpenses updates ExpectedExpenseAmount without silently changing PaidAmount
        vm.ProposeExpensesCommand.Execute(null);
        Assert.Equal(55.76m, vm.EditExpectedExpenseAmount);
        Assert.Equal(375.76m, vm.EditSubtotal);
        Assert.Equal(375.76m, vm.EditSuggestedPaidAmount);
        Assert.Equal(320.00m, vm.EditPaidAmount);

        // Explicit ApplySuggestedPaidAmount updates EditPaidAmount on demand
        vm.ApplySuggestedPaidAmountCommand.Execute(null);
        Assert.Equal(375.76m, vm.EditPaidAmount);
    }

    [Fact]
    public void SavePayment_DuplicateTenantMonth_ShowsVisibleErrorAndKeepsFormOpen()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property DupCheck" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant Dup", PropertyId = propId };
            seed.Tenants.Add(tenant);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(currentMonth),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Fixed,
                FixedExpenseAmount = 50m
            });

            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = currentMonth.Year,
                Month = currentMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 50m,
                PaidAmount = 370m,
                Status = PaymentStatus.Paid
            });
            seed.SaveChanges();
        }

        using var vmDb = CreateContext();
        var vm = new MonthlyPaymentListViewModel(vmDb);
        vm.LoadPayments(propId);

        vm.NewPaymentCommand.Execute(null);
        vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == tenantId);
        vm.SavePaymentCommand.Execute(null);

        Assert.True(vm.IsEditing);
        Assert.True(vm.HasSaveError);
        Assert.False(string.IsNullOrWhiteSpace(vm.SaveErrorMessage));
    }
}
