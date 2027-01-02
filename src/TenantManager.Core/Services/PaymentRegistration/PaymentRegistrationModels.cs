using System;
using System.Text.Json.Serialization;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>Why a request was refused. No proposal is created with any of them.</summary>
public static class PaymentRegistrationErrorCodes
{
    public const string WriteDisabled = "write_disabled";
    public const string WriteUnavailable = "write_unavailable";
    public const string ConfirmationRequired = "confirmation_required";
    public const string ConfirmationInProgress = "confirmation_in_progress";
    public const string ProposalNotFound = "proposal_not_found";
    public const string ProposalExpired = "proposal_expired";
    public const string DigestMismatch = "digest_mismatch";

    // Also the reason of a conflict when the data changed after the proposal.
    public const string InvalidYear = "invalid_year";
    public const string InvalidMonth = "invalid_month";
    public const string InvalidAmount = "invalid_amount";
    public const string InvalidDate = "invalid_date";
    public const string FutureDate = "future_date";
    public const string PropertyNotFound = "property_not_found";
    public const string PropertyInactive = "property_inactive";
    public const string TenantNotFound = "tenant_not_found";
    public const string NoContract = "no_contract";
    public const string AmbiguousPayment = "ambiguous_payment";
    public const string PaymentInAnotherProperty = "payment_in_another_property";
    public const string AlreadyPaid = "already_paid";
    public const string Waived = "waived";
    public const string UnsupportedStatus = "unsupported_status";
    public const string ExpenseReviewRequired = "expense_review_required";
    public const string ExceedsPending = "exceeds_pending";
}

/// <summary>Why a proposal ended without being registered, besides the codes of <see cref="PaymentRegistrationErrorCodes"/>.</summary>
public static class PaymentReasonCodes
{
    public const string RejectedByUser = "rejected_by_user";
    public const string PropertyChanged = "property_changed";
    public const string TenantChanged = "tenant_changed";
    public const string PaymentChanged = "payment_changed";
    public const string ContractChanged = "contract_changed";
    public const string ExpectedAmountChanged = "expected_amount_changed";
    public const string InvoicesChanged = "invoices_changed";
    public const string CreditChanged = "credit_changed";
    public const string AuditUnavailable = "audit_unavailable";
    public const string SaveFailed = "save_failed";
    public const string Unverified = "unverified";
}

[JsonConverter(typeof(JsonStringEnumConverter<PaymentProposalState>))]
public enum PaymentProposalState
{
    [JsonStringEnumMemberName("proposed")] Proposed,
    [JsonStringEnumMemberName("awaiting_confirmation")] AwaitingConfirmation,
    [JsonStringEnumMemberName("registered")] Registered,
    [JsonStringEnumMemberName("rejected")] Rejected,
    [JsonStringEnumMemberName("expired")] Expired,
    [JsonStringEnumMemberName("conflict")] Conflict,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("uncertain")] Uncertain
}

/// <summary>Status of the month. Pending also means that there is no stored payment.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PaymentMonthStatus>))]
public enum PaymentMonthStatus
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("partial")] Partial,
    [JsonStringEnumMemberName("paid")] Paid
}

/// <summary>A payment described by the client. The amount is always in EUR; the expected amounts are never accepted.</summary>
/// <param name="AllowExcess">Accepts an amount greater than what is pending for the month.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PaymentRequest(
    int PropertyId,
    int TenantId,
    int Year,
    int Month,
    decimal Amount,
    DateOnly PaidDate,
    string? Notes = null,
    bool AllowExcess = false);

/// <summary>Everything that the user confirms. All of it is part of the digest.</summary>
/// <param name="ExistingPaymentId">Stored payment that will be completed, or null if a new one will be created.</param>
/// <param name="CreditAppliedAmount">Credit from previous months that reduces what is pending.</param>
/// <param name="PendingBefore">Expected minus credit minus paid before. Debt from other months is not included.</param>
/// <param name="ExcessAmount">Part of the amount above <paramref name="PendingBefore"/>.</param>
public sealed record PaymentProposalDetails(
    int PropertyId,
    string PropertyName,
    int TenantId,
    string TenantName,
    int Year,
    int Month,
    int? ExistingPaymentId,
    decimal ExpectedRentAmount,
    decimal ExpectedExpenseAmount,
    decimal CreditAppliedAmount,
    decimal PaidBefore,
    decimal Amount,
    decimal PaidAfter,
    decimal PendingBefore,
    decimal PendingAfter,
    decimal ExcessAmount,
    bool AllowExcess,
    PaymentMonthStatus StatusBefore,
    PaymentMonthStatus StatusAfter,
    DateOnly? PaidDateBefore,
    DateOnly PaidDate,
    string? NotesBefore,
    string? NewNotes,
    string? NotesAfter)
{
    public decimal ExpectedAmount => ExpectedRentAmount + ExpectedExpenseAmount;

    /// <summary>
    /// The expenses are zero only because the month has no chargeable invoice yet, so it may become paid without them.
    /// </summary>
    public bool IsMissingInvoices { get; init; }

    /// <summary>
    /// Expenses calculated now for a partial payment, which keeps its stored ones. Null for any other payment, or if they
    /// cannot be calculated because the contract covers only part of the previous month.
    /// </summary>
    public decimal? CalculatedExpenseAmount { get; init; }

    /// <summary>The expenses calculated now are not the ones that the payment keeps.</summary>
    public bool HasExpenseDifference => CalculatedExpenseAmount is { } calculated && calculated != ExpectedExpenseAmount;

    // Exact content of the stored payment, and terms of the contracts that cover the month.
    internal PaymentValues? Existing { get; init; }
    internal string ContractTerms { get; init; } = string.Empty;
}

public sealed record PaymentProposal(
    string Id,
    string Digest,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    PaymentProposalDetails Details);

/// <param name="IsSaving">The user has accepted and the save is running; it can no longer be rejected.</param>
/// <param name="PaymentId">Identifier of the saved payment; only when the state is registered.</param>
public sealed record PaymentProposalStatus(
    PaymentProposal Proposal,
    PaymentProposalState State,
    bool IsSaving,
    int? PaymentId = null,
    string? ReasonCode = null,
    string? Reason = null,
    string? Warning = null);

/// <summary>
/// Ok means that the request was understood, not that the payment was registered: read Status.State for that.
/// </summary>
public sealed record PaymentRegistrationResult(
    bool Ok,
    string? ErrorCode,
    string? ErrorMessage,
    PaymentProposalStatus? Status)
{
    internal static PaymentRegistrationResult Success(PaymentProposalStatus status) => new(true, null, null, status);

    internal static PaymentRegistrationResult Failure(
        string errorCode, string errorMessage, PaymentProposalStatus? status = null) =>
        new(false, errorCode, errorMessage, status);
}

/// <summary>Every stored field of a payment except its identifier, to compare contents.</summary>
internal sealed record PaymentValues(
    int PropertyId,
    int TenantId,
    int Year,
    int Month,
    decimal ExpectedRentAmount,
    decimal ExpectedExpenseAmount,
    decimal PaidAmount,
    PaymentStatus Status,
    DateTime? PaidDate,
    string? Notes)
{
    public static PaymentValues From(MonthlyPayment payment) => new(
        payment.PropertyId, payment.TenantId, payment.Year, payment.Month, payment.ExpectedRentAmount,
        payment.ExpectedExpenseAmount, payment.PaidAmount, payment.Status, payment.PaidDate, payment.Notes);

    /// <summary>The payment as the proposal leaves it, with the date in the same form as the payment form.</summary>
    public static PaymentValues After(PaymentProposalDetails details) => new(
        details.PropertyId, details.TenantId, details.Year, details.Month, details.ExpectedRentAmount,
        details.ExpectedExpenseAmount, details.PaidAfter,
        details.StatusAfter == PaymentMonthStatus.Paid ? PaymentStatus.Paid : PaymentStatus.Partial,
        details.PaidDate.ToDateTime(TimeOnly.MinValue), details.NotesAfter);

    public void ApplyTo(MonthlyPayment payment)
    {
        payment.PropertyId = PropertyId;
        payment.TenantId = TenantId;
        payment.Year = Year;
        payment.Month = Month;
        payment.ExpectedRentAmount = ExpectedRentAmount;
        payment.ExpectedExpenseAmount = ExpectedExpenseAmount;
        payment.PaidAmount = PaidAmount;
        payment.Status = Status;
        payment.PaidDate = PaidDate;
        payment.Notes = Notes;
    }
}
