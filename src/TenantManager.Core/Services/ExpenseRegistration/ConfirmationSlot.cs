using System;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// The only place for a proposal that awaits confirmation, shared by the coordinators that receive the same object.
/// The stores call it inside their own lock and it never calls them, so the locks are always taken in the same order.
/// </summary>
public sealed class ConfirmationSlot
{
    private readonly object _sync = new();
    private string? _holderId;
    private DateTimeOffset _expiresAt;
    private bool _isSaving;

    /// <summary>
    /// Takes the place if it is free. An expired holder does not count, even if its store has not noticed it yet;
    /// one that is being saved does.
    /// </summary>
    internal bool TryAcquire(string proposalId, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_holderId != null && (_isSaving || now < _expiresAt))
                return false;

            _holderId = proposalId;
            _expiresAt = expiresAt;
            _isSaving = false;
            return true;
        }
    }

    /// <summary>From here on the place is kept until it is released. False if it expired and another proposal took it.</summary>
    internal bool TryBeginSave(string proposalId)
    {
        lock (_sync)
        {
            if (_holderId != proposalId)
                return false;
            _isSaving = true;
            return true;
        }
    }

    /// <summary>Has no effect if the proposal does not hold the place.</summary>
    internal void Release(string proposalId)
    {
        lock (_sync)
        {
            if (_holderId == proposalId)
                _holderId = null;
        }
    }
}
