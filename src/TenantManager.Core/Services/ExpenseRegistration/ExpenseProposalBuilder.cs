using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.BankImport;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>Validated content of a proposal, before it receives an identifier and an expiry time.</summary>
internal sealed record ExpenseProposalDraft(
    int PropertyId,
    string PropertyName,
    ExpenseProposalSource Source,
    IReadOnlyList<ExpenseProposalRow> Rows,
    string Digest);

/// <summary>Validates requests and grades duplicates. Only reads the database.</summary>
internal sealed class ExpenseProposalBuilder
{
    private const int MaxConceptLength = 200;

    private readonly Func<AppDbContext> _dbFactory;
    private readonly string? _mappingsFilePath;

    public ExpenseProposalBuilder(Func<AppDbContext> dbFactory, string? mappingsFilePath)
    {
        _dbFactory = dbFactory;
        _mappingsFilePath = mappingsFilePath;
    }

    public (ExpenseProposalDraft? Draft, ExpenseRegistrationResult? Error) BuildStatement(StatementExpenseRequest request)
    {
        if (request.Rows == null || request.Rows.Count == 0)
            return Invalid("Select at least one statement row.");

        var (data, loadError) = LoadPropertyData(request.PropertyId);
        if (data == null)
            return (null, loadError);

        // Duplicates are graded below with the period and concept sent by the client, so the preview gets no expenses.
        var preview = BankImportPreviewService.Preview(
            request.FileName,
            request.Content,
            new BankImportPreviewOptions
            {
                PropertyId = request.PropertyId,
                SheetName = request.SheetName,
                HeaderRowIndexOverride = request.HeaderRowIndex,
                MappingOverride = request.MappingOverride,
                RelevanceFilter = "All"
            },
            data.Property.Name,
            data.Categories,
            Array.Empty<ExpenseInvoice>(),
            BankColumnMappingStore.LoadAll(_mappingsFilePath));

        if (!preview.Ok)
            return Invalid(preview.ErrorMessage ?? "The statement could not be read.");

        var fileRows = new Dictionary<string, BankPreviewRow>(StringComparer.Ordinal);
        foreach (var fileRow in preview.Rows)
        {
            if (!fileRows.TryAdd(fileRow.RowFingerprint, fileRow))
                return Invalid("Two rows of the file have the same fingerprint, so the selection is ambiguous.");
        }

        var issues = new List<ExpenseRowIssue>();
        var selected = new List<(BankPreviewRow FileRow, ExpenseProposalRow Row)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < request.Rows.Count; i++)
        {
            var selection = request.Rows[i];
            int rowNumber = i + 1;
            var fingerprint = selection?.RowFingerprint;

            if (selection == null || fingerprint == null || !fileRows.TryGetValue(fingerprint, out var fileRow))
            {
                issues.Add(new(rowNumber, fingerprint, ExpenseReasonCodes.UnknownFingerprint, "The file has no row with this fingerprint."));
                continue;
            }

            if (!seen.Add(fingerprint))
            {
                issues.Add(new(rowNumber, fingerprint, ExpenseReasonCodes.RepeatedFingerprint, "The row is selected more than once."));
                continue;
            }

            var refusal = CheckStatementRow(fileRow);
            if (refusal != null)
            {
                issues.Add(new(rowNumber, fingerprint, refusal.Value.Code, refusal.Value.Message));
                continue;
            }

            // The check has refused real amounts with more decimals, so this only removes the noise of a stored double.
            var amount = decimal.Round(fileRow.AbsoluteAmount!.Value, 2);
            fileRow = fileRow with { AbsoluteAmount = amount };

            var concept = string.IsNullOrWhiteSpace(selection.Concept) ? fileRow.ProposedConcept : selection.Concept;
            var row = ValidateRow(
                data, rowNumber, selection.CategoryId, selection.Year, selection.Month, concept,
                amount, notes: null, selection.AcceptDuplicate, fileRow, issues);
            if (row != null)
                selected.Add((fileRow, row));
        }

        for (int i = 0; i < selected.Count; i++)
        {
            var others = selected.Where((_, j) => j != i).ToList();
            var (fileRow, row) = selected[i];
            selected[i] = (fileRow, row with { Duplicates = row.Duplicates.Concat(GradeInsideProposal(fileRow, row, others)).ToArray() });
        }

        return Finish(data, ExpenseProposalSource.Statement, selected.Select(s => s.Row), issues);
    }

    public (ExpenseProposalDraft? Draft, ExpenseRegistrationResult? Error) BuildSingle(SingleExpenseRequest request)
    {
        var (data, loadError) = LoadPropertyData(request.PropertyId);
        if (data == null)
            return (null, loadError);

        var issues = new List<ExpenseRowIssue>();
        var row = ValidateRow(
            data, 1, request.CategoryId, request.Year, request.Month, request.Concept,
            request.Amount, request.Notes, request.AcceptDuplicate, fileRow: null, issues);

        return Finish(data, ExpenseProposalSource.Single, row == null ? Array.Empty<ExpenseProposalRow>() : new[] { row }, issues);
    }

    public static string ComputeDigest(
        int propertyId,
        string propertyName,
        ExpenseProposalSource source,
        IReadOnlyList<ExpenseProposalRow> rows)
    {
        // JSON keeps the limits between fields, so different contents never produce the same text.
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            propertyId,
            propertyName,
            source,
            rows = rows.Select(r => new
            {
                r.RowNumber,
                r.CategoryId,
                r.CategoryName,
                r.Year,
                r.Month,
                r.Concept,
                Amount = r.Amount.ToString("0.00", CultureInfo.InvariantCulture),
                r.Notes,
                r.AcceptDuplicate,
                r.RowFingerprint,
                r.SourceRowIndex,
                r.MatchText
            })
        });
        return Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
    }

    public static IReadOnlyList<BankDuplicateMatch> GradeAgainstDatabase(
        int propertyId,
        ExpenseProposalRow row,
        IReadOnlyList<ExpenseInvoice> existingExpenses) =>
        BankImportPreviewService.GradeAgainstExistingExpenses(
            propertyId, row.Amount, row.Year, row.Month,
            BankImportPreviewService.ExtractMeaningfulTokens(row.MatchText), existingExpenses);

    /// <summary>Expenses of the property with only the fields that duplicate grading needs, without attached files.</summary>
    public static List<ExpenseInvoice> LoadExpenses(AppDbContext db, int propertyId) =>
        db.ExpenseInvoices
            .AsNoTracking()
            .Where(e => e.PropertyId == propertyId)
            .Select(e => new ExpenseInvoice
            {
                Id = e.Id,
                PropertyId = e.PropertyId,
                Concept = e.Concept,
                Notes = e.Notes,
                Year = e.Year,
                Month = e.Month,
                Amount = e.Amount
            })
            .ToList();

    private sealed record PropertyData(
        Property Property,
        IReadOnlyList<ExpenseCategory> Categories,
        IReadOnlyList<ExpenseInvoice> Expenses);

    private (PropertyData? Data, ExpenseRegistrationResult? Error) LoadPropertyData(int propertyId)
    {
        try
        {
            using var db = _dbFactory();
            var property = db.Properties.AsNoTracking().FirstOrDefault(p => p.Id == propertyId);
            if (property == null)
                return (null, Invalid($"Property with id={propertyId} was not found.").Error);
            if (!property.IsActive)
                return (null, Invalid($"Property with id={propertyId} is not active.").Error);

            return (new PropertyData(
                property,
                db.ExpenseCategories.AsNoTracking().OrderBy(c => c.Id).ToList(),
                LoadExpenses(db, propertyId)), null);
        }
        catch (Exception)
        {
            return (null, ExpenseRegistrationResult.Failure(
                ExpenseRegistrationErrorCodes.WriteUnavailable, "The database could not be read."));
        }
    }

    private static (string Code, string Message)? CheckStatementRow(BankPreviewRow row)
    {
        // The preview leaves a row without date as ambiguous before looking at its text, so the text is checked here.
        var classification = row.Classification == BankMovementClassification.Ambiguous
            ? BankImportPreviewService.ClassifyByKeywords($"{row.RawConcept} {row.RawMovement} {row.RawNotes}") ?? row.Classification
            : row.Classification;

        if (classification == BankMovementClassification.InternalTransfer)
            return (ExpenseReasonCodes.InternalTransfer, "Internal transfers cannot be registered as expenses.");
        if (classification == BankMovementClassification.RefundOrReversal)
            return (ExpenseReasonCodes.Refund, "Refunds and reversals cannot be registered as expenses.");
        if (row.SignedAmount > 0m)
            return (ExpenseReasonCodes.Income, "Income cannot be registered as an expense.");
        if (row.IsNonEur)
            return (ExpenseReasonCodes.OtherCurrency, $"The movement is in {row.Currency}; only EUR can be registered.");
        if (row.SignedAmount is null or 0m)
            return (ExpenseReasonCodes.InvalidAmount, "The file has no valid amount other than zero for this row.");
        if (classification is not (BankMovementClassification.CandidateExpense or BankMovementClassification.Ambiguous))
            return (ExpenseReasonCodes.Income, "Only charges can be registered as expenses.");

        return StatementAmountReader.Check(row);
    }

    private static ExpenseProposalRow? ValidateRow(
        PropertyData data,
        int rowNumber,
        int? categoryId,
        int? year,
        int? month,
        string? concept,
        decimal amount,
        string? notes,
        bool acceptDuplicate,
        BankPreviewRow? fileRow,
        List<ExpenseRowIssue> issues)
    {
        int issuesBefore = issues.Count;
        void Refuse(string code, string message) => issues.Add(new(rowNumber, fileRow?.RowFingerprint, code, message));

        var category = data.Categories.FirstOrDefault(c => c.Id == categoryId);
        if (categoryId == null)
            Refuse(ExpenseReasonCodes.MissingCategory, "categoryId is required.");
        else if (category == null)
            Refuse(ExpenseReasonCodes.CategoryNotFound, $"Category with id={categoryId} was not found.");

        if (year == null || month == null)
        {
            Refuse(ExpenseReasonCodes.MissingPeriod, "year and month are required.");
        }
        else
        {
            if (year is < 2000 or > 2100)
                Refuse(ExpenseReasonCodes.InvalidYear, "year must be between 2000 and 2100.");
            if (month is < 1 or > 12)
                Refuse(ExpenseReasonCodes.InvalidMonth, "month must be between 1 and 12.");
        }

        var trimmedConcept = concept?.Trim() ?? string.Empty;
        if (trimmedConcept.Length is 0 or > MaxConceptLength)
            Refuse(ExpenseReasonCodes.InvalidConcept, $"concept must have between 1 and {MaxConceptLength} characters.");

        if (amount <= 0m || decimal.Round(amount, 2) != amount)
            Refuse(ExpenseReasonCodes.InvalidAmount, "The amount must be greater than zero and have at most two decimals.");

        if (issues.Count > issuesBefore)
            return null;

        var trimmedNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        var row = new ExpenseProposalRow(
            rowNumber,
            category!.Id,
            category.Name,
            year!.Value,
            month!.Value,
            trimmedConcept,
            decimal.Round(amount, 2),
            trimmedNotes,
            acceptDuplicate,
            fileRow?.RowFingerprint,
            fileRow?.SourceRowIndex,
            Array.Empty<BankDuplicateMatch>(),
            fileRow?.PotentialReversalPairs.Select(p => p.Reason).ToArray() ?? Array.Empty<string>())
        {
            MatchText = fileRow == null
                ? $"{trimmedConcept} {trimmedNotes}"
                : $"{trimmedConcept} {fileRow.ProposedConcept} {fileRow.RawNotes}"
        };
        return row with { Duplicates = GradeAgainstDatabase(data.Property.Id, row, data.Expenses) };
    }

    private static IEnumerable<BankDuplicateMatch> GradeInsideProposal(
        BankPreviewRow fileRow,
        ExpenseProposalRow row,
        IEnumerable<(BankPreviewRow FileRow, ExpenseProposalRow Row)> others)
    {
        var tokens = BankImportPreviewService.ExtractMeaningfulTokens(row.MatchText);
        foreach (var (otherFileRow, other) in others)
        {
            if (Math.Abs(row.Amount - other.Amount) > 0.01m)
                continue;

            bool sameDate = !string.IsNullOrEmpty(fileRow.OperationDate) && fileRow.OperationDate == otherFileRow.OperationDate;
            bool conceptOverlap = BankImportPreviewService.HasTokenOverlap(
                tokens, BankImportPreviewService.ExtractMeaningfulTokens(other.MatchText));
            if (!sameDate && !conceptOverlap)
                continue;

            yield return BankImportPreviewService.GradeWithinFile(sameDate, conceptOverlap, otherFileRow with
            {
                ProposedOperationalYear = other.Year,
                ProposedOperationalMonth = other.Month,
                ProposedConcept = other.Concept
            });
        }
    }

    private static (ExpenseProposalDraft? Draft, ExpenseRegistrationResult? Error) Finish(
        PropertyData data,
        ExpenseProposalSource source,
        IEnumerable<ExpenseProposalRow> validRows,
        List<ExpenseRowIssue> issues)
    {
        var rows = validRows.ToList().AsReadOnly();
        bool hasInvalidRows = issues.Count > 0;

        foreach (var row in rows.Where(r => !r.AcceptDuplicate))
        {
            var probable = row.Duplicates.Where(d => d.MatchStrength != BankDuplicateMatchStrength.WeakAmountOnly).ToList();
            if (probable.Count > 0)
            {
                issues.Add(new(
                    row.RowNumber,
                    row.RowFingerprint,
                    ExpenseRegistrationErrorCodes.DuplicateNotAccepted,
                    "Probable duplicate; set acceptDuplicate=true only if the user confirms it. " + string.Join(" ", probable.Select(d => d.Reason))));
            }
        }

        if (hasInvalidRows)
        {
            return (null, ExpenseRegistrationResult.Failure(
                ExpenseRegistrationErrorCodes.InvalidRows, "Some rows cannot be registered. No proposal was created.", rowIssues: issues));
        }

        if (issues.Count > 0)
        {
            return (null, ExpenseRegistrationResult.Failure(
                ExpenseRegistrationErrorCodes.DuplicateNotAccepted, "Some rows are probable duplicates. No proposal was created.", rowIssues: issues));
        }

        var digest = ComputeDigest(data.Property.Id, data.Property.Name, source, rows);
        return (new ExpenseProposalDraft(data.Property.Id, data.Property.Name, source, rows, digest), null);
    }

    private static (ExpenseProposalDraft? Draft, ExpenseRegistrationResult? Error) Invalid(string message) =>
        (null, ExpenseRegistrationResult.Failure(ExpenseRegistrationErrorCodes.InvalidRows, message));
}
