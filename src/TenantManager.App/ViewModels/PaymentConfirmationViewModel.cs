using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;

namespace TenantManager.App.ViewModels;

/// <summary>
/// Confirmation window of one payment proposal. It is used from the UI thread; only the save runs in the background.
/// The "TextKey" properties are i18n resource keys, or null when there is nothing to show.
/// </summary>
public sealed class PaymentConfirmationViewModel : ViewModelBase
{
    private readonly PaymentProposal _proposal;
    private readonly IPaymentConfirmationCoordinator _coordinator;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<int>? _paymentsChanged;

    private bool _isSaving;
    private bool _hasResult;
    private bool _hasAuditWarning;
    private PaymentProposalState? _finalState;
    private string? _resultTextKey;
    private string? _resultDetailTextKey;
    private string _timeLeftText = string.Empty;

    /// <param name="paymentsChanged">Receives the property identifier when the payment was, or may have been, saved.</param>
    public PaymentConfirmationViewModel(
        PaymentProposal proposal,
        IPaymentConfirmationCoordinator coordinator,
        Action<int>? paymentsChanged = null,
        Func<DateTimeOffset>? clock = null)
    {
        _proposal = proposal;
        _coordinator = coordinator;
        _paymentsChanged = paymentsChanged;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        var details = proposal.Details;
        PropertyName = ExpenseText.SingleLine(details.PropertyName, 200);
        TenantName = ExpenseText.SingleLine(details.TenantName, 200);
        PeriodText = PlainText.Period(details.Year, details.Month);
        PaidDateText = Date(details.PaidDate);
        PaidDateBeforeText = details.PaidDateBefore is { } before ? Date(before) : string.Empty;

        // The notes are saved, so they are always shown whole. The stored ones may have several lines.
        NotesText = string.Join('\n', (details.NotesAfter ?? string.Empty).ReplaceLineEndings("\n").Split('\n')
            .Select(line => ExpenseText.SingleLine(line)));
        IsNoteAdded = details.NewNotes != null && !string.IsNullOrWhiteSpace(details.NotesBefore);

        AmountText = PlainText.Euros(details.Amount);
        ExpectedRentText = PlainText.Euros(details.ExpectedRentAmount);
        ExpectedExpenseText = PlainText.Euros(details.ExpectedExpenseAmount);
        CalculatedExpenseText = details.CalculatedExpenseAmount is { } calculated ? PlainText.Euros(calculated) : string.Empty;
        ExpectedText = PlainText.Euros(details.ExpectedAmount);
        CreditAppliedText = PlainText.Euros(details.CreditAppliedAmount);
        PaidBeforeText = PlainText.Euros(details.PaidBefore);
        PaidAfterText = PlainText.Euros(details.PaidAfter);
        PendingBeforeText = PlainText.Euros(details.PendingBefore);
        PendingAfterText = PlainText.Euros(details.PendingAfter);
        ExcessText = PlainText.Euros(details.ExcessAmount);
        StatusBeforeTextKey = StatusKey(details.StatusBefore);
        StatusAfterTextKey = StatusKey(details.StatusAfter);

        AcceptCommand = new RelayCommand(_ => { _ = AcceptAsync(); }, _ => CanAccept);
        CloseCommand = new RelayCommand(_ => Close(), _ => !IsSaving);
        Update();
    }

    /// <summary>The window must close.</summary>
    public event Action? CloseRequested;

    public string PropertyName { get; }
    public string TenantName { get; }
    public string PeriodText { get; }
    public string PaidDateText { get; }

    /// <summary>Date of the stored payment that the new one replaces, or empty.</summary>
    public string PaidDateBeforeText { get; }

    /// <summary>All the notes that the payment will have.</summary>
    public string NotesText { get; }

    /// <summary>The last line of the notes is new and the others were already stored.</summary>
    public bool IsNoteAdded { get; }

    public string AmountText { get; }
    public string ExpectedRentText { get; }
    public string ExpectedExpenseText { get; }
    public string ExpectedText { get; }
    public string CreditAppliedText { get; }
    public string PaidBeforeText { get; }
    public string PaidAfterText { get; }
    public string PendingBeforeText { get; }
    public string PendingAfterText { get; }
    public string StatusBeforeTextKey { get; }
    public string StatusAfterTextKey { get; }

    public bool HasExcess => _proposal.Details.ExcessAmount > 0m;
    public string ExcessText { get; }

    public bool IsMissingInvoices => _proposal.Details.IsMissingInvoices;

    /// <summary>The payment keeps its stored expenses, but the ones calculated now are different.</summary>
    public bool HasExpenseDifference => _proposal.Details.HasExpenseDifference;

    /// <summary>Expenses calculated now, or empty if the payment does not keep stored ones.</summary>
    public string CalculatedExpenseText { get; }

    public RelayCommand AcceptCommand { get; }

    /// <summary>Cancel before the result and Close after it. Cancelling rejects the proposal.</summary>
    public RelayCommand CloseCommand { get; }

    public string CloseTextKey => HasResult ? "CloseButton" : "CancelButton";

    public bool CanAccept => !IsSaving && !HasResult && _clock() < _proposal.ExpiresAt;

    /// <summary>While saving, the window must not be closed by the user.</summary>
    public bool IsSaving
    {
        get => _isSaving;
        private set
        {
            if (SetProperty(ref _isSaving, value))
                RaiseCommandsChanged();
        }
    }

    public bool HasResult
    {
        get => _hasResult;
        private set
        {
            if (SetProperty(ref _hasResult, value))
            {
                OnPropertyChanged(nameof(CloseTextKey));
                OnPropertyChanged(nameof(IsCountingDown));
                RaiseCommandsChanged();
            }
        }
    }

    public bool IsCountingDown => !HasResult;

    /// <summary>How the proposal ended. Null without result, or if the proposal no longer exists.</summary>
    public PaymentProposalState? FinalState
    {
        get => _finalState;
        private set
        {
            if (SetProperty(ref _finalState, value))
                OnPropertyChanged(nameof(IsRegistered));
        }
    }

    public bool IsRegistered => FinalState == PaymentProposalState.Registered;

    public string? ResultTextKey
    {
        get => _resultTextKey;
        private set => SetProperty(ref _resultTextKey, value);
    }

    public string? ResultDetailTextKey
    {
        get => _resultDetailTextKey;
        private set => SetProperty(ref _resultDetailTextKey, value);
    }

    /// <summary>The outcome is final, but it could not be written to the audit file.</summary>
    public bool HasAuditWarning
    {
        get => _hasAuditWarning;
        private set => SetProperty(ref _hasAuditWarning, value);
    }

    /// <summary>Minutes and seconds until the proposal expires.</summary>
    public string TimeLeftText
    {
        get => _timeLeftText;
        private set => SetProperty(ref _timeLeftText, value);
    }

    /// <summary>Called every second by the window: updates the time left and detects that the proposal has ended.</summary>
    public void Update()
    {
        var left = _proposal.ExpiresAt - _clock();
        var seconds = (long)Math.Ceiling(Math.Max(0, left.TotalSeconds));
        TimeLeftText = string.Create(CultureInfo.InvariantCulture, $"{seconds / 60:00}:{seconds % 60:00}");

        if (IsSaving || HasResult)
            return;

        // Rejecting a proposal that is no longer pending changes nothing and returns how it ended.
        if (_coordinator.GetPendingConfirmation()?.Proposal.Id != _proposal.Id)
            ShowResult(_coordinator.Reject(_proposal.Id).Status);
        else if (left <= TimeSpan.Zero)
            ShowResult(PaymentProposalState.Expired);
    }

    /// <summary>Registers the proposal. Only the accept button calls it.</summary>
    public async Task AcceptAsync()
    {
        Update();
        if (!CanAccept)
            return;

        IsSaving = true;
        PaymentProposalStatus? status = null;
        bool isUnknown = false;
        try
        {
            status = (await Task.Run(() => _coordinator.Accept(_proposal.Id))).Status;
        }
        catch (Exception)
        {
            // The coordinator does not throw; if it ever did, nobody would know whether it had saved.
            isUnknown = true;
        }

        IsSaving = false;
        if (isUnknown)
            ShowResult(PaymentProposalState.Uncertain);
        else
            ShowResult(status);

        if (FinalState is PaymentProposalState.Registered or PaymentProposalState.Uncertain)
        {
            try
            {
                _paymentsChanged?.Invoke(_proposal.Details.PropertyId);
            }
            catch (Exception)
            {
                // The views reload when the tab changes; a failed refresh must not hide the result.
            }
        }
    }

    /// <summary>
    /// Rejects the proposal if it is still pending. The window calls it when it is closed in any way;
    /// it has no effect while saving or after the result.
    /// </summary>
    public void Reject()
    {
        if (IsSaving)
            return;

        var status = _coordinator.Reject(_proposal.Id).Status;
        if (!HasResult)
            ShowResult(status);
    }

    private void Close()
    {
        if (IsSaving)
            return;

        Reject();
        CloseRequested?.Invoke();
    }

    private void ShowResult(PaymentProposalStatus? status)
    {
        HasAuditWarning = status?.Warning != null;
        ShowResult(status?.State, status?.ReasonCode);
    }

    private void ShowResult(PaymentProposalState? state, string? reasonCode = null)
    {
        FinalState = state;
        (ResultTextKey, ResultDetailTextKey) = state switch
        {
            PaymentProposalState.Registered => ("PaymentConfirmRegistered", null),
            PaymentProposalState.Rejected => ("PaymentConfirmRejected", null),
            PaymentProposalState.Expired => ("PaymentConfirmExpired", "PaymentConfirmExpiredDetail"),
            PaymentProposalState.Conflict => ("PaymentConfirmConflict", ConflictKey(reasonCode)),
            PaymentProposalState.Failed => ("PaymentConfirmFailed", reasonCode == PaymentReasonCodes.AuditUnavailable
                ? "PaymentConfirmAuditUnavailableDetail"
                : "PaymentConfirmSaveFailedDetail"),
            PaymentProposalState.Uncertain => ("PaymentConfirmUncertain", "PaymentConfirmUncertainDetail"),
            _ => ("PaymentConfirmUnavailable", (string?)null)
        };
        HasResult = true;
    }

    private static string ConflictKey(string? reasonCode) => reasonCode switch
    {
        PaymentRegistrationErrorCodes.WriteDisabled => "PaymentConfirmWriteDisabledDetail",
        PaymentReasonCodes.PropertyChanged or
        PaymentRegistrationErrorCodes.PropertyNotFound or
        PaymentRegistrationErrorCodes.PropertyInactive => "PaymentConfirmPropertyChangedDetail",
        PaymentReasonCodes.PaymentChanged or
        PaymentRegistrationErrorCodes.AlreadyPaid or
        PaymentRegistrationErrorCodes.PaymentInAnotherProperty => "PaymentConfirmPaymentChangedDetail",
        _ => "PaymentConfirmDataChangedDetail"
    };

    private static string StatusKey(PaymentMonthStatus status) => status switch
    {
        PaymentMonthStatus.Paid => "PaymentPaidStatusText",
        PaymentMonthStatus.Partial => "PaymentPartialStatusText",
        _ => "PaymentConfirmStatusPending"
    };

    private static string Date(DateOnly date) => date.ToString("d", CultureInfo.CurrentCulture);

    private void RaiseCommandsChanged()
    {
        OnPropertyChanged(nameof(CanAccept));
        AcceptCommand.RaiseCanExecuteChanged();
        CloseCommand.RaiseCanExecuteChanged();
    }
}
