using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    private const string ChargeWords =
        "(?:cargos?|debes?|debitos?|adeudos?|gastos?|debits?|charges?|withdrawals?|outflows?)";
    private const string CreditWords =
        "(?:abonos?|haber(?:es)?|creditos?|credits?|deposits?|inflows?|ingresos?)";

    // Whole words of a header normalized by BankColumnMappingDetector.
    private static readonly Regex BalanceHeaderRegex = new(
        @"\b(?:saldos?|balances?|disponibles?)\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ChargeHeaderRegex = new(
        $@"\b{ChargeWords}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CreditHeaderRegex = new(
        $@"\b{CreditWords}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Both words side by side, as in "Cargo/Abono" or "Importe cargo / importe abono". "Abono de gastos" is only a credit.
    private const string BetweenWords = "(?: (?:y|e|o|u|and|or|eur|euros?|importe|amount))* ";
    private static readonly Regex ChargeAndCreditHeaderRegex = new(
        $@"\b(?:{ChargeWords}{BetweenWords}{CreditWords}|{CreditWords}{BetweenWords}{ChargeWords})\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A minus next to the charge, as in "Cargo (-) / Abono". Read, like the next one, before the punctuation is removed.
    private const string Dash = @"[\p{Pd}\u2212]";
    private static readonly Regex ChargeMinusRegex = new(
        $@"\b{ChargeWords}\s*[(\[]?\s*{Dash}(?!\s*\w)|(?<![\w)\]€][\s(\[]*){Dash}\s*[)\]]?\s*{ChargeWords}\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A plus, or a dash that does not separate two words as in "Cargo - Abono".
    private static readonly Regex HeaderSignRegex = new(
        $@"\+|(?<![\w)\]€]\s*){Dash}|{Dash}(?!\s*[\w(\[])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A debit or credit card is neither a charge nor a credit.
    private static readonly Regex CardHeaderRegex = new(
        @"\btarjetas? (?:de )?(?:debito|credito)s?(?: (?:[yo] )?(?:de )?(?:debito|credito)s?)*\b" +
        @"|\b(?:debit|credit)s?(?: (?:(?:and|or) )?(?:debit|credit)s?)* cards?\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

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

        var mappingProblem = CheckMapping(preview.AppliedMapping!, preview.DetectedColumns) ??
            CheckChargeSign(preview.AppliedMapping!, preview.DetectedColumns, preview.Rows);
        if (mappingProblem != null)
            return Invalid(mappingProblem);

        var mixedChargeColumns = FindMixedChargeColumns(
            preview.AppliedMapping!, preview.DetectedColumns, preview.Rows, preview.IsSheetTruncated);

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

            var refusal = CheckStatementRow(fileRow, preview.AppliedMapping!, mixedChargeColumns);
            if (refusal != null)
            {
                issues.Add(new(rowNumber, fingerprint, refusal.Value.Code, refusal.Value.Message));
                continue;
            }

            // The check has refused real amounts with more decimals, so this only removes the noise of a stored double.
            var amount = decimal.Round(fileRow.AbsoluteAmount!.Value, 2);
            fileRow = fileRow with { AbsoluteAmount = amount };

            var concept = string.IsNullOrWhiteSpace(selection.Concept) ? fileRow.ProposedConcept : selection.Concept;
            // With another concept, the bank text stays in the notes: duplicates of the same row are found through it.
            bool isConceptChanged = ExpenseText.SingleLine(concept) != ExpenseText.SingleLine(fileRow.ProposedConcept);
            var row = ValidateRow(
                data, rowNumber, selection.CategoryId, selection.Year, selection.Month, concept,
                amount, isConceptChanged ? ReadBankText(fileRow) : null, selection.AcceptDuplicate, fileRow, issues);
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

    /// <summary>
    /// A mapping sent or saved by the client may complete what the headers do not say, but not contradict them:
    /// income, balances or other currencies could become expenses in EUR. The automatic mapping always passes.
    /// </summary>
    private static string? CheckMapping(BankColumnMapping mapping, IReadOnlyList<BankDetectedColumn> columns)
    {
        var detected = BankColumnMappingDetector.BuildHeuristicMapping(columns, new List<string>());
        var amountRole = RoleOf(mapping.AmountColumnIndex);
        var debitRole = RoleOf(mapping.DebitColumnIndex);

        if (detected.CurrencyColumnIndex.HasValue && mapping.CurrencyColumnIndex != detected.CurrencyColumnIndex)
            return $"The column mapping must use the currency column of the file (index {detected.CurrencyColumnIndex}).";
        if (amountRole == BankColumnRole.Balance || debitRole == BankColumnRole.Balance)
            return "The column mapping uses the balance column as the amount.";
        if (amountRole == BankColumnRole.Credit || debitRole == BankColumnRole.Credit)
            return "The column mapping uses the credit column as the charge.";
        if (IsChargeAndCreditColumn(columns, mapping.CreditColumnIndex))
            return "The column mapping uses a column with charges and credits as the credit column; map it as the amount.";

        // A debit column ignores the sign, so income in a signed amount column would become a charge.
        if (debitRole == BankColumnRole.Amount)
            return "The column mapping uses the signed amount column as the debit column; map it as the amount.";
        if (mapping.DebitColumnIndex.HasValue && debitRole != BankColumnRole.Debit)
        {
            return $"The column mapped as debit (index {mapping.DebitColumnIndex}) is not recognised as a debit column by its header, " +
                "so it is not possible to know whether it contains income.";
        }

        // The sign only matters for an amount column. Without one, the detector deduces positive charges from separate
        // debit and credit columns, which says something about the debit column but not about any other.
        bool chargesArePositive = !detected.DebitIsNegative && amountRole == BankColumnRole.Debit;
        if (mapping.AmountColumnIndex.HasValue && mapping.DebitIsNegative == chargesArePositive)
        {
            return chargesArePositive
                ? "The column mapping reads the sign the wrong way: the charges of this column are positive."
                : "The column mapping reads the sign the wrong way: charges must be negative in the amount column.";
        }

        return null;

        BankColumnRole RoleOf(int? index)
        {
            var column = columns.FirstOrDefault(c => c.ColumnIndex == index);
            if (column == null)
                return BankColumnRole.Unknown;
            if (column.SuggestedRole != BankColumnRole.Unknown)
                return column.SuggestedRole;

            // The detector only knows complete headers, and the preview depends on its roles. "Saldo contable" is unknown
            // to it, but here it counts as the balance, and "Cargo/Abono" as a signed amount.
            var header = ReadHeaderWords(column);
            if (BalanceHeaderRegex.IsMatch(header))
                return BankColumnRole.Balance;
            if (IsChargeAndCreditColumn(columns, index))
                return BankColumnRole.Amount;
            return CreditHeaderRegex.IsMatch(header) ? BankColumnRole.Credit : BankColumnRole.Unknown;
        }
    }

    /// <summary>
    /// The header "Cargo/Abono" does not say which sign the charges have. They are taken as negative only if the file has
    /// a negative amount in that column, in any of its rows.
    /// </summary>
    private static string? CheckChargeSign(
        BankColumnMapping mapping, IReadOnlyList<BankDetectedColumn> columns, IReadOnlyList<BankPreviewRow> rows)
    {
        if (!IsChargeAndCreditColumn(columns, mapping.AmountColumnIndex))
            return null;

        return rows.Any(r => ReadSignedCell(r, mapping.AmountColumnIndex) < 0m)
            ? null
            : $"The column with charges and credits (index {mapping.AmountColumnIndex}) has no negative amount in the file, " +
              "so it is not possible to know which amounts are charges.";
    }

    /// <summary>
    /// Mapped charge columns with positive and negative amounts in the file, with the sign that most of their rows have:
    /// 1, -1, or 0 if there are as many of each. That sign holds the charges and the other one, the refunds. Columns with
    /// a single sign are not included: all their amounts are charges. A charge column can also be mapped as the amount.
    /// If the file has rows that were not read, every mapped charge column is included with null: its sign is unknown.
    /// </summary>
    private static Dictionary<int, int?> FindMixedChargeColumns(
        BankColumnMapping mapping, IReadOnlyList<BankDetectedColumn> columns, IReadOnlyList<BankPreviewRow> rows, bool isTruncated)
    {
        var majoritySigns = new Dictionary<int, int?>();
        foreach (var column in columns.Where(IsChargeColumn))
        {
            int index = column.ColumnIndex;
            if (index != mapping.DebitColumnIndex && index != mapping.AmountColumnIndex)
                continue;

            if (isTruncated)
            {
                majoritySigns[index] = null;
                continue;
            }

            int positives = rows.Count(r => ReadSignedCell(r, index) > 0m);
            int negatives = rows.Count(r => ReadSignedCell(r, index) < 0m);
            if (positives > 0 && negatives > 0)
                majoritySigns[index] = Math.Sign(positives - negatives);
        }
        return majoritySigns;
    }

    /// <summary>Refuses the amounts of a charge column with both signs that are not charges, or that could be refunds.</summary>
    private static (string Code, string Message)? CheckMixedChargeColumn(
        BankPreviewRow row, BankColumnMapping mapping, IReadOnlyDictionary<int, int?> mixedChargeColumns)
    {
        // The preview takes a charge from the debit cell and, only if it is empty, from the amount cell.
        var chargeColumn = string.IsNullOrWhiteSpace(row.RawCells.ElementAtOrDefault(mapping.DebitColumnIndex ?? -1))
            ? mapping.AmountColumnIndex
            : mapping.DebitColumnIndex;
        if (row.SignedAmount is null or 0m || !mixedChargeColumns.TryGetValue(chargeColumn ?? -1, out int? majoritySign))
            return null;

        int sign = Math.Sign(ReadSignedCell(row, chargeColumn) ?? 0m);
        if (sign == 0)
            return null;

        bool isMappedAsAmount = chargeColumn != mapping.DebitColumnIndex;
        // With positive charges in an amount column, its negative amounts are income whatever the majority is.
        bool isNegativeIncome = isMappedAsAmount && !mapping.DebitIsNegative && sign < 0;

        if (majoritySign is null or 0)
        {
            return (isNegativeIncome || (isMappedAsAmount && sign > 0) ? ExpenseReasonCodes.Income : ExpenseReasonCodes.Refund,
                majoritySign == null
                    ? $"The file has more than the {BankSpreadsheetReader.MaxRowsPerSheet} rows that can be read, so it is not possible " +
                      "to know which amounts of the charge column are charges and none can be registered from the file. Use a shorter " +
                      "statement, or propose_single_expense for the charges that the user confirms."
                    : "The charge column has as many positive as negative amounts, so it is not possible to know which ones are charges " +
                      "and none can be registered from the file. Use propose_single_expense for the charges that the user confirms.");
        }

        if (isNegativeIncome)
            return null;

        if (sign != majoritySign)
        {
            return (ExpenseReasonCodes.Refund,
                $"Most amounts of the charge column are {(majoritySign > 0 ? "positive" : "negative")}, so this " +
                $"{(sign > 0 ? "positive" : "negative")} amount is a refund and cannot be registered as an expense.");
        }

        if (isMappedAsAmount && mapping.DebitIsNegative && sign > 0)
        {
            return (ExpenseReasonCodes.Income,
                "Most amounts of the charge column are positive, but the column mapping says that charges are negative, " +
                "so no amount of this column can be registered with this mapping.");
        }

        return null;
    }

    /// <summary>
    /// The detector only knows complete headers. "Cargo (EUR)" or "Débito" are unknown to it, but here they hold charges.
    /// </summary>
    private static bool IsChargeColumn(BankDetectedColumn column)
    {
        if (column.SuggestedRole != BankColumnRole.Unknown)
            return column.SuggestedRole == BankColumnRole.Debit;

        var header = ReadHeaderWords(column);
        return ChargeHeaderRegex.IsMatch(header) && !CreditHeaderRegex.IsMatch(header) && !BalanceHeaderRegex.IsMatch(header);
    }

    /// <summary>Amount with the sign written in the cell, which the preview removes from a debit column. Null if unreadable.</summary>
    private static decimal? ReadSignedCell(BankPreviewRow row, int? index) =>
        index.HasValue && BankImportPreviewService.TryParseDecimal(
            row.RawCells.ElementAtOrDefault(index.Value) ?? string.Empty, out var value, out _)
            ? value
            : null;

    private static bool IsChargeAndCreditColumn(IReadOnlyList<BankDetectedColumn> columns, int? index)
    {
        var column = columns.FirstOrDefault(c => c.ColumnIndex == index);
        if (column == null || column.SuggestedRole != BankColumnRole.Unknown)
            return false;

        var header = ReadHeaderWords(column);
        return !BalanceHeaderRegex.IsMatch(header) && ChargeAndCreditHeaderRegex.IsMatch(header) &&
            !SignsContradictNegativeCharges(column.RawHeader);
    }

    /// <summary>
    /// "Cargo(+)/Abono(-)" and "Cargo/Abono(-)" say that the negative amounts are income. The only sign accepted is a minus
    /// next to the charge; with any other, the column still counts as a credit column.
    /// </summary>
    private static bool SignsContradictNegativeCharges(string rawHeader)
    {
        // The compatibility form also unifies the full-width and small signs.
        var header = Regex.Replace(rawHeader.Normalize(NormalizationForm.FormKD), @"\p{Mn}", "").ToLowerInvariant();
        return HeaderSignRegex.IsMatch(ChargeMinusRegex.Replace(header, "/"));
    }

    /// <summary>
    /// Normalized header without the names of cards. NormalizeHeader joins the words around other punctuation, symbols,
    /// line breaks, tabs and hard spaces, so they become spaces first: "Saldo(EUR)" would be a single word.
    /// </summary>
    private static string ReadHeaderWords(BankDetectedColumn column) =>
        CardHeaderRegex.Replace(
            BankColumnMappingDetector.NormalizeHeader(Regex.Replace(column.RawHeader, @"[\p{P}\p{S}\s]", " ")), "card");

    private static (string Code, string Message)? CheckStatementRow(
        BankPreviewRow row, BankColumnMapping mapping, IReadOnlyDictionary<int, int?> mixedChargeColumns)
    {
        // The preview only reads the mapped columns, and not even their text in a row without date. Here all the cells of
        // the file are checked, because the mapping may leave out the one that says what the movement is.
        var classification =
            BankImportPreviewService.ClassifyByKeywords($"{row.RawConcept} {row.RawMovement} {row.RawNotes}") ??
            BankImportPreviewService.ClassifyByKeywords(string.Join(" ", row.RawCells.Where(c => !string.IsNullOrWhiteSpace(c)))) ??
            row.Classification;
        var foreignCurrency = row.IsNonEur
            ? row.Currency
            : row.RawCells.Select(BankImportPreviewService.FindForeignCurrency).FirstOrDefault(c => c != null);
        // The list of currencies is never complete, so any other text in the currency or amount cell is refused too.
        // RawAmount is the debit cell when it has text, so the cell of a mapped amount column is checked apart.
        var amountCell = mapping.AmountColumnIndex is int index && index >= 0 && index < row.RawCells.Count
            ? row.RawCells[index]
            : string.Empty;
        bool isUnknownCurrency = row.IsNonEur
            ? BankImportPreviewService.FindForeignCurrency(row.Currency) == null
            : foreignCurrency == null &&
              (StatementAmountReader.HasUnknownText(row.RawAmount) || StatementAmountReader.HasUnknownText(amountCell));

        if (classification == BankMovementClassification.InternalTransfer)
            return (ExpenseReasonCodes.InternalTransfer, "Internal transfers cannot be registered as expenses.");
        if (classification == BankMovementClassification.RefundOrReversal)
            return (ExpenseReasonCodes.Refund, "Refunds and reversals cannot be registered as expenses.");
        if (CheckMixedChargeColumn(row, mapping, mixedChargeColumns) is { } mixedRefusal)
            return mixedRefusal;
        if (row.SignedAmount > 0m)
            return (ExpenseReasonCodes.Income, "Income cannot be registered as an expense.");

        if (isUnknownCurrency)
            return (ExpenseReasonCodes.OtherCurrency, "The currency of the row is not recognised; only EUR can be registered.");
        if (foreignCurrency != null)
            return (ExpenseReasonCodes.OtherCurrency, $"The row of the file has the currency {foreignCurrency}; only EUR can be registered.");
        if (row.SignedAmount is null or 0m)
            return (ExpenseReasonCodes.InvalidAmount, "The file has no valid amount other than zero for this row.");
        if (classification is not (BankMovementClassification.CandidateExpense or BankMovementClassification.Ambiguous))
            return (ExpenseReasonCodes.Income, "Only charges can be registered as expenses.");

        return StatementAmountReader.Check(row);
    }

    /// <summary>
    /// Concept, movement and notes of the file in one line, without repeated texts. The concept alone may be a generic
    /// word, such as "Recibo", that cannot be compared.
    /// </summary>
    private static string ReadBankText(BankPreviewRow row) =>
        string.Join(" | ", new[] { row.RawConcept, row.RawMovement, row.RawNotes }
            .Select(text => ExpenseText.SingleLine(text))
            .Where(text => text.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));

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

        var cleanConcept = ExpenseText.SingleLine(concept);
        if (cleanConcept.Length is 0 or > MaxConceptLength)
            Refuse(ExpenseReasonCodes.InvalidConcept, $"concept must have between 1 and {MaxConceptLength} characters.");

        if (amount <= 0m || decimal.Round(amount, 2) != amount)
            Refuse(ExpenseReasonCodes.InvalidAmount, "The amount must be greater than zero and have at most two decimals.");

        if (issues.Count > issuesBefore)
            return null;

        var cleanNotes = ExpenseText.SingleLine(notes) is { Length: > 0 } text ? text : null;
        var row = new ExpenseProposalRow(
            rowNumber,
            category!.Id,
            category.Name,
            year!.Value,
            month!.Value,
            cleanConcept,
            decimal.Round(amount, 2),
            cleanNotes,
            acceptDuplicate,
            fileRow?.RowFingerprint,
            fileRow?.SourceRowIndex,
            Array.Empty<BankDuplicateMatch>(),
            fileRow?.PotentialReversalPairs.Select(p => p.Reason).ToArray() ?? Array.Empty<string>())
        {
            MatchText = fileRow == null
                ? $"{cleanConcept} {cleanNotes}"
                : $"{cleanConcept} {ReadBankText(fileRow)}"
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
