using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TenantManager.Core.Services.BankImport;

public enum BankColumnRole
{
    Unknown = 0,
    OperationDate = 1,
    ValueDate = 2,
    Concept = 3,
    Movement = 4,
    Notes = 5,
    Amount = 6,
    Debit = 7,
    Credit = 8,
    Currency = 9,
    Balance = 10,
    Account = 11
}

public enum BankMovementClassification
{
    CandidateExpense = 0,
    IncomeOrCredit = 1,
    InternalTransfer = 2,
    RefundOrReversal = 3,
    Ambiguous = 4
}

public enum BankDuplicateKind
{
    ExistingDatabaseExpense = 0,
    WithinFileDuplicate = 1
}

public enum BankDuplicateMatchStrength
{
    Strong = 0,
    Moderate = 1,
    WeakAmountOnly = 2
}

public enum BankPropertyRelevance
{
    LikelyPropertyExpense = 0,
    UncertainRequiresReview = 1,
    NotAnExpense = 2
}

public sealed record BankSheetRow(
    int SourceRowIndex,
    IReadOnlyList<string> Cells);

public sealed record BankSheetGrid(
    string SheetName,
    IReadOnlyList<BankSheetRow> Rows)
{
    /// <summary>The sheet has more rows with content than the ones read.</summary>
    public bool IsTruncated { get; init; }
}

public sealed record BankWorkbookData(
    string SourceFileName,
    string Format,
    IReadOnlyList<BankSheetGrid> Sheets);

public sealed record BankDetectedColumn(
    int ColumnIndex,
    string RawHeader,
    string NormalizedHeader,
    int DuplicateOccurrence,
    BankColumnRole SuggestedRole,
    bool IsAmbiguous,
    string? AmbiguityReason = null);

public sealed class BankColumnMapping
{
    public int? OperationDateColumnIndex { get; set; }
    public int? ValueDateColumnIndex { get; set; }
    public int? ConceptColumnIndex { get; set; }
    public int? MovementColumnIndex { get; set; }
    public int? NotesColumnIndex { get; set; }
    public int? AmountColumnIndex { get; set; }
    public int? DebitColumnIndex { get; set; }
    public int? CreditColumnIndex { get; set; }
    public int? CurrencyColumnIndex { get; set; }
    public int? BalanceColumnIndex { get; set; }
    public int? AccountColumnIndex { get; set; }

    /// <summary>
    /// When true (default for single signed Amount column), negative numbers represent expenses/outflows.
    /// Ignored when separate Debit/Credit columns are used.
    /// </summary>
    public bool DebitIsNegative { get; set; } = true;
}

/// <summary>
/// Persisted confirmed column mapping profile stored in local TenantManager config (separate from SQLite).
/// Strictly contains structural column headers and index mappings — never account numbers, balances, or movements.
/// </summary>
public sealed class SavedBankColumnMapping
{
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public string HeaderSignature { get; set; } = string.Empty;
    public List<string> NormalizedHeaders { get; set; } = new();
    public BankColumnMapping Mapping { get; set; } = new();
    public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record RowOperationalPeriodOverride(
    int SourceRowIndex,
    int Year,
    int Month);

public sealed class BankImportPreviewOptions
{
    public int PropertyId { get; set; }
    public string? SheetName { get; set; }
    public int? HeaderRowIndexOverride { get; set; }
    public BankColumnMapping? MappingOverride { get; set; }
    public int? TargetOperationalYear { get; set; }
    public int? TargetOperationalMonth { get; set; }
    public IReadOnlyList<RowOperationalPeriodOverride>? RowPeriodOverrides { get; set; }
    public int? DefaultCategoryId { get; set; }

    /// <summary>
    /// Optional explicit view filter: "All" (default, never filters silently), "LikelyPropertyExpense",
    /// "UncertainRequiresReview", or "CandidateExpensesOnly".
    /// </summary>
    public string? RelevanceFilter { get; set; }
}

public sealed record BankDuplicateMatch(
    BankDuplicateKind Kind,
    BankDuplicateMatchStrength MatchStrength,
    int? ExistingExpenseId,
    int? OtherSourceRowIndex,
    decimal MatchedAmount,
    int? MatchedYear,
    int? MatchedMonth,
    string MatchedConcept,
    bool ConceptOverlap,
    string Reason);

public sealed record BankReversalPairMatch(
    int PairedSourceRowIndex,
    decimal PairedSignedAmount,
    string? PairedOperationDate,
    string PairedConcept,
    int? DaysApart,
    string Reason);

public sealed record BankPreviewRow(
    string SourceSheet,
    int SourceRowIndex,
    string RowFingerprint,
    string RawOperationDate,
    string RawValueDate,
    string? OperationDate,
    string? ValueDate,
    int? ProposedOperationalYear,
    int? ProposedOperationalMonth,
    bool IsOperationalPeriodOverridden,
    string RawConcept,
    string RawMovement,
    string RawNotes,
    string ProposedConcept,
    decimal? SignedAmount,
    decimal? AbsoluteAmount,
    string Currency,
    bool IsNonEur,
    BankMovementClassification Classification,
    BankPropertyRelevance PropertyRelevance,
    string PropertyRelevanceReason,
    int? SuggestedCategoryId,
    string? SuggestedCategoryName,
    bool? IsChargeableCategory,
    string? CategoryMatchReason,
    int PropertyId,
    string? AccountLabel,
    bool NeedsReview,
    IReadOnlyList<string> ReviewReasons,
    IReadOnlyList<BankDuplicateMatch> ProbableDuplicates,
    IReadOnlyList<BankReversalPairMatch> PotentialReversalPairs,
    // Amount cell as written in the file, used to check its format. Not part of the preview output.
    [property: JsonIgnore] string RawAmount = "")
{
    /// <summary>All the cells of the row as written in the file, mapped or not. Not part of the preview output.</summary>
    internal IReadOnlyList<string> RawCells { get; init; } = Array.Empty<string>();

    /// <summary>Result of <see cref="ChargeColumnSignRule"/>, also if keywords decide the classification. Not part of the preview output.</summary>
    internal ChargeSignRefusal? ChargeSignRefusal { get; init; }
}

public sealed record BankImportPreviewSummary(
    int TotalDataRows,
    int ReturnedRows,
    int CandidateExpenses,
    int LikelyPropertyExpenses,
    int UncertainRelevanceExpenses,
    int IncomeOrCredits,
    int InternalTransfers,
    int RefundsOrReversals,
    int AmbiguousRows,
    int NonEurRows,
    int RowsNeedingReview,
    int RowsWithProbableDuplicates,
    int RowsWithPotentialReversalPairs);

public sealed record BankImportPreviewResult(
    bool Ok,
    string? ErrorCode,
    string? ErrorMessage,
    int PropertyId,
    string? PropertyName,
    string SourceFileName,
    string Format,
    string? SelectedSheet,
    IReadOnlyList<string> AvailableSheets,
    int? HeaderRowIndex,
    string? HeaderSignature,
    string? StatementGeneratedDate,
    string? StatementGeneratedDateSource,
    string AppliedRelevanceFilter,
    IReadOnlyList<BankDetectedColumn> DetectedColumns,
    BankColumnMapping? AppliedMapping,
    string? MatchedSavedMappingId,
    string? MatchedSavedMappingName,
    bool MappingNeedsReview,
    IReadOnlyList<string> MappingReviewReasons,
    bool HasMultipleAccounts,
    IReadOnlyList<string> DetectedAccountLabels,
    string DatePolicyNotice,
    IReadOnlyList<string> EpistemicNotices,
    BankImportPreviewSummary? Summary,
    IReadOnlyList<BankPreviewRow> Rows)
{
    public static BankImportPreviewResult Failure(string errorCode, string errorMessage, int propertyId = 0, string sourceFileName = "") =>
        new(
            Ok: false,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage,
            PropertyId: propertyId,
            PropertyName: null,
            SourceFileName: sourceFileName,
            Format: string.Empty,
            SelectedSheet: null,
            AvailableSheets: Array.Empty<string>(),
            HeaderRowIndex: null,
            HeaderSignature: null,
            StatementGeneratedDate: null,
            StatementGeneratedDateSource: null,
            AppliedRelevanceFilter: "All",
            DetectedColumns: Array.Empty<BankDetectedColumn>(),
            AppliedMapping: null,
            MatchedSavedMappingId: null,
            MatchedSavedMappingName: null,
            MappingNeedsReview: false,
            MappingReviewReasons: Array.Empty<string>(),
            HasMultipleAccounts: false,
            DetectedAccountLabels: Array.Empty<string>(),
            DatePolicyNotice: string.Empty,
            EpistemicNotices: Array.Empty<string>(),
            Summary: null,
            Rows: Array.Empty<BankPreviewRow>());
}
