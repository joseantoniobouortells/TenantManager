using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Export;
using TenantManager.Core.Services.Payments;

namespace TenantManager.App.ViewModels;

public class PaymentDisplayItem
{
    public MonthlyPayment Payment { get; init; } = null!;
    public string TenantName { get; set; } = string.Empty;
    /// <summary>True when TenantName shows the internal id because the tenant no longer exists.</summary>
    public bool IsTenantUnknown { get; init; }
    public bool IsPaid => Payment.Status == PaymentStatus.Paid;
    public bool IsPartial => Payment.Status == PaymentStatus.Partial;
}

public class MonthlyPaymentListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private readonly Func<string, string?> _findText;
    private List<PaymentDisplayItem> _allPayments = new();
    private string _searchQuery = string.Empty;
    private string _sortColumn = "Year";
    private bool _sortAscending = false;
    private PaymentDisplayItem? _selectedItem;
    private MonthlyPayment? _editingPayment;
    private bool _isEditing;
    private bool _isRegisteringPending;
    private bool _isNewManualPayment;
    private bool _isLoadingForm;
    private bool _isAutoUpdatingPaidAmount;
    private bool _isPaidAmountManuallyEdited;
    private Tenant? _editSelectedTenant;
    private decimal _editYear;
    private decimal _editMonth;
    private decimal _editExpectedRentAmount;
    private decimal _editExpectedExpenseAmount;
    private decimal _editPaidAmount;
    private PaymentStatus _editStatus = PaymentStatus.Paid;
    private DateTimeOffset? _editPaidDate;
    private string? _editNotes;
    private ComputedPendingPayment? _pendingBeingRegistered;
    private bool _requiresExpenseReview;
    private bool _isExpenseReviewConfirmed;
    private string _expenseReviewWarningText = string.Empty;
    private decimal? _referenceFullMonthExpenseAmount;
    private decimal _editPriorBalance;
    private string _saveErrorMessage = string.Empty;
    private string _expenseProposalInfoText = string.Empty;
    private bool _isShowingExplanation;
    private string _explanationTitle = string.Empty;
    private string _explanationText = string.Empty;
    private ChargeExplanationResult? _currentExplanation;
    private bool _hasExportError;

    private int _currentPropertyId;
    // The form belongs to the property where it was opened: its tenants, charges and balances come from here.
    private int _formPropertyId;
    // Stored content of the edited payment when the form was opened. Null in a new payment.
    private MonthlyPayment? _editedPaymentAtOpening;
    private bool _isEditedPaymentChanged;

    private static readonly int CurrentYear = DateTime.Today.Year;

    public MonthlyPaymentListViewModel() : this(new AppDbContext())
    {
    }

    /// <param name="findText">Finds a text of the active language by its resource key; by default, in the application resources.</param>
    public MonthlyPaymentListViewModel(AppDbContext db, Func<string, string?>? findText = null)
    {
        _db = db;
        _findText = findText ?? FindApplicationText;
        Payments = new ObservableCollection<PaymentDisplayItem>();
        PendingPayments = new ObservableCollection<ComputedPendingPayment>();
        AvailableTenants = new ObservableCollection<Tenant>();
        AvailableStatuses = new ObservableCollection<PaymentStatus>(
            Enum.GetValues<PaymentStatus>());

        LoadPaymentsCommand = new RelayCommand(_ => LoadPayments(_currentPropertyId));
        SortCommand = new RelayCommand(param => Sort(param as string));
        SavePaymentCommand = new RelayCommand(_ => SavePayment());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        ClearPaidDateCommand = new RelayCommand(_ => EditPaidDate = null);
        RegisterPendingCommand = new RelayCommand(param => StartRegisterPending(param as ComputedPendingPayment));
        NewPaymentCommand = new RelayCommand(_ => StartNewPayment());
        ProposeExpensesCommand = new RelayCommand(_ => ProposeExpenses());
        ApplySuggestedPaidAmountCommand = new RelayCommand(_ => ApplySuggestedPaidAmount());

        DeletePaymentCommand = new RelayCommand(param => DeletePayment(param));
        ConfirmDeletePaymentCommand = new RelayCommand(_ => ConfirmDeletePayment());
        CancelDeletePaymentCommand = new RelayCommand(_ => CancelDeletePayment());

        ExplainPendingCommand = new RelayCommand(param => ExplainPending(param as ComputedPendingPayment));
        ExplainHistoricalPaymentCommand = new RelayCommand(param => ExplainHistoricalPayment(param as PaymentDisplayItem));
        CompareWithCurrentRecalculationCommand = new RelayCommand(_ => CompareWithCurrentRecalculation());
        CloseExplanationCommand = new RelayCommand(_ => CloseExplanation());
    }

    public ObservableCollection<PaymentDisplayItem> Payments { get; }
    public ObservableCollection<ComputedPendingPayment> PendingPayments { get; }
    public ObservableCollection<Tenant> AvailableTenants { get; }
    public ObservableCollection<PaymentStatus> AvailableStatuses { get; }

    public RelayCommand LoadPaymentsCommand { get; }
    public RelayCommand SortCommand { get; }
    public RelayCommand SavePaymentCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand ClearPaidDateCommand { get; }
    public RelayCommand RegisterPendingCommand { get; }
    public RelayCommand NewPaymentCommand { get; }
    public RelayCommand ProposeExpensesCommand { get; }
    public RelayCommand ApplySuggestedPaidAmountCommand { get; }
    public RelayCommand DeletePaymentCommand { get; }
    public RelayCommand ConfirmDeletePaymentCommand { get; }
    public RelayCommand CancelDeletePaymentCommand { get; }
    public RelayCommand ExplainPendingCommand { get; }
    public RelayCommand ExplainHistoricalPaymentCommand { get; }
    public RelayCommand CompareWithCurrentRecalculationCommand { get; }
    public RelayCommand CloseExplanationCommand { get; }

    public PaymentDisplayItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                // Reloading the list also sets null here, and that must not discard a pending deletion.
                if (_selectedItem != null)
                {
                    CancelDeletePayment();
                    EditPayment();
                }
            }
        }
    }

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (SetProperty(ref _isEditing, value))
            {
                OnPropertyChanged(nameof(IsEditingExisting));
                OnPropertyChanged(nameof(IsFormFromAnotherProperty));
            }
        }
    }

    /// <summary>True when the open form belongs to a property other than the loaded one, so it cannot be saved.</summary>
    public bool IsFormFromAnotherProperty => IsEditing && _formPropertyId != _currentPropertyId;

    private void SetFormProperty(int propertyId)
    {
        _formPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
    }

    /// <summary>
    /// True when the stored payment is no longer as it was when the form was opened, so saving the form would undo
    /// that change and is refused.
    /// </summary>
    public bool IsEditedPaymentChanged
    {
        get => _isEditedPaymentChanged;
        private set => SetProperty(ref _isEditedPaymentChanged, value);
    }

    /// <summary>Called each time that the form is opened or closed, when _editingPayment is already set.</summary>
    private void RememberEditedPayment()
    {
        // The list may be out of date; the original values are what the list read.
        _editedPaymentAtOpening = _editingPayment == null
            ? null
            : (MonthlyPayment)_db.Entry(_editingPayment).OriginalValues.ToObject();
        IsEditedPaymentChanged = false;
    }

    private bool DiffersFromOpening(MonthlyPayment stored) =>
        _editedPaymentAtOpening is { } opened &&
        (stored.PropertyId, stored.TenantId, stored.Year, stored.Month, stored.ExpectedRentAmount,
            stored.ExpectedExpenseAmount, stored.PaidAmount, stored.Status, stored.PaidDate, stored.Notes) !=
        (opened.PropertyId, opened.TenantId, opened.Year, opened.Month, opened.ExpectedRentAmount,
            opened.ExpectedExpenseAmount, opened.PaidAmount, opened.Status, opened.PaidDate, opened.Notes);

    public bool IsRegisteringPending
    {
        get => _isRegisteringPending;
        set
        {
            if (SetProperty(ref _isRegisteringPending, value))
                OnPropertyChanged(nameof(IsEditingExisting));
        }
    }

    public bool IsNewManualPayment
    {
        get => _isNewManualPayment;
        set
        {
            if (SetProperty(ref _isNewManualPayment, value))
                OnPropertyChanged(nameof(IsEditingExisting));
        }
    }

    public bool IsEditingExisting => IsEditing && !IsRegisteringPending && !IsNewManualPayment;

    public bool HasPendingPayments => PendingPayments.Count > 0;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ApplyFiltersAndSort();
            }
        }
    }

    public string TenantSortIndicator => _sortColumn == "Tenant" ? (_sortAscending ? "▲" : "▼") : "";
    public string YearSortIndicator => _sortColumn == "Year" ? (_sortAscending ? "▲" : "▼") : "";
    public string MonthSortIndicator => _sortColumn == "Month" ? (_sortAscending ? "▲" : "▼") : "";
    public string TotalSortIndicator => _sortColumn == "Total" ? (_sortAscending ? "▲" : "▼") : "";
    public string StatusSortIndicator => _sortColumn == "Status" ? (_sortAscending ? "▲" : "▼") : "";

    public Tenant? EditSelectedTenant
    {
        get => _editSelectedTenant;
        set
        {
            if (SetProperty(ref _editSelectedTenant, value))
            {
                SaveErrorMessage = string.Empty;
                if (!_isLoadingForm)
                {
                    RefreshEditPriorBalance();
                    if (IsNewManualPayment)
                        ApplyNewPaymentProposal();
                }
            }
        }
    }

    public decimal EditYear
    {
        get => _editYear;
        set
        {
            if (SetProperty(ref _editYear, value))
            {
                SaveErrorMessage = string.Empty;
                if (!_isLoadingForm && IsNewManualPayment)
                {
                    ReloadTenantsForNewPaymentPeriod();
                    ApplyNewPaymentProposal();
                }
            }
        }
    }

    public decimal EditMonth
    {
        get => _editMonth;
        set
        {
            if (SetProperty(ref _editMonth, value))
            {
                SaveErrorMessage = string.Empty;
                if (!_isLoadingForm && IsNewManualPayment)
                {
                    ReloadTenantsForNewPaymentPeriod();
                    ApplyNewPaymentProposal();
                }
            }
        }
    }

    public decimal EditExpectedRentAmount
    {
        get => _editExpectedRentAmount;
        set
        {
            if (SetProperty(ref _editExpectedRentAmount, value))
            {
                NotifyBreakdownChanged();
                if (!_isLoadingForm && _editingPayment == null && !_isPaidAmountManuallyEdited)
                    SetEditPaidAmountProgrammatically(EditSuggestedPaidAmount);
            }
        }
    }

    public decimal EditExpectedExpenseAmount
    {
        get => _editExpectedExpenseAmount;
        set
        {
            if (SetProperty(ref _editExpectedExpenseAmount, value))
            {
                NotifyBreakdownChanged();
                if (!_isLoadingForm && _editingPayment == null && !_isPaidAmountManuallyEdited)
                    SetEditPaidAmountProgrammatically(EditSuggestedPaidAmount);
            }
        }
    }

    public decimal EditSubtotal => EditExpectedRentAmount + EditExpectedExpenseAmount;

    public decimal EditPriorBalance
    {
        get => _editPriorBalance;
        private set
        {
            if (SetProperty(ref _editPriorBalance, value))
                NotifyBreakdownChanged();
        }
    }

    private TenantBalanceBreakdown CurrentBreakdown =>
        TenantBalanceCalculator.CalculateBreakdown(
            EditExpectedRentAmount, EditExpectedExpenseAmount, EditPriorBalance);

    public decimal EditCreditAppliedAmount => CurrentBreakdown.CreditAppliedAmount;
    public decimal EditRemainingCreditAmount => CurrentBreakdown.RemainingCreditAmount;
    public bool HasCreditApplied => EditCreditAppliedAmount > 0m;
    public bool HasRemainingCredit => EditRemainingCreditAmount > 0m;
    public decimal EditSuggestedPaidAmount => CurrentBreakdown.SuggestedPaidAmount;

    private void NotifyBreakdownChanged()
    {
        OnPropertyChanged(nameof(EditSubtotal));
        OnPropertyChanged(nameof(EditCreditAppliedAmount));
        OnPropertyChanged(nameof(EditRemainingCreditAmount));
        OnPropertyChanged(nameof(HasCreditApplied));
        OnPropertyChanged(nameof(HasRemainingCredit));
        OnPropertyChanged(nameof(EditSuggestedPaidAmount));
    }

    private void RefreshEditPriorBalance()
    {
        int? beforeYear = EditYear > 2000 ? (int)EditYear : null;
        int? beforeMonth = EditMonth >= 1 && EditMonth <= 12 ? (int)EditMonth : null;

        EditPriorBalance = EditSelectedTenant != null
            ? GetTenantBalance(
                EditSelectedTenant.Id,
                excludePaymentId: _editingPayment?.Id,
                beforeYear: beforeYear,
                beforeMonth: beforeMonth,
                propertyId: _formPropertyId)
            : 0m;
    }

    /// <summary>
    /// Updates the balance of an open form after other payments change. What the user wrote stays; an amount that is
    /// still the suggested one follows the new balance, so that it is not saved with the old one.
    /// </summary>
    private void RefreshOpenFormBalance()
    {
        if (!IsEditing) return;

        var shownBalance = EditPriorBalance;
        RefreshEditPriorBalance();
        if (EditPriorBalance != shownBalance && _editingPayment == null && !_isPaidAmountManuallyEdited)
            SetEditPaidAmountProgrammatically(EditSuggestedPaidAmount);
    }

    public decimal EditPaidAmount
    {
        get => _editPaidAmount;
        set
        {
            if (SetProperty(ref _editPaidAmount, value))
            {
                if (!_isLoadingForm && !_isAutoUpdatingPaidAmount)
                    _isPaidAmountManuallyEdited = true;
            }
        }
    }

    private void SetEditPaidAmountProgrammatically(decimal amount)
    {
        _isAutoUpdatingPaidAmount = true;
        try
        {
            EditPaidAmount = amount;
        }
        finally
        {
            _isAutoUpdatingPaidAmount = false;
        }
    }

    public PaymentStatus EditStatus
    {
        get => _editStatus;
        set
        {
            if (SetProperty(ref _editStatus, value))
            {
                if (!_isLoadingForm && _editingPayment == null && !_isPaidAmountManuallyEdited)
                {
                    RefreshEditPriorBalance();
                    decimal expectedTotal = EditSubtotal;
                    decimal suggested = EditSuggestedPaidAmount;

                    if (value == PaymentStatus.Paid)
                    {
                        SetEditPaidAmountProgrammatically(suggested);
                        if (EditPaidDate == null)
                            EditPaidDate = DateTimeOffset.Now;
                    }
                    else if (value == PaymentStatus.Partial)
                    {
                        if (EditPaidAmount == 0 || EditPaidAmount == expectedTotal)
                            SetEditPaidAmountProgrammatically(suggested);
                        if (EditPaidDate == null)
                            EditPaidDate = DateTimeOffset.Now;
                    }
                }
                OnPropertyChanged(nameof(IsPaidAmountEnabled));
            }
        }
    }

    public bool IsPaidAmountEnabled => EditStatus == PaymentStatus.Partial || EditStatus == PaymentStatus.Paid;

    public DateTimeOffset? EditPaidDate
    {
        get => _editPaidDate;
        set => SetProperty(ref _editPaidDate, value);
    }

    public string? EditNotes
    {
        get => _editNotes;
        set => SetProperty(ref _editNotes, value);
    }

    public string SaveErrorMessage
    {
        get => _saveErrorMessage;
        private set
        {
            if (SetProperty(ref _saveErrorMessage, value))
                OnPropertyChanged(nameof(HasSaveError));
        }
    }

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveErrorMessage);

    public string ExpenseProposalInfoText
    {
        get => _expenseProposalInfoText;
        private set
        {
            if (SetProperty(ref _expenseProposalInfoText, value))
                OnPropertyChanged(nameof(HasExpenseProposalInfo));
        }
    }

    public bool HasExpenseProposalInfo => !string.IsNullOrWhiteSpace(ExpenseProposalInfoText);

    public bool RequiresExpenseReview
    {
        get => _requiresExpenseReview;
        private set
        {
            if (SetProperty(ref _requiresExpenseReview, value))
                OnPropertyChanged(nameof(CanSavePayment));
        }
    }

    public bool IsExpenseReviewConfirmed
    {
        get => _isExpenseReviewConfirmed;
        set
        {
            if (SetProperty(ref _isExpenseReviewConfirmed, value))
                OnPropertyChanged(nameof(CanSavePayment));
        }
    }

    public string ExpenseReviewWarningText
    {
        get => _expenseReviewWarningText;
        private set => SetProperty(ref _expenseReviewWarningText, value);
    }

    public decimal? ReferenceFullMonthExpenseAmount
    {
        get => _referenceFullMonthExpenseAmount;
        private set => SetProperty(ref _referenceFullMonthExpenseAmount, value);
    }

    public bool CanSavePayment => !RequiresExpenseReview || IsExpenseReviewConfirmed;

    // ─── Load ────────────────────────────────────────────────────────────────

    public void LoadPayments(int propertyId)
    {
        if (propertyId != _currentPropertyId) CancelDeletePayment();

        _currentPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        if (_currentPropertyId == 0) return;

        _db.ChangeTracker.Clear();

        // 1. Load only Paid/Partial records from DB into the history list
        var tenantLookup = _db.Tenants.ToDictionary(t => t.Id, t => t.FullName);

        _allPayments.Clear();
        foreach (var payment in _db.MonthlyPayments
            .Where(p => p.PropertyId == propertyId)
            .ToList())
        {
            _allPayments.Add(new PaymentDisplayItem
            {
                Payment = payment,
                TenantName = tenantLookup.TryGetValue(payment.TenantId, out var name) ? name : $"(id={payment.TenantId})",
                IsTenantUnknown = name == null
            });
        }

        // An open form must save over the reloaded record: the previous one is no longer tracked.
        if (_editingPayment != null &&
            _allPayments.FirstOrDefault(p => p.Payment.Id == _editingPayment.Id)?.Payment is { } reloaded)
        {
            _editingPayment = reloaded;
            IsEditedPaymentChanged = DiffersFromOpening(reloaded);
        }
        RefreshOpenFormBalance();

        // 2. Compute pending payments automatically from active contracts
        ComputePendingPayments(tenantLookup);

        ApplyFiltersAndSort();
    }

    /// <summary>
    /// Shows payments that have just changed, also from another AppDbContext. Unlike <see cref="LoadPayments"/>, it
    /// keeps the selection and closes the delete confirmation; both keep the open form, the search and the order.
    /// </summary>
    public void RefreshPayments(int propertyId)
    {
        if (propertyId == 0 || propertyId != _currentPropertyId) return;

        // The payment to delete may be the one that has changed: the user must ask again with the new data in view.
        CancelDeletePayment();

        var selectedId = _selectedItem?.Payment.Id;
        LoadPayments(propertyId);
        if (selectedId == null) return;

        // The property setter would open the form again and discard its changes.
        _selectedItem = Payments.FirstOrDefault(p => p.Payment.Id == selectedId);
        OnPropertyChanged(nameof(SelectedItem));
    }

    /// <summary>
    /// Computes pending payments dynamically: any contract month up to today
    /// that has no Paid or Partial record in the DB.
    /// </summary>
    private void ComputePendingPayments(Dictionary<int, string> tenantLookup)
    {
        PendingPayments.Clear();

        var today = DateTime.Today;
        var paidMonths = _allPayments
            .Select(p => (p.Payment.TenantId, p.Payment.Year, p.Payment.Month))
            .ToHashSet();

        var contracts = _db.RentalContracts
            .Include(c => c.ExpenseOverrides)
            .Where(c => c.PropertyId == _currentPropertyId)
            .ToList();

        var contractIds = contracts.Select(c => c.Id).ToList();
        var extensions = _db.RentalContractExtensions
            .Where(e => contractIds.Contains(e.RentalContractId))
            .ToList();
        var propertyInvoices = _db.ExpenseInvoices
            .Where(i => i.PropertyId == _currentPropertyId)
            .ToList();
        var allCategories = _db.ExpenseCategories.ToList();

        var pending = new List<ComputedPendingPayment>();

        foreach (var contract in contracts)
        {
            var contractExtensions = extensions.Where(e => e.RentalContractId == contract.Id).ToList();

            // Determine the earliest start (contract start)
            var startDate = new DateTime(contract.StartDate.Year, contract.StartDate.Month, 1);

            // Determine the latest effective end date
            DateTime? effectiveEnd = null;
            if (contract.EndDate.HasValue)
                effectiveEnd = new DateTime(contract.EndDate.Value.Year, contract.EndDate.Value.Month, 1);

            foreach (var ext in contractExtensions)
            {
                if (!ext.EndDate.HasValue)
                {
                    effectiveEnd = null; // open-ended extension
                    break;
                }
                var extEnd = new DateTime(ext.EndDate.Value.Year, ext.EndDate.Value.Month, 1);
                if (effectiveEnd == null || extEnd > effectiveEnd)
                    effectiveEnd = extEnd;
            }

            // Iterate each month in the contract window up to today
            var cursor = startDate;
            var cutoff = effectiveEnd.HasValue
                ? new DateTime(Math.Min(effectiveEnd.Value.Ticks, new DateTime(today.Year, today.Month, 1).Ticks))
                : new DateTime(today.Year, today.Month, 1);

            while (cursor <= cutoff)
            {
                var year = cursor.Year;
                var month = cursor.Month;

                // Skip months that already have a Paid/Partial record
                if (!paidMonths.Contains((contract.TenantId, year, month)))
                {
                    var charge = ExpectedChargeCalculator.CalculateForContractMonth(
                        contract, contractExtensions, year, month, propertyInvoices, allCategories);
                    if (charge != null)
                    {
                        pending.Add(new ComputedPendingPayment
                        {
                            TenantId = contract.TenantId,
                            TenantName = tenantLookup.TryGetValue(contract.TenantId, out var name) ? name : $"(id={contract.TenantId})",
                            Year = year,
                            Month = month,
                            ExpectedRentAmount = charge.ExpectedRentAmount,
                            ExpectedExpenseAmount = charge.ExpectedExpenseAmount,
                            ContractId = contract.Id,
                            RequiresExpenseReview = charge.RequiresExpenseReview,
                            ReferenceFullMonthExpenseAmount = charge.ReferenceFullMonthExpenseAmount,
                            PreviousMonthCoveredDays = charge.PreviousMonthCoveredDays,
                            PreviousMonthTotalDays = charge.PreviousMonthTotalDays,
                            ExpenseReviewNotice = charge.ExpenseReviewNotice
                        });
                    }
                }

                cursor = cursor.AddMonths(1);
            }
        }

        // Sort: oldest unpaid months first
        foreach (var item in pending
            .GroupBy(p => (p.TenantId, p.Year, p.Month)) // dedup in case of multiple contracts same tenant
            .Select(g => g.First())
            .OrderBy(p => p.Year)
            .ThenBy(p => p.Month)
            .ThenBy(p => p.TenantName))
        {
            PendingPayments.Add(item);
        }

        OnPropertyChanged(nameof(HasPendingPayments));
    }

    // ─── Sort & Filter ───────────────────────────────────────────────────────

    private void Sort(string? column)
    {
        if (string.IsNullOrWhiteSpace(column)) return;

        if (_sortColumn == column)
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = column;
            _sortAscending = true;
        }

        OnPropertyChanged(nameof(TenantSortIndicator));
        OnPropertyChanged(nameof(YearSortIndicator));
        OnPropertyChanged(nameof(MonthSortIndicator));
        OnPropertyChanged(nameof(TotalSortIndicator));
        OnPropertyChanged(nameof(StatusSortIndicator));

        ApplyFiltersAndSort();
    }

    private void ApplyFiltersAndSort()
    {
        var filtered = _allPayments.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.ToLowerInvariant();
            filtered = filtered.Where(i =>
                (i.TenantName?.ToLowerInvariant().Contains(q) ?? false) ||
                i.Payment.Year.ToString().Contains(q) ||
                i.Payment.Month.ToString().Contains(q) ||
                ContainsIgnoringCaseAndAccents(GetStatusText(i.Payment.Status), q) ||
                i.Payment.Status.ToString().ToLowerInvariant().Contains(q));
        }

        filtered = _sortColumn switch
        {
            "Tenant" => _sortAscending ? filtered.OrderBy(i => i.TenantName) : filtered.OrderByDescending(i => i.TenantName),
            "Year" => _sortAscending ? filtered.OrderBy(i => i.Payment.Year).ThenBy(i => i.Payment.Month) : filtered.OrderByDescending(i => i.Payment.Year).ThenByDescending(i => i.Payment.Month),
            "Month" => _sortAscending ? filtered.OrderBy(i => i.Payment.Month) : filtered.OrderByDescending(i => i.Payment.Month),
            "Total" => _sortAscending ? filtered.OrderBy(i => i.Payment.ExpectedRentAmount + i.Payment.ExpectedExpenseAmount) : filtered.OrderByDescending(i => i.Payment.ExpectedRentAmount + i.Payment.ExpectedExpenseAmount),
            "Status" => _sortAscending ? filtered.OrderBy(i => GetStatusText(i.Payment.Status)) : filtered.OrderByDescending(i => GetStatusText(i.Payment.Status)),
            _ => filtered.OrderByDescending(i => i.Payment.Year).ThenByDescending(i => i.Payment.Month)
        };

        Payments.Clear();
        foreach (var inv in filtered)
            Payments.Add(inv);

        HasExportError = false;
        OnPropertyChanged(nameof(CanExportCsv));
    }

    /// <summary>Searches and sorts again with the texts of the new language, without reloading an open form.</summary>
    public void RefreshLanguage()
    {
        var selected = _selectedItem;
        ApplyFiltersAndSort();

        // Rebuilding the list clears its selection. The property setter would discard the changes of the open form.
        if (selected != null && _selectedItem == null && Payments.Contains(selected))
        {
            _selectedItem = selected;
            OnPropertyChanged(nameof(SelectedItem));
        }
    }

    /// <summary>Status text shown in the list, or the internal name when there are no resources.</summary>
    private string GetStatusText(PaymentStatus status) =>
        _findText($"Payment{status}StatusText") ?? status.ToString();

    private static string? FindApplicationText(string key) =>
        Application.Current != null && Application.Current.TryGetResource(key, null, out var resource)
            ? resource as string
            : null;

    private static bool ContainsIgnoringCaseAndAccents(string text, string query) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            text, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    // ─── CSV export ──────────────────────────────────────────────────────────

    public bool CanExportCsv => Payments.Count > 0;

    public bool HasExportError
    {
        get => _hasExportError;
        set => SetProperty(ref _hasExportError, value);
    }

    /// <summary>
    /// Exports the saved payments shown in the list, in the same order. Computed pending charges are not included.
    /// </summary>
    public CsvExportFile CreateCsvExport(bool? isSpanish = null, DateTime? today = null) =>
        ListCsvExporter.ExportPayments(
            Payments.Select(p => new PaymentCsvRow(p.IsTenantUnknown ? string.Empty : p.TenantName, p.Payment)),
            isSpanish ?? SettingsPersistence.LoadSettings().Language == "es",
            today ?? DateTime.Today);

    // ─── Register pending payment ────────────────────────────────────────────

    /// <param name="propertyId">Property of the balance; by default, the loaded one.</param>
    public decimal GetTenantBalance(
        int tenantId,
        int? excludePaymentId = null,
        int? beforeYear = null,
        int? beforeMonth = null,
        int? propertyId = null)
    {
        int balancePropertyId = propertyId ?? _currentPropertyId;
        // Without tracking: a tracked payment would keep its old values after another context changes it.
        var payments = _db.MonthlyPayments
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.PropertyId == balancePropertyId)
            .ToList();
        return TenantBalanceCalculator.CalculateBalance(
            payments, tenantId, balancePropertyId, excludePaymentId, beforeYear, beforeMonth);
    }

    private void StartRegisterPending(ComputedPendingPayment? pending)
    {
        if (pending == null) return;

        _isLoadingForm = true;
        try
        {
            _pendingBeingRegistered = pending;
            _editingPayment = null;
            RememberEditedPayment();
            SetFormProperty(_currentPropertyId);
            _isPaidAmountManuallyEdited = false;
            SaveErrorMessage = string.Empty;
            ExpenseProposalInfoText = string.Empty;

            EditYear = pending.Year;
            EditMonth = pending.Month;
            LoadAvailableTenants(pending.TenantId);
            EditSelectedTenant = AvailableTenants.FirstOrDefault(t => t.Id == pending.TenantId);
            EditExpectedRentAmount = pending.ExpectedRentAmount;
            EditExpectedExpenseAmount = pending.ExpectedExpenseAmount;

            RefreshEditPriorBalance();
            EditPaidAmount = EditSuggestedPaidAmount;

            _editStatus = PaymentStatus.Paid;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidDate = DateTimeOffset.Now;
            EditNotes = null;

            ApplyPartialCoverageReviewState(
                pending.RequiresExpenseReview,
                pending.ReferenceFullMonthExpenseAmount,
                pending.PreviousMonthCoveredDays,
                pending.PreviousMonthTotalDays);

            IsRegisteringPending = true;
            IsNewManualPayment = false;
            IsEditing = true;
            NotifyBreakdownChanged();
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    // ─── New manual payment ──────────────────────────────────────────────────

    private void StartNewPayment()
    {
        _isLoadingForm = true;
        try
        {
            _pendingBeingRegistered = null;
            _editingPayment = null;
            RememberEditedPayment();
            SetFormProperty(_currentPropertyId);
            _isPaidAmountManuallyEdited = false;
            SaveErrorMessage = string.Empty;
            ExpenseProposalInfoText = string.Empty;
            ApplyPartialCoverageReviewState(false, null, 0, 0);

            EditYear = DateTime.Today.Year;
            EditMonth = DateTime.Today.Month;
            LoadAvailableTenants(null);
            EditSelectedTenant = null;
            EditExpectedRentAmount = 0;
            EditExpectedExpenseAmount = 0;
            EditPriorBalance = 0;

            _editStatus = PaymentStatus.Paid;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidAmount = 0;
            EditPaidDate = DateTimeOffset.Now;
            EditNotes = null;

            IsRegisteringPending = false;
            IsNewManualPayment = true;
            IsEditing = true;
            NotifyBreakdownChanged();
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    // ─── Edit existing payment ───────────────────────────────────────────────

    private void EditPayment()
    {
        if (SelectedItem == null) return;

        _isLoadingForm = true;
        try
        {
            _editingPayment = SelectedItem.Payment;
            RememberEditedPayment();
            SetFormProperty(_editingPayment.PropertyId);
            _pendingBeingRegistered = null;
            _isPaidAmountManuallyEdited = false;
            SaveErrorMessage = string.Empty;
            ExpenseProposalInfoText = string.Empty;
            ApplyPartialCoverageReviewState(false, null, 0, 0);

            EditYear = _editingPayment.Year;
            EditMonth = _editingPayment.Month;
            LoadAvailableTenants(_editingPayment.TenantId);
            EditSelectedTenant = AvailableTenants.FirstOrDefault(t => t.Id == _editingPayment.TenantId);
            EditExpectedRentAmount = _editingPayment.ExpectedRentAmount;
            EditExpectedExpenseAmount = _editingPayment.ExpectedExpenseAmount;
            EditPaidAmount = _editingPayment.PaidAmount;
            RefreshEditPriorBalance();

            _editStatus = _editingPayment.Status;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidDate = _editingPayment.PaidDate is DateTime pd ? new DateTimeOffset(pd) : null;
            EditNotes = _editingPayment.Notes;
            IsRegisteringPending = false;
            IsNewManualPayment = false;
            IsEditing = true;
            NotifyBreakdownChanged();
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    // ─── Assisted actions (Issue #3) ─────────────────────────────────────────

    private void ReloadTenantsForNewPaymentPeriod()
    {
        var previousTenantId = EditSelectedTenant?.Id;
        _isLoadingForm = true;
        try
        {
            LoadAvailableTenants(null);
            EditSelectedTenant = previousTenantId.HasValue
                ? AvailableTenants.FirstOrDefault(t => t.Id == previousTenantId.Value)
                : null;
            RefreshEditPriorBalance();
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    private void ApplyNewPaymentProposal()
    {
        ExpenseProposalInfoText = string.Empty;
        if (EditSelectedTenant == null || _formPropertyId == 0)
        {
            ApplyPartialCoverageReviewState(false, null, 0, 0);
            if (!_isPaidAmountManuallyEdited)
            {
                _isLoadingForm = true;
                try
                {
                    EditExpectedRentAmount = 0m;
                    EditExpectedExpenseAmount = 0m;
                    SetEditPaidAmountProgrammatically(0m);
                    NotifyBreakdownChanged();
                }
                finally
                {
                    _isLoadingForm = false;
                }
            }
            return;
        }

        int year = (int)EditYear;
        int month = (int)EditMonth;
        var charge = ComputeExpectedChargeForTenantMonth(EditSelectedTenant.Id, year, month);

        _isLoadingForm = true;
        try
        {
            if (charge == null)
            {
                // Do not invent obligations when no contract covers the selected period
                EditExpectedRentAmount = 0m;
                EditExpectedExpenseAmount = 0m;
                ApplyPartialCoverageReviewState(false, null, 0, 0);
            }
            else
            {
                EditExpectedRentAmount = charge.ExpectedRentAmount;
                EditExpectedExpenseAmount = charge.ExpectedExpenseAmount;
                ApplyPartialCoverageReviewState(
                    charge.RequiresExpenseReview,
                    charge.ReferenceFullMonthExpenseAmount,
                    charge.PreviousMonthCoveredDays,
                    charge.PreviousMonthTotalDays);

                bool isFuturePeriod = new DateTime(year, month, 1) > new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                if (charge.ExpensePaymentType == ExpensePaymentType.Variable
                    && !charge.RequiresExpenseReview
                    && !charge.HasPeriodChargeableInvoices
                    && isFuturePeriod)
                {
                    ExpenseProposalInfoText = "Pago futuro sin facturas repercutibles registradas en ese mes operativo; gastos propuestos en 0,00 €.";
                }
            }

            RefreshEditPriorBalance();
            NotifyBreakdownChanged();
            if (!_isPaidAmountManuallyEdited)
                SetEditPaidAmountProgrammatically(EditSuggestedPaidAmount);
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    private void ProposeExpenses()
    {
        if (EditSelectedTenant == null || _formPropertyId == 0) return;

        int year = (int)EditYear;
        int month = (int)EditMonth;
        var charge = ComputeExpectedChargeForTenantMonth(EditSelectedTenant.Id, year, month);
        if (charge == null)
        {
            ExpenseProposalInfoText = "No hay contrato activo para ese inquilino en el periodo indicado.";
            return;
        }

        ExpenseProposalInfoText = string.Empty;
        ApplyPartialCoverageReviewState(
            charge.RequiresExpenseReview,
            charge.ReferenceFullMonthExpenseAmount,
            charge.PreviousMonthCoveredDays,
            charge.PreviousMonthTotalDays);

        // Update ExpectedExpenseAmount without silently overwriting EditPaidAmount on historical records
        EditExpectedExpenseAmount = charge.ExpectedExpenseAmount;
    }

    private void ApplySuggestedPaidAmount()
    {
        RefreshEditPriorBalance();
        NotifyBreakdownChanged();
        EditPaidAmount = EditSuggestedPaidAmount;
    }

    private void ApplyPartialCoverageReviewState(bool requiresReview, decimal? refFullMonthExpense, int coveredDays, int totalDays)
    {
        RequiresExpenseReview = requiresReview;
        IsExpenseReviewConfirmed = false;
        ReferenceFullMonthExpenseAmount = refFullMonthExpense;
        if (requiresReview)
        {
            var refStr = refFullMonthExpense.HasValue ? $"{refFullMonthExpense.Value:0.00} €" : "0.00 €";
            ExpenseReviewWarningText =
                $"Cobertura contractual parcial en el mes anterior ({coveredDays}/{totalDays} días). " +
                $"Referencia con facturas del mes operativo: {refStr} (solo orientativo; el mes operativo registrado no indica fechas de consumo, emisión ni pago bancario, ni prueba ocupación física real). " +
                "Revisa e introduce el importe de gastos manualmente y confirma antes de guardar.";
        }
        else
        {
            ExpenseReviewWarningText = string.Empty;
        }
    }

    // ─── Save ────────────────────────────────────────────────────────────────

    private void SavePayment()
    {
        // With another property loaded the form stays open, unsaved. The view shows IsFormFromAnotherProperty.
        if (_formPropertyId != _currentPropertyId) return;

        if (EditSelectedTenant == null) return;
        if (RequiresExpenseReview && !IsExpenseReviewConfirmed) return;

        SaveErrorMessage = string.Empty;
        MonthlyPayment? addedPayment = null;
        bool isChanged;

        try
        {
            // BEGIN IMMEDIATE: no accepted payment can be saved between the check and the form.
            using var transaction = _db.Database.BeginTransaction();
            isChanged = IsStoredPaymentChanged();
            if (!isChanged)
            {
                addedPayment = ApplyForm();
                // LoadPayments clears the tracked entities, so a failed commit leaves them as unsaved.
                _db.SaveChanges(acceptAllChangesOnSuccess: false);
                transaction.Commit();
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException)
        {
            if (addedPayment != null)
                _db.Entry(addedPayment).State = EntityState.Detached;
            RestoreEditedPayment();

            SaveErrorMessage = IsDuplicatePayment(ex)
                ? "Ya existe un pago registrado para este inquilino en ese mes y año."
                : _findText("PaymentSaveFailedNotice") ?? "No se ha podido guardar el pago. Inténtalo de nuevo.";
            return;
        }

        if (isChanged)
        {
            // The form stays open, unsaved. The list shows the new data to open it again.
            RefreshPayments(_currentPropertyId);
            IsEditedPaymentChanged = true;
            return;
        }

        _editedPaymentAtOpening = null;
        LoadPayments(_currentPropertyId);
        CancelEdit();
    }

    /// <summary>True for SQLITE_CONSTRAINT_UNIQUE: the tenant already has a payment in that month.</summary>
    private static bool IsDuplicatePayment(Exception ex) =>
        (ex as SqliteException ?? ex.InnerException as SqliteException)
            is { SqliteErrorCode: 19, SqliteExtendedErrorCode: 2067 };

    /// <summary>Undoes ApplyForm after a failed save, so that a later save of the context does not write the form.</summary>
    private void RestoreEditedPayment()
    {
        if (_editingPayment == null) return;

        var entry = _db.Entry(_editingPayment);
        if (entry.State != EntityState.Modified) return;

        entry.CurrentValues.SetValues(entry.OriginalValues);
        entry.State = EntityState.Unchanged;
    }

    private bool IsStoredPaymentChanged()
    {
        if (_editingPayment == null) return false;

        var stored = _db.MonthlyPayments.AsNoTracking().FirstOrDefault(p => p.Id == _editingPayment.Id);
        return stored != null && DiffersFromOpening(stored);
    }

    /// <summary>Copies the form to the edited payment, or to a new one that it adds and returns.</summary>
    private MonthlyPayment? ApplyForm()
    {
        if (_editingPayment == null)
        {
            // New record (registering a pending payment)
            var addedPayment = new MonthlyPayment
            {
                PropertyId = _formPropertyId,
                TenantId = EditSelectedTenant!.Id,
                Year = (int)EditYear,
                Month = (int)EditMonth,
                ExpectedRentAmount = EditExpectedRentAmount,
                ExpectedExpenseAmount = EditExpectedExpenseAmount,
                PaidAmount = EditPaidAmount,
                Status = EditStatus,
                PaidDate = EditPaidDate?.DateTime,
                Notes = EditNotes?.Trim()
            };
            _db.MonthlyPayments.Add(addedPayment);
            return addedPayment;
        }

        // Update existing record
        _editingPayment.TenantId = EditSelectedTenant!.Id;
        _editingPayment.Year = (int)EditYear;
        _editingPayment.Month = (int)EditMonth;
        _editingPayment.ExpectedRentAmount = EditExpectedRentAmount;
        _editingPayment.ExpectedExpenseAmount = EditExpectedExpenseAmount;
        _editingPayment.PaidAmount = EditPaidAmount;
        _editingPayment.Status = EditStatus;
        _editingPayment.PaidDate = EditPaidDate?.DateTime;
        _editingPayment.Notes = EditNotes?.Trim();
        return null;
    }

    private void CancelEdit()
    {
        _isLoadingForm = true;
        try
        {
            _editingPayment = null;
            RememberEditedPayment();
            _pendingBeingRegistered = null;
            _isPaidAmountManuallyEdited = false;
            SaveErrorMessage = string.Empty;
            ExpenseProposalInfoText = string.Empty;
            ApplyPartialCoverageReviewState(false, null, 0, 0);
            SelectedItem = null;
            EditSelectedTenant = null;
            EditYear = CurrentYear;
            EditMonth = DateTime.Today.Month;
            EditExpectedRentAmount = 0;
            EditExpectedExpenseAmount = 0;
            EditPriorBalance = 0;
            EditPaidAmount = 0;

            _editStatus = PaymentStatus.Paid;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidDate = null;
            EditNotes = null;
            IsEditing = false;
            IsRegisteringPending = false;
            IsNewManualPayment = false;
            NotifyBreakdownChanged();
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    // ─── Delete ──────────────────────────────────────────────────────────────

    /// <summary>Asks for confirmation to delete the given payments. They are deleted all together or none.</summary>
    public void DeletePayments(IEnumerable<PaymentDisplayItem> itemsToDelete)
    {
        var ids = itemsToDelete.Select(i => i.Payment.Id).Distinct().ToList();
        if (ids.Count == 0) return;

        SetPaymentsToDelete(ids);
        HasDeleteError = false;
        IsConfirmingDeletePayment = true;
    }

    private bool _isConfirmingDeletePayment;
    public bool IsConfirmingDeletePayment
    {
        get => _isConfirmingDeletePayment;
        set
        {
            if (SetProperty(ref _isConfirmingDeletePayment, value))
                OnPropertyChanged(nameof(IsMainContentEnabled));
        }
    }

    public bool IsMainContentEnabled => !IsConfirmingDeletePayment && !IsShowingExplanation;

    private bool _hasDeleteError;
    /// <summary>True when the deletion failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifiers and not the records, which are no longer tracked after a reload.
    private List<int> _paymentsToDeleteIds = new();

    /// <summary>Number of payments that the open confirmation would delete.</summary>
    public int PaymentsToDeleteCount => _paymentsToDeleteIds.Count;

    private void SetPaymentsToDelete(List<int> ids)
    {
        _paymentsToDeleteIds = ids;
        OnPropertyChanged(nameof(PaymentsToDeleteCount));
    }

    private void DeletePayment(object? param)
    {
        if (param is PaymentDisplayItem item) DeletePayments(new[] { item });
    }

    private void ConfirmDeletePayment()
    {
        var ids = _paymentsToDeleteIds;
        if (ids.Count == 0) return;

        HasDeleteError = !_db.TryDelete<MonthlyPayment>(p => ids.Contains(p.Id));
        if (HasDeleteError) return;

        // A form open for another payment is kept.
        if (_editingPayment != null && ids.Contains(_editingPayment.Id)) CancelEdit();

        CancelDeletePayment();
        RefreshPayments(_currentPropertyId);
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeletePayment()
    {
        SetPaymentsToDelete(new List<int>());
        HasDeleteError = false;
        IsConfirmingDeletePayment = false;
    }

    // ─── Charge Explanation (Read-Only, Offline) ─────────────────────────────

    public bool IsShowingExplanation
    {
        get => _isShowingExplanation;
        private set
        {
            if (SetProperty(ref _isShowingExplanation, value))
                OnPropertyChanged(nameof(IsMainContentEnabled));
        }
    }

    public string ExplanationTitle
    {
        get => _explanationTitle;
        private set => SetProperty(ref _explanationTitle, value);
    }

    public string ExplanationText
    {
        get => _explanationText;
        private set => SetProperty(ref _explanationText, value);
    }

    public ChargeExplanationResult? CurrentExplanation => _currentExplanation;

    public bool CanCompareWithCurrentRecalculation =>
        _currentExplanation != null &&
        _currentExplanation.HasPersistedPayment &&
        !_currentExplanation.IsRecalculationIncluded;

    private static bool IsSpanishLanguage()
    {
        try
        {
            var lang = SettingsPersistence.LoadSettings().Language;
            return !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private void ExplainPending(ComputedPendingPayment? pending)
    {
        if (pending == null) return;
        ShowExplanation(pending.TenantId, pending.Year, pending.Month, includeCurrentRecalculation: false);
    }

    private void ExplainHistoricalPayment(PaymentDisplayItem? item)
    {
        if (item?.Payment == null) return;
        ShowExplanation(item.Payment.TenantId, item.Payment.Year, item.Payment.Month, includeCurrentRecalculation: false);
    }

    private void CompareWithCurrentRecalculation()
    {
        if (_currentExplanation == null) return;
        ShowExplanation(
            _currentExplanation.TenantId,
            _currentExplanation.Year,
            _currentExplanation.Month,
            includeCurrentRecalculation: true);
    }

    private void ShowExplanation(int tenantId, int year, int month, bool includeCurrentRecalculation)
    {
        var result = ChargeExplanationService.ExplainFromDb(
            _db,
            _currentPropertyId,
            tenantId,
            year,
            month,
            includeCurrentRecalculation);

        var isSpanish = IsSpanishLanguage();
        _currentExplanation = result;
        ExplanationTitle = isSpanish
            ? $"Explicación de cuota — {result.TenantName} ({year:0000}-{month:00})"
            : $"Charge Explanation — {result.TenantName} ({year:0000}-{month:00})";
        ExplanationText = ChargeExplanationFormatter.Format(result, isSpanish);
        IsShowingExplanation = true;
        OnPropertyChanged(nameof(CurrentExplanation));
        OnPropertyChanged(nameof(CanCompareWithCurrentRecalculation));
    }

    private void CloseExplanation()
    {
        _currentExplanation = null;
        ExplanationTitle = string.Empty;
        ExplanationText = string.Empty;
        IsShowingExplanation = false;
        OnPropertyChanged(nameof(CurrentExplanation));
        OnPropertyChanged(nameof(CanCompareWithCurrentRecalculation));
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private void LoadAvailableTenants(int? includeTenantId = null)
    {
        AvailableTenants.Clear();

        var targetYear = EditYear > 2000 ? (int)EditYear : DateTime.Today.Year;
        var targetMonth = EditMonth > 0 ? (int)EditMonth : DateTime.Today.Month;
        var monthStart = new DateOnly(targetYear, targetMonth, 1);
        var monthEnd = new DateOnly(targetYear, targetMonth, DateTime.DaysInMonth(targetYear, targetMonth));

        var propertyContracts = _db.RentalContracts.Include(c => c.ExpenseOverrides).Where(c => c.PropertyId == _formPropertyId).ToList();
        var contractIds = propertyContracts.Select(c => c.Id).ToList();
        var propertyExtensions = _db.RentalContractExtensions.Where(e => contractIds.Contains(e.RentalContractId)).ToList();

        var activeTenantIds = propertyContracts
            .Where(c =>
            {
                var exts = propertyExtensions.Where(e => e.RentalContractId == c.Id).ToList();
                bool isContractActive = ExpectedChargeCalculator.OverlapsMonth(c.StartDate, c.EndDate, monthStart, monthEnd);
                bool isExtensionActive = exts.Any(e => ExpectedChargeCalculator.OverlapsMonth(e.StartDate, e.EndDate, monthStart, monthEnd));
                return isContractActive || isExtensionActive;
            })
            .Select(c => c.TenantId)
            .Distinct()
            .ToHashSet();

        foreach (var tenant in _db.Tenants
            .Where(t => t.PropertyId == _formPropertyId)
            .ToList()
            .Where(t => activeTenantIds.Contains(t.Id) || t.Id == includeTenantId)
            .OrderBy(t => t.FullName))
        {
            AvailableTenants.Add(tenant);
        }
    }

    private ExpectedChargeResult? ComputeExpectedChargeForTenantMonth(int tenantId, int year, int month)
    {
        var contracts = _db.RentalContracts
            .Include(c => c.ExpenseOverrides)
            .Where(c => c.TenantId == tenantId && c.PropertyId == _formPropertyId)
            .ToList();
        var contractIds = contracts.Select(c => c.Id).ToList();
        var extensions = _db.RentalContractExtensions
            .Where(e => contractIds.Contains(e.RentalContractId))
            .ToList();
        var propertyInvoices = _db.ExpenseInvoices
            .Where(i => i.PropertyId == _formPropertyId)
            .ToList();
        var allCategories = _db.ExpenseCategories.ToList();

        return ExpectedChargeCalculator.CalculateForTenantMonth(
            tenantId, year, month, contracts, extensions, propertyInvoices, allCategories);
    }
}
