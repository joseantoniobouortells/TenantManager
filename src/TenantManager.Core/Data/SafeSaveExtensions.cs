using System;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Domain;

namespace TenantManager.App.Data;

/// <summary>Writes that leave nothing pending in the context when the database rejects them.</summary>
public static class SafeSaveExtensions
{
    /// <summary>Saves the pending changes. If it fails, undoes them in the context and returns false.</summary>
    public static bool TrySaveChanges(this AppDbContext db)
    {
        try
        {
            db.SaveChanges();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException)
        {
            db.DiscardPendingChanges();
            return false;
        }
    }

    /// <summary>
    /// Deletes all the records that match, looked up again in the database. Returns true if none of them exists any
    /// more, even if they had already been deleted, and false if they could not be deleted: then none of them is.
    /// </summary>
    public static bool TryDelete<T>(this AppDbContext db, Expression<Func<T, bool>> match) where T : class
    {
        try
        {
            var entities = db.Set<T>().Where(match).ToList();
            if (entities.Count == 0) return true;

            db.RemoveRange(entities);
            db.SaveChanges();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException)
        {
            db.DiscardPendingChanges();
            return false;
        }
    }

    /// <summary>
    /// Deletes a contract together with its extensions, which the database does not delete by itself. Returns true if
    /// the contract does not exist any more, and false if something could not be deleted: then nothing is.
    /// </summary>
    public static bool TryDeleteContract(this AppDbContext db, int contractId)
    {
        try
        {
            var contract = db.RentalContracts.FirstOrDefault(c => c.Id == contractId);
            if (contract == null) return true;

            db.RentalContractExtensions.RemoveRange(
                db.RentalContractExtensions.Where(e => e.RentalContractId == contractId).ToList());
            db.RentalContracts.Remove(contract);
            db.SaveChanges();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException)
        {
            db.DiscardPendingChanges();
            return false;
        }
    }

    /// <summary>Unlike ChangeTracker.Clear(), keeps tracking the records of the lists and of the open form.</summary>
    private static void DiscardPendingChanges(this AppDbContext db)
    {
        var entries = db.ChangeTracker.Entries().ToList();
        foreach (var entry in entries)
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case EntityState.Modified:
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    break;
                case EntityState.Deleted:
                    entry.State = EntityState.Unchanged;
                    break;
            }
        }

        // The collection must hold the stored percentages only: EF Core would save again one that was left in it
        // and delete one that was missing.
        var percentages = entries
            .Where(e => e.State != EntityState.Detached)
            .Select(e => e.Entity)
            .OfType<ContractExpensePercentageOverride>()
            .ToList();
        foreach (var contract in entries.Select(e => e.Entity).OfType<RentalContract>())
        {
            contract.ExpenseOverrides.Clear();
            foreach (var percentage in percentages.Where(p => p.RentalContractId == contract.Id))
            {
                percentage.RentalContract = contract;
                contract.ExpenseOverrides.Add(percentage);
            }
        }
    }
}
