using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.Payments;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>Validates requests and calculates what the payment leaves. Only reads the database.</summary>
internal sealed class PaymentProposalBuilder
{
    // Values that old versions stored and PaymentStatus no longer names.
    private const PaymentStatus LegacyPending = 0;
    private const PaymentStatus LegacyLate = (PaymentStatus)3;
    private const PaymentStatus LegacyWaived = (PaymentStatus)4;

    private readonly Func<AppDbContext> _dbFactory;
    private readonly Func<DateTimeOffset> _clock;

    public PaymentProposalBuilder(Func<AppDbContext> dbFactory, Func<DateTimeOffset> clock)
    {
        _dbFactory = dbFactory;
        _clock = clock;
    }

    public (PaymentProposalDetails? Details, PaymentRegistrationResult? Error) Build(PaymentRequest request)
    {
        PaymentProposalDetails? details;
        (string Code, string Message)? refusal;
        try
        {
            using var db = _dbFactory();
            (details, refusal) = Evaluate(db, request, _clock());
        }
        catch (Exception)
        {
            return (null, PaymentRegistrationResult.Failure(
                PaymentRegistrationErrorCodes.WriteUnavailable, "The database could not be read."));
        }

        if (details == null)
            return (null, PaymentRegistrationResult.Failure(refusal!.Value.Code, refusal.Value.Message));

        if (details.ExcessAmount > 0m && !details.AllowExcess)
        {
            return (null, PaymentRegistrationResult.Failure(
                PaymentRegistrationErrorCodes.ExceedsPending,
                string.Create(CultureInfo.InvariantCulture,
                    $"The amount exceeds by {details.ExcessAmount:0.00} EUR the {details.PendingBefore:0.00} EUR pending for the month. ") +
                "Debt from other months is not included. Set allowExcess=true only if the user explicitly confirms it."));
        }

        return (details, null);
    }

    /// <summary>
    /// Every check except the excess. The save repeats it inside its transaction and compares the result with the proposal.
    /// </summary>
    public static (PaymentProposalDetails? Details, (string Code, string Message)? Refusal) Evaluate(
        AppDbContext db, PaymentRequest request, DateTimeOffset now)
    {
        static (PaymentProposalDetails?, (string, string)?) Refuse(string code, string message) => (null, (code, message));

        if (request.Year is < 2000 or > 2100)
            return Refuse(PaymentRegistrationErrorCodes.InvalidYear, "year must be between 2000 and 2100.");
        if (request.Month is < 1 or > 12)
            return Refuse(PaymentRegistrationErrorCodes.InvalidMonth, "month must be between 1 and 12.");
        if (request.Amount <= 0m || decimal.Round(request.Amount, 2) != request.Amount)
            return Refuse(PaymentRegistrationErrorCodes.InvalidAmount, "The amount must be greater than zero and have at most two decimals.");
        if (request.PaidDate.Year < 2000)
            return Refuse(PaymentRegistrationErrorCodes.InvalidDate, "The payment date is missing or is before the year 2000.");
        if (request.PaidDate > DateOnly.FromDateTime(now.LocalDateTime))
            return Refuse(PaymentRegistrationErrorCodes.FutureDate, "The payment date cannot be in the future.");

        var property = db.Properties.AsNoTracking().FirstOrDefault(p => p.Id == request.PropertyId);
        if (property == null)
            return Refuse(PaymentRegistrationErrorCodes.PropertyNotFound, $"Property with id={request.PropertyId} was not found.");
        if (!property.IsActive)
            return Refuse(PaymentRegistrationErrorCodes.PropertyInactive, $"Property with id={request.PropertyId} is not active.");

        var tenant = db.Tenants.AsNoTracking().FirstOrDefault(t => t.Id == request.TenantId && t.PropertyId == request.PropertyId);
        if (tenant == null)
            return Refuse(PaymentRegistrationErrorCodes.TenantNotFound, $"Tenant with id={request.TenantId} was not found in the property.");

        // The expected amounts and the contract terms come from the same rows, also when the stored amounts are kept.
        var contracts = db.RentalContracts
            .AsNoTracking()
            .Include(c => c.ExpenseOverrides)
            .Where(c => c.TenantId == tenant.Id && c.PropertyId == property.Id)
            .OrderBy(c => c.Id)
            .ToList();
        var contractIds = contracts.Select(c => c.Id).ToList();
        var extensions = db.RentalContractExtensions
            .AsNoTracking()
            .Where(e => contractIds.Contains(e.RentalContractId))
            .OrderBy(e => e.Id)
            .ToList();
        // Without the attached files.
        var invoices = db.ExpenseInvoices
            .AsNoTracking()
            .Where(i => i.PropertyId == property.Id && i.Year == request.Year && i.Month == request.Month)
            .Select(i => new ExpenseInvoice
            {
                Id = i.Id,
                PropertyId = i.PropertyId,
                CategoryId = i.CategoryId,
                Year = i.Year,
                Month = i.Month,
                Amount = i.Amount
            })
            .ToList();
        var charge = ExpectedChargeCalculator.CalculateForTenantMonth(
            tenant.Id, request.Year, request.Month, contracts, extensions, invoices,
            db.ExpenseCategories.AsNoTracking().ToList());
        if (charge == null)
            return Refuse(PaymentRegistrationErrorCodes.NoContract, "No contract of the tenant covers that month.");

        var tenantPayments = db.MonthlyPayments.AsNoTracking().Where(p => p.TenantId == tenant.Id).ToList();
        var monthPayments = tenantPayments.Where(p => p.Year == request.Year && p.Month == request.Month).ToList();
        var ownPayments = monthPayments.Where(p => p.PropertyId == property.Id).ToList();
        if (ownPayments.Count > 1)
            return Refuse(PaymentRegistrationErrorCodes.AmbiguousPayment, "There is more than one payment of the tenant for that month. Review them in the application.");
        // The database allows one payment per tenant and month in all the properties.
        if (ownPayments.Count == 0 && monthPayments.Count > 0)
            return Refuse(PaymentRegistrationErrorCodes.PaymentInAnotherProperty, "The tenant already has a payment for that month in another property. Review it in the application.");

        var existing = ownPayments.FirstOrDefault();
        switch (existing?.Status)
        {
            case null or LegacyPending or LegacyLate or PaymentStatus.Partial:
                break;
            case PaymentStatus.Paid:
                return Refuse(PaymentRegistrationErrorCodes.AlreadyPaid, "That month is already paid.");
            case LegacyWaived:
                return Refuse(PaymentRegistrationErrorCodes.Waived, "The payment of that month is waived.");
            default:
                return Refuse(PaymentRegistrationErrorCodes.UnsupportedStatus, "The stored payment has an unknown status. Review it in the application.");
        }

        bool keepsExpected = existing?.Status == PaymentStatus.Partial;
        if (charge.RequiresExpenseReview && !keepsExpected)
        {
            return Refuse(
                PaymentRegistrationErrorCodes.ExpenseReviewRequired,
                "The contract covers only part of the previous month, so the expenses must be reviewed by hand. Register this payment in the application.");
        }

        decimal rent = keepsExpected ? existing!.ExpectedRentAmount : charge.ExpectedRentAmount;
        decimal expense = keepsExpected ? existing!.ExpectedExpenseAmount : charge.ExpectedExpenseAmount;
        decimal priorBalance = TenantBalanceCalculator.CalculateBalance(
            tenantPayments, tenant.Id, property.Id, existing?.Id, request.Year, request.Month);
        decimal credit = Math.Max(0m, TenantBalanceCalculator.CalculateBreakdown(rent, expense, priorBalance).CreditAppliedAmount);
        decimal paidBefore = existing?.PaidAmount ?? 0m;
        decimal amount = decimal.Round(request.Amount, 2);
        decimal pendingBefore = Math.Max(0m, rent + expense - credit - paidBefore);
        decimal pendingAfter = Math.Max(0m, pendingBefore - amount);

        var newNotes = ExpenseText.SingleLine(request.Notes) is { Length: > 0 } text ? text : null;
        var notesBefore = existing?.Notes;
        // On its own line: a clean note never contains line breaks.
        var notesAfter = newNotes == null || string.IsNullOrWhiteSpace(notesBefore)
            ? newNotes ?? notesBefore
            : $"{notesBefore}\n{newNotes}";

        return (new PaymentProposalDetails(
            property.Id,
            property.Name,
            tenant.Id,
            tenant.FullName,
            request.Year,
            request.Month,
            existing?.Id,
            rent,
            expense,
            credit,
            paidBefore,
            amount,
            paidBefore + amount,
            pendingBefore,
            pendingAfter,
            Math.Max(0m, amount - pendingBefore),
            request.AllowExcess,
            keepsExpected ? PaymentMonthStatus.Partial : PaymentMonthStatus.Pending,
            pendingAfter == 0m ? PaymentMonthStatus.Paid : PaymentMonthStatus.Partial,
            existing?.PaidDate is DateTime paidDate ? DateOnly.FromDateTime(paidDate) : null,
            request.PaidDate,
            notesBefore,
            newNotes,
            notesAfter)
        {
            // A partial payment that keeps other expenses will not be paid without them.
            IsMissingInvoices = charge.IsMissingInvoices && expense == 0m,
            // With partial coverage of the previous month, the zero of the charge is not a calculated amount.
            CalculatedExpenseAmount = keepsExpected && !charge.RequiresExpenseReview ? charge.ExpectedExpenseAmount : null,
            Existing = existing == null ? null : PaymentValues.From(existing),
            ContractTerms = DescribeTerms(contracts, extensions, request.Year, request.Month)
        }, null);
    }

    public static string ComputeDigest(PaymentProposalDetails details)
    {
        // The whole record is serialized, so a field added to what is shown is always covered.
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            details,
            existing = details.Existing,
            contractTerms = details.ContractTerms
        });
        return Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
    }

    /// <summary>
    /// What the contracts that cover the month say about dates and amounts. It reveals a change of the contract even if
    /// the expected amounts stay the same.
    /// </summary>
    private static string DescribeTerms(
        IEnumerable<RentalContract> contracts, IReadOnlyList<RentalContractExtension> extensions, int year, int month) =>
        JsonSerializer.Serialize(contracts
            .Where(c => ContractCoverageEvaluator.HasCoverageInMonth(c, extensions, year, month))
            .Select(c => new
            {
                c.Id,
                Start = Day(c.StartDate),
                End = Day(c.EndDate),
                Rent = Number(c.MonthlyRent),
                c.ExpensePaymentType,
                Fixed = Number(c.FixedExpenseAmount),
                Percentage = Number(c.VariableExpensePercentage),
                c.RoomId,
                c.GarageSpotId,
                Overrides = c.ExpenseOverrides
                    .OrderBy(o => o.CategoryId)
                    .Select(o => new { o.CategoryId, Percentage = Number(o.Percentage) }),
                Extensions = extensions
                    .Where(e => e.RentalContractId == c.Id)
                    .Select(e => new
                    {
                        e.Id,
                        Start = Day(e.StartDate),
                        End = Day(e.EndDate),
                        Rent = Number(e.MonthlyRent),
                        e.ExpensePaymentType,
                        Fixed = Number(e.FixedExpenseAmount),
                        Percentage = Number(e.VariableExpensePercentage)
                    })
            }));

    private static string? Day(DateTimeOffset? date) => date?.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The same number always gives the same text: 300.0 and 300.00 are equal.
    private static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
