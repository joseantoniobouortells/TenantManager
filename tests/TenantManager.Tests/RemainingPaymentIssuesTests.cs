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
                new ExpenseInvoice { PropertyId = propId, CategoryId = catUtil.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 100m },
                new ExpenseInvoice { PropertyId = propId, CategoryId = catNet.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 40m },
                new ExpenseInvoice { PropertyId = propId, CategoryId = catTax.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 200m }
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
    public void ExpectedChargeCalculator_RoundsPerInvoiceHalfUpForPositiveShares_AndHandlesUtcOffsets()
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
            new() { Id = 10, PropertyId = 1, CategoryId = 1, Year = 2026, Month = 12, Amount = 55.77m }
        };

        var result = ExpectedChargeCalculator.CalculateForContractMonth(contract, null, 2026, 12, invoices, categories);
        Assert.NotNull(result);
        // 55.77 * 33.33% = 18.588141 -> rounded per line to 18.59 (approved 07-12-2026)
        Assert.Equal(18.59m, result.ExpectedExpenseAmount);
        Assert.NotNull(result.ExpenseLines);
        var line = Assert.Single(result.ExpenseLines);
        Assert.Equal(18.588141m, line.RawShare);
        Assert.Equal(18.59m, line.RoundedShare);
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
                Year = currentMonth.Year,
                Month = currentMonth.Month,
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
                Year = currentMonth.Year,
                Month = currentMonth.Month,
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

    // ─── P-011: Approved Rules (Excess Credit Carry-Over, Point-in-Time Balance, Per-Invoice Rounding) ──

    [Fact]
    public void ExcessCredit400_Covers320ChargeWithZeroPaid_AndCarries80ToNextMonthWithoutDoubleConsumption()
    {
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var nextMonth = currentMonth.AddMonths(1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property Excess400" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant Credit400", PropertyId = propId };
            seed.Tenants.Add(tenant);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 320m,
                ExpensePaymentType = ExpensePaymentType.Fixed,
                FixedExpenseAmount = 0m
            });

            // Month M-1: +400.00 credit (Paid 720 on 320 expected)
            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 320m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 720m,
                Status = PaymentStatus.Paid,
                PaidDate = prevMonth.AddDays(1)
            });
            seed.SaveChanges();
        }

        // Step 1: Collect Month M (320 expected) -> 0 suggested, 320 applied, 80 remaining
        using (var vmDb = CreateContext())
        {
            var vm = new MonthlyPaymentListViewModel(vmDb);
            vm.LoadPayments(propId);
            var pendingM = Assert.Single(vm.PendingPayments, p => p.TenantId == tenantId && p.Year == currentMonth.Year && p.Month == currentMonth.Month);

            vm.RegisterPendingCommand.Execute(pendingM);
            Assert.Equal(320m, vm.EditSubtotal);
            Assert.Equal(400m, vm.EditPriorBalance);
            Assert.Equal(320m, vm.EditCreditAppliedAmount);
            Assert.Equal(80m, vm.EditRemainingCreditAmount);
            Assert.True(vm.HasCreditApplied);
            Assert.True(vm.HasRemainingCredit);
            Assert.Equal(0m, vm.EditSuggestedPaidAmount);
            Assert.Equal(0m, vm.EditPaidAmount);

            // Save Month M with PaidAmount = 0.00, Status = Paid
            vm.SavePaymentCommand.Execute(null);
            Assert.False(vm.IsEditing);
        }

        // Step 2: Verify Dashboard Refresh preserves PaidAmount = 0.00 (issue #4 parity)
        using (var dashDb = CreateContext())
        {
            var dash = new DashboardViewModel(dashDb);
            dash.Refresh(propId);
            Assert.Equal(320m, dash.ExpectedIncome);
            Assert.Equal(0m, dash.CollectedIncome);
        }

        // Step 3: Open Month M+1 (320 expected) -> carries exactly +80 credit -> 240 suggested
        using (var nextDb = CreateContext())
        {
            var vm = new MonthlyPaymentListViewModel(nextDb);
            vm.LoadPayments(propId);
            vm.NewPaymentCommand.Execute(null);
            vm.EditYear = nextMonth.Year;
            vm.EditMonth = nextMonth.Month;
            vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == tenantId);

            Assert.Equal(320m, vm.EditSubtotal);
            Assert.Equal(80m, vm.EditPriorBalance);
            Assert.Equal(80m, vm.EditCreditAppliedAmount);
            Assert.Equal(0m, vm.EditRemainingCreditAmount);
            Assert.True(vm.HasCreditApplied);
            Assert.False(vm.HasRemainingCredit);
            Assert.Equal(240m, vm.EditSuggestedPaidAmount);
            Assert.Equal(240m, vm.EditPaidAmount);
        }
    }

    [Fact]
    public void TenantBalanceBreakdown_HandlesCreditEqualLessDebtAndPartialWithoutDoubleConsumption()
    {
        // Credit equal to charge (320 vs 320)
        var eq = TenantBalanceCalculator.CalculateBreakdown(320m, 0m, 320m);
        Assert.Equal(320m, eq.CreditAppliedAmount);
        Assert.Equal(0m, eq.RemainingCreditAmount);
        Assert.Equal(0m, eq.SuggestedPaidAmount);

        // Credit less than charge (100 vs 320)
        var less = TenantBalanceCalculator.CalculateBreakdown(320m, 0m, 100m);
        Assert.Equal(100m, less.CreditAppliedAmount);
        Assert.Equal(0m, less.RemainingCreditAmount);
        Assert.Equal(220m, less.SuggestedPaidAmount);

        // Debt (-50 vs 320)
        var debt = TenantBalanceCalculator.CalculateBreakdown(320m, 0m, -50m);
        Assert.Equal(0m, debt.CreditAppliedAmount);
        Assert.Equal(0m, debt.RemainingCreditAmount);
        Assert.Equal(370m, debt.SuggestedPaidAmount);

        // Partial payment sequence: M1 +100 credit; M2 Expected 320, Paid 100 (Partial) -> M3 prior balance = +100 + (100 - 320) = -120
        var payments = new List<MonthlyPayment>
        {
            new() { Id = 1, PropertyId = 1, TenantId = 1, Year = 2026, Month = 1, ExpectedRentAmount = 320m, PaidAmount = 420m, Status = PaymentStatus.Paid },
            new() { Id = 2, PropertyId = 1, TenantId = 1, Year = 2026, Month = 2, ExpectedRentAmount = 320m, PaidAmount = 100m, Status = PaymentStatus.Partial }
        };
        var balM2 = TenantBalanceCalculator.CalculateBalance(payments, 1, 1, beforeYear: 2026, beforeMonth: 2);
        var balM3 = TenantBalanceCalculator.CalculateBalance(payments, 1, 1, beforeYear: 2026, beforeMonth: 3);
        Assert.Equal(100m, balM2);
        Assert.Equal(-120m, balM3);
    }

    [Fact]
    public void HistoricalBalanceForMarch_ExcludesMarchAndLaterAccrualPeriods_UsesAccrualNotPaidDate_AndRecomputesOnEditOrDelete()
    {
        int prop1Id;
        int tenant1Id;
        int febPaymentId;
        int marPaymentId;

        using (var seed = CreateContext())
        {
            var prop1 = new Property { Name = "Property Hist1" };
            var prop2 = new Property { Name = "Property Hist2" };
            seed.Properties.AddRange(prop1, prop2);
            seed.SaveChanges();
            prop1Id = prop1.Id;

            var t1 = new Tenant { FullName = "Tenant March", PropertyId = prop1.Id };
            var t2 = new Tenant { FullName = "Tenant Other", PropertyId = prop1.Id };
            seed.Tenants.AddRange(t1, t2);
            seed.SaveChanges();
            tenant1Id = t1.Id;

            // Jan 2026: +30 credit
            var jan = new MonthlyPayment { PropertyId = prop1.Id, TenantId = t1.Id, Year = 2026, Month = 1, ExpectedRentAmount = 300m, PaidAmount = 330m, Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 1, 5) };
            // Feb 2026: +20 credit, paid LATE on 2026-03-02 (still counts before March by accrual period!)
            var feb = new MonthlyPayment { PropertyId = prop1.Id, TenantId = t1.Id, Year = 2026, Month = 2, ExpectedRentAmount = 300m, PaidAmount = 320m, Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 3, 2) };
            // Mar 2026: settled (0 delta)
            var mar = new MonthlyPayment { PropertyId = prop1.Id, TenantId = t1.Id, Year = 2026, Month = 3, ExpectedRentAmount = 300m, PaidAmount = 300m, Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 3, 5) };
            // Apr 2026: +100 advance credit, paid EARLY on 2026-03-28 (must NOT leak into March!)
            var apr = new MonthlyPayment { PropertyId = prop1.Id, TenantId = t1.Id, Year = 2026, Month = 4, ExpectedRentAmount = 300m, PaidAmount = 400m, Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 3, 28) };
            // Isolation controls: other tenant & other property in strictly earlier periods
            var otherTenant = new MonthlyPayment { PropertyId = prop1.Id, TenantId = t2.Id, Year = 2026, Month = 1, ExpectedRentAmount = 300m, PaidAmount = 900m, Status = PaymentStatus.Paid };
            var otherProp = new MonthlyPayment { PropertyId = prop2.Id, TenantId = t1.Id, Year = 2025, Month = 12, ExpectedRentAmount = 300m, PaidAmount = 900m, Status = PaymentStatus.Paid };

            seed.MonthlyPayments.AddRange(jan, feb, mar, apr, otherTenant, otherProp);
            seed.SaveChanges();
            febPaymentId = feb.Id;
            marPaymentId = mar.Id;
        }

        using var vmDb = CreateContext();
        var vm = new MonthlyPaymentListViewModel(vmDb);
        vm.LoadPayments(prop1Id);

        // Open March 2026: prior balance must be +30 (Jan) + +20 (Feb) = +50 (excludes Mar and Apr!)
        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Id == marPaymentId);
        Assert.Equal(50m, vm.EditPriorBalance);
        Assert.Equal(50m, vm.EditCreditAppliedAmount);
        Assert.Equal(250m, vm.EditSuggestedPaidAmount);
        Assert.Equal(300m, vm.EditPaidAmount); // Historical PaidAmount preserved!

        // Correct February payment (remove +20 overpayment -> PaidAmount = 300) and verify March updates to +30
        var febItem = vm.Payments.Single(p => p.Payment.Id == febPaymentId);
        vm.SelectedItem = febItem;
        Assert.Equal(30m, vm.EditPriorBalance); // Feb only sees Jan (+30)
        vm.EditPaidAmount = 300m;
        vm.SavePaymentCommand.Execute(null);

        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Id == marPaymentId);
        Assert.Equal(30m, vm.EditPriorBalance);

        // Delete February payment and verify March still sees only Jan (+30) without corruption
        vm.DeletePayments(new[] { vm.Payments.Single(p => p.Payment.Id == febPaymentId) });
        vm.ConfirmDeletePaymentCommand.Execute(null);
        Assert.DoesNotContain(vm.Payments, p => p.Payment.Id == febPaymentId);
        Assert.Equal(30m, vm.GetTenantBalance(tenant1Id, beforeYear: 2026, beforeMonth: 3));
    }

    [Fact]
    public async Task PerInvoiceRounding_Reference10344Plus3344Equals1368_MidpointTies_AndExactCrossLayerParity()
    {
        // Exact unit checks on RoundExpenseShare (symmetric AwayFromZero: 10.345 -> 10.35, -10.345 -> -10.35)
        Assert.Equal(10.35m, ExpectedChargeCalculator.RoundExpenseShare(10.345m));
        Assert.Equal(-10.35m, ExpectedChargeCalculator.RoundExpenseShare(-10.345m));
        Assert.Equal(0.00m, ExpectedChargeCalculator.RoundExpenseShare(10.345m) + ExpectedChargeCalculator.RoundExpenseShare(-10.345m));
        Assert.Equal(10.34m, ExpectedChargeCalculator.RoundExpenseShare(10.344m));
        Assert.Equal(-10.34m, ExpectedChargeCalculator.RoundExpenseShare(-10.344m));
        Assert.Equal(3.34m, ExpectedChargeCalculator.RoundExpenseShare(3.344m));
        Assert.Equal(0.01m, ExpectedChargeCalculator.RoundExpenseShare(0.005m));
        Assert.Equal(-0.01m, ExpectedChargeCalculator.RoundExpenseShare(-0.005m));
        Assert.Equal(10.34m, ExpectedChargeCalculator.RoundExpenseShare(10.335m));
        Assert.Equal(-10.34m, ExpectedChargeCalculator.RoundExpenseShare(-10.335m));

        // Opposite expense and refund invoices cancel out exactly to 0.00 via ExpectedChargeCalculator
        var cancelContract = new RentalContract
        {
            Id = 99, PropertyId = 99, TenantId = 99,
            StartDate = new DateTimeOffset(new DateTime(2026, 10, 1)),
            MonthlyRent = 300m, ExpensePaymentType = ExpensePaymentType.Variable, VariableExpensePercentage = 50m
        };
        var cancelCategories = new List<ExpenseCategory> { new() { Id = 1, Name = "Utilities", IsChargeable = true } };
        var cancelInvoices = new List<ExpenseInvoice>
        {
            new() { Id = 1, PropertyId = 99, CategoryId = 1, Year = 2026, Month = 12, Amount = 20.69m },   // +10.345 -> +10.35
            new() { Id = 2, PropertyId = 99, CategoryId = 1, Year = 2026, Month = 12, Amount = -20.69m }   // -10.345 -> -10.35
        };
        var cancelResult = ExpectedChargeCalculator.CalculateForContractMonth(cancelContract, null, 2026, 12, cancelInvoices, cancelCategories);
        Assert.NotNull(cancelResult);
        Assert.Equal(2, cancelResult.ExpenseLines!.Count);
        Assert.Equal(0.00m, cancelResult.ExpectedExpenseAmount);
        Assert.Equal(0.00m, cancelResult.ExpenseLines!.Sum(l => l.RoundedShare));

        // Reference scenario: two invoices with 50% share yielding raw 10.344 and 3.344 -> 10.34 + 3.34 = 13.68 (NOT 13.69)
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        int propId;
        int tenantId;

        using (var seed = CreateContext())
        {
            var prop = new Property { Name = "Property RoundingRef" };
            seed.Properties.Add(prop);
            seed.SaveChanges();
            propId = prop.Id;

            var tenant = new Tenant { FullName = "Tenant Rounding", PropertyId = propId };
            var cat1 = new ExpenseCategory { Name = "Electricity", IsChargeable = true };
            var cat2 = new ExpenseCategory { Name = "Water", IsChargeable = true };
            seed.Tenants.Add(tenant);
            seed.ExpenseCategories.AddRange(cat1, cat2);
            seed.SaveChanges();
            tenantId = tenant.Id;

            seed.RentalContracts.Add(new RentalContract
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                StartDate = new DateTimeOffset(prevMonth),
                MonthlyRent = 300m,
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 50m
            });

            seed.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = propId,
                TenantId = tenant.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 300m,
                PaidAmount = 300m,
                Status = PaymentStatus.Paid
            });

            // 20.688 * 50% = 10.344 -> 10.34; 6.688 * 50% = 3.344 -> 3.34; sum = 13.68 (sum before rounding would be 13.688 -> 13.69)
            seed.ExpenseInvoices.AddRange(
                new ExpenseInvoice { PropertyId = propId, CategoryId = cat1.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 20.688m },
                new ExpenseInvoice { PropertyId = propId, CategoryId = cat2.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 6.688m }
            );
            seed.SaveChanges();
        }

        // Core breakdown check
        using (var coreDb = CreateContext())
        {
            var contract = coreDb.RentalContracts.Include(c => c.ExpenseOverrides).Single(c => c.PropertyId == propId);
            var invoices = coreDb.ExpenseInvoices.Where(i => i.PropertyId == propId).ToList();
            var categories = coreDb.ExpenseCategories.ToList();
            var charge = ExpectedChargeCalculator.CalculateForContractMonth(contract, null, currentMonth.Year, currentMonth.Month, invoices, categories);
            Assert.NotNull(charge);
            Assert.NotNull(charge.ExpenseLines);
            Assert.Equal(2, charge.ExpenseLines.Count);
            Assert.Equal(13.68m, charge.ExpenseLines.Sum(l => l.RoundedShare));
            Assert.Equal(13.68m, charge.ExpectedExpenseAmount);
        }

        // Payments parity
        using var payDb = CreateContext();
        var payVm = new MonthlyPaymentListViewModel(payDb);
        payVm.LoadPayments(propId);
        var payPending = Assert.Single(payVm.PendingPayments, p => p.TenantId == tenantId);
        Assert.Equal(13.68m, payPending.ExpectedExpenseAmount);
        Assert.Equal(313.68m, payPending.TotalExpected);

        // Dashboard parity
        using var dashDb = CreateContext();
        var dashVm = new DashboardViewModel(dashDb);
        dashVm.Refresh(propId);
        var dashPending = Assert.Single(dashVm.PendingPayments, p => p.TenantId == tenantId);
        Assert.Equal(13.68m, dashPending.ExpectedExpenseAmount);
        Assert.Equal(313.68m, dashPending.TotalExpected);

        // AI Assistant parity
        using var aiDb = CreateContext();
        var executor = new SemanticQueryExecutor(aiDb);
        var aiResultObj = await executor.ExecuteAsync(new SemanticQueryPlan
        {
            Resource = SemanticQueryResource.Payments,
            Operation = SemanticQueryOperation.List,
            Filters = new List<SemanticQueryFilter>
            {
                new() { Field = "propertyId", Operator = SemanticQueryOperator.Equals, Value = propId },
                new() { Field = "status", Operator = SemanticQueryOperator.Equals, Value = "pending" }
            },
            Language = "es"
        });
        var aiRows = Assert.IsAssignableFrom<IEnumerable<object>>(aiResultObj).Cast<SemanticPaymentResult>().ToList();
        var aiPending = Assert.Single(aiRows);
        Assert.Equal(313.68m, aiPending.ExpectedAmount);
    }
}
