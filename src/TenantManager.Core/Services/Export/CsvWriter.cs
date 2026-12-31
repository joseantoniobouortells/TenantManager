using System.Globalization;
using System.Text;

namespace TenantManager.Core.Services.Export;

/// <summary>
/// Writes CSV text for spreadsheets. Spanish uses semicolons and a decimal comma; English uses commas
/// and a decimal point. The format does not depend on the culture of the operating system.
/// </summary>
public static class CsvWriter
{
    private const string LineEnd = "\r\n";

    /// <summary>
    /// Returns the CSV text without a byte order mark. Supported values: null, string, int, decimal and DateTime.
    /// </summary>
    public static string Write(
        IEnumerable<string> headers,
        IEnumerable<IEnumerable<object?>> rows,
        bool isSpanish)
    {
        var delimiter = isSpanish ? ';' : ',';
        var csv = new StringBuilder();

        AppendRow(csv, headers, delimiter, isSpanish);
        foreach (var row in rows)
            AppendRow(csv, row, delimiter, isSpanish);

        return csv.ToString();
    }

    /// <summary>Encodes the text as UTF-8 with a single byte order mark.</summary>
    public static byte[] Encode(string csv) =>
        [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv)];

    private static void AppendRow(StringBuilder csv, IEnumerable<object?> values, char delimiter, bool isSpanish)
    {
        csv.AppendJoin(delimiter, values.Select(value => Escape(Format(value, isSpanish), delimiter)));
        csv.Append(LineEnd);
    }

    private static string Format(object? value, bool isSpanish) => value switch
    {
        null => string.Empty,
        string text => NeutralizeFormula(text),
        int number => number.ToString(CultureInfo.InvariantCulture),
        decimal amount => FormatAmount(amount, isSpanish),
        DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => throw new ArgumentException($"Unsupported CSV value type: {value.GetType()}", nameof(value))
    };

    private static string FormatAmount(decimal amount, bool isSpanish)
    {
        var text = amount.ToString("0.00", CultureInfo.InvariantCulture);
        return isSpanish ? text.Replace('.', ',') : text;
    }

    /// <summary>
    /// Puts an apostrophe before text that a spreadsheet could run as a formula. Leading blanks and
    /// invisible characters are skipped because some programs trim them when they open the file.
    /// </summary>
    private static string NeutralizeFormula(string text)
    {
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character) ||
                char.GetUnicodeCategory(character) == UnicodeCategory.Format)
                continue;

            // Includes the full-width forms, which some spreadsheets treat as the ASCII ones.
            return "=+-@＝＋－＠".Contains(character) ? "'" + text : text;
        }

        return text;
    }

    private static string Escape(string text, char delimiter) =>
        text.Contains(delimiter) || text.AsSpan().IndexOfAny('"', '\r', '\n') >= 0
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
}
