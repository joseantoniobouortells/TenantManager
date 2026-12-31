using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Contracts;

/// <summary>
/// A contract that ends soon, with its effective end day and the calendar days left (0 means today).
/// </summary>
public sealed record UpcomingContractEnding(RentalContract Contract, DateTime EndDate, int DaysLeft);

/// <summary>
/// Finds the active contracts that end within the next <see cref="WindowDays"/> calendar days.
/// Like <see cref="ContractActivityRule"/>, it compares stored calendar days without converting offsets.
/// </summary>
public static class UpcomingContractEndingsCalculator
{
    public const int WindowDays = 60;

    /// <summary>
    /// Returns the endings from today to day <see cref="WindowDays"/>, both included, soonest first
    /// and then by contract id. Contracts continued by another one for the same tenant and unit are left out.
    /// </summary>
    public static IReadOnlyList<UpcomingContractEnding> Calculate(
        IEnumerable<RentalContract> contracts,
        IEnumerable<RentalContractExtension> extensions,
        DateTimeOffset referenceDate)
    {
        var today = referenceDate.Date;
        var extensionList = extensions.ToList();
        var candidates = contracts
            .Select(c => (Contract: c, End: GetLastEndDay(c, extensionList)))
            .ToList();

        var endings = new List<UpcomingContractEnding>();
        foreach (var (contract, end) in candidates)
        {
            if (end is not DateTime endDay) continue;

            var daysLeft = (endDay - today).Days;
            if (daysLeft < 0 || daysLeft > WindowDays) continue;
            if (!ContractActivityRule.IsActiveByPeriods(contract, extensionList, referenceDate)) continue;

            // The other contract must also end later, so an old finished contract does not hide the current one.
            var isContinued = candidates.Any(other =>
                other.Contract.Id != contract.Id
                && IsSameTenantAndUnit(other.Contract, contract)
                && other.Contract.StartDate.Date <= endDay.AddDays(1)
                && (other.End == null || other.End > endDay));
            if (isContinued) continue;

            endings.Add(new UpcomingContractEnding(contract, endDay, daysLeft));
        }

        return endings.OrderBy(e => e.EndDate).ThenBy(e => e.Contract.Id).ToList();
    }

    /// <summary>
    /// Last end day among the contract and all its extensions; null if any of them is open-ended.
    /// </summary>
    private static DateTime? GetLastEndDay(RentalContract contract, IEnumerable<RentalContractExtension> extensions)
    {
        var last = contract.EndDate?.Date;
        foreach (var extension in extensions.Where(e => e.RentalContractId == contract.Id))
        {
            if (last == null || extension.EndDate == null) return null;
            if (extension.EndDate.Value.Date > last) last = extension.EndDate.Value.Date;
        }

        return last;
    }

    private static bool IsSameTenantAndUnit(RentalContract a, RentalContract b)
    {
        return a.PropertyId == b.PropertyId
            && a.TenantId == b.TenantId
            && a.RoomId == b.RoomId
            && a.GarageSpotId == b.GarageSpotId;
    }
}
