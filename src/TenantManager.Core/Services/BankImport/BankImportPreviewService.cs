using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.BankImport;

/// <summary>
/// Strictly read-only bank statement import preview engine in TenantManager.Core.
/// - Parses heterogeneous bank spreadsheets (.xlsx, .csv, .tsv) using BankSpreadsheetReader + BankColumnMappingDetector.
/// - Applies owner-confirmed decisions:
///   1. Operation date default; value date preserved as metadata; never invents invoice or consumption dates.
///   2. Proposed operational (Year, Month) defaults to the operation date's calendar month, overridable in preview.
///   3. Non-EUR movements are preserved with exact amount and currency and flagged for review (never auto-converted).
///   4. Saved column mappings are read from local config outside SQLite; preview NEVER writes to SQLite or config.
/// - Uses whole-word evidence-based category matching (eliminating substring false positives like "gas" in "gastos").
/// - Flags opposite-sign merchant/amount pairs as potential reversal/refund candidates for review.
/// - Grades probable duplicates (Strong / Moderate / WeakAmountOnly) with concept overlap evidence, never silently discarding rows.
/// - Detects pre-header statement generation date and warns if a row date exceeds it without altering any date.
/// - Signals property relevance (LikelyPropertyExpense / UncertainRequiresReview / NotAnExpense) for mixed personal/property accounts.
/// </summary>
public static class BankImportPreviewService
{
    private const int ReversalPairMaxDaysApart = 5;

    private static readonly string[] DateFormats =
    {
        "yyyy-MM-dd",
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd-MM-yyyy",
        "d-M-yyyy",
        "dd.MM.yyyy",
        "d.M.yyyy",
        "yyyy/MM/dd",
        "MM/dd/yyyy",
        "M/d/yyyy"
    };

    private static readonly Regex EmbeddedDateRegex = new(
        @"\b(\d{4}-\d{2}-\d{2}|\d{1,2}[/\-.]\d{1,2}[/\-.]\d{4})\b",
        RegexOptions.Compiled);

    private static readonly Regex TransferKeywordsRegex = BuildKeywordsRegex(
        "traspaso", "transferencia entre cuentas", "entre cuentas propias", "cuenta propia",
        "internal transfer", "own account transfer", "transfer between accounts", "traspaso interno");

    private static readonly Regex RefundKeywordsRegex = BuildKeywordsRegex(
        "devolucion", "reembolso", "retrocesion", "abono recibo", "anulacion",
        "refund", "reversal", "chargeback", "cashback");

    private static readonly string[] IncomeKeywords =
    {
        "nomina", "alquiler", "renta", "ingreso", "abono transferencia", "rent payment", "salary", "deposit"
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "de", "del", "la", "las", "el", "los", "en", "con", "por", "para", "sin", "una", "uno", "unos",
        "the", "and", "for", "from", "with",
        "gasto", "gastos", "pago", "pagos", "recibo", "recibos", "factura", "facturas", "cuota", "cuotas",
        "comision", "comisiones", "tarjeta", "compra", "cargo", "abono", "importe", "movimiento",
        "transferencia", "efectivo", "otros", "varios", "general", "mensual", "servicio", "servicios"
    };

    // Whole-word group triggers: category name must match a whole-word trigger in CategoryTriggers,
    // and movement text must match a whole-word keyword in MovementKeywords.
    private sealed record CategoryHintGroup(string[] CategoryTriggers, string[] MovementKeywords);

    private static readonly CategoryHintGroup[] CategoryHintGroups =
    {
        new(
            new[] { "electricidad", "electricity", "electric", "luz", "energia" },
            new[] { "iberdrola", "endesa", "naturgy", "repsol luz", "holaluz", "octopus", "luz", "electricidad", "electricity", "energia" }),
        new(
            new[] { "agua", "water" },
            new[] { "agua", "aguas", "canal isabel", "emivasa", "aigues", "water", "hidraqua" }),
        new(
            new[] { "gas", "calefaccion" },
            new[] { "gas natural", "nedgia", "gas", "calefaccion" }),
        new(
            new[] { "internet", "fibra", "wifi", "telefonia" },
            new[] { "digi", "movistar", "orange", "vodafone", "masmovil", "o2", "pepephone", "fibra", "internet", "telefonica", "lowi" }),
        new(
            new[] { "seguro", "seguros", "insurance" },
            new[] { "seguro", "seguros", "mapfre", "axa", "allianz", "mutua", "zurich", "linea directa", "insurance", "poliza" }),
        new(
            new[] { "comunidad", "escalera", "community", "hoa" },
            new[] { "comunidad", "propietarios", "administracion fincas", "fincas", "escalera", "community", "hoa" }),
        new(
            new[] { "ibi", "impuesto", "impuestos", "tasa", "tax" },
            new[] { "ibi", "ayuntamiento", "tasa basuras", "impuesto", "hacienda", "tax", "suma gestion" }),
        new(
            new[] { "mantenimiento", "reparacion", "reparaciones", "maintenance" },
            new[] { "ferreteria", "leroy", "fontanero", "cerrajero", "reparacion", "mantenimiento", "maintenance", "plumber", "bricomart" })
    };

    // "euro" with digits on both sides is not matched complete, so "12 euros 50" is not read as 1250.
    private static readonly Regex TrailingCurrencyRegex = new(
        @"((?<!\d.*)EUROS?|EUROS?(?!.*\d)|EUR|USD|GBP|CHF|€|\$|£)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private const string DottedDatePattern = @"(?:0?[1-9]|[12]\d|3[01])\.(?:0?[1-9]|1[0-2])\.(?:\d{4}|\d{2})";

    // Splits a text without accents and in lower case into currency symbols, currency names and other words.
    // "us $" and "$ us" count by their symbol. A name that is also a common word in singular ("libra", "corona")
    // only counts after an amount, or before one with decimals: "corona 12" can be an address.
    // A date with dots, such as "02.12.2026", is not an amount.
    private static readonly Regex CurrencyWordRegex = new(
        @"(?:(?<!\p{L})(?:us|u\.s\.|ca|au|nz|hk|mx|[acrs])[\s.\-]*|\p{L}*)(?<symbol>\p{Sc})(?:\s*us(?!\p{L}))?
        |(?<!\p{L})(?<name>
            (?:(?:us|american|canadian|australian)\s+|u\.\s*s\.\s*)?dollars?
            |dolar(?:es)?(?:\s+(?:estadounidenses?|americanos?|canadienses?|australianos?|usa|us|ee\.?\s*uu\.?))?
            |libras?\s+esterlinas?|libras
            |(?:british\s+)?pounds?\s+sterling|british\s+pounds?|pounds
            |francos?\s+suizos?|francos|(?:swiss\s+)?francs?
            |(?:japanese\s+)?yen(?:es|s)?(?:\s+japones(?:es)?)?
            |(?:chinese\s+)?yuan(?:es|s)?(?:\s+chinos?)?
            |pesos?\s+(?:mexicanos?|argentinos?|chilenos?|colombianos?|uruguayos?|dominicanos?)|pesos
            |(?:mexican|argentine|chilean|colombian)\s+pesos?
            |coronas?\s+(?:suecas?|noruegas?|danesas?|checas?)|coronas
            |(?:swedish|norwegian|danish|czech)\s+(?:crowns?|kron(?:a|e|er|or))|crowns
            |real(?:es)?\s+brasilen[oa]s?|reales|brazilian\s+real(?:s|es)?
            |liras?\s+turcas?|liras|turkish\s+liras?
            |rupias?(?:\s+indias?)?|(?:indian\s+)?rupees?
            |(?:moroccan\s+)?dirham(?:e?s)?(?:\s+marroqui(?:e?s)?)?
            |rublos?|ro?ubles?|z[lł]otys?|dinar(?:es|s)?
            |(?:(?<=^[\s+(\-]*(?!" + DottedDatePattern + @"[.,\s]*\p{L})\d[\d.,\s]*)(?:libra|pound|franco|peso|corona|crown|real|lira))
            |(?:libra|pound|franco|peso|corona|crown|real|lira)(?=[^\p{L}]*\d[.,]\d{1,2}(?![\d.,/])(?<!(?<![\d.,])" + DottedDatePattern + @"))
        )(?!\p{L})
        |\p{L}+",
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // ISO 4217 codes in use, without EUR.
    private static readonly HashSet<string> ForeignCurrencyCodes = new((
        "AED AFN ALL AMD ANG AOA ARS AUD AWG AZN BAM BBD BDT BGN BHD BIF BMD BND BOB BRL BSD BTN BWP BYN BZD CAD CDF " +
        "CHF CLP CNH CNY COP CRC CUP CVE CZK DJF DKK DOP DZD EGP ERN ETB FJD FKP GBP GEL GHS GIP GMD GNF GTQ GYD HKD " +
        "HNL HTG HUF IDR ILS INR IQD IRR ISK JMD JOD JPY KES KGS KHR KMF KPW KRW KWD KYD KZT LAK LBP LKR LRD LSL LYD " +
        "MAD MDL MGA MKD MMK MNT MOP MRU MUR MVR MWK MXN MYR MZN NAD NGN NIO NOK NPR NZD OMR PAB PEN PGK PHP PKR PLN " +
        "PYG QAR RON RSD RUB RWF SAR SBD SCR SDG SEK SGD SHP SLE SOS SRD SSP STN SVC SYP SZL THB TJS TMT TND TOP TRY " +
        "TTD TWD TZS UAH UGX USD UYU UZS VES VND VUV WST XAF XCD XCG XOF XPF YER ZAR ZMW ZWG").Split(' '),
        StringComparer.Ordinal);

    public static BankImportPreviewResult PreviewFromDb(
        AppDbContext db,
        string fileName,
        byte[] contentBytes,
        BankImportPreviewOptions options,
        string? mappingsFilePath = null)
    {
        if (db == null) throw new ArgumentNullException(nameof(db));
        if (options == null) throw new ArgumentNullException(nameof(options));

        if (options.PropertyId <= 0)
            return BankImportPreviewResult.Failure("invalid_property_id", "propertyId must be a positive integer.", options.PropertyId, fileName);

        var property = db.Properties
            .AsNoTracking()
            .FirstOrDefault(p => p.Id == options.PropertyId);

        if (property == null)
        {
            return BankImportPreviewResult.Failure(
                "property_not_found",
                $"Property with id={options.PropertyId} was not found.",
                options.PropertyId,
                fileName);
        }

        if (options.TargetOperationalYear.HasValue && (options.TargetOperationalYear.Value < 2000 || options.TargetOperationalYear.Value > 2100))
            return BankImportPreviewResult.Failure("invalid_target_year", "targetOperationalYear must be between 2000 and 2100.", options.PropertyId, fileName);

        if (options.TargetOperationalMonth.HasValue && (options.TargetOperationalMonth.Value < 1 || options.TargetOperationalMonth.Value > 12))
            return BankImportPreviewResult.Failure("invalid_target_month", "targetOperationalMonth must be between 1 and 12.", options.PropertyId, fileName);

        if (options.TargetOperationalYear.HasValue != options.TargetOperationalMonth.HasValue)
            return BankImportPreviewResult.Failure("incomplete_target_period", "Both targetOperationalYear and targetOperationalMonth must be specified together.", options.PropertyId, fileName);

        var normalizedFilter = NormalizeRelevanceFilter(options.RelevanceFilter);
        if (normalizedFilter == null)
        {
            return BankImportPreviewResult.Failure(
                "invalid_relevance_filter",
                "relevanceFilter must be one of: All, LikelyPropertyExpense, UncertainRequiresReview, CandidateExpensesOnly.",
                options.PropertyId,
                fileName);
        }

        var categories = db.ExpenseCategories
            .AsNoTracking()
            .OrderBy(c => c.Id)
            .ToList();

        var existingExpenses = db.ExpenseInvoices
            .AsNoTracking()
            .Where(e => e.PropertyId == options.PropertyId)
            .ToList();

        var savedMappings = BankColumnMappingStore.LoadAll(mappingsFilePath);

        return Preview(
            fileName,
            contentBytes,
            options,
            property.Name,
            categories,
            existingExpenses,
            savedMappings);
    }

    public static BankImportPreviewResult Preview(
        string fileName,
        byte[] contentBytes,
        BankImportPreviewOptions options,
        string propertyName,
        IReadOnlyList<ExpenseCategory> categories,
        IReadOnlyList<ExpenseInvoice> existingPropertyExpenses,
        IReadOnlyList<SavedBankColumnMapping>? savedMappings = null)
    {
        var appliedFilter = NormalizeRelevanceFilter(options.RelevanceFilter);
        if (appliedFilter == null)
        {
            return BankImportPreviewResult.Failure(
                "invalid_relevance_filter",
                "relevanceFilter must be one of: All, LikelyPropertyExpense, UncertainRequiresReview, CandidateExpensesOnly.",
                options.PropertyId,
                fileName);
        }

        BankWorkbookData workbook;
        try
        {
            workbook = BankSpreadsheetReader.Read(fileName, contentBytes);
        }
        catch (Exception)
        {
            // Fixed text: the one of an exception may contain paths or internal details.
            return BankImportPreviewResult.Failure(
                "spreadsheet_parse_error",
                "The bank statement could not be read. Check that it is an .xlsx, .csv or .tsv file, that it opens correctly, that it has data and that it is not too large.",
                options.PropertyId,
                fileName);
        }

        var availableSheets = workbook.Sheets.Select(s => s.SheetName).ToList();
        BankSheetGrid? selectedSheet;
        if (!string.IsNullOrWhiteSpace(options.SheetName))
        {
            selectedSheet = workbook.Sheets.FirstOrDefault(s =>
                string.Equals(s.SheetName, options.SheetName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (selectedSheet == null)
            {
                return BankImportPreviewResult.Failure(
                    "sheet_not_found",
                    $"Worksheet '{options.SheetName}' was not found. Available sheets: {string.Join(", ", availableSheets)}.",
                    options.PropertyId,
                    fileName);
            }
        }
        else
        {
            selectedSheet = SelectBestSheet(workbook.Sheets);
        }

        var headerDetection = BankColumnMappingDetector.Detect(
            selectedSheet,
            options.HeaderRowIndexOverride,
            options.MappingOverride,
            savedMappings);

        var (statementGeneratedDate, statementGeneratedDateSource) =
            ExtractStatementGeneratedDate(selectedSheet, headerDetection.HeaderRowPositionInGrid);
        var statementGeneratedDateStr = statementGeneratedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var mapping = headerDetection.SuggestedMapping;
        var rowOverrides = (options.RowPeriodOverrides ?? Array.Empty<RowOperationalPeriodOverride>())
            .ToDictionary(r => r.SourceRowIndex, r => r);

        var categoryById = categories.ToDictionary(c => c.Id);
        var defaultCategory = options.DefaultCategoryId.HasValue && categoryById.TryGetValue(options.DefaultCategoryId.Value, out var dc)
            ? dc
            : null;

        var rows = new List<BankPreviewRow>();
        var parsedPrimaryDates = new List<DateTime?>();
        var detectedAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int dataStartPos = headerDetection.HeaderRowPositionInGrid >= 0
            ? headerDetection.HeaderRowPositionInGrid + 1
            : 0;

        var dataRows = selectedSheet.Rows.Skip(dataStartPos).Where(r => !IsEmptyOrSummaryRow(r, mapping)).ToList();
        // The sign of the charges depends on all the rows, so it is decided before classifying any of them.
        var mixedChargeColumns = ChargeColumnSignRule.FindMixedChargeColumns(
            mapping, headerDetection.DetectedColumns, dataRows, selectedSheet.IsTruncated);

        foreach (var gridRow in dataRows)
        {
            var rawOpDate = GetCell(gridRow, mapping.OperationDateColumnIndex);
            var rawValDate = GetCell(gridRow, mapping.ValueDateColumnIndex);
            var rawConcept = GetCell(gridRow, mapping.ConceptColumnIndex);
            var rawMovement = GetCell(gridRow, mapping.MovementColumnIndex);
            var rawNotes = GetCell(gridRow, mapping.NotesColumnIndex);
            var rawCurrency = GetCell(gridRow, mapping.CurrencyColumnIndex);
            var rawAccount = GetCell(gridRow, mapping.AccountColumnIndex);

            if (!string.IsNullOrWhiteSpace(rawAccount))
                detectedAccounts.Add(MaskAccountLabel(rawAccount));

            var reviewReasons = new List<string>();

            var parsedOpDate = TryParseDate(rawOpDate);
            var parsedValDate = TryParseDate(rawValDate);

            // Owner decision #1: Operation date is the default; preserve value date as additional metadata.
            DateTime? primaryDate = parsedOpDate ?? parsedValDate;
            if (!parsedOpDate.HasValue && parsedValDate.HasValue)
                reviewReasons.Add("Operation date missing or unparseable; using value date as fallback pending review.");
            else if (!parsedOpDate.HasValue && !parsedValDate.HasValue)
                reviewReasons.Add("No valid operation or value date found in row.");

            // Date consistency check against explicit pre-header reference date (NEVER alters dates!)
            if (statementGeneratedDate.HasValue && parsedOpDate.HasValue && parsedOpDate.Value > statementGeneratedDate.Value)
            {
                var sourceInfo = string.IsNullOrWhiteSpace(statementGeneratedDateSource)
                    ? "pre-header metadata"
                    : statementGeneratedDateSource;
                reviewReasons.Add(
                    $"Operation date ({parsedOpDate.Value:yyyy-MM-dd}) is later than the pre-header reference date ({statementGeneratedDate.Value:yyyy-MM-dd}, from {sourceInfo}); this may be a valid bank posting/scheduled date or format difference — verify raw date '{rawOpDate}' (date was not altered).");
            }
            else if (statementGeneratedDate.HasValue && parsedValDate.HasValue && parsedValDate.Value > statementGeneratedDate.Value.AddDays(3))
            {
                var sourceInfo = string.IsNullOrWhiteSpace(statementGeneratedDateSource)
                    ? "pre-header metadata"
                    : statementGeneratedDateSource;
                reviewReasons.Add(
                    $"Value date ({parsedValDate.Value:yyyy-MM-dd}) is more than 3 days after the pre-header reference date ({statementGeneratedDate.Value:yyyy-MM-dd}, from {sourceInfo}); verify raw date '{rawValDate}' (date was not altered).");
            }

            // Owner decision #2: Proposed operational month = operation date's calendar month, overridable in preview.
            int? proposedYear = primaryDate?.Year;
            int? proposedMonth = primaryDate?.Month;
            bool isPeriodOverridden = false;

            if (rowOverrides.TryGetValue(gridRow.SourceRowIndex, out var rowOverride) &&
                rowOverride.Year is >= 2000 and <= 2100 &&
                rowOverride.Month is >= 1 and <= 12)
            {
                proposedYear = rowOverride.Year;
                proposedMonth = rowOverride.Month;
                isPeriodOverridden = true;
            }
            else if (options.TargetOperationalYear.HasValue && options.TargetOperationalMonth.HasValue)
            {
                proposedYear = options.TargetOperationalYear.Value;
                proposedMonth = options.TargetOperationalMonth.Value;
                isPeriodOverridden = true;
            }

            // Parse amount (either split Debit/Credit or single signed Amount)
            var (signedAmount, amountCurrencyHint, amountError) = ParseRowAmount(gridRow, mapping);
            if (!string.IsNullOrWhiteSpace(amountError))
                reviewReasons.Add(amountError);

            // The fingerprint keeps the amount as it is read: a refund of the charge column is money that comes in.
            var amountRead = signedAmount;
            var signRefusal = ChargeColumnSignRule.Check(gridRow.Cells, amountRead, mapping, mixedChargeColumns);
            if (signRefusal is { IsIncome: false, IsSignUnknown: false })
                signedAmount = Math.Abs(amountRead!.Value);

            var currency = NormalizeCurrency(rawCurrency, amountCurrencyHint);
            bool isNonEur = !string.Equals(currency, "EUR", StringComparison.OrdinalIgnoreCase);

            // Owner decision #3: Show non-EUR rows with exact amount and currency; never convert or auto-register as EUR.
            if (isNonEur)
                reviewReasons.Add($"Non-EUR movement ({currency}); kept in original currency without automatic conversion.");

            var combinedText = string.Join(" ", new[] { rawConcept, rawMovement, rawNotes }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var proposedConcept = BuildProposedConcept(rawConcept, rawMovement, rawNotes);
            var rowTokens = ExtractMeaningfulTokens(proposedConcept + " " + rawNotes);

            var classification = ClassifyMovement(signedAmount, combinedText, isNonEur, primaryDate.HasValue, signRefusal, reviewReasons);
            decimal? absAmount = signedAmount.HasValue ? Math.Abs(signedAmount.Value) : null;

            // Evidence-based whole-word category matching (only when unambiguous!)
            ExpenseCategory? suggestedCategory = null;
            string? categoryMatchReason = null;
            if (classification == BankMovementClassification.CandidateExpense)
            {
                var (matchedCat, matchEvidence) = MatchCategoryWithEvidence(combinedText, categories);
                if (matchedCat != null)
                {
                    suggestedCategory = matchedCat;
                    categoryMatchReason = matchEvidence;
                }
                else if (defaultCategory != null)
                {
                    suggestedCategory = defaultCategory;
                    categoryMatchReason = $"Fallback to user-specified defaultCategoryId={defaultCategory.Id} ('{defaultCategory.Name}').";
                }
                else
                {
                    reviewReasons.Add("Expense category could not be determined unambiguously; select category before confirming.");
                }
            }

            // Evidence-graded probable duplicates against existing ExpenseInvoices for this PropertyId
            IReadOnlyList<BankDuplicateMatch> duplicates =
                absAmount.HasValue && absAmount.Value > 0 && proposedYear.HasValue && proposedMonth.HasValue
                    ? GradeAgainstExistingExpenses(
                        options.PropertyId, absAmount.Value, proposedYear.Value, proposedMonth.Value, rowTokens, existingPropertyExpenses)
                    : Array.Empty<BankDuplicateMatch>();
            bool hasStrongExistingPropertyConceptOverlap = duplicates.Any(d => d.ConceptOverlap);

            if (duplicates.Count > 0)
            {
                bool anyStrongOrMod = duplicates.Any(d => d.MatchStrength != BankDuplicateMatchStrength.WeakAmountOnly);
                reviewReasons.Add(anyStrongOrMod
                    ? $"Probable duplicate(s) found against existing property expenses ({duplicates.Count}); verify before confirming (not discarded automatically)."
                    : $"Weak amount-only coincidence(s) with existing property expenses ({duplicates.Count}, concepts differ); verify before confirming (not certainty).");
            }

            // Property relevance signal (never assume all debits in a mixed account belong to the property!)
            BankPropertyRelevance propertyRelevance;
            string propertyRelevanceReason;
            if (classification is BankMovementClassification.IncomeOrCredit or BankMovementClassification.InternalTransfer or BankMovementClassification.RefundOrReversal)
            {
                propertyRelevance = BankPropertyRelevance.NotAnExpense;
                propertyRelevanceReason = $"Classified as {classification}; not an expense candidate.";
            }
            else if (classification == BankMovementClassification.CandidateExpense &&
                     ((suggestedCategory != null && defaultCategory == null) || hasStrongExistingPropertyConceptOverlap))
            {
                propertyRelevance = BankPropertyRelevance.LikelyPropertyExpense;
                propertyRelevanceReason = suggestedCategory != null && categoryMatchReason != null
                    ? $"Likely property expense ({categoryMatchReason}); still requires user confirmation."
                    : "Matches an existing expense concept for this property; still requires user confirmation.";
            }
            else
            {
                propertyRelevance = BankPropertyRelevance.UncertainRequiresReview;
                propertyRelevanceReason = "Property relevance not confirmed (may be personal or unrelated to this property); review explicitly before selecting.";
                reviewReasons.Add(propertyRelevanceReason);
            }

            var opDateStr = parsedOpDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var valDateStr = parsedValDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var fingerprint = ComputeRowFingerprint(
                selectedSheet.SheetName,
                gridRow.SourceRowIndex,
                opDateStr,
                valDateStr,
                amountRead,
                currency,
                proposedConcept);

            rows.Add(new BankPreviewRow(
                SourceSheet: selectedSheet.SheetName,
                SourceRowIndex: gridRow.SourceRowIndex,
                RowFingerprint: fingerprint,
                RawOperationDate: rawOpDate,
                RawValueDate: rawValDate,
                OperationDate: opDateStr,
                ValueDate: valDateStr,
                ProposedOperationalYear: proposedYear,
                ProposedOperationalMonth: proposedMonth,
                IsOperationalPeriodOverridden: isPeriodOverridden,
                RawConcept: rawConcept,
                RawMovement: rawMovement,
                RawNotes: rawNotes,
                ProposedConcept: proposedConcept,
                SignedAmount: signedAmount,
                AbsoluteAmount: absAmount,
                Currency: currency,
                IsNonEur: isNonEur,
                Classification: classification,
                PropertyRelevance: propertyRelevance,
                PropertyRelevanceReason: propertyRelevanceReason,
                SuggestedCategoryId: suggestedCategory?.Id,
                SuggestedCategoryName: suggestedCategory?.Name,
                IsChargeableCategory: suggestedCategory?.IsChargeable,
                CategoryMatchReason: categoryMatchReason,
                PropertyId: options.PropertyId,
                AccountLabel: string.IsNullOrWhiteSpace(rawAccount) ? null : MaskAccountLabel(rawAccount),
                NeedsReview: reviewReasons.Count > 0 || classification == BankMovementClassification.Ambiguous,
                ReviewReasons: reviewReasons,
                ProbableDuplicates: duplicates,
                PotentialReversalPairs: Array.Empty<BankReversalPairMatch>(),
                RawAmount: GetRawAmount(gridRow, mapping))
            {
                RawCells = gridRow.Cells,
                ChargeSignRefusal = signRefusal
            });
            parsedPrimaryDates.Add(primaryDate);
        }

        // Second pass: detect within-file probable duplicates AND opposite-sign reversal/refund pairs
        var rowTokenSets = rows.Select(r => ExtractMeaningfulTokens(r.ProposedConcept + " " + r.RawNotes)).ToList();

        for (int i = 0; i < rows.Count; i++)
        {
            var r1 = rows[i];
            if (!r1.AbsoluteAmount.HasValue || r1.AbsoluteAmount.Value <= 0 || !r1.SignedAmount.HasValue)
                continue;

            var extraDupes = new List<BankDuplicateMatch>(r1.ProbableDuplicates);
            var extraReversals = new List<BankReversalPairMatch>(r1.PotentialReversalPairs);
            var extraReasons = new List<string>(r1.ReviewReasons);
            bool addedWithinFileDupe = false;
            bool addedReversalPair = false;

            for (int j = 0; j < rows.Count; j++)
            {
                if (i == j) continue;
                var r2 = rows[j];
                if (!r2.AbsoluteAmount.HasValue || !r2.SignedAmount.HasValue) continue;

                bool sameAmount = Math.Abs(r1.AbsoluteAmount.Value - r2.AbsoluteAmount.Value) <= 0.01m;
                bool sameCurrency = string.Equals(r1.Currency, r2.Currency, StringComparison.OrdinalIgnoreCase);
                if (!sameAmount || !sameCurrency)
                    continue;

                // Without knowing which sign the charges have, two rows are compared with the signs written in the file.
                var (amount1, amount2) = (r1.SignedAmount.Value, r2.SignedAmount.Value);
                if (r1.ChargeSignRefusal is { IsSignUnknown: true } unknown1 && r2.ChargeSignRefusal is { IsSignUnknown: true } unknown2)
                    (amount1, amount2) = (unknown1.WrittenAmount, unknown2.WrittenAmount);

                bool sameSign = Math.Sign(amount1) == Math.Sign(amount2);
                bool oppositeSign = Math.Sign(amount1) == -Math.Sign(amount2);
                bool sameDate = !string.IsNullOrEmpty(r1.OperationDate) && r1.OperationDate == r2.OperationDate;
                bool conceptOverlap = HasTokenOverlap(rowTokenSets[i], rowTokenSets[j]);

                if (sameSign && (sameDate || conceptOverlap))
                {
                    extraDupes.Add(GradeWithinFile(sameDate, conceptOverlap, r2));
                    addedWithinFileDupe = true;
                }
                else if (oppositeSign && conceptOverlap)
                {
                    int? daysApart = null;
                    if (parsedPrimaryDates[i].HasValue && parsedPrimaryDates[j].HasValue)
                    {
                        daysApart = Math.Abs((parsedPrimaryDates[i]!.Value - parsedPrimaryDates[j]!.Value).Days);
                    }

                    if (!daysApart.HasValue || daysApart.Value <= ReversalPairMaxDaysApart)
                    {
                        var daysText = daysApart.HasValue ? $"{daysApart.Value} day(s) apart" : "date difference unknown";
                        extraReversals.Add(new BankReversalPairMatch(
                            PairedSourceRowIndex: r2.SourceRowIndex,
                            PairedSignedAmount: amount2,
                            PairedOperationDate: r2.OperationDate,
                            PairedConcept: r2.ProposedConcept,
                            DaysApart: daysApart,
                            Reason: $"Opposite-sign movement ({amount2:+0.00;-0.00} {r2.Currency}) in row {r2.SourceRowIndex} with matching merchant/concept ({daysText}); possible refund, reversal, or authorization release — review explicitly."));
                        addedReversalPair = true;
                    }
                }
            }

            if (addedWithinFileDupe)
            {
                extraReasons.Add("Probable duplicate or recurring charge within the same statement file; neither row was discarded.");
            }
            if (addedReversalPair)
            {
                extraReasons.Add("Potential opposite-sign reversal/refund pair detected in the same statement; review whether both rows cancel out.");
            }

            if (addedWithinFileDupe || addedReversalPair)
            {
                rows[i] = r1 with
                {
                    NeedsReview = true,
                    ReviewReasons = extraReasons,
                    ProbableDuplicates = extraDupes,
                    PotentialReversalPairs = extraReversals
                };
            }
        }

        bool hasMultipleAccounts = detectedAccounts.Count > 1;
        if (hasMultipleAccounts)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var reasons = new List<string>(rows[i].ReviewReasons)
                {
                    "Multiple accounts detected in statement; verify property assignment before confirming."
                };
                rows[i] = rows[i] with { NeedsReview = true, ReviewReasons = reasons };
            }
        }

        // Apply explicit (never silent) relevance view filter
        var filteredRows = appliedFilter switch
        {
            "LikelyPropertyExpense" => rows.Where(r => r.PropertyRelevance == BankPropertyRelevance.LikelyPropertyExpense).ToList(),
            "UncertainRequiresReview" => rows.Where(r => r.PropertyRelevance == BankPropertyRelevance.UncertainRequiresReview).ToList(),
            "CandidateExpensesOnly" => rows.Where(r => r.Classification == BankMovementClassification.CandidateExpense).ToList(),
            _ => rows
        };

        var summary = new BankImportPreviewSummary(
            TotalDataRows: rows.Count,
            ReturnedRows: filteredRows.Count,
            CandidateExpenses: rows.Count(r => r.Classification == BankMovementClassification.CandidateExpense),
            LikelyPropertyExpenses: rows.Count(r => r.PropertyRelevance == BankPropertyRelevance.LikelyPropertyExpense),
            UncertainRelevanceExpenses: rows.Count(r => r.PropertyRelevance == BankPropertyRelevance.UncertainRequiresReview),
            IncomeOrCredits: rows.Count(r => r.Classification == BankMovementClassification.IncomeOrCredit),
            InternalTransfers: rows.Count(r => r.Classification == BankMovementClassification.InternalTransfer),
            RefundsOrReversals: rows.Count(r => r.Classification == BankMovementClassification.RefundOrReversal),
            AmbiguousRows: rows.Count(r => r.Classification == BankMovementClassification.Ambiguous),
            NonEurRows: rows.Count(r => r.IsNonEur),
            RowsNeedingReview: rows.Count(r => r.NeedsReview),
            RowsWithProbableDuplicates: rows.Count(r => r.ProbableDuplicates.Count > 0),
            RowsWithPotentialReversalPairs: rows.Count(r => r.PotentialReversalPairs.Count > 0));

        var epistemicNotices = new List<string>
        {
            "Read-only preview: no expenses were created and no changes were written to SQLite or local configuration.",
            "Bank operation and value dates do not establish utility consumption periods or invoice issue dates, and dates are never altered automatically.",
            "Probable duplicates and opposite-sign reversal pairs are flagged as review evidence and are never discarded or reclassified silently.",
            "Bank statements may mix personal and property movements: never assume all debit rows belong to the selected property."
        };
        if (hasMultipleAccounts)
        {
            epistemicNotices.Add("Multiple account labels were detected in this export; confirm which rows belong to the selected property.");
        }

        return new BankImportPreviewResult(
            Ok: true,
            ErrorCode: null,
            ErrorMessage: null,
            PropertyId: options.PropertyId,
            PropertyName: propertyName,
            SourceFileName: fileName,
            Format: workbook.Format,
            SelectedSheet: selectedSheet.SheetName,
            AvailableSheets: availableSheets,
            HeaderRowIndex: headerDetection.HeaderSourceRowIndex,
            HeaderSignature: headerDetection.HeaderSignature,
            StatementGeneratedDate: statementGeneratedDateStr,
            StatementGeneratedDateSource: statementGeneratedDateSource,
            AppliedRelevanceFilter: appliedFilter,
            DetectedColumns: headerDetection.DetectedColumns,
            AppliedMapping: mapping,
            MatchedSavedMappingId: headerDetection.MatchedSavedMappingId,
            MatchedSavedMappingName: headerDetection.MatchedSavedMappingName,
            MappingNeedsReview: headerDetection.MappingNeedsReview,
            MappingReviewReasons: headerDetection.MappingReviewReasons,
            HasMultipleAccounts: hasMultipleAccounts,
            DetectedAccountLabels: detectedAccounts.OrderBy(a => a).ToList(),
            DatePolicyNotice: "Operation date is used by default to propose the operational (Year, Month); value date is preserved as additional metadata. Both can be reviewed and the operational month can be overridden before any future import.",
            EpistemicNotices: epistemicNotices,
            Summary: summary,
            Rows: filteredRows);
    }

    private static string? NormalizeRelevanceFilter(string? rawFilter)
    {
        if (string.IsNullOrWhiteSpace(rawFilter))
            return "All";

        return rawFilter.Trim().ToLowerInvariant() switch
        {
            "all" => "All",
            "likelypropertyexpense" => "LikelyPropertyExpense",
            "uncertainrequiresreview" => "UncertainRequiresReview",
            "candidateexpensesonly" => "CandidateExpensesOnly",
            _ => null
        };
    }

    private static readonly string[] ExplicitGenerationDateCues =
    {
        "generado", "generacion", "fecha informe", "fecha de informe", "fecha de emision", "emitido",
        "exportado", "descargado", "ultimos movimientos", "generated", "report date", "created", "exported"
    };

    private static (DateTime? Date, string? SourceLabel) ExtractStatementGeneratedDate(
        BankSheetGrid sheet,
        int headerRowPositionInGrid)
    {
        if (headerRowPositionInGrid <= 0)
            return (null, null);

        DateTime? best = null;
        string? bestSource = null;

        for (int i = 0; i < headerRowPositionInGrid; i++)
        {
            var row = sheet.Rows[i];
            var rowText = string.Join(" ", row.Cells.Where(c => !string.IsNullOrWhiteSpace(c)));
            var normRowText = NormalizeForMatching(rowText);

            // Require an explicit generation/report-date cue so filter/query range dates (e.g. "Desde/Hasta")
            // or filenames are never mistakenly treated as a statement generation date.
            if (!ExplicitGenerationDateCues.Any(cue => ContainsWholePhrase(normRowText, cue)))
                continue;

            foreach (var cell in row.Cells)
            {
                if (string.IsNullOrWhiteSpace(cell))
                    continue;

                var matches = EmbeddedDateRegex.Matches(cell);
                foreach (Match m in matches)
                {
                    var parsed = TryParseDate(m.Value);
                    if (parsed.HasValue && (!best.HasValue || parsed.Value > best.Value))
                    {
                        best = parsed.Value;
                        bestSource = $"row {row.SourceRowIndex} pre-header metadata";
                    }
                }
            }
        }

        return (best, bestSource);
    }

    private static BankSheetGrid SelectBestSheet(IReadOnlyList<BankSheetGrid> sheets)
    {
        if (sheets.Count == 1)
            return sheets[0];

        BankSheetGrid best = sheets[0];
        int bestScore = -1;
        foreach (var s in sheets)
        {
            var det = BankColumnMappingDetector.Detect(s);
            int score = s.Rows.Count + (det.MappingNeedsReview ? 0 : 100);
            if (score > bestScore)
            {
                bestScore = score;
                best = s;
            }
        }
        return best;
    }

    private static bool IsEmptyOrSummaryRow(BankSheetRow row, BankColumnMapping mapping)
    {
        if (row.Cells.All(string.IsNullOrWhiteSpace))
            return true;

        var firstNonEmpty = row.Cells.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim() ?? string.Empty;
        var norm = NormalizeForMatching(firstNonEmpty);
        if (norm is "total" or "totales" or "subtotal" or "resumen" or "saldo final" or "saldo inicial" or "ending balance" or "opening balance")
            return true;

        var opDate = GetCell(row, mapping.OperationDateColumnIndex);
        var valDate = GetCell(row, mapping.ValueDateColumnIndex);
        var amount = GetCell(row, mapping.AmountColumnIndex);
        var debit = GetCell(row, mapping.DebitColumnIndex);
        var credit = GetCell(row, mapping.CreditColumnIndex);
        var concept = GetCell(row, mapping.ConceptColumnIndex);

        return string.IsNullOrWhiteSpace(opDate) &&
               string.IsNullOrWhiteSpace(valDate) &&
               string.IsNullOrWhiteSpace(amount) &&
               string.IsNullOrWhiteSpace(debit) &&
               string.IsNullOrWhiteSpace(credit) &&
               string.IsNullOrWhiteSpace(concept);
    }

    private static string GetCell(BankSheetRow row, int? colIndex)
    {
        if (!colIndex.HasValue || colIndex.Value < 0 || colIndex.Value >= row.Cells.Count)
            return string.Empty;
        return row.Cells[colIndex.Value].Trim();
    }

    private static DateTime? TryParseDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        // Strip time suffix if present (e.g. "2026-12-03 00:00:00" or "03/12/2026 14:22")
        var spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx > 0 && trimmed.Length > 10)
            trimmed = trimmed[..spaceIdx];

        if (DateTime.TryParseExact(trimmed, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact.Date;

        // Excel serial number fallback if a cell lacked a date style (floor to avoid fractional-time shift)
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) &&
            serial >= 36526 && serial <= 73050) // 2000-01-01 to 2099-12-31
        {
            return DateTime.FromOADate(Math.Floor(serial)).Date;
        }

        return null;
    }

    private static (decimal? SignedAmount, string? CurrencyHint, string? Error) ParseRowAmount(
        BankSheetRow row,
        BankColumnMapping mapping)
    {
        if (mapping.DebitColumnIndex.HasValue || mapping.CreditColumnIndex.HasValue)
        {
            var rawDebit = GetCell(row, mapping.DebitColumnIndex);
            var rawCredit = GetCell(row, mapping.CreditColumnIndex);

            bool hasDebit = !string.IsNullOrWhiteSpace(rawDebit);
            bool hasCredit = !string.IsNullOrWhiteSpace(rawCredit);

            if (hasDebit && hasCredit)
            {
                var d = TryParseDecimal(rawDebit, out var dVal, out var dCur);
                var c = TryParseDecimal(rawCredit, out var cVal, out var cCur);
                if (d && c && Math.Abs(dVal) > 0 && Math.Abs(cVal) > 0)
                    return (null, dCur ?? cCur, "Both debit and credit columns contain non-zero values.");
                if (d && Math.Abs(dVal) > 0)
                    return (-Math.Abs(dVal), dCur, null);
                if (c && Math.Abs(cVal) > 0)
                    return (Math.Abs(cVal), cCur, null);
                return (0m, dCur ?? cCur, "Amount is zero.");
            }

            if (hasDebit)
            {
                if (TryParseDecimal(rawDebit, out var dVal, out var dCur))
                    return (-Math.Abs(dVal), dCur, null);
                return (null, null, $"Could not parse debit amount '{rawDebit}'.");
            }

            if (hasCredit)
            {
                if (TryParseDecimal(rawCredit, out var cVal, out var cCur))
                    return (Math.Abs(cVal), cCur, null);
                return (null, null, $"Could not parse credit amount '{rawCredit}'.");
            }
        }

        if (mapping.AmountColumnIndex.HasValue)
        {
            var rawAmount = GetCell(row, mapping.AmountColumnIndex);
            if (string.IsNullOrWhiteSpace(rawAmount))
                return (null, null, "Amount cell is empty.");

            if (TryParseDecimal(rawAmount, out var val, out var cur))
            {
                var signed = mapping.DebitIsNegative ? val : -val;
                return (signed, cur, null);
            }

            return (null, null, $"Could not parse amount '{rawAmount}'.");
        }

        return (null, null, "No amount or debit/credit column mapped.");
    }

    // Text of the cell from which ParseRowAmount takes a charge.
    private static string GetRawAmount(BankSheetRow row, BankColumnMapping mapping)
    {
        var rawDebit = GetCell(row, mapping.DebitColumnIndex);
        if (!string.IsNullOrWhiteSpace(rawDebit))
            return rawDebit;
        var rawCredit = GetCell(row, mapping.CreditColumnIndex);
        return !string.IsNullOrWhiteSpace(rawCredit) ? rawCredit : GetCell(row, mapping.AmountColumnIndex);
    }

    public static bool TryParseDecimal(string raw, out decimal value, out string? currencyHint)
    {
        value = 0m;
        currencyHint = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim();
        var curMatch = TrailingCurrencyRegex.Match(s);
        if (curMatch.Success)
        {
            currencyHint = curMatch.Value.ToUpperInvariant() switch
            {
                "€" or "EURO" or "EUROS" => "EUR",
                "$" => "USD",
                "£" => "GBP",
                var code => code
            };
            s = TrailingCurrencyRegex.Replace(s, string.Empty).Trim();
        }

        // Handle accounting parentheses: (123.45) -> -123.45
        bool isNegativeParen = s.StartsWith('(') && s.EndsWith(')');
        if (isNegativeParen)
            s = s[1..^1].Trim();

        s = s.Replace("\u00A0", string.Empty).Replace(" ", string.Empty);

        int lastDot = s.LastIndexOf('.');
        int lastComma = s.LastIndexOf(',');
        // The sign after the number, as in "49,07-", is not one of its decimals.
        int trailingSign = s.EndsWith('-') || s.EndsWith('+') ? 1 : 0;

        if (lastDot >= 0 && lastComma >= 0)
        {
            if (lastComma > lastDot)
            {
                // European: 1.234,56 -> 1234.56
                s = s.Replace(".", string.Empty).Replace(',', '.');
            }
            else
            {
                // US: 1,234.56 -> 1234.56
                s = s.Replace(",", string.Empty);
            }
        }
        else if (lastComma >= 0)
        {
            int digitsAfter = s.Length - lastComma - 1 - trailingSign;
            int commaCount = s.Count(c => c == ',');
            if (commaCount == 1 && digitsAfter is >= 1 and <= 2)
                s = s.Replace(',', '.');
            else
                s = s.Replace(",", string.Empty);
        }
        else if (lastDot >= 0)
        {
            int dotCount = s.Count(c => c == '.');
            int digitsAfter = s.Length - lastDot - 1;
            if (dotCount > 1 || (digitsAfter == 3 && trailingSign == 0 && s.Length > 4))
                s = s.Replace(".", string.Empty);
        }

        if (!decimal.TryParse(s, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
            return false;

        if (isNegativeParen)
            value = -Math.Abs(value);

        return true;
    }

    private static string NormalizeCurrency(string rawCurrency, string? amountCurrencyHint)
    {
        var candidate = !string.IsNullOrWhiteSpace(rawCurrency) ? rawCurrency.Trim() : (amountCurrencyHint ?? "EUR");
        return candidate.ToUpperInvariant() switch
        {
            "€" or "EURO" or "EUROS" or "" => "EUR",
            "$" => "USD",
            "£" => "GBP",
            var code => code
        };
    }

    /// <summary>
    /// Returns the currency other than EUR of a cell that contains only a currency, or an amount with its currency.
    /// Otherwise null: a currency code or name inside a longer text does not count. A name is returned as written,
    /// without accents, because "pesos" or "dolares" do not say which ones.
    /// </summary>
    internal static string? FindForeignCurrency(string cell)
    {
        string? foreign = null;
        foreach (Match match in CurrencyWordRegex.Matches(NormalizeForMatching(cell)))
        {
            var symbol = match.Groups["symbol"];
            var currency = NormalizeCurrency(symbol.Success ? symbol.Value : match.Value, null);
            if (currency == "EUR")
                continue;
            if (!symbol.Success && !match.Groups["name"].Success && !ForeignCurrencyCodes.Contains(currency))
                return null;
            foreign ??= currency;
        }
        return foreign;
    }

    private static BankMovementClassification ClassifyMovement(
        decimal? signedAmount,
        string combinedText,
        bool isNonEur,
        bool hasValidDate,
        ChargeSignRefusal? signRefusal,
        List<string> reviewReasons)
    {
        if (!signedAmount.HasValue || signedAmount.Value == 0m || !hasValidDate)
        {
            if (signRefusal != null)
                reviewReasons.Add(signRefusal.Message);
            return BankMovementClassification.Ambiguous;
        }

        var byKeywords = ClassifyByKeywords(combinedText);
        if (byKeywords == BankMovementClassification.InternalTransfer)
        {
            reviewReasons.Add("Detected internal transfer keywords; not treated as a tenant expense.");
            return BankMovementClassification.InternalTransfer;
        }

        if (byKeywords == BankMovementClassification.RefundOrReversal)
        {
            reviewReasons.Add("Detected refund/reversal keywords; review whether this offsets an existing expense.");
            return BankMovementClassification.RefundOrReversal;
        }

        if (signRefusal != null)
        {
            reviewReasons.Add(signRefusal.Message);
            if (signRefusal.IsSignUnknown)
                return BankMovementClassification.Ambiguous;
            return signRefusal.IsIncome
                ? BankMovementClassification.IncomeOrCredit
                : BankMovementClassification.RefundOrReversal;
        }

        if (signedAmount.Value > 0m)
        {
            var norm = NormalizeForMatching(combinedText);
            if (!IncomeKeywords.Any(k => ContainsWholePhrase(norm, k)))
                reviewReasons.Add("Positive amount (credit/inflow); excluded from expense candidates.");
            return BankMovementClassification.IncomeOrCredit;
        }

        // Negative amount (outflow)
        if (isNonEur)
            return BankMovementClassification.Ambiguous;

        return BankMovementClassification.CandidateExpense;
    }

    /// <summary>Returns InternalTransfer or RefundOrReversal when the text says so; otherwise null.</summary>
    internal static BankMovementClassification? ClassifyByKeywords(string text)
    {
        var norm = NormalizeForMatching(text);
        if (TransferKeywordsRegex.IsMatch(norm))
            return BankMovementClassification.InternalTransfer;
        if (RefundKeywordsRegex.IsMatch(norm))
            return BankMovementClassification.RefundOrReversal;
        return null;
    }

    /// <summary>Whole phrases of a normalized text, with any spaces between words and each word in singular or plural.</summary>
    private static Regex BuildKeywordsRegex(params string[] keywords)
    {
        var phrases = keywords.Select(k => string.Join(@"\s+", k.Split(' ').Select(word => $"{word}(?:e?s)?")));
        return new Regex(
            $"(?<![a-z0-9])(?:{string.Join('|', phrases)})(?![a-z0-9])",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    /// <summary>Grades one charge against the expenses already stored for the property.</summary>
    internal static List<BankDuplicateMatch> GradeAgainstExistingExpenses(
        int propertyId,
        decimal absAmount,
        int year,
        int month,
        HashSet<string> rowTokens,
        IReadOnlyList<ExpenseInvoice> existingPropertyExpenses)
    {
        var duplicates = new List<BankDuplicateMatch>();
        foreach (var existing in existingPropertyExpenses)
        {
            if (existing.PropertyId != propertyId)
                continue;

            bool amountMatch = Math.Abs(existing.Amount - absAmount) <= 0.01m;
            if (!amountMatch)
                continue;

            int monthDiff = Math.Abs((existing.Year * 12 + existing.Month) - (year * 12 + month));
            if (monthDiff > 1)
                continue;

            var existingTokens = ExtractMeaningfulTokens(existing.Concept + " " + existing.Notes);
            bool conceptOverlap = HasTokenOverlap(rowTokens, existingTokens);

            // Do not flag unrelated concepts in an adjacent month as duplicates
            if (monthDiff == 1 && !conceptOverlap)
                continue;

            var strength = GradeStrength(monthDiff == 0, conceptOverlap);
            var reason = strength switch
            {
                BankDuplicateMatchStrength.Strong =>
                    $"Strong match: existing expense #{existing.Id} ('{existing.Concept}') in {existing.Year}-{existing.Month:D2} has same amount {existing.Amount:0.00} € and overlapping concept.",
                BankDuplicateMatchStrength.Moderate =>
                    $"Moderate match: existing expense #{existing.Id} ('{existing.Concept}') in adjacent month {existing.Year}-{existing.Month:D2} has same amount {existing.Amount:0.00} € and overlapping concept.",
                _ =>
                    $"Weak amount-only coincidence: existing expense #{existing.Id} ('{existing.Concept}') in {existing.Year}-{existing.Month:D2} has same amount {existing.Amount:0.00} € but different concept (not certainty)."
            };

            duplicates.Add(new BankDuplicateMatch(
                Kind: BankDuplicateKind.ExistingDatabaseExpense,
                MatchStrength: strength,
                ExistingExpenseId: existing.Id,
                OtherSourceRowIndex: null,
                MatchedAmount: existing.Amount,
                MatchedYear: existing.Year,
                MatchedMonth: existing.Month,
                MatchedConcept: existing.Concept,
                ConceptOverlap: conceptOverlap,
                Reason: reason));
        }

        return duplicates;
    }

    /// <summary>
    /// Describes the match with another row of the same file that has the same amount, currency and sign,
    /// and also the same date, an overlapping concept, or both.
    /// </summary>
    internal static BankDuplicateMatch GradeWithinFile(bool sameDate, bool conceptOverlap, BankPreviewRow other)
    {
        var otherAmount = other.AbsoluteAmount.GetValueOrDefault();
        var strength = GradeStrength(sameDate, conceptOverlap);
        var reason = strength switch
        {
            BankDuplicateMatchStrength.Strong =>
                $"Row {other.SourceRowIndex} has same date, concept, and amount {otherAmount:0.00} {other.Currency} (may still be two legitimate identical charges).",
            BankDuplicateMatchStrength.Moderate =>
                $"Row {other.SourceRowIndex} has same concept and amount {otherAmount:0.00} {other.Currency} on a different date (may be a recurring charge).",
            _ =>
                $"Weak amount-only coincidence with row {other.SourceRowIndex} on same date ({otherAmount:0.00} {other.Currency}, concepts differ)."
        };

        return new BankDuplicateMatch(
            Kind: BankDuplicateKind.WithinFileDuplicate,
            MatchStrength: strength,
            ExistingExpenseId: null,
            OtherSourceRowIndex: other.SourceRowIndex,
            MatchedAmount: otherAmount,
            MatchedYear: other.ProposedOperationalYear,
            MatchedMonth: other.ProposedOperationalMonth,
            MatchedConcept: other.ProposedConcept,
            ConceptOverlap: conceptOverlap,
            Reason: reason);
    }

    private static BankDuplicateMatchStrength GradeStrength(bool sameTime, bool conceptOverlap) =>
        (sameTime, conceptOverlap) switch
        {
            (true, true) => BankDuplicateMatchStrength.Strong,
            (false, true) => BankDuplicateMatchStrength.Moderate,
            _ => BankDuplicateMatchStrength.WeakAmountOnly
        };

    private static (ExpenseCategory? Category, string? Evidence) MatchCategoryWithEvidence(
        string combinedText,
        IReadOnlyList<ExpenseCategory> categories)
    {
        if (string.IsNullOrWhiteSpace(combinedText) || categories.Count == 0)
            return (null, null);

        var normText = NormalizeForMatching(combinedText);
        var matches = new List<(ExpenseCategory Category, string Evidence)>();

        foreach (var cat in categories)
        {
            var normCat = NormalizeForMatching(cat.Name);
            if (string.IsNullOrWhiteSpace(normCat))
                continue;

            // 1. Whole-phrase match on full category name (if not a generic stop-word)
            if (normCat.Length >= 3 && !StopWords.Contains(normCat) && ContainsWholePhrase(normText, normCat))
            {
                matches.Add((cat, $"Matched category name '{cat.Name}' as whole phrase."));
                continue;
            }

            // 2. Whole-word hint group match (category must trigger group by whole word, e.g. "gas" will NOT match "gastos")
            foreach (var group in CategoryHintGroups)
            {
                var catTrigger = group.CategoryTriggers.FirstOrDefault(t => ContainsWholePhrase(normCat, t));
                if (catTrigger == null)
                    continue;

                var movKeyword = group.MovementKeywords.FirstOrDefault(k => ContainsWholePhrase(normText, k));
                if (movKeyword != null)
                {
                    matches.Add((cat, $"Matched whole-word keyword '{movKeyword}' for category '{cat.Name}'."));
                    break;
                }
            }
        }

        // Only auto-suggest when there is a single unambiguous category match
        return matches.Count == 1 ? matches[0] : (null, null);
    }

    private static bool ContainsWholePhrase(string normalizedHaystack, string normalizedPhrase)
    {
        if (string.IsNullOrWhiteSpace(normalizedHaystack) || string.IsNullOrWhiteSpace(normalizedPhrase))
            return false;

        return Regex.IsMatch(
            normalizedHaystack,
            $@"(?<![a-z0-9]){Regex.Escape(normalizedPhrase)}(?![a-z0-9])",
            RegexOptions.CultureInvariant);
    }

    internal static HashSet<string> ExtractMeaningfulTokens(string? text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
            return tokens;

        var norm = NormalizeForMatching(text);
        var parts = Regex.Split(norm, @"[^a-z0-9]+");
        foreach (var p in parts)
        {
            if (p.Length < 3)
                continue;
            if (StopWords.Contains(p))
                continue;
            if (p.All(char.IsDigit))
                continue;
            tokens.Add(p);
        }

        return tokens;
    }

    internal static bool HasTokenOverlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return false;

        foreach (var token in a)
        {
            if (b.Contains(token))
                return true;
        }
        return false;
    }

    private static string BuildProposedConcept(string rawConcept, string rawMovement, string rawNotes)
    {
        if (!string.IsNullOrWhiteSpace(rawConcept))
            return rawConcept.Trim();
        if (!string.IsNullOrWhiteSpace(rawMovement))
            return rawMovement.Trim();
        if (!string.IsNullOrWhiteSpace(rawNotes))
            return rawNotes.Trim();
        return string.Empty;
    }

    private static string MaskAccountLabel(string rawAccount)
    {
        var trimmed = rawAccount.Trim();
        if (trimmed.Length <= 4)
            return trimmed;
        return "****" + trimmed[^4..];
    }

    private static string ComputeRowFingerprint(
        string sheetName,
        int sourceRowIndex,
        string? opDate,
        string? valDate,
        decimal? signedAmount,
        string currency,
        string concept)
    {
        var canonical = $"{sheetName}|{sourceRowIndex}|{opDate}|{valDate}|{signedAmount?.ToString("0.00", CultureInfo.InvariantCulture)}|{currency}|{NormalizeForMatching(concept)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private static string NormalizeForMatching(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var formD = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString();
    }
}
