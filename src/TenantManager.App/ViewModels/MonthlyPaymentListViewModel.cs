using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Payments;

namespace TenantManager.App.ViewModels;

public class PaymentDisplayItem
{
    public MonthlyPayment Payment { get; init; } = null!;
    public string TenantName { get; set; } = string.Empty;
}

public class MonthlyPaymentListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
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

    private int _currentPropertyId;

    private static readonly int CurrentYear = DateTime.Today.Year;

    public MonthlyPaymentListViewModel() : this(new AppDbContext())
    {
    }

    public MonthlyPaymentListViewModel(AppDbContext db)
    {
        _db = db;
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

        DeletePaymentCommand = new RelayCommand(param => DeletePayment(param));
        ConfirmDeletePaymentCommand = new RelayCommand(_ => ConfirmDeletePayment());
        CancelDeletePaymentCommand = new RelayCommand(_ => CancelDeletePayment());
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
    public RelayCommand DeletePaymentCommand { get; }
    public RelayCommand ConfirmDeletePaymentCommand { get; }
    public RelayCommand CancelDeletePaymentCommand { get; }

    public PaymentDisplayItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                IsConfirmingDeletePayment = false;
                if (_selectedItem != null) EditPayment();
            }
        }
    }

    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    public bool IsRegisteringPending
    {
        get => _isRegisteringPending;
        set => SetProperty(ref _isRegisteringPending, value);
    }

    public bool IsNewManualPayment
    {
        get => _isNewManualPayment;
        set => SetProperty(ref _isNewManualPayment, value);
    }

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
        set => SetProperty(ref _editSelectedTenant, value);
    }

    public decimal EditYear
    {
        get => _editYear;
        set => SetProperty(ref _editYear, value);
    }

    public decimal EditMonth
    {
        get => _editMonth;
        set => SetProperty(ref _editMonth, value);
    }

    public decimal EditExpectedRentAmount
    {
        get => _editExpectedRentAmount;
        set => SetProperty(ref _editExpectedRentAmount, value);
    }

    public decimal EditExpectedExpenseAmount
    {
        get => _editExpectedExpenseAmount;
        set => SetProperty(ref _editExpectedExpenseAmount, value);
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
                    decimal balance = EditSelectedTenant != null
                        ? GetTenantBalance(EditSelectedTenant.Id, excludePaymentId: null)
                        : 0m;
                    decimal expectedTotal = EditExpectedRentAmount + EditExpectedExpenseAmount;
                    decimal suggested = TenantBalanceCalculator.CalculateSuggestedPaidAmount(
                        EditExpectedRentAmount, EditExpectedExpenseAmount, balance);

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
        _currentPropertyId = propertyId;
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
                TenantName = tenantLookup.TryGetValue(payment.TenantId, out var name) ? name : $"(id={payment.TenantId})"
            });
        }

        // 2. Compute pending payments automatically from active contracts
        ComputePendingPayments(tenantLookup);

        ApplyFiltersAndSort();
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
                    var contractInfo = GetContractForTenantMonth(contract.TenantId, year, month, contracts, extensions);
                    if (contractInfo.HasValue)
                    {
                        var info = contractInfo.Value;
                        pending.Add(new ComputedPendingPayment
                        {
                            TenantId = contract.TenantId,
                            TenantName = tenantLookup.TryGetValue(contract.TenantId, out var name) ? name : $"(id={contract.TenantId})",
                            Year = year,
                            Month = month,
                            ExpectedRentAmount = info.rent,
                            ExpectedExpenseAmount = info.expense,
                            ContractId = contract.Id,
                            RequiresExpenseReview = info.requiresReview,
                            ReferenceFullMonthExpenseAmount = info.referenceFullMonthExpense,
                            PreviousMonthCoveredDays = info.prevCoveredDays,
                            PreviousMonthTotalDays = info.prevTotalDays,
                            ExpenseReviewNotice = info.reviewNotice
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
                i.Payment.Status.ToString().ToLowerInvariant().Contains(q));
        }

        filtered = _sortColumn switch
        {
            "Tenant" => _sortAscending ? filtered.OrderBy(i => i.TenantName) : filtered.OrderByDescending(i => i.TenantName),
            "Year" => _sortAscending ? filtered.OrderBy(i => i.Payment.Year).ThenBy(i => i.Payment.Month) : filtered.OrderByDescending(i => i.Payment.Year).ThenByDescending(i => i.Payment.Month),
            "Month" => _sortAscending ? filtered.OrderBy(i => i.Payment.Month) : filtered.OrderByDescending(i => i.Payment.Month),
            "Total" => _sortAscending ? filtered.OrderBy(i => i.Payment.ExpectedRentAmount + i.Payment.ExpectedExpenseAmount) : filtered.OrderByDescending(i => i.Payment.ExpectedRentAmount + i.Payment.ExpectedExpenseAmount),
            "Status" => _sortAscending ? filtered.OrderBy(i => i.Payment.Status.ToString()) : filtered.OrderByDescending(i => i.Payment.Status.ToString()),
            _ => filtered.OrderByDescending(i => i.Payment.Year).ThenByDescending(i => i.Payment.Month)
        };

        Payments.Clear();
        foreach (var inv in filtered)
            Payments.Add(inv);
    }

    // ─── Register pending payment ────────────────────────────────────────────

    public decimal GetTenantBalance(int tenantId, int? excludePaymentId = null)
    {
        var payments = _db.MonthlyPayments
            .Where(p => p.TenantId == tenantId && p.PropertyId == _currentPropertyId)
            .ToList();
        return TenantBalanceCalculator.CalculateBalance(payments, tenantId, _currentPropertyId, excludePaymentId);
    }

    private void StartRegisterPending(ComputedPendingPayment? pending)
    {
        if (pending == null) return;

        _isLoadingForm = true;
        try
        {
            _pendingBeingRegistered = pending;
            _editingPayment = null;
            _isPaidAmountManuallyEdited = false;

            LoadAvailableTenants(pending.TenantId);
            EditSelectedTenant = AvailableTenants.FirstOrDefault(t => t.Id == pending.TenantId);
            EditYear = pending.Year;
            EditMonth = pending.Month;
            EditExpectedRentAmount = pending.ExpectedRentAmount;
            EditExpectedExpenseAmount = pending.ExpectedExpenseAmount;

            decimal balance = GetTenantBalance(pending.TenantId, excludePaymentId: null);
            EditPaidAmount = TenantBalanceCalculator.CalculateSuggestedPaidAmount(
                pending.ExpectedRentAmount, pending.ExpectedExpenseAmount, balance);

            _editStatus = PaymentStatus.Paid;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidDate = DateTimeOffset.Now;
            EditNotes = null;

            RequiresExpenseReview = pending.RequiresExpenseReview;
            IsExpenseReviewConfirmed = false;
            ReferenceFullMonthExpenseAmount = pending.ReferenceFullMonthExpenseAmount;
            if (pending.RequiresExpenseReview)
            {
                var refStr = pending.ReferenceFullMonthExpenseAmount.HasValue
                    ? $"{pending.ReferenceFullMonthExpenseAmount.Value:0.00} €"
                    : "0.00 €";
                ExpenseReviewWarningText =
                    $"Cobertura contractual parcial en el mes anterior ({pending.PreviousMonthCoveredDays}/{pending.PreviousMonthTotalDays} días). " +
                    $"Referencia mes completo: {refStr} (solo orientativo; las facturas no incluyen fechas de consumo ni prueban ocupación real). " +
                    "Revisa e introduce el importe de gastos manualmente y confirma antes de guardar.";
            }
            else
            {
                ExpenseReviewWarningText = string.Empty;
            }

            IsRegisteringPending = true;
            IsNewManualPayment = false;
            IsEditing = true;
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
            _isPaidAmountManuallyEdited = false;
            RequiresExpenseReview = false;
            IsExpenseReviewConfirmed = false;
            ReferenceFullMonthExpenseAmount = null;
            ExpenseReviewWarningText = string.Empty;

            LoadAvailableTenants(null);
            EditSelectedTenant = null;
            EditYear = DateTime.Today.Year;
            EditMonth = DateTime.Today.Month;
            EditExpectedRentAmount = 0;
            EditExpectedExpenseAmount = 0;

            _editStatus = PaymentStatus.Paid;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidAmount = 0;
            EditPaidDate = DateTimeOffset.Now;
            EditNotes = null;

            IsRegisteringPending = false;
            IsNewManualPayment = true;
            IsEditing = true;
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
            _pendingBeingRegistered = null;
            _isPaidAmountManuallyEdited = false;
            RequiresExpenseReview = false;
            IsExpenseReviewConfirmed = false;
            ReferenceFullMonthExpenseAmount = null;
            ExpenseReviewWarningText = string.Empty;

            LoadAvailableTenants(_editingPayment.TenantId);
            EditSelectedTenant = AvailableTenants.FirstOrDefault(t => t.Id == _editingPayment.TenantId);
            EditYear = _editingPayment.Year;
            EditMonth = _editingPayment.Month;
            EditExpectedRentAmount = _editingPayment.ExpectedRentAmount;
            EditExpectedExpenseAmount = _editingPayment.ExpectedExpenseAmount;
            EditPaidAmount = _editingPayment.PaidAmount;

            _editStatus = _editingPayment.Status;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidDate = _editingPayment.PaidDate is DateTime pd ? new DateTimeOffset(pd) : null;
            EditNotes = _editingPayment.Notes;
            IsRegisteringPending = false;
            IsNewManualPayment = false;
            IsEditing = true;
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    // ─── Save ────────────────────────────────────────────────────────────────

    private void SavePayment()
    {
        if (EditSelectedTenant == null) return;
        if (RequiresExpenseReview && !IsExpenseReviewConfirmed) return;

        if (_editingPayment == null)
        {
            // New record (registering a pending payment)
            var payment = new MonthlyPayment
            {
                PropertyId = _currentPropertyId,
                TenantId = EditSelectedTenant.Id,
                Year = (int)EditYear,
                Month = (int)EditMonth,
                ExpectedRentAmount = EditExpectedRentAmount,
                ExpectedExpenseAmount = EditExpectedExpenseAmount,
                PaidAmount = EditPaidAmount,
                Status = EditStatus,
                PaidDate = EditPaidDate?.DateTime,
                Notes = EditNotes?.Trim()
            };
            _db.MonthlyPayments.Add(payment);
        }
        else
        {
            // Update existing record
            _editingPayment.TenantId = EditSelectedTenant.Id;
            _editingPayment.Year = (int)EditYear;
            _editingPayment.Month = (int)EditMonth;
            _editingPayment.ExpectedRentAmount = EditExpectedRentAmount;
            _editingPayment.ExpectedExpenseAmount = EditExpectedExpenseAmount;
            _editingPayment.PaidAmount = EditPaidAmount;
            _editingPayment.Status = EditStatus;
            _editingPayment.PaidDate = EditPaidDate?.DateTime;
            _editingPayment.Notes = EditNotes?.Trim();
        }

        try
        {
            _db.SaveChanges();
        }
        catch (DbUpdateException)
        {
            LoadPayments(_currentPropertyId);
            CancelEdit();
            return;
        }

        LoadPayments(_currentPropertyId);
        CancelEdit();
    }

    private void CancelEdit()
    {
        _isLoadingForm = true;
        try
        {
            _editingPayment = null;
            _pendingBeingRegistered = null;
            _isPaidAmountManuallyEdited = false;
            RequiresExpenseReview = false;
            IsExpenseReviewConfirmed = false;
            ReferenceFullMonthExpenseAmount = null;
            ExpenseReviewWarningText = string.Empty;
            SelectedItem = null;
            EditSelectedTenant = null;
            EditYear = CurrentYear;
            EditMonth = DateTime.Today.Month;
            EditExpectedRentAmount = 0;
            EditExpectedExpenseAmount = 0;
            EditPaidAmount = 0;

            _editStatus = PaymentStatus.Paid;
            OnPropertyChanged(nameof(EditStatus));
            OnPropertyChanged(nameof(IsPaidAmountEnabled));

            EditPaidDate = null;
            EditNotes = null;
            IsEditing = false;
            IsRegisteringPending = false;
            IsNewManualPayment = false;
        }
        finally
        {
            _isLoadingForm = false;
        }
    }

    // ─── Delete ──────────────────────────────────────────────────────────────

    public void DeletePayments(IEnumerable<PaymentDisplayItem> itemsToDelete)
    {
        if (itemsToDelete == null || !itemsToDelete.Any()) return;

        foreach (var item in itemsToDelete)
            _db.MonthlyPayments.Remove(item.Payment);

        _db.SaveChanges();
        LoadPayments(_currentPropertyId);
    }

    private bool _isConfirmingDeletePayment;
    public bool IsConfirmingDeletePayment
    {
        get => _isConfirmingDeletePayment;
        set => SetProperty(ref _isConfirmingDeletePayment, value);
    }

    private PaymentDisplayItem? _paymentToDelete;

    private void DeletePayment(object? param)
    {
        if (param is PaymentDisplayItem item)
        {
            _paymentToDelete = item;
            IsConfirmingDeletePayment = true;
        }
    }

    private void ConfirmDeletePayment()
    {
        if (_paymentToDelete != null)
        {
            _db.MonthlyPayments.Remove(_paymentToDelete.Payment);
            _db.SaveChanges();

            if (SelectedItem?.Payment?.Id == _paymentToDelete.Payment.Id)
                SelectedItem = null;

            _paymentToDelete = null;
            IsConfirmingDeletePayment = false;
            LoadPayments(_currentPropertyId);
        }
    }

    private void CancelDeletePayment()
    {
        _paymentToDelete = null;
        IsConfirmingDeletePayment = false;
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private void LoadAvailableTenants(int? includeTenantId = null)
    {
        AvailableTenants.Clear();

        var targetYear = EditYear > 2000 ? (int)EditYear : DateTime.Today.Year;
        var targetMonth = EditMonth > 0 ? (int)EditMonth : DateTime.Today.Month;
        var targetDateStart = new DateTimeOffset(new DateTime(targetYear, targetMonth, 1));
        var targetDateEnd = targetDateStart.AddMonths(1).AddDays(-1);

        var propertyContracts = _db.RentalContracts.Include(c => c.ExpenseOverrides).Where(c => c.PropertyId == _currentPropertyId).ToList();
        var contractIds = propertyContracts.Select(c => c.Id).ToList();
        var propertyExtensions = _db.RentalContractExtensions.Where(e => contractIds.Contains(e.RentalContractId)).ToList();

        var activeTenantIds = propertyContracts
            .Where(c => {
                var exts = propertyExtensions.Where(e => e.RentalContractId == c.Id).ToList();
                bool isContractActive = c.StartDate <= targetDateEnd && (c.EndDate == null || c.EndDate >= targetDateStart);
                bool isExtensionActive = exts.Any(e => e.StartDate <= targetDateEnd && (e.EndDate == null || e.EndDate >= targetDateStart));
                return isContractActive || isExtensionActive;
            })
            .Select(c => c.TenantId)
            .Distinct()
            .ToHashSet();

        foreach (var tenant in _db.Tenants
            .Where(t => t.PropertyId == _currentPropertyId)
            .ToList()
            .Where(t => activeTenantIds.Contains(t.Id) || t.Id == includeTenantId)
            .OrderBy(t => t.FullName))
        {
            AvailableTenants.Add(tenant);
        }
    }

    /// <summary>
    /// Returns the expected rent, expense, and optional partial-coverage review metadata for a tenant in a given month/year.
    /// Uses pre-loaded contracts and extensions to avoid multiple DB readers.
    /// </summary>
    private (decimal rent, decimal expense, ExpensePaymentType expenseType, bool requiresReview, decimal? referenceFullMonthExpense, int prevCoveredDays, int prevTotalDays, string? reviewNotice)? GetContractForTenantMonth(
        int tenantId, int year, int month,
        List<RentalContract> allContracts,
        List<RentalContractExtension> allExtensions)
    {
        var targetDateStart = new DateTimeOffset(new DateTime(year, month, 1));
        var targetDateEnd = targetDateStart.AddMonths(1).AddDays(-1);

        var contracts = allContracts.Where(c => c.TenantId == tenantId).ToList();
        var contractIds = contracts.Select(c => c.Id).ToList();
        var extensions = allExtensions.Where(e => contractIds.Contains(e.RentalContractId)).ToList();

        var activeContract = contracts
            .Where(c => c.StartDate <= targetDateEnd && (!c.EndDate.HasValue || c.EndDate.Value >= targetDateStart))
            .OrderByDescending(c => c.StartDate)
            .FirstOrDefault();

        if (activeContract == null)
        {
            var standaloneExtension = extensions
                .Where(e => e.StartDate <= targetDateEnd && (!e.EndDate.HasValue || e.EndDate.Value >= targetDateStart))
                .OrderByDescending(e => e.StartDate)
                .FirstOrDefault();
            if (standaloneExtension == null) return null;

            var baseContract = allContracts.FirstOrDefault(c => c.Id == standaloneExtension.RentalContractId);
            var prevCoverage = baseContract != null
                ? ContractCoverageEvaluator.EvaluatePreviousMonthCoverage(baseContract, extensions, year, month)
                : new MonthCoverageResult(MonthCoverageStatus.None, 0, DateTime.DaysInMonth(new DateTime(year, month, 1).AddMonths(-1).Year, new DateTime(year, month, 1).AddMonths(-1).Month));

            return ComputeExpense(
                standaloneExtension.MonthlyRent,
                standaloneExtension.ExpensePaymentType,
                standaloneExtension.FixedExpenseAmount,
                standaloneExtension.VariableExpensePercentage,
                year, month, prevCoverage, baseContract?.ExpenseOverrides);
        }

        var activeExtension = extensions
            .Where(e => e.RentalContractId == activeContract.Id && e.StartDate <= targetDateEnd && (!e.EndDate.HasValue || e.EndDate.Value >= targetDateStart))
            .OrderByDescending(e => e.StartDate)
            .FirstOrDefault();

        var contractPrevCoverage = ContractCoverageEvaluator.EvaluatePreviousMonthCoverage(activeContract, extensions, year, month);

        if (activeExtension != null)
            return ComputeExpense(
                activeExtension.MonthlyRent,
                activeExtension.ExpensePaymentType,
                activeExtension.FixedExpenseAmount,
                activeExtension.VariableExpensePercentage,
                year, month, contractPrevCoverage, activeContract.ExpenseOverrides);

        return ComputeExpense(
            activeContract.MonthlyRent,
            activeContract.ExpensePaymentType,
            activeContract.FixedExpenseAmount,
            activeContract.VariableExpensePercentage,
            year, month, contractPrevCoverage, activeContract.ExpenseOverrides);
    }

    // Overload used from SavePayment for validation
    private (decimal rent, decimal expense, ExpensePaymentType expenseType, bool requiresReview, decimal? referenceFullMonthExpense, int prevCoveredDays, int prevTotalDays, string? reviewNotice)? GetContractForTenantMonth(int tenantId, int year, int month)
    {
        var contracts = _db.RentalContracts.Include(c => c.ExpenseOverrides).Where(c => c.TenantId == tenantId && c.PropertyId == _currentPropertyId).ToList();
        var contractIds = contracts.Select(c => c.Id).ToList();
        var extensions = _db.RentalContractExtensions.Where(e => contractIds.Contains(e.RentalContractId)).ToList();
        return GetContractForTenantMonth(tenantId, year, month, contracts, extensions);
    }

    private (decimal rent, decimal expense, ExpensePaymentType expenseType, bool requiresReview, decimal? referenceFullMonthExpense, int prevCoveredDays, int prevTotalDays, string? reviewNotice) ComputeExpense(
        decimal rent,
        ExpensePaymentType expenseType,
        decimal fixedExpenseAmount,
        decimal variableExpensePercentage,
        int year,
        int month,
        MonthCoverageResult prevMonthCoverage,
        ICollection<ContractExpensePercentageOverride>? expenseOverrides = null)
    {
        if (expenseType == ExpensePaymentType.Fixed)
            return (rent, fixedExpenseAmount, expenseType, false, null, 0, 0, null);

        if (prevMonthCoverage.Status == MonthCoverageStatus.None)
            return (rent, fixedExpenseAmount, expenseType, false, null, prevMonthCoverage.CoveredDays, prevMonthCoverage.TotalDaysInMonth, null);

        var targetDate = new DateTime(year, month, 1).AddMonths(-1);
        var targetYear = targetDate.Year;
        var targetMonth = targetDate.Month;

        var chargeableCategories = _db.ExpenseCategories.Where(c => c.IsChargeable).Select(c => c.Id).ToList();
        var invoices = _db.ExpenseInvoices
            .Where(i => i.Year == targetYear && i.Month == targetMonth && i.PropertyId == _currentPropertyId && chargeableCategories.Contains(i.CategoryId))
            .ToList();

        decimal variableExpense = 0;
        foreach (var invoice in invoices)
        {
            var overridePct = expenseOverrides?.FirstOrDefault(o => o.CategoryId == invoice.CategoryId)?.Percentage;
            var pctToApply = overridePct ?? variableExpensePercentage;
            variableExpense += invoice.Amount * (pctToApply / 100m);
        }

        if (prevMonthCoverage.Status == MonthCoverageStatus.Partial)
        {
            var notice = $"⚠ Revisar gastos (cobertura parcial M-1: {prevMonthCoverage.CoveredDays}/{prevMonthCoverage.TotalDaysInMonth} d)";
            return (rent, fixedExpenseAmount, expenseType, true, variableExpense, prevMonthCoverage.CoveredDays, prevMonthCoverage.TotalDaysInMonth, notice);
        }

        return (rent, fixedExpenseAmount + variableExpense, expenseType, false, null, prevMonthCoverage.CoveredDays, prevMonthCoverage.TotalDaysInMonth, null);
    }
}
