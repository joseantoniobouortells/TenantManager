using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

public readonly record struct TenantBalanceBreakdown(
    decimal Subtotal,
    decimal PriorBalance,
    decimal CreditAppliedAmount,
    decimal RemainingCreditAmount,
    decimal SuggestedPaidAmount);

/// <summary>
/// Pure, UI-independent calculator for tenant payment balances and suggested payment amounts.
/// </summary>
public static class TenantBalanceCalculator
{
    /// <summary>
    /// Calculates the accumulated balance for a tenant within a property:
    /// SUM(PaidAmount) - SUM(ExpectedRentAmount + ExpectedExpenseAmount).
    /// Positive values indicate credit in the tenant's favor (overpayment);
    /// negative values indicate debt owed by the tenant (underpayment).
    /// Optionally excludes a specific payment record (e.g., the payment currently being edited)
    /// and/or restricts aggregation to accrual periods strictly before (<paramref name="beforeYear"/>, <paramref name="beforeMonth"/>).
    /// Ordering is strictly by accrual period (Year, Month), NOT by PaidDate.
    /// </summary>
    public static decimal CalculateBalance(
        IEnumerable<MonthlyPayment> payments,
        int tenantId,
        int propertyId,
        int? excludePaymentId = null,
        int? beforeYear = null,
        int? beforeMonth = null)
    {
        if (payments == null) throw new ArgumentNullException(nameof(payments));

        decimal totalExpected = 0m;
        decimal totalPaid = 0m;
        bool hasPeriodCutoff = beforeYear.HasValue && beforeMonth.HasValue;

        foreach (var payment in payments)
        {
            if (payment.TenantId != tenantId || payment.PropertyId != propertyId)
                continue;

            if (excludePaymentId.HasValue && payment.Id == excludePaymentId.Value)
                continue;

            if (hasPeriodCutoff &&
                (payment.Year > beforeYear!.Value ||
                 (payment.Year == beforeYear.Value && payment.Month >= beforeMonth!.Value)))
                continue;

            totalExpected += payment.ExpectedRentAmount + payment.ExpectedExpenseAmount;
            totalPaid += payment.PaidAmount;
        }

        return totalPaid - totalExpected;
    }

    /// <summary>
    /// Calculates the raw suggested payment amount given expected rent, expected expense, and prior balance:
    /// (expectedRentAmount + expectedExpenseAmount) - priorBalance.
    /// </summary>
    public static decimal CalculateSuggestedPaidAmount(
        decimal expectedRentAmount,
        decimal expectedExpenseAmount,
        decimal priorBalance)
    {
        return (expectedRentAmount + expectedExpenseAmount) - priorBalance;
    }

    /// <summary>
    /// Calculates the full payment breakdown for a billing period:
    /// - Subtotal = expectedRentAmount + expectedExpenseAmount.
    /// - If priorBalance &gt; 0 (credit): CreditAppliedAmount = min(priorBalance, Subtotal),
    ///   RemainingCreditAmount = max(0, priorBalance - Subtotal), SuggestedPaidAmount = max(0, Subtotal - priorBalance).
    /// - If priorBalance &lt;= 0 (settled or debt): CreditAppliedAmount = 0, RemainingCreditAmount = 0,
    ///   SuggestedPaidAmount = Subtotal - priorBalance.
    /// </summary>
    public static TenantBalanceBreakdown CalculateBreakdown(
        decimal expectedRentAmount,
        decimal expectedExpenseAmount,
        decimal priorBalance)
    {
        decimal subtotal = expectedRentAmount + expectedExpenseAmount;
        decimal creditApplied = priorBalance > 0m ? Math.Min(priorBalance, subtotal) : 0m;
        decimal remainingCredit = priorBalance > subtotal ? priorBalance - subtotal : 0m;
        decimal suggested = Math.Max(0m, subtotal - priorBalance);

        return new TenantBalanceBreakdown(
            subtotal,
            priorBalance,
            creditApplied,
            remainingCredit,
            suggested);
    }
}
