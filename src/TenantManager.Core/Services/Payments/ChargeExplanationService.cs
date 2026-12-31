using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

public sealed record ChargeExplanationExpenseLine(
    int InvoiceId,
    int CategoryId,
    string CategoryName,
    string? Concept,
    decimal InvoiceAmount,
    decimal AppliedPercentage,
    bool IsOverride,
    decimal RawShare,
    decimal RoundedShare);

public sealed record ExcludedExpenseLine(
    int InvoiceId,
    int CategoryId,
    string CategoryName,
    decimal InvoiceAmount,
    string Reason);

public sealed record PersistedPaymentSnapshot(
    int PaymentId,
    decimal ExpectedRentAmount,
    decimal ExpectedExpenseAmount,
    decimal PaidAmount,
    PaymentStatus Status,
    DateTime? PaidDate,
    string? Notes)
{
    public decimal ExpectedTotal => ExpectedRentAmount + ExpectedExpenseAmount;
}

public sealed record RecalculatedChargeSnapshot(
    ExpectedChargeResult Charge,
    IReadOnlyList<ChargeExplanationExpenseLine> ExpenseLines,
    IReadOnlyList<ExcludedExpenseLine> ExcludedInvoices,
    TenantBalanceBreakdown Breakdown,
    int InvoiceYear,
    int InvoiceMonth,
    bool IsMissingPeriodChargeableInvoices);

public sealed record ChargeExplanationResult(
    int PropertyId,
    int TenantId,
    string TenantName,
    bool TenantBelongsToProperty,
    int Year,
    int Month,
    bool HasPersistedPayment,
    PersistedPaymentSnapshot? PersistedPayment,
    bool HasActiveContract,
    decimal PriorBalanceBeforePeriod,
    bool IsRecalculationIncluded,
    RecalculatedChargeSnapshot? Recalculated,
    IReadOnlyList<string> Notices)
{
    /// <summary>The same notices as <see cref="Notices"/>, in the same order, in English.</summary>
    public IReadOnlyList<string> NoticesEn { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Pure, read-only, UI-independent service that explains how a tenant's monthly rental charge
/// is calculated for a given (propertyId, tenantId, year, month).
/// Reuses <see cref="ExpectedChargeCalculator"/>, <see cref="ContractCoverageEvaluator"/>, and
/// <see cref="TenantBalanceCalculator"/> without duplicating any domain rules.
/// </summary>
public static class ChargeExplanationService
{
    public static ChargeExplanationResult ExplainFromDb(
        AppDbContext db,
        int propertyId,
        int tenantId,
        int year,
        int month,
        bool includeCurrentRecalculation = false)
    {
        ArgumentNullException.ThrowIfNull(db);

        var tenants = db.Tenants
            .AsNoTracking()
            .Where(t => t.PropertyId == propertyId)
            .ToList();

        var contracts = db.RentalContracts
            .AsNoTracking()
            .Include(c => c.ExpenseOverrides)
            .Where(c => c.PropertyId == propertyId && c.TenantId == tenantId)
            .ToList();

        var contractIds = contracts.Select(c => c.Id).ToList();
        var extensions = db.RentalContractExtensions
            .AsNoTracking()
            .Where(e => contractIds.Contains(e.RentalContractId))
            .ToList();

        var payments = db.MonthlyPayments
            .AsNoTracking()
            .Where(p => p.PropertyId == propertyId && p.TenantId == tenantId)
            .ToList();

        var invoices = db.ExpenseInvoices
            .AsNoTracking()
            .Where(i => i.PropertyId == propertyId)
            .ToList();

        var categories = db.ExpenseCategories
            .AsNoTracking()
            .ToList();

        return Explain(
            tenants,
            contracts,
            extensions,
            payments,
            invoices,
            categories,
            propertyId,
            tenantId,
            year,
            month,
            includeCurrentRecalculation);
    }

    public static ChargeExplanationResult Explain(
        IEnumerable<Tenant> propertyTenants,
        IEnumerable<RentalContract> propertyContracts,
        IEnumerable<RentalContractExtension>? extensions,
        IEnumerable<MonthlyPayment> propertyPayments,
        IEnumerable<ExpenseInvoice> propertyInvoices,
        IEnumerable<ExpenseCategory> categories,
        int propertyId,
        int tenantId,
        int year,
        int month,
        bool includeCurrentRecalculation = false)
    {
        ArgumentNullException.ThrowIfNull(propertyTenants);
        ArgumentNullException.ThrowIfNull(propertyContracts);
        ArgumentNullException.ThrowIfNull(propertyPayments);
        ArgumentNullException.ThrowIfNull(propertyInvoices);
        ArgumentNullException.ThrowIfNull(categories);

        var notices = new List<string>();
        var noticesEn = new List<string>();
        void AddNotice(string spanish, string english)
        {
            notices.Add(spanish);
            noticesEn.Add(english);
        }

        var tenant = propertyTenants.FirstOrDefault(t => t.Id == tenantId && t.PropertyId == propertyId);
        if (tenant == null)
        {
            AddNotice(
                "El inquilino indicado no pertenece a la vivienda activa (aislamiento por vivienda).",
                "The tenant does not belong to the active property (property isolation).");
            return new ChargeExplanationResult(
                propertyId,
                tenantId,
                string.Empty,
                TenantBelongsToProperty: false,
                year,
                month,
                HasPersistedPayment: false,
                PersistedPayment: null,
                HasActiveContract: false,
                PriorBalanceBeforePeriod: 0m,
                IsRecalculationIncluded: false,
                Recalculated: null,
                Notices: notices)
            {
                NoticesEn = noticesEn
            };
        }

        var paymentsList = propertyPayments.ToList();
        var persistedEntity = paymentsList.FirstOrDefault(
            p => p.PropertyId == propertyId && p.TenantId == tenantId && p.Year == year && p.Month == month);

        PersistedPaymentSnapshot? persistedSnapshot = persistedEntity == null
            ? null
            : new PersistedPaymentSnapshot(
                persistedEntity.Id,
                persistedEntity.ExpectedRentAmount,
                persistedEntity.ExpectedExpenseAmount,
                persistedEntity.PaidAmount,
                persistedEntity.Status,
                persistedEntity.PaidDate,
                persistedEntity.Notes);

        // Point-in-time prior balance strictly before accrual period (year, month)
        decimal priorBalance = TenantBalanceCalculator.CalculateBalance(
            paymentsList,
            tenantId,
            propertyId,
            excludePaymentId: persistedEntity?.Id,
            beforeYear: year,
            beforeMonth: month);

        var contractsList = propertyContracts.Where(c => c.PropertyId == propertyId && c.TenantId == tenantId).ToList();
        var extensionsList = extensions?.ToList() ?? new List<RentalContractExtension>();
        var invoicesList = propertyInvoices.Where(i => i.PropertyId == propertyId).ToList();
        var categoriesList = categories.ToList();

        var charge = ExpectedChargeCalculator.CalculateForTenantMonth(
            tenantId, year, month, contractsList, extensionsList, invoicesList, categoriesList);

        bool hasActiveContract = charge != null;
        bool shouldIncludeRecalculation = persistedSnapshot == null || includeCurrentRecalculation;
        RecalculatedChargeSnapshot? recalculated = null;

        if (persistedSnapshot != null)
        {
            AddNotice(
                "Los pagos históricos guardan los totales de renta, gastos y cobro real; el desglose histórico por factura no está almacenado en la base de datos.",
                "Historical payments store the rent, expense and actual paid totals; the historical per-invoice breakdown is not stored in the database.");
            if (includeCurrentRecalculation)
            {
                AddNotice(
                    "El recálculo mostrado a continuación usa contratos, facturas y reglas actuales solo como referencia orientativa; no sustituye ni modifica el cobro histórico guardado.",
                    "The recalculation shown uses current contracts, invoices and rules for reference only; it does not replace or change the saved historical payment.");
            }
        }

        if (shouldIncludeRecalculation)
        {
            if (charge == null)
            {
                AddNotice(
                    $"No existe ningún contrato ni prórroga activa para {year:0000}-{month:00}; no se propone renta ni gastos.",
                    $"There is no active contract or extension for {year:0000}-{month:00}; no rent or expenses are proposed.");
            }
            else
            {
                var prevDate = new DateTime(year, month, 1).AddMonths(-1);
                var activeContract = FindContractForTenantMonth(tenantId, year, month, contractsList, extensionsList);
                var overrideCatIds = activeContract?.ExpenseOverrides?
                    .Select(o => o.CategoryId)
                    .ToHashSet() ?? new HashSet<int>();

                var invoiceById = invoicesList.ToDictionary(i => i.Id, i => i);
                var lines = (charge.ExpenseLines ?? Array.Empty<ExpectedExpenseLine>())
                    .Select(l => new ChargeExplanationExpenseLine(
                        l.InvoiceId,
                        l.CategoryId,
                        l.CategoryName,
                        invoiceById.TryGetValue(l.InvoiceId, out var inv) ? inv.Concept : null,
                        l.InvoiceAmount,
                        l.AppliedPercentage,
                        IsOverride: overrideCatIds.Contains(l.CategoryId),
                        l.RawShare,
                        l.RoundedShare))
                    .ToList();

                var nonChargeableCats = categoriesList
                    .Where(c => !c.IsChargeable)
                    .ToDictionary(c => c.Id, c => c.Name);

                var excluded = invoicesList
                    .Where(i => i.Year == year
                        && i.Month == month
                        && nonChargeableCats.ContainsKey(i.CategoryId))
                    .Select(i => new ExcludedExpenseLine(
                        i.Id,
                        i.CategoryId,
                        nonChargeableCats[i.CategoryId],
                        i.Amount,
                        "Categoría no repercutible"))
                    .ToList();

                var breakdown = TenantBalanceCalculator.CalculateBreakdown(
                    charge.ExpectedRentAmount,
                    charge.ExpectedExpenseAmount,
                    priorBalance);

                bool missingInvoices = charge.ExpensePaymentType == ExpensePaymentType.Variable
                    && !charge.HasPeriodChargeableInvoices
                    && charge.PreviousMonthCoveredDays > 0;

                if (charge.RequiresExpenseReview)
                {
                    AddNotice(
                        $"Cobertura contractual parcial en el mes previo {prevDate:yyyy-MM} ({charge.PreviousMonthCoveredDays}/{charge.PreviousMonthTotalDays} días): " +
                        $"al no constar fechas de consumo en las facturas registradas en {year:0000}-{month:00}, no se prorratea ni se propone un gasto definitivo automáticamente; requiere revisión y confirmación manual.",
                        $"Partial contractual coverage in the previous month {prevDate:yyyy-MM} ({charge.PreviousMonthCoveredDays}/{charge.PreviousMonthTotalDays} days): " +
                        $"the invoices registered in {year:0000}-{month:00} have no consumption dates, so expenses are neither prorated nor proposed as final automatically; they need a manual review and confirmation.");
                }
                else if (charge.ExpensePaymentType == ExpensePaymentType.Variable && charge.PreviousMonthCoveredDays == 0)
                {
                    AddNotice(
                        $"Sin cobertura contractual en el mes previo {prevDate:yyyy-MM} (primer mes de estancia o hueco completo): no se proponen gastos variables automáticamente (0,00 €) con las facturas registradas en {year:0000}-{month:00}.",
                        $"No contractual coverage in the previous month {prevDate:yyyy-MM} (first month of stay or full gap): no variable expenses are proposed automatically (0.00 €) from the invoices registered in {year:0000}-{month:00}.");
                }
                else if (missingInvoices)
                {
                    AddNotice(
                        $"No hay facturas repercutibles registradas en el mes operativo {year:0000}-{month:00}; los gastos propuestos son 0,00 € por falta de facturas registradas (no equivale a consumo real cero).",
                        $"There are no chargeable invoices registered in the operational month {year:0000}-{month:00}; proposed expenses are 0.00 € because no invoices are registered (this does not mean zero actual consumption).");
                }

                recalculated = new RecalculatedChargeSnapshot(
                    charge,
                    lines,
                    excluded,
                    breakdown,
                    year,
                    month,
                    missingInvoices);
            }
        }

        // Epistemic boundaries (always explicit)
        AddNotice(
            "Nota: el año/mes de cada factura es el mes operativo de registro (no acredita periodo de consumo, fecha de emisión ni fecha de pago bancario), la cobertura contractual es solo un indicador de fechas de contrato (no acredita ocupación física real) y la aplicación no verifica movimientos bancarios.",
            "Note: the year/month of each invoice is its operational registration month (it does not prove the consumption period, issue date or bank payment date), contractual coverage only reflects contract dates (it does not prove actual occupancy), and the application does not verify bank transactions.");

        return new ChargeExplanationResult(
            propertyId,
            tenantId,
            tenant.FullName,
            TenantBelongsToProperty: true,
            year,
            month,
            HasPersistedPayment: persistedSnapshot != null,
            PersistedPayment: persistedSnapshot,
            HasActiveContract: hasActiveContract,
            PriorBalanceBeforePeriod: priorBalance,
            IsRecalculationIncluded: shouldIncludeRecalculation,
            Recalculated: recalculated,
            Notices: notices)
        {
            NoticesEn = noticesEn
        };
    }

    private static RentalContract? FindContractForTenantMonth(
        int tenantId,
        int year,
        int month,
        List<RentalContract> contracts,
        List<RentalContractExtension> extensions)
    {
        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = new DateOnly(year, month, DateTime.DaysInMonth(year, month));

        var activeContract = contracts
            .Where(c => c.TenantId == tenantId && ExpectedChargeCalculator.OverlapsMonth(c.StartDate, c.EndDate, monthStart, monthEnd))
            .OrderByDescending(c => c.StartDate.Date)
            .FirstOrDefault();

        if (activeContract != null)
            return activeContract;

        var contractIds = contracts.Select(c => c.Id).ToHashSet();
        var standaloneExt = extensions
            .Where(e => contractIds.Contains(e.RentalContractId) && ExpectedChargeCalculator.OverlapsMonth(e.StartDate, e.EndDate, monthStart, monthEnd))
            .OrderByDescending(e => e.StartDate.Date)
            .FirstOrDefault();

        return standaloneExt != null
            ? contracts.FirstOrDefault(c => c.Id == standaloneExt.RentalContractId)
            : null;
    }
}
