using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TenantManager.Core.Services.BankImport;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Strict check of the amount cell. The preview parser is tolerant: it reads "12,3456" as 123456 and "12.345" as
/// 12345, and it joins the digits of "12 € 50" or "12 50". That is acceptable for a preview, but not for registering money.
/// </summary>
internal static class StatementAmountReader
{
    // The complete cell: the sign, the parentheses and the euro go before or after the number, never inside it.
    // A space inside the number only separates thousands.
    private static readonly Regex UnambiguousFormat = new(
        @"^(?:EUROS?|EUR|[€\s()+\-])*
        (?<number>\d+(?:[.,]\d{1,2})?
          |[1-9]\d{0,2}(?:
              (?:\.\d{3})+,\d{1,2}
              |(?:,\d{3})+\.\d{1,2}
              |(?:\.\d{3}){2,}
              |(?:,\d{3}){2,}
              |(?:[\u0020\u00A0]\d{3})+(?:[.,]\d{1,2})?))
        (?:EUROS?|EUR|[€\s()+\-])*\z",
        RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Below 1,000,000,000 and with eight decimals or more, a real third decimal always gives a different double.
    private static readonly Regex StoredDoubleFormat = new(@"^-?[0-9]{1,9}\.[0-9]{8,}\z", RegexOptions.CultureInvariant);

    // A word other than the euro. The "E" of a number that Excel stored as "5.0000000000000003E-2" is not a word.
    private static readonly Regex UnknownWord = new(
        @"(?<!\p{L})(?!(?:EUR|EUROS?)(?!\p{L})|(?<=\d)E[+-]?\d)\p{L}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Says whether the amount cell has text other than the number, its sign and the euro.</summary>
    public static bool HasUnknownText(string rawAmount) => UnknownWord.IsMatch(rawAmount);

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

        var format = UnambiguousFormat.Match(row.RawAmount);
        if (format.Success)
        {
            // The tolerant parser may read another number, so its amount must be the one written in the cell.
            return ReadWrittenNumber(format.Groups["number"].Value) == row.AbsoluteAmount
                ? null
                : (ExpenseReasonCodes.InvalidAmount, "The amount read from the row is not the one written in the file.");
        }

        if (!IsTwoDecimalDouble(row.RawAmount.Trim(), value))
        {
            return (ExpenseReasonCodes.InvalidAmount,
                "The amount has more than two decimals, its separators are ambiguous, or it has a space or the currency between its digits. " +
                "Nothing is rounded.");
        }

        return null;
    }

    // In UnambiguousFormat, a separator followed by one or two final digits is the decimal one; the others separate thousands.
    private static decimal? ReadWrittenNumber(string number)
    {
        int separator = number.LastIndexOfAny(['.', ',']);
        int decimals = separator < 0 ? 0 : number.Length - separator - 1;
        if (decimals > 2)
            decimals = 0;

        var digits = string.Concat(number.Where(char.IsDigit));
        return decimal.TryParse(
            digits.Insert(digits.Length - decimals, "."), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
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
