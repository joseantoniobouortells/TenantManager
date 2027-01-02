using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>
/// Saves an accepted payment. It never throws; any problem becomes an outcome.
/// Exception texts are not copied to the outcome because they could contain personal data.
/// </summary>
internal sealed class PaymentCommitService
{
    private readonly Func<AppDbContext> _dbFactory;
    private readonly PaymentAuditLog _audit;
    private readonly PaymentRegistrationOptions _options;
    private readonly Func<DateTimeOffset> _clock;

    public PaymentCommitService(
        Func<AppDbContext> dbFactory,
        PaymentAuditLog audit,
        PaymentRegistrationOptions options,
        Func<DateTimeOffset> clock)
    {
        _dbFactory = dbFactory;
        _audit = audit;
        _options = options;
        _clock = clock;
    }

    public PaymentCommitOutcome Commit(PaymentProposal proposal)
    {
        try
        {
            _audit.WriteStarted(_clock(), proposal);
        }
        catch (Exception)
        {
            return new PaymentCommitOutcome(
                PaymentProposalState.Failed,
                ReasonCode: PaymentReasonCodes.AuditUnavailable,
                Reason: "The audit file could not be written, so nothing was registered.");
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

    private PaymentCommitOutcome Save(PaymentProposal proposal)
    {
        var details = proposal.Details;
        bool commitStarted = false;
        int paymentId;

        try
        {
            using var db = _dbFactory();
            // Microsoft.Data.Sqlite starts it with BEGIN IMMEDIATE, so nobody else writes between the checks and the commit.
            using var transaction = db.Database.BeginTransaction();

            var stop = Recheck(db, proposal);
            if (stop != null)
                return stop;

            MonthlyPayment payment;
            if (details.ExistingPaymentId is int existingId)
            {
                payment = db.MonthlyPayments.Single(p => p.Id == existingId);
            }
            else
            {
                payment = new MonthlyPayment();
                db.MonthlyPayments.Add(payment);
            }
            PaymentValues.After(details).ApplyTo(payment);
            db.SaveChanges();
            paymentId = payment.Id;

            commitStarted = true;
            transaction.Commit();
        }
        catch (Exception)
        {
            return commitStarted
                ? VerifyCommit(details)
                : NotSaved("The database could not be used, so nothing was registered.");
        }

        return new PaymentCommitOutcome(PaymentProposalState.Registered, paymentId);
    }

    /// <summary>Repeats, inside the transaction, every check of the proposal and compares the result with what was shown.</summary>
    private PaymentCommitOutcome? Recheck(AppDbContext db, PaymentProposal proposal)
    {
        static PaymentCommitOutcome Conflict(string code, string reason) =>
            new(PaymentProposalState.Conflict, ReasonCode: code, Reason: reason);

        if (!_options.IsWriteEnabled)
            return Conflict(PaymentRegistrationErrorCodes.WriteDisabled, PaymentRegistrationCoordinator.WriteDisabledMessage);

        var now = _clock();
        if (now >= proposal.ExpiresAt)
            return PaymentCommitOutcome.Expired;

        var shown = proposal.Details;
        if (PaymentProposalBuilder.ComputeDigest(shown) != proposal.Digest)
            return Conflict(PaymentRegistrationErrorCodes.DigestMismatch, "The content of the proposal does not match its digest.");

        var (current, refusal) = PaymentProposalBuilder.Evaluate(
            db,
            new PaymentRequest(
                shown.PropertyId, shown.TenantId, shown.Year, shown.Month, shown.Amount, shown.PaidDate, shown.NewNotes, shown.AllowExcess),
            now);
        if (current == null)
            return Conflict(refusal!.Value.Code, refusal.Value.Message);
        if (current == shown)
            return null;

        var code =
            current.PropertyName != shown.PropertyName ? PaymentReasonCodes.PropertyChanged :
            current.TenantName != shown.TenantName ? PaymentReasonCodes.TenantChanged :
            current.ExistingPaymentId != shown.ExistingPaymentId || current.Existing != shown.Existing ? PaymentReasonCodes.PaymentChanged :
            current.ContractTerms != shown.ContractTerms ? PaymentReasonCodes.ContractChanged :
            current.ExpectedRentAmount != shown.ExpectedRentAmount || current.ExpectedExpenseAmount != shown.ExpectedExpenseAmount
                ? PaymentReasonCodes.ExpectedAmountChanged :
            current.IsMissingInvoices != shown.IsMissingInvoices || current.CalculatedExpenseAmount != shown.CalculatedExpenseAmount
                ? PaymentReasonCodes.InvoicesChanged :
            PaymentReasonCodes.CreditChanged;
        return Conflict(code, "The data changed after the proposal, so nothing was registered. Create a new proposal.");
    }

    /// <summary>Finds out with another connection whether a commit that reported an error was applied.</summary>
    private PaymentCommitOutcome VerifyCommit(PaymentProposalDetails details)
    {
        try
        {
            using var db = _dbFactory();
            // Getting the write lock proves that the previous transaction is over.
            using var transaction = db.Database.BeginTransaction();

            var payments = db.MonthlyPayments.AsNoTracking();
            var stored = (details.ExistingPaymentId is int existingId
                    ? payments.Where(p => p.Id == existingId)
                    : payments.Where(p => p.TenantId == details.TenantId && p.Year == details.Year && p.Month == details.Month))
                .ToList();

            var after = PaymentValues.After(details);
            var saved = stored.FirstOrDefault(p => PaymentValues.From(p) == after);
            if (saved != null)
                return new PaymentCommitOutcome(PaymentProposalState.Registered, saved.Id);

            // Any other content may be a later change of the saved payment, so it does not prove anything.
            bool isUnchanged = details.Existing == null
                ? stored.Count == 0
                : stored.Any(p => PaymentValues.From(p) == details.Existing);
            if (isUnchanged)
                return NotSaved("The database did not complete the save, so nothing was registered.");
        }
        catch (Exception)
        {
            // The state of the database is unknown; reported below.
        }

        return new PaymentCommitOutcome(
            PaymentProposalState.Uncertain,
            ReasonCode: PaymentReasonCodes.Unverified,
            Reason: "It could not be verified whether the payment was saved. Check the payments in the application before trying again.");
    }

    private static PaymentCommitOutcome NotSaved(string reason) =>
        new(PaymentProposalState.Failed, ReasonCode: PaymentReasonCodes.SaveFailed, Reason: reason);
}
