using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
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
