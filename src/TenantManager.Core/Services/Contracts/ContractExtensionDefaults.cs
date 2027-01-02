using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Contracts;

/// <summary>Rent and expense terms that a new extension starts with.</summary>
public sealed record ContractExtensionDefaults(
    decimal MonthlyRent,
    ExpensePaymentType ExpensePaymentType,
    decimal FixedExpenseAmount,
    decimal VariableExpensePercentage)
{
    /// <summary>
    /// Copies the terms of the extension that starts last, or those of the contract if it has none.
    /// Between extensions that start on the same day, the last one created is used.
    /// </summary>
    public static ContractExtensionDefaults From(RentalContract contract, IEnumerable<RentalContractExtension> extensions)
    {
        var latest = extensions.OrderByDescending(e => e.StartDate.Date).ThenByDescending(e => e.Id).FirstOrDefault();
        return latest == null
            ? new(contract.MonthlyRent, contract.ExpensePaymentType, contract.FixedExpenseAmount, contract.VariableExpensePercentage)
            : new(latest.MonthlyRent, latest.ExpensePaymentType, latest.FixedExpenseAmount, latest.VariableExpensePercentage);
    }
}
