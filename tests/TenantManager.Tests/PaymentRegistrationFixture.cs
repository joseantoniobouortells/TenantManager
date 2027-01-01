using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Payments;
using TenantManager.Core.Services.PaymentRegistration;

namespace TenantManager.Tests;

/// <summary>
/// Payment coordinator over the temporary database, clock and transaction hooks of <see cref="ExpenseFixture"/>.
/// One fictitious tenant with a fixed contract of 320.00 EUR from 2025-01-01 and no end.
/// </summary>
internal sealed class PaymentFixture : IDisposable
{
    public readonly ExpenseFixture Db = new();
    public readonly string AuditPath;
    public readonly int TenantId;
    public readonly int ContractId;
    public readonly PaymentRegistrationOptions Options = new() { IsWriteEnabled = true };
    public PaymentRegistrationCoordinator Coordinator { get; }
    public IPaymentProposalCoordinator Client => Coordinator.Proposals;
    public int PropertyId => Db.PropertyId;

    public PaymentFixture()
    {
        AuditPath = System.IO.Path.Combine(Db.Dir, "payments.jsonl");
        TenantId = AddTenant(PropertyId, "Persona Ficticia Lumen");
        ContractId = AddContract(TenantId, PropertyId, 320m);
        Coordinator = NewCoordinator();
    }

    public PaymentRegistrationCoordinator NewCoordinator() => new(
        () => Db.FactoryBroken ? throw new InvalidOperationException("factory down") : Db.Open(),
        new PaymentAuditLog(AuditPath),
        Options,
        () => Db.Now);

    public static DateTimeOffset Day(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    public int AddTenant(int propertyId, string name)
    {
        var tenant = new Tenant { FullName = name, PropertyId = propertyId };
        Db.Edit(db => db.Tenants.Add(tenant));
        return tenant.Id;
    }

    public int AddContract(
        int tenantId, int propertyId, decimal rent, decimal fixedExpense = 0m,
        DateTimeOffset? start = null, DateTimeOffset? end = null, decimal? variablePercentage = null)
    {
        var contract = new RentalContract
        {
            TenantId = tenantId,
            PropertyId = propertyId,
            MonthlyRent = rent,
            ExpensePaymentType = variablePercentage == null ? ExpensePaymentType.Fixed : ExpensePaymentType.Variable,
            FixedExpenseAmount = fixedExpense,
            VariableExpensePercentage = variablePercentage ?? 0m,
            StartDate = start ?? Day(2025, 1, 1),
            EndDate = end
        };
        Db.Edit(db => db.RentalContracts.Add(contract));
        return contract.Id;
    }

    public void Contract(Action<RentalContract> change) =>
        Db.Edit(db => change(db.RentalContracts.Single(c => c.Id == ContractId)));

    public int AddPayment(
        int month, decimal paid, PaymentStatus status = PaymentStatus.Partial, decimal rent = 320m, decimal expense = 0m,
        int year = 2026, int? tenantId = null, int? propertyId = null, DateTime? date = null, string? notes = null)
    {
        var payment = new MonthlyPayment
        {
            PropertyId = propertyId ?? PropertyId,
            TenantId = tenantId ?? TenantId,
            Year = year,
            Month = month,
            ExpectedRentAmount = rent,
            ExpectedExpenseAmount = expense,
            PaidAmount = paid,
            Status = status,
            PaidDate = date,
            Notes = notes
        };
        Db.Edit(db => db.MonthlyPayments.Add(payment));
        return payment.Id;
    }

    public List<MonthlyPayment> Payments()
    {
        using var db = Db.Open();
        return db.MonthlyPayments.AsNoTracking().OrderBy(p => p.Id).ToList();
    }

    /// <summary>Every stored field of every payment, to prove that nothing changed.</summary>
    public List<string> Snapshot() => Payments().Select(p =>
        FormattableString.Invariant(
            $"{p.Id}|{p.PropertyId}|{p.TenantId}|{p.Year}-{p.Month}|{p.ExpectedRentAmount:0.00}|{p.ExpectedExpenseAmount:0.00}|{p.PaidAmount:0.00}|{(int)p.Status}|{p.PaidDate:O}|{p.Notes}"))
        .ToList();

    public decimal Balance(int? tenantId = null) =>
        TenantBalanceCalculator.CalculateBalance(Payments(), tenantId ?? TenantId, PropertyId);

    public PaymentRequest Request(
        decimal amount = 320m, int month = 12, int year = 2026, string? notes = null, bool allowExcess = false,
        DateOnly? date = null) =>
        new(PropertyId, TenantId, year, month, amount, date ?? new DateOnly(2026, 12, 28), notes, allowExcess);

    public PaymentProposal Propose(PaymentRequest? request = null)
    {
        var result = Client.Propose(request ?? Request());
        Assert.True(result.Ok, Describe(result));
        return result.Status!.Proposal;
    }

    public PaymentProposal Await(PaymentRequest? request = null) => Await(Propose(request));

    public PaymentProposal Await(PaymentProposal proposal)
    {
        var result = Client.RequestRegistration(proposal.Id, proposal.Digest, true);
        Assert.True(result.Ok, Describe(result));
        Assert.Equal(PaymentProposalState.AwaitingConfirmation, result.Status!.State);
        return proposal;
    }

    public PaymentProposalStatus Register(PaymentRequest? request = null)
    {
        var result = Coordinator.Accept(Await(request).Id);
        Assert.True(result.Status?.State == PaymentProposalState.Registered, Describe(result));
        return result.Status!;
    }

    public static string Describe(PaymentRegistrationResult r) =>
        $"{r.ErrorCode}: {r.ErrorMessage} {r.Status?.State} {r.Status?.ReasonCode} {r.Status?.Reason}";

    public void Dispose() => Db.Dispose();
}
