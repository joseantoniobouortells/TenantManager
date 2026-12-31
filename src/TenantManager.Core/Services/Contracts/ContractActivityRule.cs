using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Contracts;

/// <summary>
/// Single rule that decides whether a contract or extension is active on a calendar day.
/// The first and last days are included. Dates are compared with <see cref="DateTimeOffset.Date"/>,
/// so the stored calendar day is kept whatever its offset (no conversion to local time or UTC).
/// </summary>
public static class ContractActivityRule
{
    /// <summary>
    /// Checks a single period. A null end date means the period is open-ended.
    /// </summary>
    public static bool IsWithinPeriod(DateTimeOffset startDate, DateTimeOffset? endDate, DateTimeOffset referenceDate)
    {
        var day = referenceDate.Date;
        return startDate.Date <= day && (!endDate.HasValue || endDate.Value.Date >= day);
    }

    /// <summary>
    /// Active when the contract itself or any of its extensions covers the day.
    /// Days in a gap between periods are inactive.
    /// </summary>
    public static bool IsActiveByPeriods(RentalContract contract, IEnumerable<RentalContractExtension> extensions, DateTimeOffset referenceDate)
    {
        return IsWithinPeriod(contract.StartDate, contract.EndDate, referenceDate)
            || extensions.Any(e => e.RentalContractId == contract.Id && IsWithinPeriod(e.StartDate, e.EndDate, referenceDate));
    }

    /// <summary>
    /// Active when <see cref="IsActiveByPeriods"/> is, and also in the gaps between periods up to the
    /// effective end date used by the caller (null means open-ended).
    /// The effective end must be the end of one of the periods, or null if one of them is open-ended;
    /// that way it only affects the gaps.
    /// </summary>
    public static bool IsActiveBySpan(RentalContract contract, IEnumerable<RentalContractExtension> extensions, DateTimeOffset? effectiveEndDate, DateTimeOffset referenceDate)
    {
        return IsActiveByPeriods(contract, extensions, referenceDate)
            || IsWithinPeriod(contract.StartDate, effectiveEndDate, referenceDate);
    }
}
