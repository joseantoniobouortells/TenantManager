using System;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.App.Services;

/// <summary>
/// Opens the confirmation window when a proposal asks for it. If the window cannot be opened, rejects the proposal:
/// left pending, it would block the following ones until it expired.
/// </summary>
public sealed class ExpenseConfirmationPresenter
{
    private readonly IExpenseConfirmationCoordinator _coordinator;
    private readonly Action<Action> _postToUi;
    private readonly Action<ExpenseConfirmationViewModel> _show;
    private readonly Action<int>? _expensesChanged;

    /// <param name="postToUi">Queues an action on the UI thread without waiting for it.</param>
    /// <param name="show">Shows the window, on the UI thread, and returns without waiting for the answer.</param>
    /// <param name="expensesChanged">See <see cref="ExpenseConfirmationViewModel"/>.</param>
    public ExpenseConfirmationPresenter(
        IExpenseConfirmationCoordinator coordinator,
        Action<Action> postToUi,
        Action<ExpenseConfirmationViewModel> show,
        Action<int>? expensesChanged = null)
    {
        _coordinator = coordinator;
        _postToUi = postToUi;
        _show = show;
        _expensesChanged = expensesChanged;
        coordinator.ConfirmationRequested += OnConfirmationRequested;
    }

    // Runs on the thread of the MCP request and must not throw.
    private void OnConfirmationRequested(ExpenseProposalStatus status)
    {
        try
        {
            _postToUi(() => Show(status.Proposal));
        }
        catch (Exception)
        {
            _coordinator.Reject(status.Proposal.Id);
        }
    }

    private void Show(ExpenseProposal proposal)
    {
        try
        {
            _show(new ExpenseConfirmationViewModel(proposal, _coordinator, _expensesChanged));
        }
        catch (Exception)
        {
            _coordinator.Reject(proposal.Id);
        }
    }
}
