using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

public sealed record ExpectedChargeResult(
    decimal ExpectedRentAmount,
    decimal ExpectedExpenseAmount,
    ExpensePaymentType ExpensePaymentType,
    bool RequiresExpenseReview,
    decimal? ReferenceFullMonthExpenseAmount,
    int PreviousMonthCoveredDays,
    int PreviousMonthTotalDays,
    string? ExpenseReviewNotice,
    bool HasPreviousMonthChargeableInvoices);

/// <summary>
/// Centralized, pure, UI-independent calculator for expected monthly rent and expenses.
/// Consumed by Payments, Dashboard, and AI Assistant to guarantee consistent calculation rules:
/// - Date comparisons normalized to calendar dates (.Date / DateOnly) to avoid timezone/offset drift.
/// - Contractual coverage in M determines whether a charge exists for month M (no phantom charges in gaps).
/// - Contractual coverage in M-1 (Full, Partial, None) governs variable expenses without prorating.
/// - Category percentage overrides (including 0%) and chargeable flags are applied per property.
/// - Residual FixedExpenseAmount is never added when ExpensePaymentType is Variable.
/// - Exact decimal precision is preserved without arbitrary unapproved rounding.
/// </summary>
public static class ExpectedChargeCalculator
{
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
                HasPreviousMonthChargeableInvoices: false);
        }

        var prevCoverage = ContractCoverageEvaluator.EvaluatePreviousMonthCoverage(
            contract, contractExtensions, year, month);

        var prevDate = new DateTime(year, month, 1).AddMonths(-1);
        var chargeableCategoryIds = categories
            .Where(c => c.IsChargeable)
            .Select(c => c.Id)
            .ToHashSet();

        var prevInvoices = propertyInvoices
            .Where(i => i.PropertyId == contract.PropertyId
                && i.Year == prevDate.Year
                && i.Month == prevDate.Month
                && chargeableCategoryIds.Contains(i.CategoryId))
            .ToList();

        bool hasPrevInvoices = prevInvoices.Count > 0;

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
                HasPreviousMonthChargeableInvoices: hasPrevInvoices);
        }

        decimal variableExpense = 0m;
        foreach (var invoice in prevInvoices)
        {
            var overridePct = contract.ExpenseOverrides?
                .FirstOrDefault(o => o.CategoryId == invoice.CategoryId)?.Percentage;
            var pctToApply = overridePct ?? variablePct;
            variableExpense += invoice.Amount * (pctToApply / 100m);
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
                HasPreviousMonthChargeableInvoices: hasPrevInvoices);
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
            HasPreviousMonthChargeableInvoices: hasPrevInvoices);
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
