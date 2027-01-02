using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace TenantManager.Core.Services.BankImport;

/// <summary>Why the amount of a charge column is not a charge, or why that cannot be known.</summary>
/// <param name="WrittenAmount">Amount with the sign written in the cell.</param>
/// <param name="IsIncome">It is income; otherwise, a refund. With an unknown sign, the reason given to refuse it.</param>
/// <param name="IsSignUnknown">The file does not say which sign the charges have, so the movement is ambiguous.</param>
internal sealed record ChargeSignRefusal(decimal WrittenAmount, bool IsIncome, bool IsSignUnknown, string Message);

/// <summary>
/// The only implementation of the sign of a charge column: the preview applies it to classify each row, and the proposal
/// refuses the rows that the preview marked with it.
/// </summary>
internal static class ChargeColumnSignRule
{
    internal const string ChargeWords =
        "(?:cargos?|debes?|debitos?|adeudos?|gastos?|debits?|charges?|withdrawals?|outflows?)";
    internal const string CreditWords =
        "(?:abonos?|haber(?:es)?|creditos?|credits?|deposits?|inflows?|ingresos?)";

    // Whole words of a header normalized by BankColumnMappingDetector.
    internal static readonly Regex BalanceHeaderRegex = new(
        @"\b(?:saldos?|balances?|disponibles?)\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    internal static readonly Regex CreditHeaderRegex = new(
        $@"\b{CreditWords}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ChargeHeaderRegex = new(
        $@"\b{ChargeWords}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A debit or credit card is neither a charge nor a credit.
    private static readonly Regex CardHeaderRegex = new(
        @"\btarjetas? (?:de )?(?:debito|credito)s?(?: (?:[yo] )?(?:de )?(?:debito|credito)s?)*\b" +
        @"|\b(?:debit|credit)s?(?: (?:(?:and|or) )?(?:debit|credit)s?)* cards?\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Mapped charge columns with positive and negative amounts in the file, with the sign that most of their rows have:
    /// 1, -1, or 0 if there are as many of each. That sign holds the charges and the other one, the refunds. Columns with
    /// a single sign are not included: all their amounts are charges. A charge column can also be mapped as the amount.
    /// If the file has rows that were not read, every mapped charge column is included with null: its sign is unknown.
    /// </summary>
    public static Dictionary<int, int?> FindMixedChargeColumns(
        BankColumnMapping mapping, IReadOnlyList<BankDetectedColumn> columns, IReadOnlyList<BankSheetRow> rows, bool isTruncated)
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

            int positives = rows.Count(r => ReadSignedCell(r.Cells, index) > 0m);
            int negatives = rows.Count(r => ReadSignedCell(r.Cells, index) < 0m);
            if (positives > 0 && negatives > 0)
                majoritySigns[index] = Math.Sign(positives - negatives);
        }
        return majoritySigns;
    }

    /// <summary>
    /// Refuses the amounts of a charge column with both signs that are not charges, or that could be refunds. Null if the
    /// rule has nothing to say about the row.
    /// </summary>
    /// <param name="signedAmount">Amount of the row as the preview reads it with the mapping.</param>
    public static ChargeSignRefusal? Check(
        IReadOnlyList<string> cells, decimal? signedAmount, BankColumnMapping mapping, IReadOnlyDictionary<int, int?> mixedChargeColumns)
    {
        // The preview takes a charge from the debit cell and, only if it is empty, from the amount cell.
        var chargeColumn = string.IsNullOrWhiteSpace(cells.ElementAtOrDefault(mapping.DebitColumnIndex ?? -1))
            ? mapping.AmountColumnIndex
            : mapping.DebitColumnIndex;
        if (signedAmount is null or 0m || !mixedChargeColumns.TryGetValue(chargeColumn ?? -1, out int? majoritySign))
            return null;

        decimal written = ReadSignedCell(cells, chargeColumn) ?? 0m;
        int sign = Math.Sign(written);
        if (sign == 0)
            return null;

        bool isMappedAsAmount = chargeColumn != mapping.DebitColumnIndex;
        // With positive charges in an amount column, its negative amounts are income whatever the majority is.
        bool isNegativeIncome = isMappedAsAmount && !mapping.DebitIsNegative && sign < 0;

        if (majoritySign is null or 0)
        {
            return new ChargeSignRefusal(
                written,
                IsIncome: isNegativeIncome || (isMappedAsAmount && sign > 0),
                IsSignUnknown: !isNegativeIncome,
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
            return new ChargeSignRefusal(
                written,
                IsIncome: false,
                IsSignUnknown: false,
                $"Most amounts of the charge column are {(majoritySign > 0 ? "positive" : "negative")}, so this " +
                $"{(sign > 0 ? "positive" : "negative")} amount is a refund and cannot be registered as an expense.");
        }

        if (isMappedAsAmount && mapping.DebitIsNegative && sign > 0)
        {
            return new ChargeSignRefusal(
                written,
                IsIncome: true,
                IsSignUnknown: false,
                "Most amounts of the charge column are positive, but the column mapping says that charges are negative, " +
                "so no amount of this column can be registered with this mapping.");
        }

        return null;
    }

    /// <summary>Amount with the sign written in the cell, which the preview removes from a debit column. Null if unreadable.</summary>
    public static decimal? ReadSignedCell(IReadOnlyList<string> cells, int? index) =>
        index.HasValue && BankImportPreviewService.TryParseDecimal(
            cells.ElementAtOrDefault(index.Value) ?? string.Empty, out var value, out _)
            ? value
            : null;

    /// <summary>
    /// Normalized header without the names of cards. NormalizeHeader joins the words around other punctuation, symbols,
    /// line breaks, tabs and hard spaces, so they become spaces first: "Saldo(EUR)" would be a single word.
    /// </summary>
    public static string ReadHeaderWords(BankDetectedColumn column) =>
        CardHeaderRegex.Replace(
            BankColumnMappingDetector.NormalizeHeader(Regex.Replace(column.RawHeader, @"[\p{P}\p{S}\s]", " ")), "card");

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
}
