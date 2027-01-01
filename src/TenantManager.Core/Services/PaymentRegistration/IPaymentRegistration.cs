using System;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>
/// What an MCP client can do: propose, ask for the confirmation and read the state. It cannot accept.
/// </summary>
public interface IPaymentProposalCoordinator
{
    PaymentRegistrationResult Propose(PaymentRequest request);

    PaymentRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed);

    PaymentRegistrationResult GetStatus(string proposalId);
}

/// <summary>What the confirmation window of the application can do.</summary>
public interface IPaymentConfirmationCoordinator
{
    /// <summary>
    /// Raised once when a proposal starts to await confirmation, on the thread of the request.
    /// Handlers must return at once.
    /// </summary>
    event Action<PaymentProposalStatus>? ConfirmationRequested;

    /// <summary>The proposal that awaits confirmation, or null if there is none or it has expired.</summary>
    PaymentProposalStatus? GetPendingConfirmation();

    /// <summary>
    /// Registers the payment. Blocks until the save ends, so call it outside the UI thread.
    /// If it was already resolved, returns its current state without writing.
    /// </summary>
    PaymentRegistrationResult Accept(string proposalId);

    /// <summary>Rejects the proposal. If it is being saved or was already resolved, returns its current state.</summary>
    PaymentRegistrationResult Reject(string proposalId);

    /// <summary>
    /// Discards every proposal when the application closes. A save already accepted is not interrupted:
    /// this method waits a few seconds for it to end.
    /// </summary>
    void DiscardAll();
}
