using System.Globalization;
using System.Text;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Cleans texts that come from outside the application. The proposal and the confirmation window share it, so what
/// the user reads is what is saved.
/// </summary>
public static class ExpenseText
{
    /// <summary>
    /// One line without control characters or invisible marks, some of which change the order in which text is read.
    /// </summary>
    public static string SingleLine(string? text, int maxLength = int.MaxValue)
    {
        var result = new StringBuilder();
        int length = 0;
        bool pendingSpace = false;
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                pendingSpace = length > 0;
                continue;
            }
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
                continue;
            if (length >= maxLength)
                return result.Append('…').ToString();
            if (pendingSpace)
            {
                result.Append(' ');
                length++;
                pendingSpace = false;
            }
            result.Append(rune.ToString());
            length++;
        }
        return result.ToString();
    }
}
