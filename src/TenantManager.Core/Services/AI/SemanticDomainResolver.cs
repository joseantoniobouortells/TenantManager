using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Contracts;

namespace TenantManager.Core.Services.AI;

/// <summary>
/// Domain semantic resolvers for computed concepts.
/// Centralizes C# logic for effective end dates, extensions, room occupancy, rent computation, etc.
/// </summary>
public static class SemanticDomainResolver
{
    /// <summary>
    /// Gets the effective end date of a contract, considering all its extensions.
    /// </summary>
    public static DateTimeOffset? GetEffectiveEndDate(RentalContract contract, List<RentalContractExtension> extensions)
    {
        if (contract == null) return null;
        var contractExtensions = extensions.Where(e => e.RentalContractId == contract.Id).ToList();
        var validExtensions = contractExtensions.Where(e => e.EndDate.HasValue).ToList();
        if (validExtensions.Any())
        {
            return validExtensions.OrderByDescending(e => e.EndDate).First().EndDate;
        }
        return contract.EndDate;
    }

    /// <summary>
    /// Checks if a contract is active on a calendar day, using <see cref="GetEffectiveEndDate"/> for the gaps between periods.
    /// </summary>
    public static bool IsContractActive(RentalContract contract, List<RentalContractExtension> extensions, DateTimeOffset now)
    {
        return ContractActivityRule.IsActiveBySpan(contract, extensions, GetEffectiveEndDate(contract, extensions), now);
    }

    /// <summary>
    /// Gets the effective move-out date of a tenant,based on their latest contract and extensions.
    /// </summary>
    public static DateTimeOffset? GetEffectiveTenantMoveOutDate(Tenant tenant, List<RentalContract> contracts, List<RentalContractExtension> extensions)
    {
        if (tenant == null) return null;
        var latestContract = contracts
            .Where(c => c.TenantId == tenant.Id)
            .OrderByDescending(c => c.StartDate)
            .FirstOrDefault();

        return latestContract != null ? GetEffectiveEndDate(latestContract, extensions) : null;
    }

    /// <summary>
    /// Checks if a room is occupied at a given point in time.
    /// </summary>
    public static bool IsRoomOccupied(Room room, List<RentalContract> contracts, List<RentalContractExtension> extensions, DateTimeOffset now)
    {
        if (room == null) return false;
        var occupiedRoomIds = GetOccupiedRoomIds(contracts, extensions, now);
        return occupiedRoomIds.Contains(room.Id);
    }

    /// <summary>
    /// Checks if a room is active and available at a given point in time.
    /// </summary>
    public static bool IsRoomAvailable(Room room, List<RentalContract> contracts, List<RentalContractExtension> extensions, DateTimeOffset now)
    {
        if (room == null) return false;
        return room.IsActive && !IsRoomOccupied(room, contracts, extensions, now);
    }

    /// <summary>
    /// Gets the list of Room IDs occupied at a given point in time.
    /// </summary>
    public static HashSet<int> GetOccupiedRoomIds(List<RentalContract> contracts, List<RentalContractExtension> extensions, DateTimeOffset now)
    {
        return contracts
            .Where(c => c.RoomId.HasValue && IsContractActive(c, extensions, now))
            .Select(c => c.RoomId!.Value)
            .ToHashSet();
    }

    /// <summary>
    /// Resolves the current monthly rent for a room.
    /// </summary>
    public static decimal GetCurrentRentForRoom(Room room, List<RentalContract> contracts, List<RentalContractExtension> extensions, DateTimeOffset now)
    {
        if (room == null) return 0m;
        var activeContract = contracts.FirstOrDefault(c => c.RoomId == room.Id && IsContractActive(c, extensions, now));
        if (activeContract == null) return room.BaseRent;

        var activeExtension = extensions
            .Where(e => e.RentalContractId == activeContract.Id && ContractActivityRule.IsWithinPeriod(e.StartDate, e.EndDate, now))
            .OrderByDescending(e => e.StartDate)
            .FirstOrDefault();

        return activeExtension != null ? activeExtension.MonthlyRent : activeContract.MonthlyRent;
    }

    /// <summary>
    /// Resolves both base rent and calculated expenses for a tenant in a specific billing month,
    /// delegating to the centralized <see cref="TenantManager.Core.Services.Payments.ExpectedChargeCalculator"/>
    /// for full parity with Payments and Dashboard.
    /// </summary>
    public static (decimal rent, decimal expense) GetRentAndExpenseForMonth(
        RentalContract contract, 
        List<RentalContractExtension> extensions, 
        int year, 
        int month, 
        List<Room> rooms, 
        List<RentalContract> allContracts, 
        List<ExpenseInvoice> allExpenses, 
        List<ExpenseCategory> categories)
    {
        var result = TenantManager.Core.Services.Payments.ExpectedChargeCalculator.CalculateForContractMonth(
            contract, extensions, year, month, allExpenses, categories);

        if (result == null)
            return (0m, 0m);

        return (result.ExpectedRentAmount, result.ExpectedExpenseAmount);
    }
}
