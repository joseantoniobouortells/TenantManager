using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

public sealed record ExpectedExpenseLine(
    int InvoiceId,
    int CategoryId,
    string CategoryName,
    decimal InvoiceAmount,
    decimal AppliedPercentage,
    decimal RawShare,
    decimal RoundedShare);

/// <param name="IsMissingInvoices">
/// The month has no chargeable invoice, and one would normally add expenses: the contract has a variable percentage and
/// covers at least part of the previous month. False for garage spots and for the first month.
/// </param>
public sealed record ExpectedChargeResult(
    decimal ExpectedRentAmount,
    decimal ExpectedExpenseAmount,
    ExpensePaymentType ExpensePaymentType,
    bool RequiresExpenseReview,
    decimal? ReferenceFullMonthExpenseAmount,
    int PreviousMonthCoveredDays,
    int PreviousMonthTotalDays,
    string? ExpenseReviewNotice,
    bool HasPeriodChargeableInvoices,
    IReadOnlyList<ExpectedExpenseLine>? ExpenseLines = null,
    bool IsMissingInvoices = false);

/// <summary>
/// Centralized, pure, UI-independent calculator for expected monthly rent and expenses.
/// Consumed by Payments, Dashboard, Charge Explanation, and AI Assistant to guarantee consistent calculation rules:
/// - Date comparisons normalized to calendar dates (.Date / DateOnly) to avoid timezone/offset drift.
/// - Contractual coverage in M determines whether a charge exists for month M (no phantom charges in gaps).
/// - Chargeable variable expense invoices are selected from the operational month M (year, month) without
///   shifting to M-1; the invoice's (Year, Month) is the operational registration month and does not imply
///   consumption dates, issue date, or bank payment date.
/// - Contractual coverage in M-1 (Full, Partial, None) is retained as a protective guard against charging
///   prior-consumption invoices to first-month, gap, or partial-stay tenants without prorating.
/// - Category percentage overrides (including 0%) and chargeable flags are applied per property.
/// - Residual FixedExpenseAmount is never added when ExpensePaymentType is Variable.
/// - Per-invoice symmetric rounding (approved 07-12-2026): each attributed invoice share is rounded
///   to 2 decimals symmetrically away from zero on midpoint ties (MidpointRounding.AwayFromZero:
///   10.345 -> 10.35, -10.345 -> -10.35, so opposite charges and refunds cancel to 0.00), and the
///   monthly total is the exact sum of the rounded lines. UI negative-invoice entry remains disabled.
/// </summary>
public static class ExpectedChargeCalculator
{
    /// <summary>
    /// Rounds a single attributed invoice share to 2 decimal places symmetrically away from zero
    /// on midpoint ties (MidpointRounding.AwayFromZero: 10.345 -&gt; 10.35, -10.345 -&gt; -10.35).
    /// </summary>
    public static decimal RoundExpenseShare(decimal rawShare)
    {
        return Math.Round(rawShare, 2, MidpointRounding.AwayFromZero);
    }

    public static ExpectedChargeResult? CalculateForContractMonth(
        RentalContract contract,
        IEnumerable<RentalContractExtension>? allExtensions,
        int year,
        int month,
        IEnumerable<ExpenseInvoice> propertyInvoices,
        IEnumerable<ExpenseCategory> categories)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(propertyInvoices);
        ArgumentNullException.ThrowIfNull(categories);

        var contractExtensions = allExtensions?
            .Where(e => e.RentalContractId == contract.Id)
            .ToList() ?? new List<RentalContractExtension>();

        if (!ContractCoverageEvaluator.HasCoverageInMonth(contract, contractExtensions, year, month))
            return null;

        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = new DateOnly(year, month, DateTime.DaysInMonth(year, month));

        var activeExtension = contractExtensions
            .Where(e => OverlapsMonth(e.StartDate, e.EndDate, monthStart, monthEnd))
            .OrderByDescending(e => e.StartDate.Date)
            .FirstOrDefault();

        decimal rent;
        ExpensePaymentType expenseType;
        decimal fixedAmt;
        decimal variablePct;

        if (activeExtension != null)
        {
            rent = activeExtension.MonthlyRent;
            expenseType = activeExtension.ExpensePaymentType;
            fixedAmt = activeExtension.FixedExpenseAmount;
            variablePct = activeExtension.VariableExpensePercentage;
        }
        else
        {
            rent = contract.MonthlyRent;
            expenseType = contract.ExpensePaymentType;
            fixedAmt = contract.FixedExpenseAmount;
            variablePct = contract.VariableExpensePercentage;
        }

        if (expenseType == ExpensePaymentType.Fixed)
        {
            return new ExpectedChargeResult(
                rent,
                fixedAmt,
                expenseType,
                RequiresExpenseReview: false,
                ReferenceFullMonthExpenseAmount: null,
                PreviousMonthCoveredDays: 0,
                PreviousMonthTotalDays: 0,
                ExpenseReviewNotice: null,
                HasPeriodChargeableInvoices: false,
                ExpenseLines: Array.Empty<ExpectedExpenseLine>());
        }

        var prevCoverage = ContractCoverageEvaluator.EvaluatePreviousMonthCoverage(
            contract, contractExtensions, year, month);

        var chargeableCategories = categories
            .Where(c => c.IsChargeable)
            .ToDictionary(c => c.Id, c => c.Name);

        var periodInvoices = propertyInvoices
            .Where(i => i.PropertyId == contract.PropertyId
                && i.Year == year
                && i.Month == month
                && chargeableCategories.ContainsKey(i.CategoryId))
            .ToList();

        bool hasPeriodInvoices = periodInvoices.Count > 0;

        if (prevCoverage.Status == MonthCoverageStatus.None)
        {
            return new ExpectedChargeResult(
                rent,
                0m,
                expenseType,
                RequiresExpenseReview: false,
                ReferenceFullMonthExpenseAmount: null,
                PreviousMonthCoveredDays: prevCoverage.CoveredDays,
                PreviousMonthTotalDays: prevCoverage.TotalDaysInMonth,
                ExpenseReviewNotice: null,
                HasPeriodChargeableInvoices: hasPeriodInvoices,
                ExpenseLines: Array.Empty<ExpectedExpenseLine>());
        }

        bool isMissingInvoices = !hasPeriodInvoices &&
            (variablePct > 0m || contract.ExpenseOverrides?.Any(o => o.Percentage > 0m) == true);

        var lines = new List<ExpectedExpenseLine>(periodInvoices.Count);
        decimal variableExpense = 0m;
        foreach (var invoice in periodInvoices)
        {
            var overridePct = contract.ExpenseOverrides?
                .FirstOrDefault(o => o.CategoryId == invoice.CategoryId)?.Percentage;
            var pctToApply = overridePct ?? variablePct;
            var rawShare = invoice.Amount * (pctToApply / 100m);
            var roundedShare = RoundExpenseShare(rawShare);

            lines.Add(new ExpectedExpenseLine(
                invoice.Id,
                invoice.CategoryId,
                chargeableCategories[invoice.CategoryId],
                invoice.Amount,
                pctToApply,
                rawShare,
                roundedShare));

            variableExpense += roundedShare;
        }

        if (prevCoverage.Status == MonthCoverageStatus.Partial)
        {
            var notice = $"⚠ Revisar gastos (cobertura parcial M-1: {prevCoverage.CoveredDays}/{prevCoverage.TotalDaysInMonth} d)";
            return new ExpectedChargeResult(
                rent,
                0m,
                expenseType,
                RequiresExpenseReview: true,
                ReferenceFullMonthExpenseAmount: variableExpense,
                PreviousMonthCoveredDays: prevCoverage.CoveredDays,
                PreviousMonthTotalDays: prevCoverage.TotalDaysInMonth,
                ExpenseReviewNotice: notice,
                HasPeriodChargeableInvoices: hasPeriodInvoices,
                ExpenseLines: lines,
                IsMissingInvoices: isMissingInvoices);
        }

        return new ExpectedChargeResult(
            rent,
            variableExpense,
            expenseType,
            RequiresExpenseReview: false,
            ReferenceFullMonthExpenseAmount: null,
            PreviousMonthCoveredDays: prevCoverage.CoveredDays,
            PreviousMonthTotalDays: prevCoverage.TotalDaysInMonth,
            ExpenseReviewNotice: null,
            HasPeriodChargeableInvoices: hasPeriodInvoices,
            ExpenseLines: lines,
            IsMissingInvoices: isMissingInvoices);
    }

    public static ExpectedChargeResult? CalculateForTenantMonth(
        int tenantId,
        int year,
        int month,
        IEnumerable<RentalContract> propertyContracts,
        IEnumerable<RentalContractExtension>? allExtensions,
        IEnumerable<ExpenseInvoice> propertyInvoices,
        IEnumerable<ExpenseCategory> categories)
    {
        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = new DateOnly(year, month, DateTime.DaysInMonth(year, month));

        var tenantContracts = propertyContracts.Where(c => c.TenantId == tenantId).ToList();
        var tenantContractIds = tenantContracts.Select(c => c.Id).ToHashSet();
        var tenantExtensions = allExtensions?
            .Where(e => tenantContractIds.Contains(e.RentalContractId))
            .ToList() ?? new List<RentalContractExtension>();

        var activeContract = tenantContracts
            .Where(c => OverlapsMonth(c.StartDate, c.EndDate, monthStart, monthEnd))
            .OrderByDescending(c => c.StartDate.Date)
            .FirstOrDefault();

        if (activeContract != null)
        {
            return CalculateForContractMonth(activeContract, tenantExtensions, year, month, propertyInvoices, categories);
        }

        var standaloneExtension = tenantExtensions
            .Where(e => OverlapsMonth(e.StartDate, e.EndDate, monthStart, monthEnd))
            .OrderByDescending(e => e.StartDate.Date)
            .FirstOrDefault();

        if (standaloneExtension == null) return null;

        var baseContract = tenantContracts.FirstOrDefault(c => c.Id == standaloneExtension.RentalContractId);
        if (baseContract == null) return null;

        return CalculateForContractMonth(baseContract, tenantExtensions, year, month, propertyInvoices, categories);
    }

    public static bool OverlapsMonth(DateTimeOffset startOffset, DateTimeOffset? endOffset, DateOnly monthStart, DateOnly monthEnd)
    {
        var start = DateOnly.FromDateTime(startOffset.Date);
        var end = endOffset.HasValue ? DateOnly.FromDateTime(endOffset.Value.Date) : monthEnd;
        return end >= start && start <= monthEnd && end >= monthStart;
    }
}
