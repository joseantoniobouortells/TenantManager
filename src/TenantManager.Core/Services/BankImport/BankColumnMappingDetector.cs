using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TenantManager.Core.Services.BankImport;

public sealed record BankHeaderDetectionResult(
    int HeaderRowPositionInGrid,
    int HeaderSourceRowIndex,
    string HeaderSignature,
    IReadOnlyList<string> NormalizedHeaders,
    IReadOnlyList<BankDetectedColumn> DetectedColumns,
    BankColumnMapping SuggestedMapping,
    string? MatchedSavedMappingId,
    string? MatchedSavedMappingName,
    bool MappingNeedsReview,
    IReadOnlyList<string> MappingReviewReasons);

/// <summary>
/// Bank-agnostic header-row locator and semantic column mapper.
/// Supports non-initial header rows, duplicate headers (e.g., two currency columns),
/// signed-amount vs. split debit/credit layouts, and saved-mapping lookup by HeaderSignature.
/// </summary>
public static class BankColumnMappingDetector
{
    private const int MaxHeaderScanRows = 25;

    public static string NormalizeHeader(string rawHeader)
    {
        if (string.IsNullOrWhiteSpace(rawHeader))
            return string.Empty;

        var formD = rawHeader.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
            else if (c is ' ' or '.' or '_' or '-' or '/')
                sb.Append(' ');
        }

        // Collapse multiple spaces
        var parts = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    public static string ComputeHeaderSignature(IReadOnlyList<string> normalizedHeaders)
    {
        var canonical = string.Join("|", normalizedHeaders.Select(h => (h ?? string.Empty).Trim().ToLowerInvariant()));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    public static BankHeaderDetectionResult Detect(
        BankSheetGrid sheet,
        int? headerRowIndexOverride = null,
        BankColumnMapping? mappingOverride = null,
        IReadOnlyList<SavedBankColumnMapping>? savedMappings = null)
    {
        if (sheet.Rows.Count == 0)
        {
            return new BankHeaderDetectionResult(
                HeaderRowPositionInGrid: -1,
                HeaderSourceRowIndex: 0,
                HeaderSignature: string.Empty,
                NormalizedHeaders: Array.Empty<string>(),
                DetectedColumns: Array.Empty<BankDetectedColumn>(),
                SuggestedMapping: new BankColumnMapping(),
                MatchedSavedMappingId: null,
                MatchedSavedMappingName: null,
                MappingNeedsReview: true,
                MappingReviewReasons: new[] { "Worksheet contains no rows." });
        }

        int headerPos = LocateHeaderRowPosition(sheet, headerRowIndexOverride);
        var headerRow = sheet.Rows[headerPos];

        var normalizedHeaders = headerRow.Cells.Select(NormalizeHeader).ToList();
        var headerSignature = ComputeHeaderSignature(normalizedHeaders);

        // Track duplicate header occurrences (1-based)
        var occurrenceCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var detectedColumns = new List<BankDetectedColumn>(headerRow.Cells.Count);

        for (int i = 0; i < headerRow.Cells.Count; i++)
        {
            var raw = headerRow.Cells[i];
            var norm = normalizedHeaders[i];
            int occ = 1;
            if (!string.IsNullOrEmpty(norm))
            {
                occurrenceCounts.TryGetValue(norm, out occ);
                occ++;
                occurrenceCounts[norm] = occ;
            }

            var role = ClassifyHeader(norm);
            detectedColumns.Add(new BankDetectedColumn(
                ColumnIndex: i,
                RawHeader: raw,
                NormalizedHeader: norm,
                DuplicateOccurrence: occ,
                SuggestedRole: role,
                IsAmbiguous: false));
        }

        // Flag duplicate headers for clarity
        var duplicatedNames = occurrenceCounts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < detectedColumns.Count; i++)
        {
            var col = detectedColumns[i];
            if (!string.IsNullOrEmpty(col.NormalizedHeader) && duplicatedNames.Contains(col.NormalizedHeader))
            {
                detectedColumns[i] = col with
                {
                    IsAmbiguous = true,
                    AmbiguityReason = $"Duplicate header '{col.RawHeader}' (occurrence #{col.DuplicateOccurrence})."
                };
            }
        }

        var reviewReasons = new List<string>();
        string? matchedId = null;
        string? matchedName = null;
        BankColumnMapping mapping;

        if (mappingOverride != null)
        {
            mapping = mappingOverride;
        }
        else
        {
            var matchingSaved = (savedMappings ?? Array.Empty<SavedBankColumnMapping>())
                .Where(m => string.Equals(m.HeaderSignature, headerSignature, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingSaved.Count == 1)
            {
                matchedId = matchingSaved[0].ProfileId;
                matchedName = matchingSaved[0].ProfileName;
                mapping = matchingSaved[0].Mapping;
            }
            else
            {
                if (matchingSaved.Count > 1)
                {
                    reviewReasons.Add(
                        $"Multiple saved column mappings ({matchingSaved.Count}) match this header signature; explicit review required.");
                }
                mapping = BuildHeuristicMapping(detectedColumns, reviewReasons);
            }
        }

        // Clarify duplicate currency columns (e.g. transaction currency adjacent to Amount vs. balance currency adjacent to Balance)
        // and clear ambiguity when an explicit saved mapping profile matched cleanly.
        for (int i = 0; i < detectedColumns.Count; i++)
        {
            var col = detectedColumns[i];
            if (col.SuggestedRole == BankColumnRole.Currency && duplicatedNames.Contains(col.NormalizedHeader))
            {
                if (mapping.CurrencyColumnIndex == col.ColumnIndex)
                {
                    detectedColumns[i] = col with
                    {
                        IsAmbiguous = matchedId == null && mappingOverride == null,
                        AmbiguityReason = matchedId != null
                            ? $"Confirmed as transaction currency by saved profile '{matchedName}'."
                            : "Mapped as transaction currency (adjacent to amount column); confirm before saving profile."
                    };
                }
                else if (mapping.BalanceColumnIndex.HasValue && col.ColumnIndex == mapping.BalanceColumnIndex.Value + 1)
                {
                    detectedColumns[i] = col with
                    {
                        IsAmbiguous = false,
                        AmbiguityReason = $"Duplicate header '{col.RawHeader}' (occurrence #{col.DuplicateOccurrence}, adjacent to balance column; not mapped as transaction currency)."
                    };
                }
            }
            else if (matchedId != null && col.IsAmbiguous)
            {
                detectedColumns[i] = col with
                {
                    IsAmbiguous = false,
                    AmbiguityReason = $"Resolved by saved profile '{matchedName}'."
                };
            }
        }

        // Validate essential columns regardless of heuristic or saved mapping
        bool hasDate = mapping.OperationDateColumnIndex.HasValue || mapping.ValueDateColumnIndex.HasValue;
        bool hasAmount = mapping.AmountColumnIndex.HasValue ||
                         (mapping.DebitColumnIndex.HasValue || mapping.CreditColumnIndex.HasValue);

        if (!hasDate)
            reviewReasons.Add("No operation date or value date column could be identified.");
        else if (!mapping.OperationDateColumnIndex.HasValue && mapping.ValueDateColumnIndex.HasValue)
            reviewReasons.Add("Operation date column is missing; falling back to value date requires user review.");

        if (!hasAmount)
            reviewReasons.Add("No amount or debit/credit columns could be identified.");

        if (!mapping.ConceptColumnIndex.HasValue && !mapping.MovementColumnIndex.HasValue && !mapping.NotesColumnIndex.HasValue)
            reviewReasons.Add("No description/concept column could be identified.");

        // If no saved mapping matched and no explicit override was provided, always invite initial review
        // when duplicate headers exist or format is unrecognized.
        if (mappingOverride == null && matchedId == null && duplicatedNames.Count > 0)
        {
            reviewReasons.Add(
                $"Duplicate column header(s) detected ({string.Join(", ", duplicatedNames)}); confirm mapped column indices before saving profile.");
        }

        return new BankHeaderDetectionResult(
            HeaderRowPositionInGrid: headerPos,
            HeaderSourceRowIndex: headerRow.SourceRowIndex,
            HeaderSignature: headerSignature,
            NormalizedHeaders: normalizedHeaders,
            DetectedColumns: detectedColumns,
            SuggestedMapping: mapping,
            MatchedSavedMappingId: matchedId,
            MatchedSavedMappingName: matchedName,
            MappingNeedsReview: reviewReasons.Count > 0,
            MappingReviewReasons: reviewReasons);
    }

    private static int LocateHeaderRowPosition(BankSheetGrid sheet, int? headerRowIndexOverride)
    {
        if (headerRowIndexOverride.HasValue)
        {
            for (int i = 0; i < sheet.Rows.Count; i++)
            {
                if (sheet.Rows[i].SourceRowIndex == headerRowIndexOverride.Value)
                    return i;
            }
        }

        int scanLimit = Math.Min(sheet.Rows.Count, MaxHeaderScanRows);
        int bestPos = 0;
        int bestScore = int.MinValue;

        for (int i = 0; i < scanLimit; i++)
        {
            var cells = sheet.Rows[i].Cells;
            if (cells.Count < 2)
                continue;

            int matchedRoles = 0;
            bool hasDate = false;
            bool hasAmount = false;
            var seenRoles = new HashSet<BankColumnRole>();

            foreach (var cell in cells)
            {
                var role = ClassifyHeader(NormalizeHeader(cell));
                if (role != BankColumnRole.Unknown)
                {
                    if (seenRoles.Add(role))
                        matchedRoles++;
                    if (role is BankColumnRole.OperationDate or BankColumnRole.ValueDate)
                        hasDate = true;
                    if (role is BankColumnRole.Amount or BankColumnRole.Debit or BankColumnRole.Credit)
                        hasAmount = true;
                }
            }

            int score = matchedRoles * 10 + (hasDate ? 15 : 0) + (hasAmount ? 15 : 0);
            // Penalize rows that look like numeric data rather than text headers
            int numericLike = cells.Count(c => !string.IsNullOrWhiteSpace(c) && char.IsDigit(c.Trim()[0]));
            score -= numericLike * 4;

            if (score > bestScore)
            {
                bestScore = score;
                bestPos = i;
            }
        }

        return bestPos;
    }

    private static BankColumnRole ClassifyHeader(string norm)
    {
        if (string.IsNullOrWhiteSpace(norm))
            return BankColumnRole.Unknown;

        // Value date (check BEFORE generic "fecha" / "date")
        if (norm is "f valor" or "fecha valor" or "valor" or "value date" or "fecha de valor" or "fec valor")
            return BankColumnRole.ValueDate;

        // Operation / transaction date
        if (norm is "fecha" or "f operacion" or "fecha operacion" or "fecha de operacion" or "fecha contable" or "f contable"
            or "operation date" or "transaction date" or "booking date" or "posting date" or "date" or "fecha mov" or "fecha movimiento")
            return BankColumnRole.OperationDate;

        // Separate debit / credit columns
        if (norm is "cargo" or "cargos" or "debe" or "debit" or "debits" or "withdrawal" or "withdrawals" or "outflow" or "gasto" or "importe cargo")
            return BankColumnRole.Debit;

        if (norm is "abono" or "abonos" or "haber" or "credit" or "credits" or "deposit" or "deposits" or "inflow" or "ingreso" or "importe abono")
            return BankColumnRole.Credit;

        // Single signed amount
        if (norm is "importe" or "cantidad" or "amount" or "monto" or "importe eur" or "importe movimiento")
            return BankColumnRole.Amount;

        // Currency
        if (norm is "divisa" or "moneda" or "currency" or "ccy" or "curr")
            return BankColumnRole.Currency;

        // Balance
        if (norm is "disponible" or "saldo" or "saldo disponible" or "saldo posterior" or "balance" or "running balance")
            return BankColumnRole.Balance;

        // Concept / description
        if (norm is "concepto" or "descripcion" or "description" or "detalle" or "details" or "narrative" or "beneficiario" or "comercio" or "merchant")
            return BankColumnRole.Concept;

        // Movement type
        if (norm is "movimiento" or "tipo" or "tipo movimiento" or "type" or "transaction type" or "operacion")
            return BankColumnRole.Movement;

        // Notes / observations
        if (norm is "observaciones" or "notas" or "notes" or "comentarios" or "memo" or "referencia" or "reference" or "mas datos")
            return BankColumnRole.Notes;

        // Account
        if (norm is "cuenta" or "iban" or "account" or "numero de cuenta" or "n cuenta" or "account number" or "producto")
            return BankColumnRole.Account;

        return BankColumnRole.Unknown;
    }

    internal static BankColumnMapping BuildHeuristicMapping(
        IReadOnlyList<BankDetectedColumn> columns,
        List<string> reviewReasons)
    {
        var mapping = new BankColumnMapping();

        int? FirstOf(BankColumnRole role)
        {
            var matches = columns.Where(c => c.SuggestedRole == role).ToList();
            return matches.Count > 0 ? matches[0].ColumnIndex : null;
        }

        mapping.OperationDateColumnIndex = FirstOf(BankColumnRole.OperationDate);
        mapping.ValueDateColumnIndex = FirstOf(BankColumnRole.ValueDate);
        mapping.ConceptColumnIndex = FirstOf(BankColumnRole.Concept);
        mapping.MovementColumnIndex = FirstOf(BankColumnRole.Movement);
        mapping.NotesColumnIndex = FirstOf(BankColumnRole.Notes);
        mapping.DebitColumnIndex = FirstOf(BankColumnRole.Debit);
        mapping.CreditColumnIndex = FirstOf(BankColumnRole.Credit);
        mapping.AmountColumnIndex = FirstOf(BankColumnRole.Amount);
        mapping.BalanceColumnIndex = FirstOf(BankColumnRole.Balance);
        mapping.AccountColumnIndex = FirstOf(BankColumnRole.Account);

        // If both Debit and Credit exist, prefer split columns over a generic Amount column unless Amount is explicitly separate
        if (mapping.DebitColumnIndex.HasValue && mapping.CreditColumnIndex.HasValue && !mapping.AmountColumnIndex.HasValue)
        {
            mapping.DebitIsNegative = false;
        }

        // Smart disambiguation for duplicate Currency columns (e.g., BBVA has Divisa after Importe AND Divisa after Disponible):
        var currencyCols = columns.Where(c => c.SuggestedRole == BankColumnRole.Currency).ToList();
        if (currencyCols.Count == 1)
        {
            mapping.CurrencyColumnIndex = currencyCols[0].ColumnIndex;
        }
        else if (currencyCols.Count > 1)
        {
            var anchor = mapping.AmountColumnIndex ?? mapping.DebitColumnIndex ?? mapping.CreditColumnIndex;
            if (anchor.HasValue)
            {
                // Prefer the currency column immediately following the amount column
                var adjacent = currencyCols.FirstOrDefault(c => c.ColumnIndex == anchor.Value + 1);
                mapping.CurrencyColumnIndex = (adjacent ?? currencyCols[0]).ColumnIndex;
            }
            else
            {
                mapping.CurrencyColumnIndex = currencyCols[0].ColumnIndex;
                reviewReasons.Add("Multiple currency columns found without an adjacent amount column; verify currency column mapping.");
            }
        }

        return mapping;
    }
}
