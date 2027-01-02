using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Export;

namespace TenantManager.App.ViewModels;

public class ExpenseInvoiceListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private System.Collections.Generic.List<ExpenseInvoice> _allInvoices = new();
    private string _searchQuery = string.Empty;
    private ExpenseCategory? _selectedFilterCategory;
    private string _selectedFilterYear = "Todos los años";
    private string _sortColumn = "Year";
    private bool _sortAscending = false;
    private ExpenseInvoice? _editingInvoice;
    private ExpenseInvoice? _selectedInvoice;
    private bool _isEditing;

    private ExpenseCategory? _editCategory;
    private string _editConcept = string.Empty;
    private bool _isManagingCategory;
    private bool _isEditingExistingCategory;
    private string _newCategoryName = string.Empty;
    private bool _newCategoryIsChargeable;
    private int _categoryUsageCount;

    private decimal _editYear;
    private decimal _editMonth;
    private decimal _editAmount;
    private string? _editNotes;
    private string _editFilePath = string.Empty;
    private byte[]? _editFileContent;
    private int _currentPropertyId;
    private int _formPropertyId;
    private bool _hasExportError;

    public ExpenseInvoiceListViewModel() : this(new AppDbContext())
    {
    }

    public ExpenseInvoiceListViewModel(AppDbContext db)
    {
        _db = db;
        Invoices = new ObservableCollection<ExpenseInvoice>();
        AvailableCategories = new ObservableCollection<ExpenseCategory>();
        FilterCategories = new ObservableCollection<ExpenseCategory>();
        FilterYears = new ObservableCollection<string>();

        LoadInvoicesCommand = new RelayCommand(_ => LoadInvoices(_currentPropertyId));
        SortCommand = new RelayCommand(param => Sort(param as string));
        NewInvoiceCommand = new RelayCommand(_ => StartNewInvoice());
        EditInvoiceCommand = new RelayCommand(_ => EditInvoice());
        SaveInvoiceCommand = new RelayCommand(_ => SaveInvoice());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        DeleteInvoiceCommand = new RelayCommand(param => DeleteInvoice(param));
        OpenFileCommand = new RelayCommand(param => OpenFile(param));
        ClearFileCommand = new RelayCommand(_ => { EditFilePath = string.Empty; EditFileContent = null; });
        ConfirmDeleteInvoiceCommand = new RelayCommand(_ => ConfirmDeleteInvoice());
        CancelDeleteInvoiceCommand = new RelayCommand(_ => CancelDeleteInvoice());
        StartNewCategoryCommand = new RelayCommand(_ => StartNewCategory());
        StartEditCategoryCommand = new RelayCommand(_ => StartEditCategory());
        SaveNewCategoryCommand = new RelayCommand(_ => SaveCategory());
        CancelNewCategoryCommand = new RelayCommand(_ => { ClearCategoryErrors(); IsManagingCategory = false; });
        DeleteCategoryCommand = new RelayCommand(_ => DeleteCategory());
    }

    public ObservableCollection<ExpenseInvoice> Invoices { get; }
    public ObservableCollection<ExpenseCategory> AvailableCategories { get; }
    public ObservableCollection<ExpenseCategory> FilterCategories { get; }
    public ObservableCollection<string> FilterYears { get; }

    public RelayCommand LoadInvoicesCommand { get; }
    public RelayCommand SortCommand { get; }
    public RelayCommand NewInvoiceCommand { get; }
    public RelayCommand EditInvoiceCommand { get; }
    public RelayCommand SaveInvoiceCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand DeleteInvoiceCommand { get; }
    public RelayCommand OpenFileCommand { get; }
    public RelayCommand ClearFileCommand { get; }
    public RelayCommand ConfirmDeleteInvoiceCommand { get; }
    public RelayCommand CancelDeleteInvoiceCommand { get; }
    public RelayCommand StartNewCategoryCommand { get; }
    public RelayCommand StartEditCategoryCommand { get; }
    public RelayCommand SaveNewCategoryCommand { get; }
    public RelayCommand CancelNewCategoryCommand { get; }
    public RelayCommand DeleteCategoryCommand { get; }

    public ExpenseInvoice? SelectedInvoice
    {
        get => _selectedInvoice;
        set
        {
            if (SetProperty(ref _selectedInvoice, value))
            {
                // Reloading the list also sets null here, and that must not discard a pending deletion.
                if (_selectedInvoice != null)
                {
                    CancelDeleteInvoice();
                    EditInvoice();
                }
                OnPropertyChanged(nameof(HasSelectedInvoice));
                OnPropertyChanged(nameof(SelectedInvoiceHasFile));
            }
        }
    }

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (SetProperty(ref _isEditing, value))
                OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        }
    }

    /// <summary>True when the form edits a stored expense, and false when it adds one or is closed.</summary>
    public bool IsEditingExistingInvoice => _editingInvoice != null;

    private void SetEditingInvoice(ExpenseInvoice? invoice)
    {
        _editingInvoice = invoice;
        // The form can change from a stored expense to a new one without closing, so IsEditing does not notify it.
        OnPropertyChanged(nameof(IsEditingExistingInvoice));
    }

    /// <summary>True when the open form belongs to a property other than the loaded one, so it cannot be saved.</summary>
    public bool IsFormFromAnotherProperty => IsEditing && _formPropertyId != _currentPropertyId;

    private void SetFormProperty(int propertyId)
    {
        _formPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
    }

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

    public ExpenseCategory? SelectedFilterCategory
    {
        get => _selectedFilterCategory;
        set
        {
            if (SetProperty(ref _selectedFilterCategory, value))
            {
                ApplyFiltersAndSort();
            }
        }
    }

    public string SelectedFilterYear
    {
        get => _selectedFilterYear;
        set
        {
            if (SetProperty(ref _selectedFilterYear, value))
            {
                ApplyFiltersAndSort();
            }
        }
    }

    public string ConceptSortIndicator => _sortColumn == "Concept" ? (_sortAscending ? "▲" : "▼") : "";
    public string CategorySortIndicator => _sortColumn == "CategoryName" ? (_sortAscending ? "▲" : "▼") : "";
    public string YearSortIndicator => _sortColumn == "Year" ? (_sortAscending ? "▲" : "▼") : "";
    public string MonthSortIndicator => _sortColumn == "Month" ? (_sortAscending ? "▲" : "▼") : "";
    public string AmountSortIndicator => _sortColumn == "Amount" ? (_sortAscending ? "▲" : "▼") : "";

    public ExpenseCategory? EditCategory
    {
        get => _editCategory;
        set => SetProperty(ref _editCategory, value);
    }

    public string EditConcept
    {
        get => _editConcept;
        set => SetProperty(ref _editConcept, value);
    }

    public bool IsManagingCategory
    {
        get => _isManagingCategory;
        set => SetProperty(ref _isManagingCategory, value);
    }

    /// <summary>True when the category form edits a stored category, and false when it adds one.</summary>
    public bool IsEditingExistingCategory
    {
        get => _isEditingExistingCategory;
        private set
        {
            if (SetProperty(ref _isEditingExistingCategory, value))
                OnPropertyChanged(nameof(CategoryOverlayTitle));
        }
    }

    public string CategoryOverlayTitle => IsEditingExistingCategory ? "Editar Categoría" : "Añadir Categoría de Gasto";

    public string NewCategoryName
    {
        get => _newCategoryName;
        set => SetProperty(ref _newCategoryName, value);
    }

    public bool NewCategoryIsChargeable
    {
        get => _newCategoryIsChargeable;
        set => SetProperty(ref _newCategoryIsChargeable, value);
    }

    /// <summary>Number of expenses that prevented the last deletion of the category, or 0.</summary>
    public int CategoryUsageCount
    {
        get => _categoryUsageCount;
        private set
        {
            if (SetProperty(ref _categoryUsageCount, value))
                OnPropertyChanged(nameof(HasCategoryInUseError));
        }
    }

    /// <summary>True when the category was not deleted because there are expenses that use it.</summary>
    public bool HasCategoryInUseError => CategoryUsageCount > 0;

    private bool _hasCategorySaveError;
    /// <summary>True when the last save of the category form failed.</summary>
    public bool HasCategorySaveError
    {
        get => _hasCategorySaveError;
        private set => SetProperty(ref _hasCategorySaveError, value);
    }

    private bool _hasCategoryDeleteError;
    /// <summary>True when the category could not be deleted, for example because a contract uses it.</summary>
    public bool HasCategoryDeleteError
    {
        get => _hasCategoryDeleteError;
        private set => SetProperty(ref _hasCategoryDeleteError, value);
    }

    private void ClearCategoryErrors()
    {
        CategoryUsageCount = 0;
        HasCategorySaveError = false;
        HasCategoryDeleteError = false;
    }

    private bool _hasSaveError;
    /// <summary>True when the last save of the expense form failed.</summary>
    public bool HasSaveError
    {
        get => _hasSaveError;
        private set => SetProperty(ref _hasSaveError, value);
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

    public decimal EditAmount
    {
        get => _editAmount;
        set => SetProperty(ref _editAmount, value);
    }

    public string? EditNotes
    {
        get => _editNotes;
        set => SetProperty(ref _editNotes, value);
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

    public bool HasSelectedInvoice => SelectedInvoice != null;

    public bool SelectedInvoiceHasFile => SelectedInvoice != null && (SelectedInvoice.FileContent != null || (!string.IsNullOrWhiteSpace(SelectedInvoice.FilePath) && File.Exists(SelectedInvoice.FilePath)));

    public void LoadInvoices(int propertyId)
    {
        if (propertyId != _currentPropertyId) CancelDeleteInvoice();

        _currentPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        if (_currentPropertyId == 0) return;

        _db.ChangeTracker.Clear();
        
        var categories = _db.ExpenseCategories.OrderBy(c => c.Name).ToList();
        // Clearing the list makes the ComboBox set EditCategory to null, so the choice is kept and restored.
        var editCategoryId = EditCategory?.Id;
        AvailableCategories.Clear();
        foreach (var c in categories) AvailableCategories.Add(c);
        EditCategory = AvailableCategories.FirstOrDefault(c => c.Id == editCategoryId);

        // Update filters
        FilterCategories.Clear();
        FilterCategories.Add(new ExpenseCategory { Id = 0, Name = "Todas las categorías" });
        foreach (var c in categories) FilterCategories.Add(c);
        SelectedFilterCategory = FilterCategories.FirstOrDefault();

        _allInvoices = _db.ExpenseInvoices.Where(i => i.PropertyId == propertyId).ToList();

        // An open form must save over the reloaded record: the previous one is no longer tracked.
        // If it is not in the list, the old one is kept so that saving does not create another expense.
        if (_editingInvoice != null)
            _editingInvoice = _allInvoices.FirstOrDefault(i => i.Id == _editingInvoice.Id) ?? _editingInvoice;

        FilterYears.Clear();
        FilterYears.Add("Todos los años");
        var distinctYears = _allInvoices.Select(i => i.Year).Distinct().OrderByDescending(y => y).ToList();
        foreach (var y in distinctYears) FilterYears.Add(y.ToString());
        SelectedFilterYear = "Todos los años";

        // Map category UI properties
        foreach (var inv in _allInvoices)
        {
            var cat = categories.FirstOrDefault(c => c.Id == inv.CategoryId);
            if (cat != null)
            {
                inv.CategoryName = cat.Name;
                inv.IsChargeableToTenant = cat.IsChargeable;
            }
        }
        
        ApplyFiltersAndSort();
    }

    /// <summary>
    /// Adds to the list the expenses saved by another AppDbContext. Unlike <see cref="LoadInvoices"/>, it keeps the
    /// tracked entities, the selection, the filters and the category lists.
    /// </summary>
    public void AddNewInvoices(int propertyId)
    {
        if (propertyId == 0 || propertyId != _currentPropertyId) return;

        var knownIds = _allInvoices.Select(i => i.Id).ToHashSet();
        var newInvoices = _db.ExpenseInvoices
            .Where(i => i.PropertyId == propertyId)
            .OrderBy(i => i.Id)
            .Select(i => i.Id)
            .ToList()
            .Where(id => !knownIds.Contains(id))
            .Select(id => _db.ExpenseInvoices.Find(id))
            .OfType<ExpenseInvoice>()
            .ToList();
        if (newInvoices.Count == 0) return;

        var categories = _db.ExpenseCategories.AsNoTracking().ToDictionary(c => c.Id);
        foreach (var invoice in newInvoices)
        {
            if (categories.TryGetValue(invoice.CategoryId, out var category))
            {
                invoice.CategoryName = category.Name;
                invoice.IsChargeableToTenant = category.IsChargeable;
            }
            _allInvoices.Add(invoice);

            var year = invoice.Year.ToString();
            if (!FilterYears.Contains(year))
            {
                // The first item means all years; the rest are in descending order.
                int position = 1;
                while (position < FilterYears.Count && int.Parse(FilterYears[position]) > invoice.Year) position++;
                FilterYears.Insert(position, year);
            }
        }

        // Clearing the list would also clear the selection, so each new expense is inserted in its place.
        int index = 0;
        foreach (var invoice in GetFilteredAndSorted())
        {
            if (index >= Invoices.Count || !ReferenceEquals(Invoices[index], invoice))
                Invoices.Insert(index, invoice);
            index++;
        }
        OnPropertyChanged(nameof(CanExportCsv));
    }

    private void Sort(string? column)
    {
        if (string.IsNullOrWhiteSpace(column)) return;

        if (_sortColumn == column)
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortColumn = column;
            _sortAscending = true;
        }

        OnPropertyChanged(nameof(ConceptSortIndicator));
        OnPropertyChanged(nameof(CategorySortIndicator));
        OnPropertyChanged(nameof(YearSortIndicator));
        OnPropertyChanged(nameof(MonthSortIndicator));
        OnPropertyChanged(nameof(AmountSortIndicator));

        ApplyFiltersAndSort();
    }

    private System.Collections.Generic.IEnumerable<ExpenseInvoice> GetFilteredAndSorted()
    {
        var filtered = _allInvoices.AsEnumerable();

        if (SelectedFilterCategory != null && SelectedFilterCategory.Id > 0)
        {
            filtered = filtered.Where(i => i.CategoryId == SelectedFilterCategory.Id);
        }

        if (SelectedFilterYear != "Todos los años")
        {
            filtered = filtered.Where(i => i.Year.ToString() == SelectedFilterYear);
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.ToLowerInvariant();
            filtered = filtered.Where(i => 
                (i.Concept?.ToLowerInvariant().Contains(q) ?? false) ||
                (i.CategoryName?.ToLowerInvariant().Contains(q) ?? false) ||
                i.Year.ToString().Contains(q) ||
                i.Month.ToString().Contains(q));
        }

        return _sortColumn switch
        {
            "Concept" => _sortAscending ? filtered.OrderBy(i => i.Concept) : filtered.OrderByDescending(i => i.Concept),
            "CategoryName" => _sortAscending ? filtered.OrderBy(i => i.CategoryName) : filtered.OrderByDescending(i => i.CategoryName),
            "Year" => _sortAscending ? filtered.OrderBy(i => i.Year).ThenBy(i => i.Month) : filtered.OrderByDescending(i => i.Year).ThenByDescending(i => i.Month),
            "Month" => _sortAscending ? filtered.OrderBy(i => i.Month) : filtered.OrderByDescending(i => i.Month),
            "Amount" => _sortAscending ? filtered.OrderBy(i => i.Amount) : filtered.OrderByDescending(i => i.Amount),
            _ => filtered.OrderByDescending(i => i.Year).ThenByDescending(i => i.Month)
        };
    }

    private void ApplyFiltersAndSort()
    {
        Invoices.Clear();
        foreach (var inv in GetFilteredAndSorted())
        {
            Invoices.Add(inv);
        }

        HasExportError = false;
        OnPropertyChanged(nameof(CanExportCsv));
    }

    public bool CanExportCsv => Invoices.Count > 0;

    public bool HasExportError
    {
        get => _hasExportError;
        set => SetProperty(ref _hasExportError, value);
    }

    /// <summary>Exports the expenses shown in the list, in the same order.</summary>
    public CsvExportFile CreateCsvExport(bool? isSpanish = null, DateTime? today = null) =>
        ListCsvExporter.ExportExpenses(
            Invoices,
            isSpanish ?? SettingsPersistence.LoadSettings().Language == "es",
            today ?? DateTime.Today);

    private void StartNewInvoice()
    {
        SetEditingInvoice(null);
        SetFormProperty(_currentPropertyId);
        EditConcept = string.Empty;
        EditCategory = AvailableCategories.FirstOrDefault();
        IsManagingCategory = false;
        NewCategoryName = string.Empty;
        NewCategoryIsChargeable = false;
        EditYear = DateTime.Today.Year;
        EditMonth = DateTime.Today.Month;
        EditAmount = 0;
        EditNotes = null;
        EditFilePath = string.Empty;
        EditFileContent = null;
        HasSaveError = false;
        IsEditing = true;
    }

    private void EditInvoice()
    {
        if (SelectedInvoice == null) return;

        SetEditingInvoice(SelectedInvoice);
        SetFormProperty(_editingInvoice!.PropertyId);
        EditConcept = _editingInvoice.Concept;
        EditCategory = AvailableCategories.FirstOrDefault(c => c.Id == _editingInvoice.CategoryId);
        IsManagingCategory = false;
        NewCategoryName = string.Empty;
        NewCategoryIsChargeable = false;
        EditYear = _editingInvoice.Year;
        EditMonth = _editingInvoice.Month;
        EditAmount = _editingInvoice.Amount;
        EditNotes = _editingInvoice.Notes;
        EditFilePath = _editingInvoice.FilePath ?? string.Empty;
        EditFileContent = _editingInvoice.FileContent;
        HasSaveError = false;
        IsEditing = true;
    }

    private void StartNewCategory()
    {
        IsEditingExistingCategory = false;
        NewCategoryName = string.Empty;
        NewCategoryIsChargeable = false;
        ClearCategoryErrors();
        IsManagingCategory = true;
    }

    private void StartEditCategory()
    {
        if (EditCategory == null) return;
        IsEditingExistingCategory = true;
        NewCategoryName = EditCategory.Name;
        NewCategoryIsChargeable = EditCategory.IsChargeable;
        ClearCategoryErrors();
        IsManagingCategory = true;
    }

    private void DeleteCategory()
    {
        if (EditCategory == null) return;

        ClearCategoryErrors();
        int categoryId = EditCategory.Id;
        CategoryUsageCount = _db.ExpenseInvoices.Count(i => i.CategoryId == categoryId);
        if (HasCategoryInUseError) return;

        HasCategoryDeleteError = !_db.TryDelete<ExpenseCategory>(c => c.Id == categoryId);
        if (HasCategoryDeleteError) return;

        // Resync categories in alphabetical order
        var sorted = _db.ExpenseCategories.OrderBy(c => c.Name).ToList();
        AvailableCategories.Clear();
        foreach (var c in sorted) AvailableCategories.Add(c);

        // Also update FilterCategories
        var prevFilterId = SelectedFilterCategory?.Id ?? 0;
        FilterCategories.Clear();
        FilterCategories.Add(new ExpenseCategory { Id = 0, Name = "Todas las categorías" });
        foreach (var c in sorted) FilterCategories.Add(c);
        SelectedFilterCategory = FilterCategories.FirstOrDefault(c => c.Id == prevFilterId) ?? FilterCategories.FirstOrDefault();

        EditCategory = AvailableCategories.FirstOrDefault();

        IsManagingCategory = false;
    }

    private void SaveCategory()
    {
        if (string.IsNullOrWhiteSpace(NewCategoryName)) return;

        ClearCategoryErrors();
        int selectedId = 0;

        if (IsEditingExistingCategory && EditCategory != null)
        {
            var cat = _db.ExpenseCategories.Find(EditCategory.Id);
            if (cat != null)
            {
                cat.Name = NewCategoryName.Trim();
                cat.IsChargeable = NewCategoryIsChargeable;
                HasCategorySaveError = !_db.TrySaveChanges();
                if (HasCategorySaveError) return;
                selectedId = cat.Id;

                // Visual refresh: update historical invoices in memory so UI reflects the new name without a full reload
                foreach (var inv in _allInvoices.Where(i => i.CategoryId == cat.Id))
                {
                    inv.CategoryName = cat.Name;
                    inv.IsChargeableToTenant = cat.IsChargeable;
                }
                
                // Force UI re-filter/sort to update the table immediately
                ApplyFiltersAndSort();
            }
        }
        else
        {
            var newCat = new ExpenseCategory { Name = NewCategoryName.Trim(), IsChargeable = NewCategoryIsChargeable };
            _db.ExpenseCategories.Add(newCat);
            HasCategorySaveError = !_db.TrySaveChanges();
            if (HasCategorySaveError) return;
            selectedId = newCat.Id;
        }

        // Resync categories in alphabetical order
        var sorted = _db.ExpenseCategories.OrderBy(c => c.Name).ToList();
        AvailableCategories.Clear();
        foreach (var c in sorted) AvailableCategories.Add(c);

        // Also update FilterCategories
        var prevFilterId = SelectedFilterCategory?.Id ?? 0;
        FilterCategories.Clear();
        FilterCategories.Add(new ExpenseCategory { Id = 0, Name = "Todas las categorías" });
        foreach (var c in sorted) FilterCategories.Add(c);
        SelectedFilterCategory = FilterCategories.FirstOrDefault(c => c.Id == prevFilterId) ?? FilterCategories.FirstOrDefault();

        if (selectedId > 0)
        {
            EditCategory = AvailableCategories.FirstOrDefault(c => c.Id == selectedId);
        }

        IsManagingCategory = false;
    }

    private void SaveInvoice()
    {
        // The form belongs to the property where it was opened: with another one loaded it stays open, unsaved.
        if (_formPropertyId != _currentPropertyId) return;

        if (EditAmount < 0 || EditCategory == null || string.IsNullOrWhiteSpace(EditConcept))
            return;
            
        int finalCategoryId = EditCategory.Id;

        if (_editingInvoice == null)
        {
            var invoice = new ExpenseInvoice
            {
                PropertyId = _currentPropertyId,
                Concept = EditConcept.Trim(),
                CategoryId = finalCategoryId,
                Year = (int)EditYear,
                Month = (int)EditMonth,
                Amount = EditAmount,
                Notes = EditNotes?.Trim(),
                FilePath = EditFilePath?.Trim(),
                FileContent = EditFileContent
            };
            _db.ExpenseInvoices.Add(invoice);
        }
        else
        {
            _editingInvoice.Concept = EditConcept.Trim();
            _editingInvoice.CategoryId = finalCategoryId;
            _editingInvoice.Year = (int)EditYear;
            _editingInvoice.Month = (int)EditMonth;
            _editingInvoice.Amount = EditAmount;
            _editingInvoice.Notes = EditNotes?.Trim() ?? string.Empty;
            _editingInvoice.FilePath = EditFilePath?.Trim() ?? string.Empty;
            _editingInvoice.FileContent = EditFileContent;
        }

        HasSaveError = !_db.TrySaveChanges();
        if (HasSaveError) return;

        // Update FilterYears if a new year was added
        var invoiceYearStr = ((int)EditYear).ToString();
        if (!FilterYears.Contains(invoiceYearStr))
        {
            var years = FilterYears.Where(y => y != "Todos los años").Select(int.Parse).ToList();
            years.Add((int)EditYear);
            years = years.OrderByDescending(y => y).ToList();
            FilterYears.Clear();
            FilterYears.Add("Todos los años");
            foreach (var y in years) FilterYears.Add(y.ToString());
        }

        LoadInvoices(_currentPropertyId);
        CancelEdit();
    }

    private void CancelEdit()
    {
        SetEditingInvoice(null);
        EditConcept = string.Empty;
        EditCategory = null;
        IsManagingCategory = false;
        NewCategoryName = string.Empty;
        NewCategoryIsChargeable = false;
        EditYear = DateTime.Today.Year;
        EditMonth = DateTime.Today.Month;
        EditAmount = 0;
        EditNotes = null;
        EditFilePath = string.Empty;
        EditFileContent = null;
        HasSaveError = false;
        IsEditing = false;
    }

    private bool _isConfirmingDeleteInvoice;
    public bool IsConfirmingDeleteInvoice
    {
        get => _isConfirmingDeleteInvoice;
        set => SetProperty(ref _isConfirmingDeleteInvoice, value);
    }

    private bool _hasDeleteError;
    /// <summary>True when the deletion failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifier and not the record, which is no longer tracked after a reload.
    private int? _invoiceToDeleteId;

    private void DeleteInvoice(object? param)
    {
        // The button of the form has no parameter: it deletes the open expense, if its property is the loaded one.
        var invoice = param as ExpenseInvoice ?? (IsFormFromAnotherProperty ? null : _editingInvoice);
        if (invoice == null) return;

        _invoiceToDeleteId = invoice.Id;
        HasDeleteError = false;
        IsConfirmingDeleteInvoice = true;
    }

    private void ConfirmDeleteInvoice()
    {
        if (_invoiceToDeleteId is not int id) return;

        HasDeleteError = !_db.TryDelete<ExpenseInvoice>(i => i.Id == id);
        if (HasDeleteError) return;

        if (SelectedInvoice?.Id == id)
        {
            SelectedInvoice = null;
        }

        CancelDeleteInvoice();
        LoadInvoices(_currentPropertyId);
        // Deleting another expense keeps the open form and what was written in it.
        if (_editingInvoice?.Id == id) CancelEdit();
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteInvoice()
    {
        _invoiceToDeleteId = null;
        HasDeleteError = false;
        IsConfirmingDeleteInvoice = false;
    }

    private void OpenFile(object? param)
    {
        var invoice = param as ExpenseInvoice ?? SelectedInvoice;
        if (invoice == null || (invoice.FileContent == null && (string.IsNullOrWhiteSpace(invoice.FilePath) || !File.Exists(invoice.FilePath))))
            return;

        try
        {
            string targetPath = invoice.FilePath ?? string.Empty;

            if (invoice.FileContent != null && invoice.FileContent.Length > 0)
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "TenantManagerInvoices");
                Directory.CreateDirectory(tempDir);
                
                var fileName = string.IsNullOrWhiteSpace(targetPath) ? $"invoice_{invoice.Id}.pdf" : Path.GetFileName(targetPath);
                targetPath = Path.Combine(tempDir, fileName);
                
                File.WriteAllBytes(targetPath, invoice.FileContent);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = true
            });
        }
        catch
        {
            // Fail silently
        }
    }
}
