using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TenantManager.Core.Services.BankImport;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Strict check of the amount cell. The preview parser is tolerant: it reads "12,3456" as 123456 and "12.345" as
/// 12345. That is acceptable for a preview, but not for registering money.
/// </summary>
internal static class StatementAmountReader
{
    private static readonly Regex UnambiguousFormat = new(
        @"^(\d+([.,]\d{1,2})?|\d{1,3}(\.\d{3})+,\d{1,2}|\d{1,3}(,\d{3})+\.\d{1,2}|\d{1,3}(\.\d{3}){2,}|\d{1,3}(,\d{3}){2,})\z",
        RegexOptions.CultureInvariant);

    // Below 1,000,000,000 and with eight decimals or more, a real third decimal always gives a different double.
    private static readonly Regex StoredDoubleFormat = new(@"^-?[0-9]{1,9}\.[0-9]{8,}\z", RegexOptions.CultureInvariant);

    /// <summary>Returns null when the amount of the row can be registered; otherwise, the reason.</summary>
    public static (string Code, string Message)? Check(BankPreviewRow row)
    {
        if (!BankImportPreviewService.TryParseDecimal(row.RawAmount, out var value, out var currency) ||
            row.AbsoluteAmount != Math.Abs(value))
        {
            return (ExpenseReasonCodes.InvalidAmount, "The amount could not be read from the file.");
        }

        if (currency != null && currency != "EUR")
            return (ExpenseReasonCodes.OtherCurrency, $"The amount is in {currency}; only EUR can be registered.");

        var number = string.Concat(row.RawAmount.Where(c => char.IsDigit(c) || c is '.' or ','));
        if (!UnambiguousFormat.IsMatch(number) && !IsTwoDecimalDouble(row.RawAmount.Trim(), value))
        {
            return (ExpenseReasonCodes.InvalidAmount,
                "The amount has more than two decimals, or its thousands and decimal separators are ambiguous. Nothing is rounded.");
        }

        return null;
    }

    /// <summary>
    /// Excel stores numbers as doubles and writes up to 17 digits, so 45.13 can appear as "45.130000000000003".
    /// It is accepted only when it has the 16 or 17 digits of that notation and is the same double as the
    /// amount with two decimals.
    /// </summary>
    private static bool IsTwoDecimalDouble(string text, decimal value) =>
        StoredDoubleFormat.IsMatch(text) &&
        text.TrimStart('-', '0', '.').Count(char.IsDigit) is 16 or 17 &&
        double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) == (double)decimal.Round(value, 2);
}
