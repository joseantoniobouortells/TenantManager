using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using TenantManager.Core.Services.BankImport;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>Error codes returned to the MCP client (section 9 of the specification).</summary>
public static class ExpenseRegistrationErrorCodes
{
    public const string WriteDisabled = "write_disabled";
    public const string WriteUnavailable = "write_unavailable";
    public const string ConfirmationRequired = "confirmation_required";
    public const string ConfirmationInProgress = "confirmation_in_progress";
    public const string ProposalNotFound = "proposal_not_found";
    public const string ProposalExpired = "proposal_expired";
    public const string DigestMismatch = "digest_mismatch";
    public const string InvalidRows = "invalid_rows";
    public const string DuplicateNotAccepted = "duplicate_not_accepted";
}

/// <summary>Why a row was refused, or why a proposal or a row ended without being registered.</summary>
public static class ExpenseReasonCodes
{
    public const string UnknownFingerprint = "unknown_fingerprint";
    public const string RepeatedFingerprint = "repeated_fingerprint";
    public const string Income = "income";
    public const string InternalTransfer = "internal_transfer";
    public const string Refund = "refund";
    public const string OtherCurrency = "other_currency";
    public const string InvalidAmount = "invalid_amount";
    public const string MissingCategory = "missing_category";
    public const string CategoryNotFound = "category_not_found";
    public const string MissingPeriod = "missing_period";
    public const string InvalidYear = "invalid_year";
    public const string InvalidMonth = "invalid_month";
    public const string InvalidConcept = "invalid_concept";

    public const string RejectedByUser = "rejected_by_user";
    public const string PropertyChanged = "property_changed";
    public const string CategoryChanged = "category_changed";
    public const string NewDuplicate = "new_duplicate";
    public const string AuditUnavailable = "audit_unavailable";
    public const string SaveFailed = "save_failed";
    public const string NotSaved = "not_saved";
    public const string Unverified = "unverified";
}

[JsonConverter(typeof(JsonStringEnumConverter<ExpenseProposalSource>))]
public enum ExpenseProposalSource
{
    [JsonStringEnumMemberName("statement")] Statement,
    [JsonStringEnumMemberName("single")] Single
}

[JsonConverter(typeof(JsonStringEnumConverter<ExpenseProposalState>))]
public enum ExpenseProposalState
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

[JsonConverter(typeof(JsonStringEnumConverter<ExpenseRowOutcomeKind>))]
public enum ExpenseRowOutcomeKind
{
    [JsonStringEnumMemberName("created")] Created,
    [JsonStringEnumMemberName("skipped")] Skipped,
    [JsonStringEnumMemberName("conflict")] Conflict,
    [JsonStringEnumMemberName("error")] Error
}

/// <summary>
/// A statement row chosen by the client. It has no amount on purpose: the amount is always read from the file,
/// and JSON with an unknown property such as "amount" is refused when deserialized.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StatementExpenseSelection(
    string RowFingerprint,
    int? CategoryId,
    int? Year,
    int? Month,
    string? Concept = null,
    bool AcceptDuplicate = false);

public sealed record StatementExpenseRequest(
    int PropertyId,
    string FileName,
    byte[] Content,
    IReadOnlyList<StatementExpenseSelection> Rows,
    string? SheetName = null,
    int? HeaderRowIndex = null,
    BankColumnMapping? MappingOverride = null);

/// <summary>A single expense described by the client. The amount is always in EUR.</summary>
public sealed record SingleExpenseRequest(
    int PropertyId,
    int? CategoryId,
    int? Year,
    int? Month,
    string Concept,
    decimal Amount,
    string? Notes = null,
    bool AcceptDuplicate = false);

/// <param name="RowNumber">1-based position in the request.</param>
public sealed record ExpenseProposalRow(
    int RowNumber,
    int CategoryId,
    string CategoryName,
    int Year,
    int Month,
    string Concept,
    decimal Amount,
    string? Notes,
    bool AcceptDuplicate,
    string? RowFingerprint,
    int? SourceRowIndex,
    IReadOnlyList<BankDuplicateMatch> Duplicates,
    IReadOnlyList<string> Warnings)
{
    // Text compared with other expenses: the final concept plus, for statement rows, the original bank text.
    internal string MatchText { get; init; } = string.Empty;
}

public sealed record ExpenseProposal(
    string Id,
    string Digest,
    int PropertyId,
    string PropertyName,
    ExpenseProposalSource Source,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<ExpenseProposalRow> Rows)
{
    public decimal Total => Rows.Sum(r => r.Amount);
}

public sealed record ExpenseRowOutcome(
    int RowNumber,
    ExpenseRowOutcomeKind Outcome,
    int? ExpenseInvoiceId = null,
    string? ReasonCode = null,
    string? Reason = null);

/// <param name="IsSaving">The user has accepted and the save is running; it can no longer be rejected.</param>
/// <param name="Rows">Per-row outcomes. Empty until the proposal reaches a final state.</param>
public sealed record ExpenseProposalStatus(
    ExpenseProposal Proposal,
    ExpenseProposalState State,
    bool IsSaving,
    IReadOnlyList<ExpenseRowOutcome> Rows,
    string? ReasonCode = null,
    string? Reason = null,
    string? Warning = null);

/// <param name="RowNumber">1-based position in the request.</param>
public sealed record ExpenseRowIssue(
    int RowNumber,
    string? RowFingerprint,
    string Code,
    string Message);

/// <summary>
/// Ok means that the request was understood, not that expenses were registered: read Status.State for that.
/// </summary>
public sealed record ExpenseRegistrationResult(
    bool Ok,
    string? ErrorCode,
    string? ErrorMessage,
    ExpenseProposalStatus? Status,
    IReadOnlyList<ExpenseRowIssue> RowIssues)
{
    internal static ExpenseRegistrationResult Success(ExpenseProposalStatus status) =>
        new(true, null, null, status, Array.Empty<ExpenseRowIssue>());

    internal static ExpenseRegistrationResult Failure(
        string errorCode,
        string errorMessage,
        ExpenseProposalStatus? status = null,
        IReadOnlyList<ExpenseRowIssue>? rowIssues = null) =>
        new(false, errorCode, errorMessage, status, rowIssues ?? Array.Empty<ExpenseRowIssue>());
}
