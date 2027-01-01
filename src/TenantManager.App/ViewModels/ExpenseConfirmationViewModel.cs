using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TenantManager.Core.Services.BankImport;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.App.ViewModels;

/// <summary>
/// Confirmation window of one expense proposal. It is used from the UI thread; only the save runs in the background.
/// The "TextKey" properties are i18n resource keys, or null when there is nothing to show.
/// </summary>
public sealed class ExpenseConfirmationViewModel : ViewModelBase
{
    private readonly ExpenseProposal _proposal;
    private readonly IExpenseConfirmationCoordinator _coordinator;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<int>? _expensesChanged;

    private bool _isSaving;
    private bool _hasResult;
    private bool _hasAuditWarning;
    private ExpenseProposalState? _finalState;
    private string? _resultTextKey;
    private string? _resultDetailTextKey;
    private string _timeLeftText = string.Empty;

    /// <param name="expensesChanged">Receives the property identifier when expenses were, or may have been, saved.</param>
    public ExpenseConfirmationViewModel(
        ExpenseProposal proposal,
        IExpenseConfirmationCoordinator coordinator,
        Action<int>? expensesChanged = null,
        Func<DateTimeOffset>? clock = null)
    {
        _proposal = proposal;
        _coordinator = coordinator;
        _expensesChanged = expensesChanged;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        PropertyName = PlainText.SingleLine(proposal.PropertyName, 200);
        Rows = proposal.Rows.Select(r => new ExpenseConfirmationRow(r)).ToList();
        TotalText = PlainText.Euros(proposal.Total);

        AcceptCommand = new RelayCommand(_ => { _ = AcceptAsync(); }, _ => CanAccept);
        CloseCommand = new RelayCommand(_ => Close(), _ => !IsSaving);
        Update();
    }

    /// <summary>The window must close.</summary>
    public event Action? CloseRequested;

    public string PropertyName { get; }
    public IReadOnlyList<ExpenseConfirmationRow> Rows { get; }
    public int RowCount => Rows.Count;
    public string TotalText { get; }
    public bool IsStatement => _proposal.Source == ExpenseProposalSource.Statement;
    public bool HasProbableDuplicates => Rows.Any(r => r.Duplicates.Any(d => d.IsProbable));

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
    public ExpenseProposalState? FinalState
    {
        get => _finalState;
        private set
        {
            if (SetProperty(ref _finalState, value))
                OnPropertyChanged(nameof(IsRegistered));
        }
    }

    public bool IsRegistered => FinalState == ExpenseProposalState.Registered;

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
            ShowResult(ExpenseProposalState.Expired);
    }

    /// <summary>Registers the proposal. Only the accept button calls it.</summary>
    public async Task AcceptAsync()
    {
        Update();
        if (!CanAccept)
            return;

        IsSaving = true;
        ExpenseProposalStatus? status = null;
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
            ShowResult(ExpenseProposalState.Uncertain);
        else
            ShowResult(status);

        if (FinalState is ExpenseProposalState.Registered or ExpenseProposalState.Uncertain)
        {
            try
            {
                _expensesChanged?.Invoke(_proposal.PropertyId);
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

    private void ShowResult(ExpenseProposalStatus? status)
    {
        HasAuditWarning = status?.Warning != null;
        foreach (var outcome in status?.Rows ?? Array.Empty<ExpenseRowOutcome>())
        {
            var row = Rows.FirstOrDefault(r => r.RowNumber == outcome.RowNumber);
            if (row != null)
                row.OutcomeTextKey = OutcomeKey(outcome);
        }
        ShowResult(status?.State, status?.ReasonCode);
    }

    private void ShowResult(ExpenseProposalState? state, string? reasonCode = null)
    {
        FinalState = state;
        (ResultTextKey, ResultDetailTextKey) = state switch
        {
            ExpenseProposalState.Registered => ("ExpenseConfirmRegistered", null),
            ExpenseProposalState.Rejected => ("ExpenseConfirmRejected", null),
            ExpenseProposalState.Expired => ("ExpenseConfirmExpired", "ExpenseConfirmExpiredDetail"),
            ExpenseProposalState.Conflict => ("ExpenseConfirmConflict", ConflictKey(reasonCode)),
            ExpenseProposalState.Failed => ("ExpenseConfirmFailed", reasonCode == ExpenseReasonCodes.AuditUnavailable
                ? "ExpenseConfirmAuditUnavailableDetail"
                : "ExpenseConfirmSaveFailedDetail"),
            ExpenseProposalState.Uncertain => ("ExpenseConfirmUncertain", "ExpenseConfirmUncertainDetail"),
            _ => ("ExpenseConfirmUnavailable", (string?)null)
        };
        HasResult = true;
    }

    private static string ConflictKey(string? reasonCode) => reasonCode switch
    {
        ExpenseRegistrationErrorCodes.WriteDisabled => "ExpenseConfirmWriteDisabledDetail",
        ExpenseReasonCodes.PropertyChanged => "ExpenseConfirmPropertyChangedDetail",
        _ => "ExpenseConfirmDataChangedDetail"
    };

    private static string? OutcomeKey(ExpenseRowOutcome outcome) => outcome switch
    {
        { Outcome: ExpenseRowOutcomeKind.Created } => "ExpenseConfirmRowCreated",
        { ReasonCode: ExpenseReasonCodes.CategoryChanged } => "ExpenseConfirmRowCategoryChanged",
        { ReasonCode: ExpenseReasonCodes.NewDuplicate } => "ExpenseConfirmRowNewDuplicate",
        { Outcome: ExpenseRowOutcomeKind.Error, ReasonCode: ExpenseReasonCodes.SaveFailed } => "ExpenseConfirmRowSaveFailed",
        _ => null
    };

    private void RaiseCommandsChanged()
    {
        OnPropertyChanged(nameof(CanAccept));
        AcceptCommand.RaiseCanExecuteChanged();
        CloseCommand.RaiseCanExecuteChanged();
    }
}

public sealed class ExpenseConfirmationRow : ViewModelBase
{
    private string? _outcomeTextKey;

    public ExpenseConfirmationRow(ExpenseProposalRow row)
    {
        RowNumber = row.RowNumber;
        CategoryName = PlainText.SingleLine(row.CategoryName, 100);
        PeriodText = PlainText.Period(row.Year, row.Month);
        // The concept has at most 200 characters, so it is always shown whole.
        Concept = PlainText.SingleLine(row.Concept, int.MaxValue);
        Notes = PlainText.SingleLine(row.Notes, 300);
        AmountText = PlainText.Euros(row.Amount);
        Duplicates = row.Duplicates
            .OrderBy(d => d.MatchStrength)
            .Select(d => new ExpenseConfirmationDuplicate(d))
            .ToList();
        // The only row warnings are possible refunds of the same charge in the statement.
        HasRefundWarning = row.Warnings.Count > 0;
    }

    public int RowNumber { get; }
    public string CategoryName { get; }
    public string PeriodText { get; }
    public string Concept { get; }
    public string Notes { get; }
    public string AmountText { get; }
    public IReadOnlyList<ExpenseConfirmationDuplicate> Duplicates { get; }
    public bool HasRefundWarning { get; }

    /// <summary>What happened to this row, once the proposal has ended.</summary>
    public string? OutcomeTextKey
    {
        get => _outcomeTextKey;
        internal set => SetProperty(ref _outcomeTextKey, value);
    }
}

public sealed class ExpenseConfirmationDuplicate
{
    public ExpenseConfirmationDuplicate(BankDuplicateMatch match)
    {
        IsProbable = match.MatchStrength != BankDuplicateMatchStrength.WeakAmountOnly;
        TextKey = (match.Kind, match.MatchStrength) switch
        {
            (BankDuplicateKind.WithinFileDuplicate, _) => "ExpenseConfirmDuplicateInProposal",
            (_, BankDuplicateMatchStrength.Strong) => "ExpenseConfirmDuplicateStrong",
            (_, BankDuplicateMatchStrength.Moderate) => "ExpenseConfirmDuplicateModerate",
            _ => "ExpenseConfirmDuplicateAmountOnly"
        };

        var period = match is { MatchedYear: { } year, MatchedMonth: { } month } ? PlainText.Period(year, month) + " · " : string.Empty;
        Detail = $"{period}{PlainText.Euros(match.MatchedAmount)} · {PlainText.SingleLine(match.MatchedConcept, 200)}";
    }

    /// <summary>False when only the amount matches.</summary>
    public bool IsProbable { get; }
    public string TextKey { get; }

    /// <summary>Period, amount and concept of the other expense.</summary>
    public string Detail { get; }
}

/// <summary>Prepares values for the window. Concepts and notes come from outside the application.</summary>
internal static class PlainText
{
    public static string Period(int year, int month) => string.Create(CultureInfo.InvariantCulture, $"{month:00}/{year}");

    public static string Euros(decimal amount) => amount.ToString("N2", CultureInfo.CurrentCulture) + " €";

    /// <summary>
    /// One line without control characters or invisible marks, some of which change the order in which text is read.
    /// </summary>
    public static string SingleLine(string? text, int maxLength)
    {
        var result = new StringBuilder();
        int length = 0;
        bool pendingSpace = false;
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                pendingSpace = length > 0;
                continue;
            }
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
                continue;
            if (length >= maxLength)
                return result.Append('…').ToString();
            if (pendingSpace)
            {
                result.Append(' ');
                length++;
                pendingSpace = false;
            }
            result.Append(rune.ToString());
            length++;
        }
        return result.ToString();
    }
}
