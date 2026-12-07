using System;
using System.Collections.Generic;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

public enum MonthCoverageStatus
{
    None = 0,
    Partial = 1,
    Full = 2
}

public readonly record struct MonthCoverageResult(
    MonthCoverageStatus Status,
    int CoveredDays,
    int TotalDaysInMonth)
{
    public bool HasAnyCoverage => Status != MonthCoverageStatus.None;
}

/// <summary>
/// Evaluates contractual date coverage for a contract and its extensions within a calendar month.
/// Note: Contractual coverage is only an indicator of active lease dates; it does not prove
/// actual physical occupancy or the consumption period of utility invoices.
/// </summary>
public static class ContractCoverageEvaluator
{
    /// <summary>
    /// Evaluates how many calendar days of (<paramref name="year"/>, <paramref name="month"/>)
    /// are covered by the union of <paramref name="contract"/> and its <paramref name="extensions"/>.
    /// Correctly handles 28-, 29-, 30-, and 31-day months as well as overlapping or contiguous extensions.
    /// </summary>
    public static MonthCoverageResult EvaluateMonthCoverage(
        RentalContract contract,
        IEnumerable<RentalContractExtension>? extensions,
        int year,
        int month)
    {
        ArgumentNullException.ThrowIfNull(contract);

        int totalDays = DateTime.DaysInMonth(year, month);
        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = new DateOnly(year, month, totalDays);

        Span<bool> covered = stackalloc bool[totalDays];

        MarkInterval(covered, monthStart, monthEnd, contract.StartDate, contract.EndDate);

        if (extensions != null)
        {
            foreach (var ext in extensions)
            {
                if (ext.RentalContractId != contract.Id) continue;
                MarkInterval(covered, monthStart, monthEnd, ext.StartDate, ext.EndDate);
            }
        }

        int coveredDays = 0;
        for (int i = 0; i < totalDays; i++)
        {
            if (covered[i]) coveredDays++;
        }

        var status = coveredDays == 0
            ? MonthCoverageStatus.None
            : coveredDays == totalDays
                ? MonthCoverageStatus.Full
                : MonthCoverageStatus.Partial;

        return new MonthCoverageResult(status, coveredDays, totalDays);
    }

    /// <summary>
    /// Returns true if the contract or any of its extensions covers at least one day of (<paramref name="year"/>, <paramref name="month"/>).
    /// Used to decide whether a pending payment exists for billing month M.
    /// </summary>
    public static bool HasCoverageInMonth(
        RentalContract contract,
        IEnumerable<RentalContractExtension>? extensions,
        int year,
        int month)
    {
        return EvaluateMonthCoverage(contract, extensions, year, month).HasAnyCoverage;
    }

    /// <summary>
    /// Evaluates contractual coverage during the calendar month immediately preceding
    /// (<paramref name="billingYear"/>, <paramref name="billingMonth"/>), handling New Year crossover (Jan -> Dec).
    /// </summary>
    public static MonthCoverageResult EvaluatePreviousMonthCoverage(
        RentalContract contract,
        IEnumerable<RentalContractExtension>? extensions,
        int billingYear,
        int billingMonth)
    {
        var prev = new DateTime(billingYear, billingMonth, 1).AddMonths(-1);
        return EvaluateMonthCoverage(contract, extensions, prev.Year, prev.Month);
    }

    private static void MarkInterval(
        Span<bool> covered,
        DateOnly monthStart,
        DateOnly monthEnd,
        DateTimeOffset startOffset,
        DateTimeOffset? endOffset)
    {
        var start = DateOnly.FromDateTime(startOffset.Date);
        var end = endOffset.HasValue ? DateOnly.FromDateTime(endOffset.Value.Date) : monthEnd;

        if (end < start) return;
        if (end < monthStart || start > monthEnd) return;

        var clampedStart = start < monthStart ? monthStart : start;
        var clampedEnd = end > monthEnd ? monthEnd : end;

        for (int day = clampedStart.Day; day <= clampedEnd.Day; day++)
        {
            covered[day - 1] = true;
        }
    }
}
