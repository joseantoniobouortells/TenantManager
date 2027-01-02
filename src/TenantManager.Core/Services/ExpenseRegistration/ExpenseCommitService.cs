using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.BankImport;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Saves an accepted proposal: every row or none. It never throws; any problem becomes an outcome.
/// Exception texts are not copied to the outcome because they could contain expense data.
/// </summary>
internal sealed class ExpenseCommitService
{
    private readonly Func<AppDbContext> _dbFactory;
    private readonly ExpenseAuditLog _audit;
    private readonly Func<bool> _isWriteEnabled;
    private readonly Func<DateTimeOffset> _clock;

    public ExpenseCommitService(
        Func<AppDbContext> dbFactory,
        ExpenseAuditLog audit,
        Func<bool> isWriteEnabled,
        Func<DateTimeOffset> clock)
    {
        _dbFactory = dbFactory;
        _audit = audit;
        _isWriteEnabled = isWriteEnabled;
        _clock = clock;
    }

    public ExpenseCommitOutcome Commit(ExpenseProposal proposal)
    {
        try
        {
            _audit.WriteStarted(_clock(), proposal);
        }
        catch (Exception)
        {
            return ExpenseProposalStore.NotRegistered(
                proposal,
                ExpenseProposalState.Failed,
                ExpenseReasonCodes.AuditUnavailable,
                "The audit file could not be written, so nothing was registered.");
        }

        var outcome = Save(proposal);

        try
        {
            _audit.WriteFinished(_clock(), proposal, outcome);
        }
        catch (Exception)
        {
            outcome = outcome with { Warning = "The outcome could not be written to the audit file." };
        }
        return outcome;
    }

    private ExpenseCommitOutcome Save(ExpenseProposal proposal)
    {
        var saved = new List<ExpenseInvoice>();
        int? rowBeingSaved = null;
        bool commitStarted = false;

        try
        {
            using var db = _dbFactory();
            // Microsoft.Data.Sqlite starts it with BEGIN IMMEDIATE, so nobody else writes between the checks and the commit.
            using var transaction = db.Database.BeginTransaction();

            var stop = Recheck(db, proposal);
            if (stop != null)
                return stop;

            // One by one, to know which row fails.
            foreach (var row in proposal.Rows)
            {
                rowBeingSaved = row.RowNumber;
                var expense = new ExpenseInvoice
                {
                    PropertyId = proposal.PropertyId,
                    CategoryId = row.CategoryId,
                    Year = row.Year,
                    Month = row.Month,
                    Concept = row.Concept,
                    Amount = row.Amount,
                    Notes = row.Notes
                };
                db.ExpenseInvoices.Add(expense);
                db.SaveChanges();
                db.ChangeTracker.Clear();
                saved.Add(expense);
            }
            rowBeingSaved = null;

            commitStarted = true;
            transaction.Commit();
        }
        catch (Exception)
        {
            if (commitStarted)
                return VerifyCommit(proposal, saved);
            return rowBeingSaved.HasValue
                ? RowFailed(proposal, rowBeingSaved.Value)
                : ExpenseProposalStore.NotRegistered(
                    proposal,
                    ExpenseProposalState.Failed,
                    ExpenseReasonCodes.SaveFailed,
                    "The database could not be used, so nothing was registered.",
                    ExpenseRowOutcomeKind.Error);
        }

        return Registered(proposal, saved);
    }

    /// <summary>Repeats, inside the transaction, every check that may have changed since the proposal.</summary>
    private ExpenseCommitOutcome? Recheck(AppDbContext db, ExpenseProposal proposal)
    {
        ExpenseCommitOutcome Conflict(string code, string reason) => ExpenseProposalStore.NotRegistered(
            proposal, ExpenseProposalState.Conflict, code, reason, ExpenseRowOutcomeKind.Conflict);

        if (!_isWriteEnabled())
            return Conflict(ExpenseRegistrationErrorCodes.WriteDisabled, "Registering expenses through MCP is disabled in Settings.");

        if (_clock() >= proposal.ExpiresAt)
            return ExpenseProposalStore.Expired(proposal);

        var digest = ExpenseProposalBuilder.ComputeDigest(proposal.PropertyId, proposal.PropertyName, proposal.Source, proposal.Rows);
        if (digest != proposal.Digest)
            return Conflict(ExpenseRegistrationErrorCodes.DigestMismatch, "The content of the proposal does not match its digest.");

        var property = db.Properties.AsNoTracking().FirstOrDefault(p => p.Id == proposal.PropertyId);
        if (property == null || !property.IsActive || property.Name != proposal.PropertyName)
            return Conflict(ExpenseReasonCodes.PropertyChanged, "The property was deleted, deactivated or renamed after the proposal.");

        var categoryNames = db.ExpenseCategories.AsNoTracking().ToDictionary(c => c.Id, c => c.Name);
        var expenses = ExpenseProposalBuilder.LoadExpenses(db, proposal.PropertyId);
        var conflicts = new Dictionary<int, (string Code, string Reason)>();
        foreach (var row in proposal.Rows)
        {
            if (!categoryNames.TryGetValue(row.CategoryId, out var name) || name != row.CategoryName)
            {
                conflicts[row.RowNumber] = (ExpenseReasonCodes.CategoryChanged, "The category was deleted or renamed after the proposal.");
                continue;
            }

            // Accepting a duplicate only covers the ones shown in the proposal.
            var known = ProbableDuplicates(row.Duplicates);
            if (ProbableDuplicates(ExpenseProposalBuilder.GradeAgainstDatabase(proposal.PropertyId, row, expenses)).Any(d => !known.Contains(d)))
                conflicts[row.RowNumber] = (ExpenseReasonCodes.NewDuplicate, "A probable duplicate appeared after the proposal.");
        }

        if (conflicts.Count == 0)
            return null;

        return new ExpenseCommitOutcome(
            ExpenseProposalState.Conflict,
            proposal.Rows.Select(r => conflicts.TryGetValue(r.RowNumber, out var conflict)
                ? new ExpenseRowOutcome(r.RowNumber, ExpenseRowOutcomeKind.Conflict, null, conflict.Code, conflict.Reason)
                : SkippedRow(r.RowNumber)).ToArray(),
            conflicts.Values.First().Code,
            "The data changed after the proposal, so nothing was registered. Create a new proposal.");
    }

    private static HashSet<(int? ExpenseId, BankDuplicateMatchStrength Strength)> ProbableDuplicates(IEnumerable<BankDuplicateMatch> matches) =>
        matches
            .Where(m => m.Kind == BankDuplicateKind.ExistingDatabaseExpense && m.MatchStrength != BankDuplicateMatchStrength.WeakAmountOnly)
            .Select(m => (m.ExistingExpenseId, m.MatchStrength))
            .ToHashSet();

    /// <summary>Finds out with another connection whether a commit that reported an error was applied.</summary>
    private ExpenseCommitOutcome VerifyCommit(ExpenseProposal proposal, List<ExpenseInvoice> saved)
    {
        try
        {
            using var db = _dbFactory();
            // Getting the write lock proves that the previous transaction is over.
            using var transaction = db.Database.BeginTransaction();

            int firstId = saved.Min(e => e.Id);
            int lastId = saved.Max(e => e.Id);
            var stored = db.ExpenseInvoices
                .AsNoTracking()
                .Where(e => e.Id >= firstId && e.Id <= lastId)
                .Select(e => new { e.Id, e.PropertyId, e.CategoryId, e.Year, e.Month, e.Concept, e.Amount, e.Notes })
                .ToDictionary(e => e.Id);

            // After a rollback, another expense can receive the same identifier, so the content is compared too.
            int found = saved.Count(e => stored.TryGetValue(e.Id, out var s) &&
                s.PropertyId == e.PropertyId && s.CategoryId == e.CategoryId && s.Year == e.Year && s.Month == e.Month &&
                s.Concept == e.Concept && s.Amount == e.Amount && s.Notes == e.Notes);

            if (found == saved.Count)
                return Registered(proposal, saved);
            if (found == 0)
            {
                return ExpenseProposalStore.NotRegistered(
                    proposal,
                    ExpenseProposalState.Failed,
                    ExpenseReasonCodes.SaveFailed,
                    "The database did not complete the save, so nothing was registered.",
                    ExpenseRowOutcomeKind.Error);
            }
        }
        catch (Exception)
        {
            // The state of the database is unknown; reported below.
        }

        return ExpenseProposalStore.NotRegistered(
            proposal,
            ExpenseProposalState.Uncertain,
            ExpenseReasonCodes.Unverified,
            "It could not be verified whether the expenses were saved. Check the expenses in the application before trying again.",
            ExpenseRowOutcomeKind.Error);
    }

    private static ExpenseCommitOutcome Registered(ExpenseProposal proposal, List<ExpenseInvoice> saved) => new(
        ExpenseProposalState.Registered,
        proposal.Rows.Select((r, i) => new ExpenseRowOutcome(r.RowNumber, ExpenseRowOutcomeKind.Created, saved[i].Id)).ToArray());

    private static ExpenseCommitOutcome RowFailed(ExpenseProposal proposal, int failedRow) => new(
        ExpenseProposalState.Failed,
        proposal.Rows.Select(r => r.RowNumber == failedRow
            ? new ExpenseRowOutcome(r.RowNumber, ExpenseRowOutcomeKind.Error, null, ExpenseReasonCodes.SaveFailed, "The row could not be saved.")
            : SkippedRow(r.RowNumber)).ToArray(),
        ExpenseReasonCodes.SaveFailed,
        $"Row {failedRow} could not be saved, so nothing was registered.");

    private static ExpenseRowOutcome SkippedRow(int rowNumber) => new(
        rowNumber, ExpenseRowOutcomeKind.Skipped, null, ExpenseReasonCodes.NotSaved, "Not registered because of another row.");
}
