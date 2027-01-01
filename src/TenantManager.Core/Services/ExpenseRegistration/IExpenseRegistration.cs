using System;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// What the MCP server can do: propose, ask for the confirmation window and read the state. It cannot accept.
/// </summary>
public interface IExpenseProposalCoordinator
{
    ExpenseRegistrationResult ProposeStatement(StatementExpenseRequest request);

    ExpenseRegistrationResult ProposeSingle(SingleExpenseRequest request);

    ExpenseRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed);

    ExpenseRegistrationResult GetStatus(string proposalId);
}

/// <summary>What the confirmation window of the application can do.</summary>
public interface IExpenseConfirmationCoordinator
{
    /// <summary>
    /// Raised once when a proposal starts to await confirmation, on the thread of the MCP request.
    /// Handlers must return at once; the window is opened through the UI dispatcher.
    /// </summary>
    event Action<ExpenseProposalStatus>? ConfirmationRequested;

    /// <summary>The proposal that awaits confirmation, or null if there is none or it has expired.</summary>
    ExpenseProposalStatus? GetPendingConfirmation();

    /// <summary>
    /// Registers the proposal. Blocks until the save ends, so call it outside the UI thread.
    /// If it was already resolved, returns its current state without writing.
    /// </summary>
    ExpenseRegistrationResult Accept(string proposalId);

    /// <summary>Rejects the proposal. If it is being saved or was already resolved, returns its current state.</summary>
    ExpenseRegistrationResult Reject(string proposalId);

    /// <summary>
    /// Discards every proposal when the application closes. A save already accepted is not interrupted:
    /// this method waits a few seconds for it to end.
    /// </summary>
    void DiscardAll();
}
