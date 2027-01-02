using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Contracts;

namespace TenantManager.App.ViewModels;

public enum ContractStatusFilter
{
    Active,
    Expired,
    All
}

public class ContractDisplayItem
{
    public RentalContract Contract { get; init; } = null!;
    public string TenantName { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string FileStatus { get; set; } = string.Empty;
    public bool FileExists { get; set; }
    public bool HasFile => FileExists;
    public DateTimeOffset StartDate { get; set; }
    public DateTimeOffset? EndDate { get; set; }
    public decimal MonthlyRent { get; set; }
    public decimal DepositAmount { get; set; }
    public int PaymentDay { get; set; } = 1;
    public int ExtensionCount { get; set; }
    
    public IReadOnlyList<RentalContractExtension> Extensions { get; init; } = Array.Empty<RentalContractExtension>();
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;

    public bool IsActive => ContractActivityRule.IsActiveBySpan(Contract, Extensions, EndDate, Clock());
}

public class ContractListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private readonly Func<DateTimeOffset> _clock;
    private List<ContractDisplayItem> _allContracts = new();
    private string _searchQuery = string.Empty;
    private ContractStatusFilter _selectedStatusFilter = ContractStatusFilter.Active;
    private ContractDisplayItem? _selectedItem;
    private RentalContract? _editingContract;
    private bool _isEditing;
    private Tenant? _editSelectedTenant;
    private Room? _editSelectedRoom;
    private GarageSpot? _editSelectedGarageSpot;
    private bool _isGarageContract;
    private string _editFilePath = string.Empty;
    private byte[]? _editFileContent;
    private DateTimeOffset? _editStartDate;
    private DateTimeOffset? _editEndDate;
    private decimal _editMonthlyRent;
    private decimal _editDepositAmount;
    private ExpensePaymentType _editExpensePaymentType;
    private decimal _editFixedExpenseAmount;
    private decimal _editVariableExpensePercentage;
    private string? _editNotes;
    private int _currentPropertyId;
    // The contract form and its extension form belong to the property where they were opened.
    private int _formPropertyId;

    public ContractListViewModel() : this(new AppDbContext())
    {
    }

    public ContractListViewModel(AppDbContext db, Func<DateTimeOffset>? clock = null)
    {
        _db = db;
        _clock = clock ?? (() => DateTimeOffset.Now);
        Contracts = new ObservableCollection<ContractDisplayItem>();
        AvailableTenants = new ObservableCollection<Tenant>();
        AvailableRooms = new ObservableCollection<Room>();
        AvailableGarageSpots = new ObservableCollection<GarageSpot>();
        AvailableExpenseTypes = new ObservableCollection<ExpensePaymentType>(Enum.GetValues<ExpensePaymentType>());
        AvailableStatusFilters = new ObservableCollection<ContractStatusFilter>(Enum.GetValues<ContractStatusFilter>());
        Extensions = new ObservableCollection<RentalContractExtension>();

        EditExpenseOverrides = new ObservableCollection<ContractExpensePercentageOverride>();
        AvailableExpenseCategories = new ObservableCollection<ExpenseCategory>();
        
        LoadContractsCommand = new RelayCommand(_ => LoadContracts(_currentPropertyId));
        NewContractCommand = new RelayCommand(_ => StartNewContract());
        EditContractCommand = new RelayCommand(_ => EditContract());
        SaveContractCommand = new RelayCommand(_ => SaveContract());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        OpenFileCommand = new RelayCommand(param => OpenFile(param));
        DeleteContractCommand = new RelayCommand(param => DeleteContract(param));
        SortCommand = new RelayCommand(field => Sort(field as string));
        ConfirmDeleteContractCommand = new RelayCommand(_ => ConfirmDeleteContract());
        CancelDeleteContractCommand = new RelayCommand(_ => CancelDeleteContract());
        AddExpenseOverrideCommand = new RelayCommand(_ => AddExpenseOverride());
        RemoveExpenseOverrideCommand = new RelayCommand(param => RemoveExpenseOverride(param));

        NewExtensionCommand = new RelayCommand(_ => StartNewExtension());
        EditExtensionCommand = new RelayCommand(_ => EditExtension());
        SaveExtensionCommand = new RelayCommand(_ => SaveExtension());
        CancelExtensionCommand = new RelayCommand(_ => CancelExtension());
        DeleteExtensionCommand = new RelayCommand(_ => DeleteExtension());
        OpenFileExtensionCommand = new RelayCommand(_ => OpenFileExtension());
        ConfirmDeleteExtensionCommand = new RelayCommand(_ => ConfirmDeleteExtension());
        CancelDeleteExtensionCommand = new RelayCommand(_ => CancelDeleteExtension());
    }

    public ObservableCollection<ContractDisplayItem> Contracts { get; }
    public ObservableCollection<Tenant> AvailableTenants { get; }
    public ObservableCollection<Room> AvailableRooms { get; }
    public ObservableCollection<GarageSpot> AvailableGarageSpots { get; }
    public ObservableCollection<ExpensePaymentType> AvailableExpenseTypes { get; }
    public ObservableCollection<ContractStatusFilter> AvailableStatusFilters { get; }
    public ObservableCollection<ContractExpensePercentageOverride> EditExpenseOverrides { get; }
    public ObservableCollection<ExpenseCategory> AvailableExpenseCategories { get; }
    public ObservableCollection<RentalContractExtension> Extensions { get; }

    public ContractStatusFilter SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
            {
                ApplyFiltersAndSort();
            }
        }
    }

    public RelayCommand LoadContractsCommand { get; }
    public RelayCommand NewContractCommand { get; }
    public RelayCommand EditContractCommand { get; }
    public RelayCommand SaveContractCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand OpenFileCommand { get; }
    public RelayCommand DeleteContractCommand { get; }
    public RelayCommand SortCommand { get; }
    public RelayCommand ConfirmDeleteContractCommand { get; }
    public RelayCommand CancelDeleteContractCommand { get; }
    public RelayCommand AddExpenseOverrideCommand { get; }
    public RelayCommand RemoveExpenseOverrideCommand { get; }

    public RelayCommand NewExtensionCommand { get; }
    public RelayCommand EditExtensionCommand { get; }
    public RelayCommand SaveExtensionCommand { get; }
    public RelayCommand CancelExtensionCommand { get; }
    public RelayCommand DeleteExtensionCommand { get; }
    public RelayCommand OpenFileExtensionCommand { get; }
    public RelayCommand ConfirmDeleteExtensionCommand { get; }
    public RelayCommand CancelDeleteExtensionCommand { get; }

    public ContractDisplayItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            // Null is not a choice: rebuilding the list sets it.
            if (IsEditingExtension && value != null && !ReferenceEquals(value, _selectedItem))
            {
                SelectContractOfOpenExtension(value.Contract.Id);
                return;
            }

            if (SetProperty(ref _selectedItem, value))
            {
                OnPropertyChanged(nameof(HasSelectedContract));
                OnPropertyChanged(nameof(IsExtensionPanelVisible));
                LoadExtensions();
                // Rebuilding the list also sets null here, and that must not discard an open extension form
                // or a pending deletion.
                if (_selectedItem != null)
                {
                    CancelDeleteContract();
                    CancelDeleteExtension();
                    CancelExtension();
                    EditContract();
                }
            }
        }
    }

    /// <summary>
    /// With an open extension form, the selection stays on its contract, or is empty if the list does not show it.
    /// Choosing another contract only shows the notice. Both forms keep what was written.
    /// </summary>
    private void SelectContractOfOpenExtension(int chosenContractId)
    {
        if (chosenContractId != _extensionContractId) IsBlockedByOpenExtension();

        var item = Contracts.FirstOrDefault(c => c.Contract.Id == _extensionContractId);
        var changed = !ReferenceEquals(item, _selectedItem);
        _selectedItem = item;
        // Notified even if it did not change, because the list shows the contract that was chosen.
        OnPropertyChanged(nameof(SelectedItem));
        if (!changed) return;

        OnPropertyChanged(nameof(HasSelectedContract));
        OnPropertyChanged(nameof(IsExtensionPanelVisible));
        LoadExtensions();
    }

    public bool HasSelectedContract => SelectedItem != null;

    /// <summary>An open extension form stays visible while its contract is not in the list.</summary>
    public bool IsExtensionPanelVisible => HasSelectedContract || IsEditingExtension;

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (SetProperty(ref _isEditing, value))
                OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        }
    }

    /// <summary>True when the open form belongs to a property other than the loaded one, so it cannot be saved.</summary>
    public bool IsFormFromAnotherProperty => IsEditing && _formPropertyId != _currentPropertyId;

    /// <summary>Called each time that the contract form is opened, before its choices are set.</summary>
    private void SetFormProperty(int propertyId)
    {
        _formPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        LoadAvailableTenants(propertyId);
        LoadAvailableRooms(propertyId);
        LoadAvailableGarageSpots(propertyId);
    }

    public Tenant? EditSelectedTenant
    {
        get => _editSelectedTenant;
        set => SetProperty(ref _editSelectedTenant, value);
    }

    public Room? EditSelectedRoom
    {
        get => _editSelectedRoom;
        set => SetProperty(ref _editSelectedRoom, value);
    }

    public GarageSpot? EditSelectedGarageSpot
    {
        get => _editSelectedGarageSpot;
        set => SetProperty(ref _editSelectedGarageSpot, value);
    }

    public bool IsGarageContract
    {
        get => _isGarageContract;
        set => SetProperty(ref _isGarageContract, value);
    }

    public string EditFilePath
    {
        get => _editFilePath;
        set => SetProperty(ref _editFilePath, value);
    }

    public byte[]? EditFileContent
    {
        get => _editFileContent;
        set => SetProperty(ref _editFileContent, value);
    }

    public DateTimeOffset? EditStartDate
    {
        get => _editStartDate;
        set => SetProperty(ref _editStartDate, value);
    }

    public DateTimeOffset? EditEndDate
    {
        get => _editEndDate;
        set => SetProperty(ref _editEndDate, value);
    }

    public decimal EditMonthlyRent
    {
        get => _editMonthlyRent;
        set => SetProperty(ref _editMonthlyRent, value);
    }

    public decimal EditDepositAmount
    {
        get => _editDepositAmount;
        set => SetProperty(ref _editDepositAmount, value);
    }

    private int _editPaymentDay = 1;
    public int EditPaymentDay
    {
        get => _editPaymentDay;
        set => SetProperty(ref _editPaymentDay, value);
    }

    public ExpensePaymentType EditExpensePaymentType
    {
        get => _editExpensePaymentType;
        set => SetProperty(ref _editExpensePaymentType, value);
    }

    public decimal EditFixedExpenseAmount
    {
        get => _editFixedExpenseAmount;
        set => SetProperty(ref _editFixedExpenseAmount, value);
    }

    public decimal EditVariableExpensePercentage
    {
        get => _editVariableExpensePercentage;
        set 
        {
            if (SetProperty(ref _editVariableExpensePercentage, value))
            {
                NewOverridePercentage = value;
            }
        }
    }
    
    private ExpenseCategory? _newOverrideCategory;
    public ExpenseCategory? NewOverrideCategory
    {
        get => _newOverrideCategory;
        set => SetProperty(ref _newOverrideCategory, value);
    }
    
    private decimal _newOverridePercentage;
    public decimal NewOverridePercentage
    {
        get => _newOverridePercentage;
        set => SetProperty(ref _newOverridePercentage, value);
    }

    public string? EditNotes
    {
        get => _editNotes;
        set => SetProperty(ref _editNotes, value);
    }

    private RentalContractExtension? _selectedExtension;
    public RentalContractExtension? SelectedExtension
    {
        get => _selectedExtension;
        set
        {
            // Reloading the list also sets null here, and that must not discard a pending deletion.
            if (SetProperty(ref _selectedExtension, value) && value != null)
            {
                CancelDeleteExtension();
            }
        }
    }

    private RentalContractExtension? _editingExtension;
    private int _extensionContractId;
    private bool _isEditingExtension;
    public bool IsEditingExtension
    {
        get => _isEditingExtension;
        set
        {
            if (SetProperty(ref _isEditingExtension, value))
            {
                OnPropertyChanged(nameof(IsExtensionPanelVisible));
                if (!value) HasOpenExtensionNotice = false;
            }
        }
    }

    private bool _hasOpenExtensionNotice;
    /// <summary>
    /// True when the contract was not saved or closed, or another one was not opened, because an extension form is open.
    /// </summary>
    public bool HasOpenExtensionNotice
    {
        get => _hasOpenExtensionNotice;
        private set => SetProperty(ref _hasOpenExtensionNotice, value);
    }

    private DateTimeOffset _extensionEditStartDate = DateTimeOffset.Now;
    public DateTimeOffset ExtensionEditStartDate
    {
        get => _extensionEditStartDate;
        set => SetProperty(ref _extensionEditStartDate, value);
    }

    private DateTimeOffset? _extensionEditEndDate;
    public DateTimeOffset? ExtensionEditEndDate
    {
        get => _extensionEditEndDate;
        set => SetProperty(ref _extensionEditEndDate, value);
    }

    private decimal _extensionEditMonthlyRent;
    public decimal ExtensionEditMonthlyRent
    {
        get => _extensionEditMonthlyRent;
        set
        {
            if (SetProperty(ref _extensionEditMonthlyRent, value))
                OnPropertyChanged(nameof(IsExtensionRentZero));
        }
    }

    /// <summary>True while the extension form has no rent, which is allowed but leaves its months without it.</summary>
    public bool IsExtensionRentZero => ExtensionEditMonthlyRent == 0;

    private ExpensePaymentType _extensionEditExpensePaymentType;
    public ExpensePaymentType ExtensionEditExpensePaymentType
    {
        get => _extensionEditExpensePaymentType;
        set => SetProperty(ref _extensionEditExpensePaymentType, value);
    }

    private decimal _extensionEditFixedExpenseAmount;
    public decimal ExtensionEditFixedExpenseAmount
    {
        get => _extensionEditFixedExpenseAmount;
        set => SetProperty(ref _extensionEditFixedExpenseAmount, value);
    }

    private decimal _extensionEditVariableExpensePercentage;
    public decimal ExtensionEditVariableExpensePercentage
    {
        get => _extensionEditVariableExpensePercentage;
        set => SetProperty(ref _extensionEditVariableExpensePercentage, value);
    }

    private string _extensionEditFilePath = string.Empty;
    public string ExtensionEditFilePath
    {
        get => _extensionEditFilePath;
        set => SetProperty(ref _extensionEditFilePath, value);
    }

    private byte[]? _extensionEditFileContent;
    public byte[]? ExtensionEditFileContent
    {
        get => _extensionEditFileContent;
        set => SetProperty(ref _extensionEditFileContent, value);
    }

    private string? _extensionEditNotes;
    public string? ExtensionEditNotes
    {
        get => _extensionEditNotes;
        set => SetProperty(ref _extensionEditNotes, value);
    }

    private bool _hasSaveError;
    /// <summary>True when the last save of the contract form failed.</summary>
    public bool HasSaveError
    {
        get => _hasSaveError;
        private set => SetProperty(ref _hasSaveError, value);
    }

    private bool _hasExtensionSaveError;
    /// <summary>True when the last save of the extension form failed.</summary>
    public bool HasExtensionSaveError
    {
        get => _hasExtensionSaveError;
        private set => SetProperty(ref _hasExtensionSaveError, value);
    }

    public void LoadContracts(int propertyId)
    {
        if (propertyId != _currentPropertyId)
        {
            CancelDeleteContract();
            CancelDeleteExtension();
        }

        _currentPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        if (_currentPropertyId == 0) return;

        // The edited contract loses its selection while another property is loaded and recovers it on return.
        var selectedContractId = SelectedItem?.Contract?.Id ?? _editingContract?.Id;

        _db.ChangeTracker.Clear();
        ReloadFormChoices();

        var tenantLookup = _db.Tenants.ToDictionary(t => t.Id, t => t.FullName);
        var roomLookup = _db.Rooms.ToDictionary(r => r.Id, r => r.Name);

        var contractIds = _db.RentalContracts.Where(c => c.PropertyId == propertyId).Select(c => c.Id).ToList();
        var extensions = _db.RentalContractExtensions.Where(e => contractIds.Contains(e.RentalContractId)).ToList();

        var items = new List<ContractDisplayItem>();
        foreach (var contract in _db.RentalContracts.Include(c => c.ExpenseOverrides).ThenInclude(o => o.Category).Where(c => c.PropertyId == propertyId).AsEnumerable())
        {
            var exists = contract.FileContent != null || (!string.IsNullOrWhiteSpace(contract.FilePath) && File.Exists(contract.FilePath));
            
            var contractExtensions = extensions.Where(e => e.RentalContractId == contract.Id).ToList();
            var displayEndDate = contract.EndDate;
            if (contractExtensions.Any())
            {
                var latestExtension = contractExtensions.OrderByDescending(e => e.StartDate).First();
                displayEndDate = latestExtension.EndDate;
            }

            items.Add(new ContractDisplayItem
            {
                Contract = contract,
                TenantName = tenantLookup.TryGetValue(contract.TenantId, out var name) ? name : $"(id={contract.TenantId})",
                RoomName = contract.RoomId.HasValue && roomLookup.TryGetValue(contract.RoomId.Value, out var rName) ? rName : (contract.GarageSpotId.HasValue ? $"(Garaje {contract.GarageSpotId})" : "(Sin unidad)"),
                FileExists = exists,
                FileStatus = exists ? "Yes" : "No",
                StartDate = contract.StartDate,
                EndDate = displayEndDate,
                MonthlyRent = contract.MonthlyRent,
                DepositAmount = contract.DepositAmount,
                PaymentDay = contract.PaymentDay,
                ExtensionCount = contractExtensions.Count,
                Extensions = contractExtensions,
                Clock = _clock
            });
        }

        _allContracts = items;

        // Open forms must save over the reloaded records: the previous ones are no longer tracked.
        // If one is not in the list, the old one is kept so that saving does not create another record.
        if (_editingContract != null)
            _editingContract = items.FirstOrDefault(i => i.Contract.Id == _editingContract.Id)?.Contract ?? _editingContract;
        if (_editingExtension != null)
            _editingExtension = extensions.FirstOrDefault(e => e.Id == _editingExtension.Id) ?? _editingExtension;

        ApplyFiltersAndSort();

        if (selectedContractId.HasValue)
        {
            // The property setter would open the contract again and discard the changes of its forms.
            _selectedItem = Contracts.FirstOrDefault(c => c.Contract.Id == selectedContractId.Value);
            OnPropertyChanged(nameof(SelectedItem));
            OnPropertyChanged(nameof(HasSelectedContract));
            OnPropertyChanged(nameof(IsExtensionPanelVisible));
            LoadExtensions();

            if (_extensionToDeleteId != null)
            {
                // Shows again which extension is being deleted. The property setter would close the confirmation.
                _selectedExtension = Extensions.FirstOrDefault(e => e.Id == _extensionToDeleteId);
                OnPropertyChanged(nameof(SelectedExtension));
            }
        }
    }

    /// <summary>
    /// Reloads the lists of the form. With an open form they come from its property and keep what was chosen,
    /// because clearing a list makes its ComboBox set the choice to null.
    /// </summary>
    private void ReloadFormChoices()
    {
        var propertyId = IsEditing ? _formPropertyId : _currentPropertyId;
        var tenantId = EditSelectedTenant?.Id;
        var roomId = EditSelectedRoom?.Id;
        var garageSpotId = EditSelectedGarageSpot?.Id;

        LoadAvailableTenants(propertyId);
        LoadAvailableRooms(propertyId, roomId);
        LoadAvailableGarageSpots(propertyId, garageSpotId);

        EditSelectedTenant = AvailableTenants.FirstOrDefault(t => t.Id == tenantId);
        EditSelectedRoom = AvailableRooms.FirstOrDefault(r => r.Id == roomId);
        EditSelectedGarageSpot = AvailableGarageSpots.FirstOrDefault(s => s.Id == garageSpotId);

        if (IsEditing)
        {
            var categoryId = NewOverrideCategory?.Id;
            LoadAvailableExpenseCategories();
            NewOverrideCategory = AvailableExpenseCategories.FirstOrDefault(c => c.Id == categoryId);
        }
    }

    private void ApplyFiltersAndSort()
    {
        var filtered = _allContracts.AsEnumerable();

        if (SelectedStatusFilter == ContractStatusFilter.Active)
        {
            filtered = filtered.Where(i => i.IsActive);
        }
        else if (SelectedStatusFilter == ContractStatusFilter.Expired)
        {
            filtered = filtered.Where(i => !i.IsActive);
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.ToLowerInvariant();
            filtered = filtered.Where(i => 
                (i.TenantName?.ToLowerInvariant().Contains(q) ?? false) ||
                (i.RoomName?.ToLowerInvariant().Contains(q) ?? false) ||
                (i.Contract.Notes?.ToLowerInvariant().Contains(q) ?? false));
        }

        IEnumerable<ContractDisplayItem> sorted;
        if (_currentSortField == "StartDate")
        {
            sorted = _isSortAscending 
                ? filtered.OrderBy(i => i.StartDate) 
                : filtered.OrderByDescending(i => i.StartDate);
        }
        else if (_currentSortField == "EndDate")
        {
            sorted = _isSortAscending 
                ? filtered.OrderBy(i => i.EndDate ?? DateTimeOffset.MaxValue) 
                : filtered.OrderByDescending(i => i.EndDate ?? DateTimeOffset.MinValue);
        }
        else if (_currentSortField == "MonthlyRent")
        {
            sorted = _isSortAscending 
                ? filtered.OrderBy(i => i.MonthlyRent) 
                : filtered.OrderByDescending(i => i.MonthlyRent);
        }
        else
        {
            sorted = _isSortAscending 
                ? filtered.OrderBy(i => i.TenantName) 
                : filtered.OrderByDescending(i => i.TenantName);
        }

        Contracts.Clear();
        foreach (var item in sorted)
        {
            Contracts.Add(item);
        }
    }

    private string _currentSortField = "Tenant";
    private bool _isSortAscending = true;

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

    public string TenantSortIndicator => GetSortIndicator("Tenant");
    public string StartDateSortIndicator => GetSortIndicator("StartDate");
    public string EndDateSortIndicator => GetSortIndicator("EndDate");
    public string MonthlyRentSortIndicator => GetSortIndicator("MonthlyRent");

    private string GetSortIndicator(string field)
    {
        if (_currentSortField != field) return string.Empty;
        return _isSortAscending ? " ▲" : " ▼";
    }

    private void NotifySortIndicators()
    {
        OnPropertyChanged(nameof(TenantSortIndicator));
        OnPropertyChanged(nameof(StartDateSortIndicator));
        OnPropertyChanged(nameof(EndDateSortIndicator));
        OnPropertyChanged(nameof(MonthlyRentSortIndicator));
    }

    public void Sort(string? field)
    {
        if (string.IsNullOrEmpty(field)) return;
        
        if (_currentSortField == field)
        {
            _isSortAscending = !_isSortAscending;
        }
        else
        {
            _currentSortField = field;
            _isSortAscending = true;
        }
        
        NotifySortIndicators();
        ApplyFiltersAndSort();
    }

    private void LoadAvailableTenants(int propertyId)
    {
        AvailableTenants.Clear();
        foreach (var tenant in _db.Tenants.Where(t => t.PropertyId == propertyId).OrderBy(t => t.FullName))
        {
            AvailableTenants.Add(tenant);
        }
    }

    /// <summary>The room of the edited contract is in the list even if it is no longer active.</summary>
    /// <param name="chosenId">Room chosen in the open form, which stays in the list even if it is no longer active.</param>
    private void LoadAvailableRooms(int propertyId, int? chosenId = null)
    {
        var contractRoomId = _editingContract?.RoomId;
        AvailableRooms.Clear();
        foreach (var room in _db.Rooms.Where(r => (r.IsActive || r.Id == chosenId || r.Id == contractRoomId) && r.PropertyId == propertyId).OrderBy(r => r.Name))
        {
            AvailableRooms.Add(room);
        }
    }

    /// <summary>The spot of the edited contract is in the list even if it is no longer active.</summary>
    /// <param name="chosenId">Spot chosen in the open form, which stays in the list even if it is no longer active.</param>
    private void LoadAvailableGarageSpots(int propertyId, int? chosenId = null)
    {
        var contractSpotId = _editingContract?.GarageSpotId;
        AvailableGarageSpots.Clear();
        foreach (var spot in _db.GarageSpots.Where(s => (s.IsActive || s.Id == chosenId || s.Id == contractSpotId) && s.PropertyId == propertyId).OrderBy(s => s.Name))
        {
            AvailableGarageSpots.Add(spot);
        }
    }

    private void LoadAvailableExpenseCategories()
    {
        AvailableExpenseCategories.Clear();
        foreach (var cat in _db.ExpenseCategories.Where(c => c.IsChargeable).ToList())
        {
            AvailableExpenseCategories.Add(cat);
        }
    }

    private void StartNewContract()
    {
        if (IsBlockedByOpenExtension()) return;

        SelectedItem = null;
        CancelDeleteExtension();
        _editingContract = null;
        SetFormProperty(_currentPropertyId);
        IsGarageContract = false;
        EditSelectedTenant = AvailableTenants.FirstOrDefault();
        EditSelectedRoom = AvailableRooms.FirstOrDefault();
        EditSelectedGarageSpot = AvailableGarageSpots.FirstOrDefault();
        EditFilePath = string.Empty;
        EditFileContent = null;
        EditStartDate = null;
        EditEndDate = null;
        EditMonthlyRent = 0;
        EditDepositAmount = 0;
        EditPaymentDay = 1;
        EditExpensePaymentType = ExpensePaymentType.Variable;
        EditFixedExpenseAmount = 0;
        var roomCount = AvailableRooms.Count;
        EditVariableExpensePercentage = roomCount > 0 ? 100m / roomCount : 0m;
        EditNotes = null;
        EditExpenseOverrides.Clear();
        HasSaveError = false;
        IsEditing = true;

        LoadAvailableExpenseCategories();
    }

    private void EditContract()
    {
        if (SelectedItem == null)
            return;

        _editingContract = SelectedItem.Contract;
        SetFormProperty(_editingContract.PropertyId);
        IsGarageContract = _editingContract.GarageSpotId.HasValue;
        EditSelectedTenant = AvailableTenants.FirstOrDefault(t => t.Id == _editingContract.TenantId);
        EditSelectedRoom = AvailableRooms.FirstOrDefault(r => r.Id == _editingContract.RoomId);
        EditSelectedGarageSpot = AvailableGarageSpots.FirstOrDefault(g => g.Id == _editingContract.GarageSpotId);
        EditFilePath = _editingContract.FilePath;
        EditFileContent = _editingContract.FileContent;
        EditStartDate = _editingContract.StartDate != default
            ? _editingContract.StartDate
            : null;
        EditEndDate = _editingContract.EndDate is DateTimeOffset ed
            ? ed
            : null;
        EditMonthlyRent = _editingContract.MonthlyRent;
        EditDepositAmount = _editingContract.DepositAmount;
        EditPaymentDay = _editingContract.PaymentDay;
        EditExpensePaymentType = _editingContract.ExpensePaymentType;
        EditFixedExpenseAmount = _editingContract.FixedExpenseAmount;
        EditVariableExpensePercentage = _editingContract.VariableExpensePercentage;
        EditNotes = _editingContract.Notes;
        
        EditExpenseOverrides.Clear();
        if (_editingContract.ExpenseOverrides != null)
        {
            foreach (var ov in _editingContract.ExpenseOverrides)
            {
                EditExpenseOverrides.Add(new ContractExpensePercentageOverride 
                {
                    Id = ov.Id,
                    RentalContractId = ov.RentalContractId,
                    CategoryId = ov.CategoryId,
                    Category = ov.Category ?? _db.ExpenseCategories.Find(ov.CategoryId),
                    Percentage = ov.Percentage
                });
            }
        }
        
        LoadAvailableExpenseCategories();

        HasSaveError = false;
        IsEditing = true;
    }

    private void SaveContract()
    {
        // The form belongs to the property where it was opened: with another one loaded it stays open, unsaved.
        if (_formPropertyId != _currentPropertyId) return;
        if (IsBlockedByOpenExtension()) return;

        if (EditSelectedTenant == null || EditEndDate == null)
            return;

        if (IsGarageContract && EditSelectedGarageSpot == null) return;
        if (!IsGarageContract && EditSelectedRoom == null) return;

        // A garage contract has no expenses. The form is not changed, so that a failed save keeps what was written.
        var expenseType = IsGarageContract ? ExpensePaymentType.Variable : EditExpensePaymentType;
        var fixedExpenseAmount = expenseType == ExpensePaymentType.Fixed ? EditFixedExpenseAmount : 0;
        var variableExpensePercentage =
            !IsGarageContract && expenseType == ExpensePaymentType.Variable ? EditVariableExpensePercentage : 0;
        var expenseOverrides = !IsGarageContract && expenseType == ExpensePaymentType.Variable
            ? EditExpenseOverrides.ToList()
            : new List<ContractExpensePercentageOverride>();

        if (_editingContract == null)
        {
            var contract = new RentalContract
            {
                PropertyId = _currentPropertyId,
                TenantId = EditSelectedTenant.Id,
                RoomId = !IsGarageContract ? EditSelectedRoom!.Id : null,
                GarageSpotId = IsGarageContract ? EditSelectedGarageSpot!.Id : null,
                FilePath = EditFilePath.Trim(),
                FileContent = EditFileContent,
                StartDate = EditStartDate ?? DateTimeOffset.Now,
                EndDate = EditEndDate,
                MonthlyRent = EditMonthlyRent,
                DepositAmount = EditDepositAmount,
                PaymentDay = EditPaymentDay,
                ExpensePaymentType = expenseType,
                FixedExpenseAmount = fixedExpenseAmount,
                VariableExpensePercentage = variableExpensePercentage,
                Notes = EditNotes?.Trim()
            };
            foreach (var ov in expenseOverrides)
            {
                contract.ExpenseOverrides.Add(new ContractExpensePercentageOverride
                {
                    CategoryId = ov.CategoryId,
                    Percentage = ov.Percentage
                });
            }
            _db.RentalContracts.Add(contract);
        }
        // Detached: the contract was deleted while the form was open, so neither it nor its percentages are written.
        else if (_db.Entry(_editingContract).State != EntityState.Detached)
        {
            _editingContract.TenantId = EditSelectedTenant.Id;
            _editingContract.RoomId = !IsGarageContract ? EditSelectedRoom!.Id : null;
            _editingContract.GarageSpotId = IsGarageContract ? EditSelectedGarageSpot!.Id : null;
            _editingContract.FilePath = EditFilePath.Trim();
            _editingContract.FileContent = EditFileContent;
            _editingContract.StartDate = EditStartDate ?? DateTimeOffset.Now;
            _editingContract.EndDate = EditEndDate;
            _editingContract.MonthlyRent = EditMonthlyRent;
            _editingContract.DepositAmount = EditDepositAmount;
            _editingContract.PaymentDay = EditPaymentDay;
            _editingContract.ExpensePaymentType = expenseType;
            _editingContract.FixedExpenseAmount = fixedExpenseAmount;
            _editingContract.VariableExpensePercentage = variableExpensePercentage;
            _editingContract.Notes = EditNotes?.Trim();

            var existingIds = expenseOverrides.Where(o => o.Id != 0).Select(o => o.Id).ToHashSet();
            var toRemove = _editingContract.ExpenseOverrides.Where(o => !existingIds.Contains(o.Id)).ToList();
            foreach (var rm in toRemove) _db.ContractExpensePercentageOverrides.Remove(rm);

            foreach (var ov in expenseOverrides)
            {
                if (ov.Id == 0)
                {
                    _editingContract.ExpenseOverrides.Add(new ContractExpensePercentageOverride
                    {
                        CategoryId = ov.CategoryId,
                        Percentage = ov.Percentage
                    });
                }
                else
                {
                    var existing = _editingContract.ExpenseOverrides.FirstOrDefault(x => x.Id == ov.Id);
                    if (existing != null)
                    {
                        existing.CategoryId = ov.CategoryId;
                        existing.Percentage = ov.Percentage;
                    }
                }
            }
        }

        HasSaveError = !_db.TrySaveChanges();
        if (HasSaveError) return;

        LoadContracts(_currentPropertyId);
        CloseForm();
    }

    private void CancelEdit()
    {
        if (IsBlockedByOpenExtension()) return;

        CloseForm();
    }

    /// <summary>
    /// Closing the contract or opening another one would discard what was written in the extension form, so it asks to
    /// finish it first.
    /// </summary>
    private bool IsBlockedByOpenExtension()
    {
        HasOpenExtensionNotice = IsEditingExtension;
        return IsEditingExtension;
    }

    /// <summary>Closes the contract form together with its extension form.</summary>
    private void CloseForm()
    {
        _editingContract = null;
        EditSelectedTenant = null;
        EditSelectedRoom = null;
        EditSelectedGarageSpot = null;
        IsGarageContract = false;
        EditFilePath = string.Empty;
        EditFileContent = null;
        EditStartDate = null;
        EditEndDate = null;
        EditMonthlyRent = 0;
        EditDepositAmount = 0;
        EditExpensePaymentType = ExpensePaymentType.Variable;
        EditFixedExpenseAmount = 0;
        EditNotes = null;
        EditExpenseOverrides.Clear();
        NewOverrideCategory = null;
        NewOverridePercentage = EditVariableExpensePercentage;
        HasSaveError = false;
        IsEditing = false;
        SelectedItem = null;
        CancelDeleteExtension();
        CancelExtension();
    }

    private void OpenFile(object? param = null)
    {
        var targetItem = (param as ContractDisplayItem) ?? SelectedItem;
        if (targetItem == null || !targetItem.FileExists)
            return;

        try
        {
            string targetPath = targetItem.Contract.FilePath;

            if (targetItem.Contract.FileContent != null && targetItem.Contract.FileContent.Length > 0)
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "TenantManagerContracts");
                Directory.CreateDirectory(tempDir);
                
                var fileName = string.IsNullOrWhiteSpace(targetPath) ? $"contract_{targetItem.Contract.Id}.pdf" : Path.GetFileName(targetPath);
                targetPath = Path.Combine(tempDir, fileName);
                
                File.WriteAllBytes(targetPath, targetItem.Contract.FileContent);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    private bool _hasDeleteError;
    /// <summary>True when the deletion of the contract failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifier and not the record, which is no longer tracked after a reload.
    private int? _contractToDeleteId;
    private bool _isConfirmingDeleteContract;
    public bool IsConfirmingDeleteContract
    {
        get => _isConfirmingDeleteContract;
        set => SetProperty(ref _isConfirmingDeleteContract, value);
    }

    private bool _contractToDeleteHasExtensions;
    /// <summary>True when the contract of the confirmation has extensions, which are deleted with it.</summary>
    public bool ContractToDeleteHasExtensions
    {
        get => _contractToDeleteHasExtensions;
        private set => SetProperty(ref _contractToDeleteHasExtensions, value);
    }

    private void DeleteContract(object? param)
    {
        // The button of the form has no parameter: it deletes the open contract, if its property is the loaded one.
        var contract = param is ContractDisplayItem item ? item.Contract
            : IsFormFromAnotherProperty ? null
            : _editingContract;
        if (contract == null) return;

        _contractToDeleteId = contract.Id;
        ContractToDeleteHasExtensions = _db.RentalContractExtensions.Any(e => e.RentalContractId == contract.Id);
        HasDeleteError = false;
        IsConfirmingDeleteContract = true;
    }

    private void ConfirmDeleteContract()
    {
        if (_contractToDeleteId is not int id) return;

        HasDeleteError = !_db.TryDeleteContract(id);
        if (HasDeleteError) return;

        // Its extension form is closed too, because an extension cannot be saved without its contract.
        if (_editingContract?.Id == id) CloseForm();

        CancelDeleteContract();
        LoadContracts(_currentPropertyId);
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteContract()
    {
        _contractToDeleteId = null;
        ContractToDeleteHasExtensions = false;
        HasDeleteError = false;
        IsConfirmingDeleteContract = false;
    }
    
    private void AddExpenseOverride()
    {
        if (NewOverrideCategory != null)
        {
            if (!EditExpenseOverrides.Any(o => o.CategoryId == NewOverrideCategory.Id))
            {
                EditExpenseOverrides.Add(new ContractExpensePercentageOverride
                {
                    CategoryId = NewOverrideCategory.Id,
                    Category = NewOverrideCategory,
                    Percentage = NewOverridePercentage
                });
            }
            NewOverrideCategory = null;
            NewOverridePercentage = EditVariableExpensePercentage;
        }
    }

    private void RemoveExpenseOverride(object? param)
    {
        if (param is ContractExpensePercentageOverride ov)
        {
            EditExpenseOverrides.Remove(ov);
        }
    }

    private void LoadExtensions()
    {
        Extensions.Clear();
        if (SelectedItem != null)
        {
            var exts = _db.RentalContractExtensions
                .Where(e => e.RentalContractId == SelectedItem.Contract.Id)
                .AsEnumerable()
                .OrderByDescending(e => e.StartDate)
                .ToList();

            foreach (var ext in exts)
            {
                Extensions.Add(ext);
            }
        }

        // An extension of a contract that is no longer loaded must not stay selected: it could be deleted.
        // The property setter would close a pending confirmation.
        if (_selectedExtension is { } selected)
        {
            _selectedExtension = Extensions.FirstOrDefault(e => e.Id == selected.Id);
            OnPropertyChanged(nameof(SelectedExtension));
        }
    }

    private void StartNewExtension()
    {
        if (SelectedItem == null) return;

        _editingExtension = null;
        _extensionContractId = SelectedItem.Contract.Id;
        // Read from the database: what is written in the contract form is not saved yet.
        var defaults = ContractExtensionDefaults.From(
            _db.RentalContracts.AsNoTracking().FirstOrDefault(c => c.Id == _extensionContractId) ?? SelectedItem.Contract,
            _db.RentalContractExtensions.AsNoTracking().Where(e => e.RentalContractId == _extensionContractId).ToList());
        ExtensionEditStartDate = DateTimeOffset.Now;
        ExtensionEditEndDate = null;
        ExtensionEditMonthlyRent = defaults.MonthlyRent;
        ExtensionEditExpensePaymentType = defaults.ExpensePaymentType;
        ExtensionEditFixedExpenseAmount = defaults.FixedExpenseAmount;
        ExtensionEditVariableExpensePercentage = defaults.VariableExpensePercentage;
        ExtensionEditFilePath = string.Empty;
        ExtensionEditFileContent = null;
        ExtensionEditNotes = null;
        HasExtensionSaveError = false;
        IsEditingExtension = true;
    }

    private void EditExtension()
    {
        if (SelectedExtension == null) return;

        _editingExtension = SelectedExtension;
        _extensionContractId = _editingExtension.RentalContractId;
        ExtensionEditStartDate = _editingExtension.StartDate;
        ExtensionEditEndDate = _editingExtension.EndDate;
        ExtensionEditMonthlyRent = _editingExtension.MonthlyRent;
        ExtensionEditExpensePaymentType = _editingExtension.ExpensePaymentType;
        ExtensionEditFixedExpenseAmount = _editingExtension.FixedExpenseAmount;
        ExtensionEditVariableExpensePercentage = _editingExtension.VariableExpensePercentage;
        ExtensionEditFilePath = _editingExtension.FilePath ?? string.Empty;
        ExtensionEditFileContent = _editingExtension.FileContent;
        ExtensionEditNotes = _editingExtension.Notes;
        HasExtensionSaveError = false;
        IsEditingExtension = true;
    }

    private void SaveExtension()
    {
        if (!IsEditingExtension || _formPropertyId != _currentPropertyId) return;

        // The contract was deleted while the form was open.
        if (_allContracts.All(i => i.Contract.Id != _extensionContractId))
        {
            CancelExtension();
            return;
        }

        if (_editingExtension == null)
        {
            var ext = new RentalContractExtension
            {
                PropertyId = _currentPropertyId,
                RentalContractId = _extensionContractId,
                StartDate = ExtensionEditStartDate,
                EndDate = ExtensionEditEndDate,
                MonthlyRent = ExtensionEditMonthlyRent,
                ExpensePaymentType = ExtensionEditExpensePaymentType,
                FixedExpenseAmount = ExtensionEditExpensePaymentType == ExpensePaymentType.Fixed ? ExtensionEditFixedExpenseAmount : 0,
                VariableExpensePercentage = ExtensionEditExpensePaymentType == ExpensePaymentType.Variable ? ExtensionEditVariableExpensePercentage : 0,
                FilePath = ExtensionEditFilePath.Trim(),
                FileContent = ExtensionEditFileContent,
                Notes = ExtensionEditNotes?.Trim()
            };
            _db.RentalContractExtensions.Add(ext);
        }
        else
        {
            _editingExtension.StartDate = ExtensionEditStartDate;
            _editingExtension.EndDate = ExtensionEditEndDate;
            _editingExtension.MonthlyRent = ExtensionEditMonthlyRent;
            _editingExtension.ExpensePaymentType = ExtensionEditExpensePaymentType;
            _editingExtension.FixedExpenseAmount = ExtensionEditExpensePaymentType == ExpensePaymentType.Fixed ? ExtensionEditFixedExpenseAmount : 0;
            _editingExtension.VariableExpensePercentage = ExtensionEditExpensePaymentType == ExpensePaymentType.Variable ? ExtensionEditVariableExpensePercentage : 0;
            _editingExtension.FilePath = ExtensionEditFilePath.Trim();
            _editingExtension.FileContent = ExtensionEditFileContent;
            _editingExtension.Notes = ExtensionEditNotes?.Trim();
        }

        HasExtensionSaveError = !_db.TrySaveChanges();
        if (HasExtensionSaveError) return;

        LoadExtensions();
        CancelExtension();
        LoadContracts(_currentPropertyId); // Reload to update EndDate if it's derived from extensions visually (for later)
    }

    private void CancelExtension()
    {
        _editingExtension = null;
        ExtensionEditFilePath = string.Empty;
        ExtensionEditFileContent = null;
        HasExtensionSaveError = false;
        IsEditingExtension = false;
    }

    private bool _isConfirmingDeleteExtension;
    public bool IsConfirmingDeleteExtension
    {
        get => _isConfirmingDeleteExtension;
        set => SetProperty(ref _isConfirmingDeleteExtension, value);
    }

    private bool _hasExtensionDeleteError;
    /// <summary>True when the deletion of the extension failed. The confirmation stays open to try again.</summary>
    public bool HasExtensionDeleteError
    {
        get => _hasExtensionDeleteError;
        private set => SetProperty(ref _hasExtensionDeleteError, value);
    }

    // SelectedExtension is not enough: reloading the list sets it to null.
    private int? _extensionToDeleteId;

    private void DeleteExtension()
    {
        if (SelectedExtension == null) return;
        _extensionToDeleteId = SelectedExtension.Id;
        HasExtensionDeleteError = false;
        IsConfirmingDeleteExtension = true;
    }

    private void ConfirmDeleteExtension()
    {
        if (_extensionToDeleteId is not int id) return;

        HasExtensionDeleteError = !_db.TryDelete<RentalContractExtension>(e => e.Id == id);
        if (HasExtensionDeleteError) return;

        if (_editingExtension?.Id == id) CancelExtension();
        CancelDeleteExtension();
        LoadExtensions();
        LoadContracts(_currentPropertyId);
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteExtension()
    {
        _extensionToDeleteId = null;
        HasExtensionDeleteError = false;
        IsConfirmingDeleteExtension = false;
    }

    private void OpenFileExtension()
    {
        if (SelectedExtension == null)
            return;

        try
        {
            string targetPath = SelectedExtension.FilePath ?? string.Empty;

            if (SelectedExtension.FileContent != null && SelectedExtension.FileContent.Length > 0)
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "TenantManagerContracts");
                Directory.CreateDirectory(tempDir);
                
                var fileName = string.IsNullOrWhiteSpace(targetPath) ? $"ext_{SelectedExtension.Id}.pdf" : Path.GetFileName(targetPath);
                targetPath = Path.Combine(tempDir, fileName);
                
                File.WriteAllBytes(targetPath, SelectedExtension.FileContent);
            }

            if (!string.IsNullOrEmpty(targetPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = targetPath,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
        }
    }
}
