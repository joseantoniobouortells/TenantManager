using System;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.PaymentRegistration;

namespace TenantManager.App.Services;

/// <summary>
/// Opens the confirmation window when a payment proposal asks for it. If the window cannot be opened, rejects the
/// proposal: left pending, it would block the following ones, also those of expenses, until it expired.
/// </summary>
public sealed class PaymentConfirmationPresenter
{
    private readonly IPaymentConfirmationCoordinator _coordinator;
    private readonly Action<Action> _postToUi;
    private readonly Action<PaymentConfirmationViewModel> _show;
    private readonly Action<int>? _paymentsChanged;

    /// <param name="postToUi">Queues an action on the UI thread without waiting for it.</param>
    /// <param name="show">Shows the window, on the UI thread, and returns without waiting for the answer.</param>
    /// <param name="paymentsChanged">See <see cref="PaymentConfirmationViewModel"/>.</param>
    public PaymentConfirmationPresenter(
        IPaymentConfirmationCoordinator coordinator,
        Action<Action> postToUi,
        Action<PaymentConfirmationViewModel> show,
        Action<int>? paymentsChanged = null)
    {
        _coordinator = coordinator;
        _postToUi = postToUi;
        _show = show;
        _paymentsChanged = paymentsChanged;
        coordinator.ConfirmationRequested += OnConfirmationRequested;
    }

    // Runs on the thread of the request and must not throw.
    private void OnConfirmationRequested(PaymentProposalStatus status)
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

    private void Show(PaymentProposal proposal)
    {
        try
        {
            _show(new PaymentConfirmationViewModel(proposal, _coordinator, _paymentsChanged));
        }
        catch (Exception)
        {
            _coordinator.Reject(proposal.Id);
        }
    }
}
