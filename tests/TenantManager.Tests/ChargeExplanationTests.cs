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
public class ChargeExplanationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public ChargeExplanationTests()
    {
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

    private static (Property prop, Room room, Tenant tenant) SeedPropertyAndTenant(
        AppDbContext db,
        string propertyName = "Vivienda Demo A",
        string roomName = "Habitación 1",
        string tenantName = "Inquilino Ficticio 1")
    {
        var prop = new Property { Name = propertyName };
        db.Properties.Add(prop);
        db.SaveChanges();

        var room = new Room
        {
            PropertyId = prop.Id,
            Name = roomName,
            BaseRent = 300m,
            IsActive = true
        };
        db.Rooms.Add(room);
        db.SaveChanges();

        var tenant = new Tenant
        {
            PropertyId = prop.Id,
            FullName = tenantName
        };
        db.Tenants.Add(tenant);
        db.SaveChanges();

        return (prop, room, tenant);
    }

    [Fact]
    public void VariableContract_Overrides_PerLineRounding_AndNonChargeableExclusion_MatchesCalculator()
    {
        // Covers P-013 C01 & C02: variable contract, overrides (50%, 0%), base % (25%),
        // symmetric per-line rounding (10.344 + 3.344 => 10.34 + 3.34 = 13.68, not 13.69),
        // and non-chargeable invoice exclusion (IBI).
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Variable");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        var catWater = new ExpenseCategory { Name = "Agua", IsChargeable = true };
        var catNet = new ExpenseCategory { Name = "Internet", IsChargeable = true };
        var catIbi = new ExpenseCategory { Name = "IBI", IsChargeable = false };
        db.ExpenseCategories.AddRange(catElec, catWater, catNet, catIbi);
        db.SaveChanges();

        var contract = new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 320m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 25m,
            ExpenseOverrides = new List<ContractExpensePercentageOverride>
            {
                new() { CategoryId = catWater.Id, Percentage = 50m },
                new() { CategoryId = catNet.Id, Percentage = 0m }
            }
        };
        db.RentalContracts.Add(contract);

        // Invoices registered in operational month M (2026-03) for target month 2026-03:
        // Luz: 41.376 * 25% = 10.344 -> 10.34
        // Agua: 6.688 * 50% = 3.344 -> 3.34
        // Internet: 30.00 * 0% = 0.00
        // IBI: 120.00 (non-chargeable -> excluded)
        // Plus a Feb invoice (2026-02) that MUST NOT be included in March's charge!
        db.ExpenseInvoices.AddRange(
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElec.Id, Year = 2026, Month = 3, Amount = 41.376m, Concept = "Factura Luz Mar" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catWater.Id, Year = 2026, Month = 3, Amount = 6.688m, Concept = "Factura Agua Mar" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catNet.Id, Year = 2026, Month = 3, Amount = 30.00m, Concept = "Fibra Mar" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catIbi.Id, Year = 2026, Month = 3, Amount = 120.00m, Concept = "IBI Anual" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElec.Id, Year = 2026, Month = 2, Amount = 999.00m, Concept = "Factura Luz Feb (excluida)" });
        db.SaveChanges();

        var explanation = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 3);

        // Exact parity with ExpectedChargeCalculator
        var directCalc = ExpectedChargeCalculator.CalculateForTenantMonth(
            tenant.Id, 2026, 3,
            db.RentalContracts.Include(c => c.ExpenseOverrides).Where(c => c.PropertyId == prop.Id).ToList(),
            db.RentalContractExtensions.ToList(),
            db.ExpenseInvoices.Where(i => i.PropertyId == prop.Id).ToList(),
            db.ExpenseCategories.ToList());

        Assert.NotNull(directCalc);
        Assert.True(explanation.TenantBelongsToProperty);
        Assert.False(explanation.HasPersistedPayment);
        Assert.True(explanation.HasActiveContract);
        Assert.True(explanation.IsRecalculationIncluded);
        Assert.NotNull(explanation.Recalculated);

        Assert.Equal(directCalc!.ExpectedRentAmount, explanation.Recalculated!.Charge.ExpectedRentAmount);
        Assert.Equal(directCalc.ExpectedExpenseAmount, explanation.Recalculated.Charge.ExpectedExpenseAmount);
        Assert.Equal(320m, explanation.Recalculated.Charge.ExpectedRentAmount);
        Assert.Equal(13.68m, explanation.Recalculated.Charge.ExpectedExpenseAmount);
        Assert.Equal(333.68m, explanation.Recalculated.Breakdown.Subtotal);
        Assert.Equal(333.68m, explanation.Recalculated.Breakdown.SuggestedPaidAmount);

        // Verify per-line details & overrides
        Assert.Equal(3, explanation.Recalculated.ExpenseLines.Count);
        var elecLine = Assert.Single(explanation.Recalculated.ExpenseLines, l => l.CategoryName == "Luz");
        Assert.False(elecLine.IsOverride);
        Assert.Equal(25m, elecLine.AppliedPercentage);
        Assert.Equal(10.34m, elecLine.RoundedShare);

        var waterLine = Assert.Single(explanation.Recalculated.ExpenseLines, l => l.CategoryName == "Agua");
        Assert.True(waterLine.IsOverride);
        Assert.Equal(50m, waterLine.AppliedPercentage);
        Assert.Equal(3.34m, waterLine.RoundedShare);

        var netLine = Assert.Single(explanation.Recalculated.ExpenseLines, l => l.CategoryName == "Internet");
        Assert.True(netLine.IsOverride);
        Assert.Equal(0m, netLine.AppliedPercentage);
        Assert.Equal(0m, netLine.RoundedShare);

        // Verify non-chargeable exclusion
        var excluded = Assert.Single(explanation.Recalculated.ExcludedInvoices);
        Assert.Equal("IBI", excluded.CategoryName);
        Assert.Equal(120m, excluded.InvoiceAmount);

        var formattedEs = ChargeExplanationFormatter.Format(explanation, isSpanish: true);
        Assert.Contains("13,68 €", formattedEs);
        Assert.Contains("excepción", formattedEs);
        Assert.Contains("IBI", formattedEs);
        Assert.Contains("mes operativo de registro", formattedEs);
        Assert.Contains("ocupación física", formattedEs);
        Assert.Contains("bancarios", formattedEs);
    }

    [Fact]
    public void FixedExpenseContract_FromFirstMonth_DoesNotDependOnPreviousMonthInvoices()
    {
        // Covers P-013 C03: fixed-expense contract from first month.
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Fijo");

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 400m,
            StartDate = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Fixed,
            FixedExpenseAmount = 60m
        });
        db.SaveChanges();

        var explanation = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 3);

        Assert.True(explanation.HasActiveContract);
        Assert.NotNull(explanation.Recalculated);
        Assert.Equal(400m, explanation.Recalculated!.Charge.ExpectedRentAmount);
        Assert.Equal(60m, explanation.Recalculated.Charge.ExpectedExpenseAmount);
        Assert.Equal(460m, explanation.Recalculated.Breakdown.SuggestedPaidAmount);
        Assert.False(explanation.Recalculated.Charge.RequiresExpenseReview);
        Assert.False(explanation.Recalculated.IsMissingPeriodChargeableInvoices);

        var textEn = ChargeExplanationFormatter.Format(explanation, isSpanish: false);
        Assert.Contains("fixed expense", textEn, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("460.00 €", textEn);
    }

    [Fact]
    public void PriorCreditExceedingCharge_AndPriorDebt_ExplainBreakdownAccurately()
    {
        // Covers P-013 C05: excess credit (+400 vs 320 => 0 suggested, 320 applied, 80 remaining)
        // and prior debt (-50 vs 320 => 370 suggested).
        using var db = CreateContext();
        var (prop, room, tenantCredit) = SeedPropertyAndTenant(db, tenantName: "Inquilino Saldo Favor");

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenantCredit.Id,
            RoomId = room.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Fixed,
            FixedExpenseAmount = 20m
        });

        // January payment overpaid by +400 (expected 320, paid 720)
        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id,
            TenantId = tenantCredit.Id,
            Year = 2026,
            Month = 1,
            ExpectedRentAmount = 300m,
            ExpectedExpenseAmount = 20m,
            PaidAmount = 720m,
            Status = PaymentStatus.Paid,
            PaidDate = new DateTime(2026, 1, 5)
        });

        var tenantDebt = new Tenant { PropertyId = prop.Id, FullName = "Inquilino Deuda" };
        db.Tenants.Add(tenantDebt);
        db.SaveChanges();

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenantDebt.Id,
            RoomId = room.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Fixed,
            FixedExpenseAmount = 20m
        });

        // January payment underpaid by -50 (expected 320, paid 270)
        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id,
            TenantId = tenantDebt.Id,
            Year = 2026,
            Month = 1,
            ExpectedRentAmount = 300m,
            ExpectedExpenseAmount = 20m,
            PaidAmount = 270m,
            Status = PaymentStatus.Partial,
            PaidDate = new DateTime(2026, 1, 5)
        });
        db.SaveChanges();

        var creditExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenantCredit.Id, 2026, 2);
        Assert.Equal(400m, creditExp.PriorBalanceBeforePeriod);
        Assert.Equal(320m, creditExp.Recalculated!.Breakdown.Subtotal);
        Assert.Equal(320m, creditExp.Recalculated.Breakdown.CreditAppliedAmount);
        Assert.Equal(80m, creditExp.Recalculated.Breakdown.RemainingCreditAmount);
        Assert.Equal(0m, creditExp.Recalculated.Breakdown.SuggestedPaidAmount);

        var debtExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenantDebt.Id, 2026, 2);
        Assert.Equal(-50m, debtExp.PriorBalanceBeforePeriod);
        Assert.Equal(320m, debtExp.Recalculated!.Breakdown.Subtotal);
        Assert.Equal(0m, debtExp.Recalculated.Breakdown.CreditAppliedAmount);
        Assert.Equal(0m, debtExp.Recalculated.Breakdown.RemainingCreditAmount);
        Assert.Equal(370m, debtExp.Recalculated.Breakdown.SuggestedPaidAmount);
    }

    [Fact]
    public void PointInTimeHistoricalBalance_ExcludesTargetAndLaterAccrualPeriodsEvenIfPaidEarly()
    {
        // Covers P-013 C06: evaluating March 2026 must include Jan/Feb accrual periods only,
        // excluding March and excluding an April accrual payment even if PaidDate was in February.
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Devengo");

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Fixed,
            FixedExpenseAmount = 0m
        });

        db.MonthlyPayments.AddRange(
            // Jan 2026: +20 credit
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 1,
                ExpectedRentAmount = 300m, ExpectedExpenseAmount = 0m, PaidAmount = 320m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 1, 3)
            },
            // Feb 2026: exact 0
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 2,
                ExpectedRentAmount = 300m, ExpectedExpenseAmount = 0m, PaidAmount = 300m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 2, 3)
            },
            // Apr 2026 paid early in Feb 2026 (+100 overpaid): MUST NOT affect March's prior balance!
            new MonthlyPayment
            {
                PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 4,
                ExpectedRentAmount = 300m, ExpectedExpenseAmount = 0m, PaidAmount = 400m,
                Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 2, 20)
            });
        db.SaveChanges();

        var marchExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 3);

        Assert.Equal(20m, marchExp.PriorBalanceBeforePeriod);
        Assert.Equal(280m, marchExp.Recalculated!.Breakdown.SuggestedPaidAmount);
    }

    [Fact]
    public void PartialPreviousMonthCoverage_RequiresManualReview_AndDoesNotProrate()
    {
        // Covers P-013 C07: tenant enters mid-month in M-1 (15/30 days covered in April -> May charge).
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Parcial");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        db.ExpenseCategories.Add(catElec);
        db.SaveChanges();

        // Contract starts 2026-04-16 => 15 of 30 days covered in April 2026
        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 350m,
            StartDate = new DateTimeOffset(2026, 4, 16, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        });

        db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = prop.Id,
            CategoryId = catElec.Id,
            Year = 2026,
            Month = 5,
            Amount = 100m,
            Concept = "Luz Mayo"
        });
        db.SaveChanges();

        var mayExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 5);

        Assert.NotNull(mayExp.Recalculated);
        Assert.Equal(350m, mayExp.Recalculated!.Charge.ExpectedRentAmount);
        Assert.Equal(0m, mayExp.Recalculated.Charge.ExpectedExpenseAmount);
        Assert.True(mayExp.Recalculated.Charge.RequiresExpenseReview);
        Assert.Equal(15, mayExp.Recalculated.Charge.PreviousMonthCoveredDays);
        Assert.Equal(30, mayExp.Recalculated.Charge.PreviousMonthTotalDays);
        Assert.Equal(50m, mayExp.Recalculated.Charge.ReferenceFullMonthExpenseAmount);

        var textEs = ChargeExplanationFormatter.Format(mayExp, isSpanish: true);
        Assert.Contains("15/30", textEs);
        Assert.Contains("50,00 €", textEs);
        Assert.Contains("no se prorratea", textEs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MultiMonthGap_WithZeroPreviousMonthCoverage_AssignsZeroExpensesWithoutProrating()
    {
        // Covers P-013 C08: contract ended in Jan, extension starts in Apr (gap in Feb & Mar).
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Hueco");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        db.ExpenseCategories.Add(catElec);
        db.SaveChanges();

        var contract = new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        };
        db.RentalContracts.Add(contract);
        db.SaveChanges();

        db.RentalContractExtensions.Add(new RentalContractExtension
        {
            RentalContractId = contract.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero)
        });

        db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = prop.Id,
            CategoryId = catElec.Id,
            Year = 2026,
            Month = 3,
            Amount = 90m,
            Concept = "Luz Marzo"
        });
        db.SaveChanges();

        var aprilExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 4);

        Assert.NotNull(aprilExp.Recalculated);
        Assert.Equal(300m, aprilExp.Recalculated!.Charge.ExpectedRentAmount);
        Assert.Equal(0m, aprilExp.Recalculated.Charge.ExpectedExpenseAmount);
        Assert.False(aprilExp.Recalculated.Charge.RequiresExpenseReview);
        Assert.Equal(0, aprilExp.Recalculated.Charge.PreviousMonthCoveredDays);
        Assert.Contains(aprilExp.Notices, n => n.Contains("Sin cobertura contractual", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingInvoicesInPreviousMonth_AndMissingContractInTargetMonth_AreExplicitlyReported()
    {
        // Covers P-013 C09 & C10: missing M-1 invoices vs zero consumption; no active contract in M.
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Sin Facturas");

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 310m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 3, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        });
        db.SaveChanges();

        // Case 1: Active in March, full coverage in Feb, but NO chargeable invoices registered for Feb
        var marchExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 3);
        Assert.True(marchExp.HasActiveContract);
        Assert.NotNull(marchExp.Recalculated);
        Assert.True(marchExp.Recalculated!.IsMissingPeriodChargeableInvoices);
        Assert.Equal(0m, marchExp.Recalculated.Charge.ExpectedExpenseAmount);
        Assert.Contains(marchExp.Notices, n => n.Contains("consumo real cero", StringComparison.OrdinalIgnoreCase));

        // Case 2: No active contract in May 2026
        var mayExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 5);
        Assert.False(mayExp.HasActiveContract);
        Assert.Null(mayExp.Recalculated);
        Assert.Contains(mayExp.Notices, n => n.Contains("No existe ningún contrato", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MultiPropertyIsolation_NeverLeaksCrossPropertyTenantsOrInvoices()
    {
        // Covers P-013 C12: PropertyId isolation.
        using var db = CreateContext();
        var (propA, roomA, tenantA) = SeedPropertyAndTenant(db, "Vivienda A", "Hab A1", "Inquilino A");
        var (propB, roomB, tenantB) = SeedPropertyAndTenant(db, "Vivienda B", "Hab B1", "Inquilino B");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        db.ExpenseCategories.Add(catElec);
        db.SaveChanges();

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = propA.Id,
            TenantId = tenantA.Id,
            RoomId = roomA.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        });

        // Invoice in Property B only (must NEVER leak into Property A!)
        db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = propB.Id,
            CategoryId = catElec.Id,
            Year = 2026,
            Month = 2,
            Amount = 500m,
            Concept = "Luz Vivienda B"
        });
        db.SaveChanges();

        var expA = ChargeExplanationService.ExplainFromDb(db, propA.Id, tenantA.Id, 2026, 3);
        Assert.True(expA.TenantBelongsToProperty);
        Assert.Equal(0m, expA.Recalculated!.Charge.ExpectedExpenseAmount);
        Assert.Empty(expA.Recalculated.ExpenseLines);

        // Requesting tenantB from propertyA must refuse
        var crossExp = ChargeExplanationService.ExplainFromDb(db, propA.Id, tenantB.Id, 2026, 3);
        Assert.False(crossExp.TenantBelongsToProperty);
        Assert.Null(crossExp.Recalculated);
    }

    [Fact]
    public void HistoricalPersistedPayment_ShowsStoredFiguresByDefault_AndRecalculatesOnlyOnOptIn()
    {
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Histórico");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        db.ExpenseCategories.Add(catElec);
        db.SaveChanges();

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        });

        // Current DB invoice in operational month 2026-03 would recalculate 50€ expenses, whereas saved historical payment had 42€ manually confirmed
        db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = prop.Id,
            CategoryId = catElec.Id,
            Year = 2026,
            Month = 3,
            Amount = 100m,
            Concept = "Luz Mar"
        });

        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            Year = 2026,
            Month = 3,
            ExpectedRentAmount = 300m,
            ExpectedExpenseAmount = 42m,
            PaidAmount = 342m,
            Status = PaymentStatus.Paid,
            PaidDate = new DateTime(2026, 3, 5)
        });
        db.SaveChanges();

        // Default: stored totals only, no recalculation
        var defaultExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 3, includeCurrentRecalculation: false);
        Assert.True(defaultExp.HasPersistedPayment);
        Assert.NotNull(defaultExp.PersistedPayment);
        Assert.Equal(42m, defaultExp.PersistedPayment!.ExpectedExpenseAmount);
        Assert.False(defaultExp.IsRecalculationIncluded);
        Assert.Null(defaultExp.Recalculated);
        Assert.Contains(defaultExp.Notices, n => n.Contains("el desglose histórico por factura no está almacenado", StringComparison.OrdinalIgnoreCase));

        // Opt-in recalculation: clearly labeled alongside stored figures
        var optInExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2026, 3, includeCurrentRecalculation: true);
        Assert.True(optInExp.HasPersistedPayment);
        Assert.True(optInExp.IsRecalculationIncluded);
        Assert.NotNull(optInExp.Recalculated);
        Assert.Equal(42m, optInExp.PersistedPayment!.ExpectedExpenseAmount);
        Assert.Equal(50m, optInExp.Recalculated!.Charge.ExpectedExpenseAmount);

        var formattedOptIn = ChargeExplanationFormatter.Format(optInExp, isSpanish: true);
        Assert.Contains("42,00 €", formattedOptIn);
        Assert.Contains("50,00 €", formattedOptIn);
        Assert.Contains("Recálculo orientativo con reglas y datos actuales", formattedOptIn);
    }

    [Fact]
    public void PaymentListViewModel_OfflineExplanationCommands_AreReadOnly_AndDoNotDisturbEditingState()
    {
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, tenantName: "Inquilino Offline");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        db.ExpenseCategories.Add(catElec);
        db.SaveChanges();

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 300m,
            StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        });

        db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = prop.Id,
            CategoryId = catElec.Id,
            Year = 2026,
            Month = 2,
            Amount = 80m,
            Concept = "Luz Febrero"
        });

        var historical = new MonthlyPayment
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            Year = 2026,
            Month = 2,
            ExpectedRentAmount = 300m,
            ExpectedExpenseAmount = 35m,
            PaidAmount = 335m,
            Status = PaymentStatus.Paid,
            PaidDate = new DateTime(2026, 2, 4)
        };
        db.MonthlyPayments.Add(historical);
        db.SaveChanges();

        var vm = new MonthlyPaymentListViewModel(db);
        vm.LoadPayments(prop.Id);

        int initialPaymentCount = db.MonthlyPayments.Count();
        Assert.False(vm.IsEditing);
        Assert.False(vm.IsShowingExplanation);

        // 1. Explain a historical payment (stored figures by default, opt-in available)
        var histDisplay = Assert.Single(vm.Payments);
        vm.ExplainHistoricalPaymentCommand.Execute(histDisplay);

        Assert.True(vm.IsShowingExplanation);
        Assert.False(vm.IsMainContentEnabled);
        Assert.False(vm.IsEditing);
        Assert.True(vm.CanCompareWithCurrentRecalculation);
        Assert.NotNull(vm.CurrentExplanation);
        Assert.False(vm.CurrentExplanation!.IsRecalculationIncluded);
        Assert.NotEmpty(vm.ExplanationText);

        // 2. Opt-in comparison with current recalculation
        vm.CompareWithCurrentRecalculationCommand.Execute(null);
        Assert.True(vm.IsShowingExplanation);
        Assert.False(vm.CanCompareWithCurrentRecalculation);
        Assert.True(vm.CurrentExplanation!.IsRecalculationIncluded);
        Assert.Equal(40m, vm.CurrentExplanation.Recalculated!.Charge.ExpectedExpenseAmount);

        // 3. Close explanation
        vm.CloseExplanationCommand.Execute(null);
        Assert.False(vm.IsShowingExplanation);
        Assert.True(vm.IsMainContentEnabled);
        Assert.Null(vm.CurrentExplanation);

        // 4. Explain a pending payment card
        var pending = new ComputedPendingPayment
        {
            TenantId = tenant.Id,
            TenantName = tenant.FullName,
            Year = 2026,
            Month = 3
        };
        vm.ExplainPendingCommand.Execute(pending);

        Assert.True(vm.IsShowingExplanation);
        Assert.False(vm.CanCompareWithCurrentRecalculation);
        Assert.False(vm.IsEditing);
        Assert.False(vm.RequiresExpenseReview);
        Assert.False(vm.IsExpenseReviewConfirmed);

        // Verify strictly read-only: zero DB mutations
        Assert.Equal(initialPaymentCount, db.MonthlyPayments.Count());
        var reloaded = db.MonthlyPayments.AsNoTracking().Single(p => p.Id == historical.Id);
        Assert.Equal(35m, reloaded.ExpectedExpenseAmount);
        Assert.Equal(335m, reloaded.PaidAmount);
    }

    [Fact]
    public void P016_DecemberOperationalMonth_SelectsDecemberInvoices_ExcludesNovember_SeparatesPriorBalance_AndMatchesAllLayers()
    {
        // Covers P-016 reference scenario with fictitious data:
        // Rent 310€, Dec electricity 174.77€ @ 30% = 52.43€, Dec internet 10€ @ 1/3 (33.33%) = 3.33€ -> subtotal 365.76€.
        // Nov electricity 159.54€ MUST NOT be included in December's charge.
        // Zero prior balance -> suggested 365.76€; separate +0.76€ prior credit -> applied separately (365.00€ suggested).
        var currentMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var prevMonth = currentMonth.AddMonths(-1);
        var twoMonthsAgo = currentMonth.AddMonths(-2);

        using var db = CreateContext();
        var (prop, room, tenantZeroBalance) = SeedPropertyAndTenant(db, "Vivienda P016", "Hab P1", "Inquilino Ficticio A");
        var tenantWithCredit = new Tenant { PropertyId = prop.Id, FullName = "Inquilino Ficticio B" };
        db.Tenants.Add(tenantWithCredit);

        var catElec = new ExpenseCategory { Name = "Electricidad", IsChargeable = true };
        var catNet = new ExpenseCategory { Name = "Internet", IsChargeable = true };
        db.ExpenseCategories.AddRange(catElec, catNet);
        db.SaveChanges();

        foreach (var t in new[] { tenantZeroBalance, tenantWithCredit })
        {
            db.RentalContracts.Add(new RentalContract
            {
                PropertyId = prop.Id,
                TenantId = t.Id,
                RoomId = room.Id,
                MonthlyRent = 310m,
                StartDate = new DateTimeOffset(twoMonthsAgo),
                EndDate = new DateTimeOffset(currentMonth.AddMonths(6)),
                ExpensePaymentType = ExpensePaymentType.Variable,
                VariableExpensePercentage = 30m,
                ExpenseOverrides = new List<ContractExpensePercentageOverride>
                {
                    new() { CategoryId = catNet.Id, Percentage = 33.33m }
                }
            });

            // Mark prevMonth as Paid so currentMonth is the active pending month
            db.MonthlyPayments.Add(new MonthlyPayment
            {
                PropertyId = prop.Id,
                TenantId = t.Id,
                Year = prevMonth.Year,
                Month = prevMonth.Month,
                ExpectedRentAmount = 310m,
                ExpectedExpenseAmount = 0m,
                PaidAmount = 310m,
                Status = PaymentStatus.Paid
            });
        }

        // Tenant A has exact 0.00 prior balance; Tenant B has +0.76 arithmetic credit from twoMonthsAgo (375 expected, 375.76 paid)
        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id,
            TenantId = tenantZeroBalance.Id,
            Year = twoMonthsAgo.Year,
            Month = twoMonthsAgo.Month,
            ExpectedRentAmount = 310m,
            ExpectedExpenseAmount = 65m,
            PaidAmount = 375m,
            Status = PaymentStatus.Paid
        });
        db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = prop.Id,
            TenantId = tenantWithCredit.Id,
            Year = twoMonthsAgo.Year,
            Month = twoMonthsAgo.Month,
            ExpectedRentAmount = 310m,
            ExpectedExpenseAmount = 65m,
            PaidAmount = 375.76m,
            Status = PaymentStatus.Paid
        });

        // Operational month M invoices (included) + M-1 invoice (159.54€, MUST BE EXCLUDED)
        db.ExpenseInvoices.AddRange(
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElec.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 174.77m, Concept = "Luz Mes Actual" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catNet.Id, Year = currentMonth.Year, Month = currentMonth.Month, Amount = 10.00m, Concept = "Internet Mes Actual" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElec.Id, Year = prevMonth.Year, Month = prevMonth.Month, Amount = 159.54m, Concept = "Luz Mes Anterior (excluida)" });
        db.SaveChanges();

        // 1. ChargeExplanationService (zero prior balance)
        var expA = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenantZeroBalance.Id, currentMonth.Year, currentMonth.Month);
        Assert.NotNull(expA.Recalculated);
        Assert.Equal(currentMonth.Year, expA.Recalculated!.InvoiceYear);
        Assert.Equal(currentMonth.Month, expA.Recalculated.InvoiceMonth);
        Assert.Equal(310.00m, expA.Recalculated.Charge.ExpectedRentAmount);
        Assert.Equal(55.76m, expA.Recalculated.Charge.ExpectedExpenseAmount); // 52.43 + 3.33
        Assert.Equal(365.76m, expA.Recalculated.Breakdown.Subtotal);
        Assert.Equal(0.00m, expA.PriorBalanceBeforePeriod);
        Assert.Equal(365.76m, expA.Recalculated.Breakdown.SuggestedPaidAmount);
        Assert.Equal(2, expA.Recalculated.ExpenseLines.Count);
        Assert.DoesNotContain(expA.Recalculated.ExpenseLines, l => l.InvoiceAmount == 159.54m);

        // 2. ChargeExplanationService (separate +0.76 prior credit)
        var expB = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenantWithCredit.Id, currentMonth.Year, currentMonth.Month);
        Assert.NotNull(expB.Recalculated);
        Assert.Equal(365.76m, expB.Recalculated!.Breakdown.Subtotal);
        Assert.Equal(0.76m, expB.PriorBalanceBeforePeriod);
        Assert.Equal(0.76m, expB.Recalculated.Breakdown.CreditAppliedAmount);
        Assert.Equal(0.00m, expB.Recalculated.Breakdown.RemainingCreditAmount);
        Assert.Equal(365.00m, expB.Recalculated.Breakdown.SuggestedPaidAmount);

        // 3. Cross-layer coherence: Payments, Dashboard, and AI SemanticDomainResolver
        var paymentsVm = new MonthlyPaymentListViewModel(db);
        paymentsVm.LoadPayments(prop.Id);
        var payPendingA = Assert.Single(paymentsVm.PendingPayments, p => p.TenantId == tenantZeroBalance.Id);
        Assert.Equal(310.00m, payPendingA.ExpectedRentAmount);
        Assert.Equal(55.76m, payPendingA.ExpectedExpenseAmount);

        var dashboardVm = new DashboardViewModel(db);
        dashboardVm.Refresh(prop.Id);
        var dashPendingA = Assert.Single(dashboardVm.PendingPayments, p => p.TenantId == tenantZeroBalance.Id);
        Assert.Equal(310.00m, dashPendingA.ExpectedRentAmount);
        Assert.Equal(55.76m, dashPendingA.ExpectedExpenseAmount);

        var contractA = db.RentalContracts.Include(c => c.ExpenseOverrides).Single(c => c.TenantId == tenantZeroBalance.Id);
        var (aiRent, aiExp) = TenantManager.Core.Services.AI.SemanticDomainResolver.GetRentAndExpenseForMonth(
            contractA,
            new List<RentalContractExtension>(),
            currentMonth.Year,
            currentMonth.Month,
            db.Rooms.ToList(),
            db.RentalContracts.ToList(),
            db.ExpenseInvoices.Where(i => i.PropertyId == prop.Id).ToList(),
            db.ExpenseCategories.ToList());
        Assert.Equal(310.00m, aiRent);
        Assert.Equal(55.76m, aiExp);
    }

    [Fact]
    public void P016_YearCrossing_JanuarySelectsJanuaryOperationalInvoices_ExcludesDecember_AndChecksDecemberCoverage()
    {
        using var db = CreateContext();
        var (prop, room, tenant) = SeedPropertyAndTenant(db, "Vivienda Año Nuevo", "Hab 1", "Inquilino Enero");

        var catElec = new ExpenseCategory { Name = "Luz", IsChargeable = true };
        db.ExpenseCategories.Add(catElec);
        db.SaveChanges();

        db.RentalContracts.Add(new RentalContract
        {
            PropertyId = prop.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = 320m,
            StartDate = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2027, 6, 30, 0, 0, 0, TimeSpan.Zero),
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 50m
        });

        db.ExpenseInvoices.AddRange(
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElec.Id, Year = 2026, Month = 12, Amount = 200m, Concept = "Luz Dic 2026 (excluida en Ene 2027)" },
            new ExpenseInvoice { PropertyId = prop.Id, CategoryId = catElec.Id, Year = 2027, Month = 1, Amount = 100m, Concept = "Luz Ene 2027 (incluida en Ene 2027)" });
        db.SaveChanges();

        var janExp = ChargeExplanationService.ExplainFromDb(db, prop.Id, tenant.Id, 2027, 1);

        Assert.True(janExp.HasActiveContract);
        Assert.NotNull(janExp.Recalculated);
        Assert.Equal(2027, janExp.Recalculated!.InvoiceYear);
        Assert.Equal(1, janExp.Recalculated.InvoiceMonth);
        Assert.Equal(31, janExp.Recalculated.Charge.PreviousMonthCoveredDays);
        Assert.Equal(31, janExp.Recalculated.Charge.PreviousMonthTotalDays);
        Assert.Equal(50.00m, janExp.Recalculated.Charge.ExpectedExpenseAmount); // 50% of 100€ (Jan 2027), NOT 200€ (Dec 2026)
        Assert.Single(janExp.Recalculated.ExpenseLines);
    }
}
