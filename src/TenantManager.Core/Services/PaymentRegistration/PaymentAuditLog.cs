using System;
using System.IO;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>
/// Appends the audit record of each payment registration to its own JSON Lines file, readable only by its owner.
/// It never receives names, amounts, notes or exception texts.
/// </summary>
public sealed class PaymentAuditLog
{
    public const string FileName = "payment-registration-audit.jsonl";

    private readonly string _path;

    public PaymentAuditLog(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("An audit file path is required.", nameof(path));
        _path = Path.GetFullPath(path.Trim());
    }

    /// <summary>In the same folder as the audit of expenses, also when its path comes from the environment variable.</summary>
    public static string GetDefaultFilePath() =>
        Path.Combine(Path.GetDirectoryName(ExpenseAuditLog.GetDefaultFilePath())!, FileName);

    internal void WriteStarted(DateTimeOffset now, PaymentProposal proposal) => ExpenseAuditLog.Append(_path, new
    {
        timeUtc = now.UtcDateTime,
        entry = "started",
        propertyId = proposal.Details.PropertyId,
        existingPaymentId = proposal.Details.ExistingPaymentId,
        digest = proposal.Digest
    });

    internal void WriteFinished(DateTimeOffset now, PaymentProposal proposal, PaymentCommitOutcome outcome) =>
        ExpenseAuditLog.Append(_path, new
        {
            timeUtc = now.UtcDateTime,
            entry = "finished",
            outcome = outcome.State,
            reasonCode = outcome.ReasonCode,
            propertyId = proposal.Details.PropertyId,
            existingPaymentId = proposal.Details.ExistingPaymentId,
            paymentId = outcome.PaymentId,
            digest = proposal.Digest
        });
}
