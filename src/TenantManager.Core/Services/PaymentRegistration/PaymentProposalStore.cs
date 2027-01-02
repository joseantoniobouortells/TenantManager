using System;
using System.Collections.Generic;
using System.Linq;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>How a proposal ended.</summary>
internal sealed record PaymentCommitOutcome(
    PaymentProposalState State,
    int? PaymentId = null,
    string? ReasonCode = null,
    string? Reason = null,
    string? Warning = null)
{
    public static readonly PaymentCommitOutcome Expired = new(
        PaymentProposalState.Expired,
        ReasonCode: PaymentRegistrationErrorCodes.ProposalExpired,
        Reason: "The proposal expired before it was accepted.");
}

/// <summary>
/// Proposals in memory and their state changes. The lock only protects short operations, never file or database access.
/// </summary>
internal sealed class PaymentProposalStore
{
    public const int MaxFinalProposals = 100;

    private sealed class Entry
    {
        public required PaymentProposal Proposal { get; init; }
        public PaymentProposalState State { get; set; } = PaymentProposalState.Proposed;
        public bool IsSaving { get; set; }
        public PaymentCommitOutcome? Outcome { get; set; }

        public PaymentProposalStatus ToStatus() => new(
            Proposal, State, IsSaving, Outcome?.PaymentId, Outcome?.ReasonCode, Outcome?.Reason, Outcome?.Warning);
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _finalIds = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConfirmationSlot? _slot;

    public PaymentProposalStore(Func<DateTimeOffset> clock, ConfirmationSlot? slot = null)
    {
        _clock = clock;
        _slot = slot;
    }

    public PaymentProposalStatus Add(PaymentProposalDetails details, TimeSpan lifetime)
    {
        var digest = PaymentProposalBuilder.ComputeDigest(details);
        lock (_sync)
        {
            var now = _clock();
            ExpireDue(now);
            var entry = new Entry
            {
                Proposal = new PaymentProposal(Guid.NewGuid().ToString("N"), digest, now, now + lifetime, details)
            };
            _entries.Add(entry.Proposal.Id, entry);
            return entry.ToStatus();
        }
    }

    /// <summary>Started is true only for the request that moves the proposal to awaiting confirmation.</summary>
    public (PaymentRegistrationResult Result, bool Started) RequestConfirmation(string proposalId, string digest)
    {
        lock (_sync)
        {
            var now = _clock();
            ExpireDue(now);
            if (!TryFind(proposalId, out var entry))
                return (NotFound(), false);
            if (!string.Equals(entry.Proposal.Digest, digest, StringComparison.Ordinal))
            {
                return (PaymentRegistrationResult.Failure(
                    PaymentRegistrationErrorCodes.DigestMismatch, "The digest does not match the proposal."), false);
            }
            if (entry.State == PaymentProposalState.Expired)
                return (ExpiredResult(entry), false);
            if (entry.State != PaymentProposalState.Proposed)
                return (PaymentRegistrationResult.Success(entry.ToStatus()), false);
            if (_entries.Values.Any(e => e.State == PaymentProposalState.AwaitingConfirmation) ||
                _slot?.TryAcquire(entry.Proposal.Id, entry.Proposal.ExpiresAt, now) == false)
            {
                return (PaymentRegistrationResult.Failure(
                    PaymentRegistrationErrorCodes.ConfirmationInProgress,
                    "Another proposal is awaiting confirmation in the application.",
                    entry.ToStatus()), false);
            }

            entry.State = PaymentProposalState.AwaitingConfirmation;
            return (PaymentRegistrationResult.Success(entry.ToStatus()), true);
        }
    }

    public PaymentRegistrationResult Get(string proposalId)
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            return TryFind(proposalId, out var entry) ? PaymentRegistrationResult.Success(entry.ToStatus()) : NotFound();
        }
    }

    public PaymentProposalStatus? GetPending()
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            return _entries.Values.FirstOrDefault(e => e.State == PaymentProposalState.AwaitingConfirmation)?.ToStatus();
        }
    }

    /// <summary>
    /// Claims the proposal for saving. From then on it cannot be rejected, expired or claimed again.
    /// Without a claim, the result explains the current state.
    /// </summary>
    public (PaymentProposal? Claimed, PaymentRegistrationResult Result) TryBeginSave(string proposalId)
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            if (!TryFind(proposalId, out var entry))
                return (null, NotFound());
            if (entry.State == PaymentProposalState.Expired)
                return (null, ExpiredResult(entry));
            if (entry.State == PaymentProposalState.Proposed)
            {
                return (null, PaymentRegistrationResult.Failure(
                    PaymentRegistrationErrorCodes.ConfirmationRequired,
                    "Registration has not been requested for this proposal.",
                    entry.ToStatus()));
            }
            if (entry.State != PaymentProposalState.AwaitingConfirmation || entry.IsSaving)
                return (null, PaymentRegistrationResult.Success(entry.ToStatus()));
            if (_slot?.TryBeginSave(entry.Proposal.Id) == false)
            {
                // It expired after the check above and another proposal is already awaiting confirmation.
                SetFinal(entry, PaymentCommitOutcome.Expired);
                return (null, ExpiredResult(entry));
            }

            entry.IsSaving = true;
            return (entry.Proposal, PaymentRegistrationResult.Success(entry.ToStatus()));
        }
    }

    public PaymentRegistrationResult CompleteSave(string proposalId, PaymentCommitOutcome outcome)
    {
        lock (_sync)
        {
            var entry = _entries[proposalId];
            SetFinal(entry, outcome);
            return entry.State == PaymentProposalState.Expired
                ? ExpiredResult(entry)
                : PaymentRegistrationResult.Success(entry.ToStatus());
        }
    }

    public PaymentRegistrationResult Reject(string proposalId)
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            if (!TryFind(proposalId, out var entry))
                return NotFound();
            if (entry.State == PaymentProposalState.AwaitingConfirmation && !entry.IsSaving)
            {
                SetFinal(entry, new PaymentCommitOutcome(
                    PaymentProposalState.Rejected,
                    ReasonCode: PaymentReasonCodes.RejectedByUser,
                    Reason: "The user did not accept the proposal."));
            }
            return PaymentRegistrationResult.Success(entry.ToStatus());
        }
    }

    public void DiscardAll()
    {
        lock (_sync)
        {
            foreach (var id in _entries.Values.Where(e => !e.IsSaving).Select(e => e.Proposal.Id).ToList())
            {
                _entries.Remove(id);
                _slot?.Release(id);
            }
            _finalIds.Clear();
        }
    }

    private void ExpireDue(DateTimeOffset now)
    {
        var due = _entries.Values
            .Where(e => e.State is PaymentProposalState.Proposed or PaymentProposalState.AwaitingConfirmation)
            .Where(e => !e.IsSaving && now >= e.Proposal.ExpiresAt)
            .ToList();
        foreach (var entry in due)
            SetFinal(entry, PaymentCommitOutcome.Expired);
    }

    private void SetFinal(Entry entry, PaymentCommitOutcome outcome)
    {
        entry.State = outcome.State;
        entry.Outcome = outcome;
        entry.IsSaving = false;
        _slot?.Release(entry.Proposal.Id);

        _finalIds.Enqueue(entry.Proposal.Id);
        while (_finalIds.Count > MaxFinalProposals)
            _entries.Remove(_finalIds.Dequeue());
    }

    private bool TryFind(string? proposalId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Entry? entry)
    {
        entry = null;
        return proposalId != null && _entries.TryGetValue(proposalId, out entry);
    }

    private static PaymentRegistrationResult NotFound() =>
        PaymentRegistrationResult.Failure(
            PaymentRegistrationErrorCodes.ProposalNotFound, "The proposal does not exist or was discarded.");

    private static PaymentRegistrationResult ExpiredResult(Entry entry) =>
        PaymentRegistrationResult.Failure(
            PaymentRegistrationErrorCodes.ProposalExpired, "The proposal has expired; create a new one.", entry.ToStatus());
}
