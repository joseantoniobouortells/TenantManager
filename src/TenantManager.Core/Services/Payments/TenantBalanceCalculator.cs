using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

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
    /// to prevent self-inclusion and double-counting.
    /// </summary>
    public static decimal CalculateBalance(
        IEnumerable<MonthlyPayment> payments,
        int tenantId,
        int propertyId,
        int? excludePaymentId = null)
    {
        if (payments == null) throw new ArgumentNullException(nameof(payments));

        decimal totalExpected = 0m;
        decimal totalPaid = 0m;

        foreach (var payment in payments)
        {
            if (payment.TenantId != tenantId || payment.PropertyId != propertyId)
                continue;

            if (excludePaymentId.HasValue && payment.Id == excludePaymentId.Value)
                continue;

            totalExpected += payment.ExpectedRentAmount + payment.ExpectedExpenseAmount;
            totalPaid += payment.PaidAmount;
        }

        return totalPaid - totalExpected;
    }

    /// <summary>
    /// Calculates the suggested payment amount given expected rent, expected expense, and prior balance:
    /// (expectedRentAmount + expectedExpenseAmount) - priorBalance.
    /// </summary>
    public static decimal CalculateSuggestedPaidAmount(
        decimal expectedRentAmount,
        decimal expectedExpenseAmount,
        decimal priorBalance)
    {
        return (expectedRentAmount + expectedExpenseAmount) - priorBalance;
    }
}
