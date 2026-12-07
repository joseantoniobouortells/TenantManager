using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using TenantManager.Core.Services.BankImport;
using TenantManager.Core.Services.Payments;

namespace TenantManager.Mcp;

[McpServerToolType]
public sealed class TenantManagerMcpTools
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ReadOnlyDatabaseFactory _dbFactory;

    public TenantManagerMcpTools(ReadOnlyDatabaseFactory dbFactory)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    }

    [McpServerTool(
        Name = "list_properties",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Lists minimal property identifiers (id and name) available in the local TenantManager database (read-only).")]
    public string ListProperties()
    {
        using var scope = _dbFactory.OpenReadOnly();
        var properties = scope.Context.Properties
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .Select(p => new { id = p.Id, name = p.Name })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            ok = true,
            count = properties.Count,
            properties
        }, JsonOptions);
    }

    [McpServerTool(
        Name = "list_tenants",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Lists minimal tenant identifiers (id, propertyId, fullName) strictly scoped to a single propertyId (read-only).")]
    public string ListTenants(
        [Description("Positive numeric ID of the property to list tenants for.")] int propertyId)
    {
        if (propertyId <= 0)
        {
            return SerializeError("invalid_property_id", "propertyId must be a positive integer.");
        }

        using var scope = _dbFactory.OpenReadOnly();
        bool propertyExists = scope.Context.Properties
            .AsNoTracking()
            .Any(p => p.Id == propertyId);

        if (!propertyExists)
        {
            return SerializeError("property_not_found", $"Property with id={propertyId} was not found.");
        }

        var tenants = scope.Context.Tenants
            .AsNoTracking()
            .Where(t => t.PropertyId == propertyId)
            .OrderBy(t => t.Id)
            .Select(t => new { id = t.Id, propertyId = t.PropertyId, fullName = t.FullName })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            ok = true,
            propertyId,
            count = tenants.Count,
            tenants
        }, JsonOptions);
    }

    [McpServerTool(
        Name = "explain_charge",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Deterministically explains how a tenant's monthly rental charge is calculated for an unambiguous (propertyId, tenantId, year, month) using TenantManager.Core (read-only). " +
        "For persisted historical payments, returns stored totals only by default; set includeCurrentRecalculation=true to explicitly include a clearly labeled reference recalculation using current rules and data.")]
    public string ExplainCharge(
        [Description("Positive numeric ID of the property.")] int propertyId,
        [Description("Positive numeric ID of the tenant belonging to propertyId.")] int tenantId,
        [Description("Billing year (2000 to 2100).")] int year,
        [Description("Billing month (1 to 12).")] int month,
        [Description("Optional. For persisted historical payments, set true to also include a clearly labeled reference recalculation using current contracts and invoices. Defaults to false.")] bool includeCurrentRecalculation = false,
        [Description("Optional output language for formattedExplanation: 'es' (default) or 'en'.")] string language = "es")
    {
        if (propertyId <= 0)
            return SerializeError("invalid_property_id", "propertyId must be a positive integer.");

        if (tenantId <= 0)
            return SerializeError("invalid_tenant_id", "tenantId must be a positive integer.");

        if (year < 2000 || year > 2100)
            return SerializeError("invalid_year", "year must be between 2000 and 2100.");

        if (month < 1 || month > 12)
            return SerializeError("invalid_month", "month must be between 1 and 12.");

        var normalizedLang = string.IsNullOrWhiteSpace(language) ? "es" : language.Trim().ToLowerInvariant();
        if (normalizedLang != "es" && normalizedLang != "en")
            return SerializeError("invalid_language", "language must be 'es' or 'en'.");

        bool isSpanish = normalizedLang == "es";

        using var scope = _dbFactory.OpenReadOnly();
        bool propertyExists = scope.Context.Properties
            .AsNoTracking()
            .Any(p => p.Id == propertyId);

        if (!propertyExists)
            return SerializeError("property_not_found", $"Property with id={propertyId} was not found.");

        var result = ChargeExplanationService.ExplainFromDb(
            scope.Context,
            propertyId,
            tenantId,
            year,
            month,
            includeCurrentRecalculation);

        if (!result.TenantBelongsToProperty)
        {
            return SerializeError(
                "tenant_not_in_property",
                $"Tenant with id={tenantId} does not belong to property id={propertyId} (or does not exist).");
        }

        var formatted = ChargeExplanationFormatter.Format(result, isSpanish);

        string mode = result.HasPersistedPayment
            ? (result.IsRecalculationIncluded ? "historical_with_opt_in_recalculation" : "historical_stored_only")
            : (result.HasActiveContract ? "pending_proposal" : "no_active_contract");

        object? recalculatedPayload = result.Recalculated == null
            ? null
            : new
            {
                isReferenceRecalculationForHistoricalPayment = result.HasPersistedPayment,
                invoiceOperationalYear = result.Recalculated.InvoiceYear,
                invoiceOperationalMonth = result.Recalculated.InvoiceMonth,
                expensePaymentType = result.Recalculated.Charge.ExpensePaymentType.ToString(),
                expectedRentAmount = result.Recalculated.Charge.ExpectedRentAmount,
                expectedExpenseAmount = result.Recalculated.Charge.ExpectedExpenseAmount,
                requiresExpenseReview = result.Recalculated.Charge.RequiresExpenseReview,
                referenceFullMonthExpenseAmount = result.Recalculated.Charge.ReferenceFullMonthExpenseAmount,
                previousMonthCoveredDays = result.Recalculated.Charge.PreviousMonthCoveredDays,
                previousMonthTotalDays = result.Recalculated.Charge.PreviousMonthTotalDays,
                isMissingPeriodChargeableInvoices = result.Recalculated.IsMissingPeriodChargeableInvoices,
                expenseLines = result.Recalculated.ExpenseLines.Select(l => new
                {
                    invoiceId = l.InvoiceId,
                    categoryId = l.CategoryId,
                    categoryName = l.CategoryName,
                    concept = l.Concept,
                    invoiceAmount = l.InvoiceAmount,
                    appliedPercentage = l.AppliedPercentage,
                    isOverride = l.IsOverride,
                    rawShare = l.RawShare,
                    roundedShare = l.RoundedShare
                }).ToList(),
                excludedInvoices = result.Recalculated.ExcludedInvoices.Select(e => new
                {
                    invoiceId = e.InvoiceId,
                    categoryId = e.CategoryId,
                    categoryName = e.CategoryName,
                    invoiceAmount = e.InvoiceAmount,
                    reason = e.Reason
                }).ToList(),
                subtotal = result.Recalculated.Breakdown.Subtotal,
                priorBalance = result.Recalculated.Breakdown.PriorBalance,
                creditAppliedAmount = result.Recalculated.Breakdown.CreditAppliedAmount,
                remainingCreditAmount = result.Recalculated.Breakdown.RemainingCreditAmount,
                suggestedPaidAmount = result.Recalculated.Breakdown.SuggestedPaidAmount
            };

        object? persistedPayload = result.PersistedPayment == null
            ? null
            : new
            {
                paymentId = result.PersistedPayment.PaymentId,
                expectedRentAmount = result.PersistedPayment.ExpectedRentAmount,
                expectedExpenseAmount = result.PersistedPayment.ExpectedExpenseAmount,
                expectedTotal = result.PersistedPayment.ExpectedTotal,
                paidAmount = result.PersistedPayment.PaidAmount,
                status = result.PersistedPayment.Status.ToString(),
                paidDate = result.PersistedPayment.PaidDate?.ToString("yyyy-MM-dd"),
                notes = result.PersistedPayment.Notes
            };

        return JsonSerializer.Serialize(new
        {
            ok = true,
            mode,
            propertyId = result.PropertyId,
            tenantId = result.TenantId,
            tenantName = result.TenantName,
            year = result.Year,
            month = result.Month,
            language = normalizedLang,
            hasPersistedPayment = result.HasPersistedPayment,
            persistedPayment = persistedPayload,
            hasActiveContract = result.HasActiveContract,
            priorBalanceBeforePeriod = result.PriorBalanceBeforePeriod,
            isRecalculationIncluded = result.IsRecalculationIncluded,
            recalculated = recalculatedPayload,
            notices = result.Notices,
            formattedExplanation = formatted
        }, JsonOptions);
    }

    [McpServerTool(
        Name = "list_expense_categories",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Lists all configured expense categories (id, name, isChargeable) from the local TenantManager database (read-only).")]
    public string ListExpenseCategories()
    {
        using var scope = _dbFactory.OpenReadOnly();
        var categories = scope.Context.ExpenseCategories
            .AsNoTracking()
            .OrderBy(c => c.Id)
            .Select(c => new
            {
                id = c.Id,
                name = c.Name,
                isChargeable = c.IsChargeable
            })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            ok = true,
            count = categories.Count,
            categories
        }, JsonOptions);
    }

    [McpServerTool(
        Name = "list_expenses",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Lists existing expense invoices strictly scoped to a single propertyId, optionally filtered by operational year and/or month (read-only).")]
    public string ListExpenses(
        [Description("Positive numeric ID of the property.")] int propertyId,
        [Description("Optional operational year filter (2000 to 2100).")] int? year = null,
        [Description("Optional operational month filter (1 to 12).")] int? month = null)
    {
        if (propertyId <= 0)
            return SerializeError("invalid_property_id", "propertyId must be a positive integer.");

        if (year.HasValue && (year.Value < 2000 || year.Value > 2100))
            return SerializeError("invalid_year", "year must be between 2000 and 2100.");

        if (month.HasValue && (month.Value < 1 || month.Value > 12))
            return SerializeError("invalid_month", "month must be between 1 and 12.");

        using var scope = _dbFactory.OpenReadOnly();
        bool propertyExists = scope.Context.Properties
            .AsNoTracking()
            .Any(p => p.Id == propertyId);

        if (!propertyExists)
            return SerializeError("property_not_found", $"Property with id={propertyId} was not found.");

        var categories = scope.Context.ExpenseCategories
            .AsNoTracking()
            .ToDictionary(c => c.Id);

        var query = scope.Context.ExpenseInvoices
            .AsNoTracking()
            .Where(e => e.PropertyId == propertyId);

        if (year.HasValue)
            query = query.Where(e => e.Year == year.Value);
        if (month.HasValue)
            query = query.Where(e => e.Month == month.Value);

        var expenses = query
            .OrderByDescending(e => e.Year)
            .ThenByDescending(e => e.Month)
            .ThenBy(e => e.Id)
            .ToList()
            .Select(e =>
            {
                categories.TryGetValue(e.CategoryId, out var cat);
                return new
                {
                    id = e.Id,
                    propertyId = e.PropertyId,
                    categoryId = e.CategoryId,
                    categoryName = cat?.Name ?? string.Empty,
                    isChargeable = cat?.IsChargeable ?? false,
                    year = e.Year,
                    month = e.Month,
                    concept = e.Concept,
                    amount = e.Amount,
                    notes = e.Notes
                };
            })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            ok = true,
            propertyId,
            year,
            month,
            count = expenses.Count,
            expenses
        }, JsonOptions);
    }

    [McpServerTool(
        Name = "preview_bank_statement_import",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Strictly read-only preview of a bank statement (.xlsx, .csv, or .tsv) against a single TenantManager property. " +
        "Detects sheets, non-initial/duplicate headers, dynamic column mapping, movement classification (expense candidate, income, transfer, refund, ambiguous), " +
        "non-EUR currencies (without conversion), and probable duplicates (against existing property expenses and within the file, never silently discarded). " +
        "Provide EITHER filePath (absolute path in Downloads/Desktop/Documents/temp or TENANTMANAGER_BANK_IMPORT_ALLOWED_DIRS) OR fileContentBase64 + fileName. " +
        "NEVER writes to SQLite or local mapping configuration.")]
    public string PreviewBankStatementImport(
        [Description("Positive numeric ID of the target property.")] int propertyId,
        [Description("Optional absolute local path to a .xlsx, .csv, or .tsv statement inside allowed directories. Mutually exclusive with fileContentBase64.")] string? filePath = null,
        [Description("Optional Base64-encoded file bytes (portable when client and server do not share a filesystem path). Requires fileName. Mutually exclusive with filePath.")] string? fileContentBase64 = null,
        [Description("Required when using fileContentBase64 (must end in .xlsx, .csv, or .tsv).")] string? fileName = null,
        [Description("Optional worksheet name for multi-sheet .xlsx files.")] string? sheetName = null,
        [Description("Optional 1-based header row index override.")] int? headerRowIndex = null,
        [Description("Optional JSON BankColumnMapping override for reviewing/correcting detected columns.")] string? mappingOverrideJson = null,
        [Description("Optional target operational year override applied to all preview rows (requires targetOperationalMonth).")] int? targetOperationalYear = null,
        [Description("Optional target operational month override (1..12) applied to all preview rows (requires targetOperationalYear).")] int? targetOperationalMonth = null,
        [Description("Optional JSON array of {sourceRowIndex, year, month} overrides to edit specific rows' operational period in preview.")] string? rowPeriodOverridesJson = null,
        [Description("Optional default categoryId fallback for candidate expenses whose category is otherwise ambiguous.")] int? defaultCategoryId = null,
        [Description("Optional explicit view filter: 'All' (default, never hides rows silently), 'LikelyPropertyExpense', 'UncertainRequiresReview', or 'CandidateExpensesOnly'.")] string? relevanceFilter = null)
    {
        if (propertyId <= 0)
            return SerializeError("invalid_property_id", "propertyId must be a positive integer.");

        bool hasPath = !string.IsNullOrWhiteSpace(filePath);
        bool hasBase64 = !string.IsNullOrWhiteSpace(fileContentBase64);

        if (hasPath == hasBase64)
        {
            return SerializeError(
                "invalid_file_input",
                "Provide exactly one of 'filePath' OR 'fileContentBase64' (with 'fileName').");
        }

        var loadResult = hasPath
            ? BankImportFileAccessGuard.LoadFromLocalPath(filePath!)
            : BankImportFileAccessGuard.LoadFromBase64(fileName ?? string.Empty, fileContentBase64!);

        if (!loadResult.Ok || loadResult.ContentBytes == null)
        {
            return SerializeError(
                loadResult.ErrorCode ?? "file_load_failed",
                loadResult.ErrorMessage ?? "Could not load bank statement file.");
        }

        BankColumnMapping? mappingOverride = null;
        if (!string.IsNullOrWhiteSpace(mappingOverrideJson))
        {
            try
            {
                mappingOverride = JsonSerializer.Deserialize<BankColumnMapping>(mappingOverrideJson, JsonOptions);
            }
            catch (JsonException ex)
            {
                return SerializeError("invalid_mapping_override", $"Invalid mappingOverrideJson: {ex.Message}");
            }
        }

        List<RowOperationalPeriodOverride>? rowPeriodOverrides = null;
        if (!string.IsNullOrWhiteSpace(rowPeriodOverridesJson))
        {
            try
            {
                rowPeriodOverrides = JsonSerializer.Deserialize<List<RowOperationalPeriodOverride>>(rowPeriodOverridesJson, JsonOptions);
            }
            catch (JsonException ex)
            {
                return SerializeError("invalid_row_period_overrides", $"Invalid rowPeriodOverridesJson: {ex.Message}");
            }
        }

        var options = new BankImportPreviewOptions
        {
            PropertyId = propertyId,
            SheetName = sheetName,
            HeaderRowIndexOverride = headerRowIndex,
            MappingOverride = mappingOverride,
            TargetOperationalYear = targetOperationalYear,
            TargetOperationalMonth = targetOperationalMonth,
            RowPeriodOverrides = rowPeriodOverrides,
            DefaultCategoryId = defaultCategoryId,
            RelevanceFilter = relevanceFilter
        };

        using var scope = _dbFactory.OpenReadOnly();
        var preview = BankImportPreviewService.PreviewFromDb(
            scope.Context,
            loadResult.FileName,
            loadResult.ContentBytes,
            options);

        return JsonSerializer.Serialize(preview, JsonOptions);
    }

    [McpServerTool(
        Name = "list_bank_column_mappings",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Lists user-confirmed bank column mapping profiles stored in local TenantManager configuration (outside SQLite, read-only). " +
        "Contains only structural headers and column index mappings — never account numbers, balances, or movements.")]
    public string ListBankColumnMappings()
    {
        var mappings = BankColumnMappingStore.LoadAll();
        return JsonSerializer.Serialize(new
        {
            ok = true,
            count = mappings.Count,
            mappings
        }, JsonOptions);
    }

    [McpServerTool(
        Name = "save_bank_column_mapping",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Explicitly saves a user-confirmed bank statement column mapping profile to local TenantManager configuration (0600 file, separate from SQLite). " +
        "Requires confirmSave=true after the user reviews the preview. NEVER writes to SQLite, NEVER stores expenses, and rejects IBANs, raw account numbers, or email addresses.")]
    public string SaveBankColumnMapping(
        [Description("Short descriptive profile name (e.g., 'Bank A Monthly Export'). Must NOT contain IBANs, account numbers, or personal data.")] string profileName,
        [Description("JSON array of normalized column headers from preview_bank_statement_import detectedColumns[].normalizedHeader.")] string normalizedHeadersJson,
        [Description("JSON BankColumnMapping object confirmed by the user (e.g., from appliedMapping or user-corrected indices).")] string mappingJson,
        [Description("Must be explicitly set to true to confirm saving this local configuration profile.")] bool confirmSave = false)
    {
        if (!confirmSave)
        {
            return SerializeError(
                "confirmation_required",
                "Explicit user confirmation is required: set confirmSave=true only after the user reviews and confirms the column mapping.");
        }

        if (string.IsNullOrWhiteSpace(profileName))
            return SerializeError("invalid_profile_name", "profileName is required.");

        if (string.IsNullOrWhiteSpace(normalizedHeadersJson))
            return SerializeError("invalid_headers", "normalizedHeadersJson must be a non-empty JSON string array.");

        if (string.IsNullOrWhiteSpace(mappingJson))
            return SerializeError("invalid_mapping", "mappingJson must be a valid BankColumnMapping JSON object.");

        List<string>? headers;
        try
        {
            headers = JsonSerializer.Deserialize<List<string>>(normalizedHeadersJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            return SerializeError("invalid_headers", $"Invalid normalizedHeadersJson: {ex.Message}");
        }

        if (headers == null || headers.Count == 0)
            return SerializeError("invalid_headers", "normalizedHeadersJson must contain at least one header.");

        BankColumnMapping? mapping;
        try
        {
            mapping = JsonSerializer.Deserialize<BankColumnMapping>(mappingJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            return SerializeError("invalid_mapping", $"Invalid mappingJson: {ex.Message}");
        }

        if (mapping == null)
            return SerializeError("invalid_mapping", "mappingJson deserialized to null.");

        try
        {
            var saved = BankColumnMappingStore.SaveMapping(profileName, headers, mapping);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                storedOutsideDatabase = true,
                sqliteModified = false,
                profile = saved
            }, JsonOptions);
        }
        catch (ArgumentException ex)
        {
            return SerializeError("invalid_mapping_profile", ex.Message);
        }
        catch (Exception ex)
        {
            return SerializeError("mapping_save_failed", $"Could not save bank column mapping profile: {ex.Message}");
        }
    }

    private static string SerializeError(string errorCode, string message)
    {
        return JsonSerializer.Serialize(new
        {
            ok = false,
            errorCode,
            message
        }, JsonOptions);
    }
}
