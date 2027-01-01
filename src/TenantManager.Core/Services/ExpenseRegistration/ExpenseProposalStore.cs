using System;
using System.Collections.Generic;
using System.Linq;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>How a save ended.</summary>
internal sealed record ExpenseCommitOutcome(
    ExpenseProposalState State,
    IReadOnlyList<ExpenseRowOutcome> Rows,
    string? ReasonCode = null,
    string? Reason = null,
    string? Warning = null);

/// <summary>
/// Proposals in memory and their state changes. The lock only protects short operations, never file or database access.
/// </summary>
internal sealed class ExpenseProposalStore
{
    public const int MaxFinalProposals = 100;

    private sealed class Entry
    {
        public required ExpenseProposal Proposal { get; init; }
        public ExpenseProposalState State { get; set; } = ExpenseProposalState.Proposed;
        public bool IsSaving { get; set; }
        public ExpenseCommitOutcome? Outcome { get; set; }

        public ExpenseProposalStatus ToStatus() => new(
            Proposal,
            State,
            IsSaving,
            Outcome?.Rows ?? Array.Empty<ExpenseRowOutcome>(),
            Outcome?.ReasonCode,
            Outcome?.Reason,
            Outcome?.Warning);
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _finalIds = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConfirmationSlot? _slot;

    public ExpenseProposalStore(Func<DateTimeOffset> clock, ConfirmationSlot? slot = null)
    {
        _clock = clock;
        _slot = slot;
    }

    public ExpenseProposalStatus Add(ExpenseProposalDraft draft, TimeSpan lifetime)
    {
        lock (_sync)
        {
            var now = _clock();
            ExpireDue(now);
            var entry = new Entry
            {
                Proposal = new ExpenseProposal(
                    Guid.NewGuid().ToString("N"),
                    draft.Digest,
                    draft.PropertyId,
                    draft.PropertyName,
                    draft.Source,
                    now,
                    now + lifetime,
                    draft.Rows)
            };
            _entries.Add(entry.Proposal.Id, entry);
            return entry.ToStatus();
        }
    }

    /// <summary>Started is true only for the request that moves the proposal to awaiting confirmation.</summary>
    public (ExpenseRegistrationResult Result, bool Started) RequestConfirmation(string proposalId, string digest)
    {
        lock (_sync)
        {
            var now = _clock();
            ExpireDue(now);
            if (!TryFind(proposalId, out var entry))
                return (NotFound(), false);
            if (!string.Equals(entry.Proposal.Digest, digest, StringComparison.Ordinal))
            {
                return (ExpenseRegistrationResult.Failure(
                    ExpenseRegistrationErrorCodes.DigestMismatch, "The digest does not match the proposal."), false);
            }
            if (entry.State == ExpenseProposalState.Expired)
                return (ExpiredResult(entry), false);
            if (entry.State != ExpenseProposalState.Proposed)
                return (ExpenseRegistrationResult.Success(entry.ToStatus()), false);
            if (_entries.Values.Any(e => e.State == ExpenseProposalState.AwaitingConfirmation) ||
                _slot?.TryAcquire(entry.Proposal.Id, entry.Proposal.ExpiresAt, now) == false)
            {
                return (ExpenseRegistrationResult.Failure(
                    ExpenseRegistrationErrorCodes.ConfirmationInProgress,
                    "Another proposal is awaiting confirmation in the application.",
                    entry.ToStatus()), false);
            }

            entry.State = ExpenseProposalState.AwaitingConfirmation;
            return (ExpenseRegistrationResult.Success(entry.ToStatus()), true);
        }
    }

    public ExpenseRegistrationResult Get(string proposalId)
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            return TryFind(proposalId, out var entry) ? ExpenseRegistrationResult.Success(entry.ToStatus()) : NotFound();
        }
    }

    public ExpenseProposalStatus? GetPending()
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            return _entries.Values.FirstOrDefault(e => e.State == ExpenseProposalState.AwaitingConfirmation)?.ToStatus();
        }
    }

    /// <summary>
    /// Claims the proposal for saving. From then on it cannot be rejected, expired or claimed again.
    /// Without a claim, the result explains the current state.
    /// </summary>
    public (ExpenseProposal? Claimed, ExpenseRegistrationResult Result) TryBeginSave(string proposalId)
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            if (!TryFind(proposalId, out var entry))
                return (null, NotFound());
            if (entry.State == ExpenseProposalState.Expired)
                return (null, ExpiredResult(entry));
            if (entry.State == ExpenseProposalState.Proposed)
            {
                return (null, ExpenseRegistrationResult.Failure(
                    ExpenseRegistrationErrorCodes.ConfirmationRequired,
                    "Registration has not been requested for this proposal.",
                    entry.ToStatus()));
            }
            if (entry.State != ExpenseProposalState.AwaitingConfirmation || entry.IsSaving)
                return (null, ExpenseRegistrationResult.Success(entry.ToStatus()));
            if (_slot?.TryBeginSave(entry.Proposal.Id) == false)
            {
                // It expired after the check above and another proposal is already awaiting confirmation.
                SetFinal(entry, Expired(entry.Proposal));
                return (null, ExpiredResult(entry));
            }

            entry.IsSaving = true;
            return (entry.Proposal, ExpenseRegistrationResult.Success(entry.ToStatus()));
        }
    }

    public ExpenseRegistrationResult CompleteSave(string proposalId, ExpenseCommitOutcome outcome)
    {
        lock (_sync)
        {
            var entry = _entries[proposalId];
            SetFinal(entry, outcome);
            return entry.State == ExpenseProposalState.Expired
                ? ExpiredResult(entry)
                : ExpenseRegistrationResult.Success(entry.ToStatus());
        }
    }

    public ExpenseRegistrationResult Reject(string proposalId)
    {
        lock (_sync)
        {
            ExpireDue(_clock());
            if (!TryFind(proposalId, out var entry))
                return NotFound();
            if (entry.State == ExpenseProposalState.AwaitingConfirmation && !entry.IsSaving)
            {
                SetFinal(entry, NotRegistered(
                    entry.Proposal,
                    ExpenseProposalState.Rejected,
                    ExpenseReasonCodes.RejectedByUser,
                    "The user did not accept the proposal."));
            }
            return ExpenseRegistrationResult.Success(entry.ToStatus());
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

    public static ExpenseCommitOutcome Expired(ExpenseProposal proposal) => NotRegistered(
        proposal,
        ExpenseProposalState.Expired,
        ExpenseRegistrationErrorCodes.ProposalExpired,
        "The proposal expired before it was accepted.");

    public static ExpenseCommitOutcome NotRegistered(
        ExpenseProposal proposal,
        ExpenseProposalState state,
        string reasonCode,
        string reason,
        ExpenseRowOutcomeKind rowOutcome = ExpenseRowOutcomeKind.Skipped) =>
        new(
            state,
            proposal.Rows.Select(r => new ExpenseRowOutcome(r.RowNumber, rowOutcome, null, reasonCode, reason)).ToArray(),
            reasonCode,
            reason);

    private void ExpireDue(DateTimeOffset now)
    {
        var due = _entries.Values
            .Where(e => e.State is ExpenseProposalState.Proposed or ExpenseProposalState.AwaitingConfirmation)
            .Where(e => !e.IsSaving && now >= e.Proposal.ExpiresAt)
            .ToList();
        foreach (var entry in due)
            SetFinal(entry, Expired(entry.Proposal));
    }

    private void SetFinal(Entry entry, ExpenseCommitOutcome outcome)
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

    private static ExpenseRegistrationResult NotFound() =>
        ExpenseRegistrationResult.Failure(ExpenseRegistrationErrorCodes.ProposalNotFound, "The proposal does not exist or was discarded.");

    private static ExpenseRegistrationResult ExpiredResult(Entry entry) =>
        ExpenseRegistrationResult.Failure(
            ExpenseRegistrationErrorCodes.ProposalExpired, "The proposal has expired; create a new one.", entry.ToStatus());
}
