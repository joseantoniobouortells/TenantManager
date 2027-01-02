using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.App.ViewModels;

public class TenantListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private List<Tenant> _allTenants = new();
    private string _searchQuery = string.Empty;
    private string _sortColumn = "Name";
    private bool _sortAscending = true;
    private Tenant? _editingTenant;
    private Tenant? _selectedTenant;
    private bool _isEditing;
    private string _editFullName = string.Empty;
    private string? _editPhone;
    private string? _editEmail;
    private string? _editNotes;
    private int _currentPropertyId;
    private int _formPropertyId;

    public TenantListViewModel()
    {
        _db = new AppDbContext();
        Tenants = new ObservableCollection<Tenant>();

        LoadTenantsCommand = new RelayCommand(_ => LoadTenants(_currentPropertyId));
        SortCommand = new RelayCommand(param => Sort(param as string));
        NewTenantCommand = new RelayCommand(_ => StartNewTenant());
        SaveTenantCommand = new RelayCommand(_ => SaveTenant());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        DeleteTenantCommand = new RelayCommand(param => DeleteTenant(param));
        ConfirmDeleteTenantCommand = new RelayCommand(_ => ConfirmDeleteTenant());
        CancelDeleteTenantCommand = new RelayCommand(_ => CancelDeleteTenant());
    }

    public ObservableCollection<Tenant> Tenants { get; }

    public RelayCommand LoadTenantsCommand { get; }
    public RelayCommand SortCommand { get; }
    public RelayCommand NewTenantCommand { get; }
    public RelayCommand SaveTenantCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand DeleteTenantCommand { get; }
    public RelayCommand ConfirmDeleteTenantCommand { get; }
    public RelayCommand CancelDeleteTenantCommand { get; }

    public Tenant? SelectedTenant
    {
        get => _selectedTenant;
        set
        {
            if (SetProperty(ref _selectedTenant, value))
            {
                // Reloading the list also sets null here, and that must not discard a pending deletion.
                if (_selectedTenant != null)
                {
                    CancelDeleteTenant();
                    EditTenant();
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
                OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        }
    }

    /// <summary>True when the open form belongs to a property other than the loaded one, so it cannot be saved.</summary>
    public bool IsFormFromAnotherProperty => IsEditing && _formPropertyId != _currentPropertyId;

    private void SetFormProperty(int propertyId)
    {
        _formPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
    }

    public string EditFullName
    {
        get => _editFullName;
        set => SetProperty(ref _editFullName, value);
    }

    public string? EditPhone
    {
        get => _editPhone;
        set => SetProperty(ref _editPhone, value);
    }

    public string? EditEmail
    {
        get => _editEmail;
        set => SetProperty(ref _editEmail, value);
    }

    public string? EditNotes
    {
        get => _editNotes;
        set => SetProperty(ref _editNotes, value);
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

    public string NameSortIndicator => _sortColumn == "Name" ? (_sortAscending ? "▲" : "▼") : "";
    public string PhoneSortIndicator => _sortColumn == "Phone" ? (_sortAscending ? "▲" : "▼") : "";

    private bool _hasSaveError;
    /// <summary>True when the last save of the form failed.</summary>
    public bool HasSaveError
    {
        get => _hasSaveError;
        private set => SetProperty(ref _hasSaveError, value);
    }

    public void LoadTenants(int propertyId)
    {
        if (propertyId != _currentPropertyId) CancelDeleteTenant();

        _currentPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        if (_currentPropertyId == 0) return;

        _db.ChangeTracker.Clear();

        _allTenants.Clear();
        foreach (var tenant in _db.Tenants.Where(t => t.PropertyId == propertyId).ToList())
        {
            _allTenants.Add(tenant);
        }

        // An open form must save over the reloaded record: the previous one is no longer tracked.
        // If it is not in the list, the old one is kept so that saving does not create another tenant.
        if (_editingTenant != null)
            _editingTenant = _allTenants.FirstOrDefault(t => t.Id == _editingTenant.Id) ?? _editingTenant;

        ApplyFiltersAndSort();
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

        OnPropertyChanged(nameof(NameSortIndicator));
        OnPropertyChanged(nameof(PhoneSortIndicator));

        ApplyFiltersAndSort();
    }

    private void ApplyFiltersAndSort()
    {
        var filtered = _allTenants.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.ToLowerInvariant();
            filtered = filtered.Where(t => 
                (t.FullName?.ToLowerInvariant().Contains(q) ?? false) ||
                (t.Phone?.ToLowerInvariant().Contains(q) ?? false) ||
                (t.Email?.ToLowerInvariant().Contains(q) ?? false));
        }

        filtered = _sortColumn switch
        {
            "Name" => _sortAscending ? filtered.OrderBy(t => t.FullName) : filtered.OrderByDescending(t => t.FullName),
            "Phone" => _sortAscending ? filtered.OrderBy(t => t.Phone) : filtered.OrderByDescending(t => t.Phone),
            _ => filtered.OrderBy(t => t.FullName)
        };

        Tenants.Clear();
        foreach (var t in filtered)
        {
            Tenants.Add(t);
        }
    }



    private void StartNewTenant()
    {
        _editingTenant = null;
        SetFormProperty(_currentPropertyId);
        EditFullName = string.Empty;
        EditPhone = null;
        EditEmail = null;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = true;
    }

    private void EditTenant()
    {
        if (SelectedTenant == null)
            return;

        _editingTenant = SelectedTenant;
        SetFormProperty(_editingTenant.PropertyId);
        EditFullName = _editingTenant.FullName;
        EditPhone = _editingTenant.Phone;
        EditEmail = _editingTenant.Email;
        EditNotes = _editingTenant.Notes;
        HasSaveError = false;
        IsEditing = true;
    }

    private void SaveTenant()
    {
        // The form belongs to the property where it was opened: with another one loaded it stays open, unsaved.
        if (_formPropertyId != _currentPropertyId) return;

        if (string.IsNullOrWhiteSpace(EditFullName))
            return;

        if (_editingTenant == null)
        {
            var tenant = new Tenant
            {
                FullName = EditFullName.Trim(),
                Phone = EditPhone?.Trim(),
                Email = EditEmail?.Trim(),
                Notes = EditNotes?.Trim(),
                PropertyId = _currentPropertyId
            };
            _db.Tenants.Add(tenant);
        }
        else
        {
            _editingTenant.FullName = EditFullName.Trim();
            _editingTenant.Phone = EditPhone?.Trim();
            _editingTenant.Email = EditEmail?.Trim();
            _editingTenant.Notes = EditNotes?.Trim();
        }

        HasSaveError = !_db.TrySaveChanges();
        if (HasSaveError) return;

        LoadTenants(_currentPropertyId);
        CancelEdit();
    }

    private void CancelEdit()
    {
        _editingTenant = null;
        EditFullName = string.Empty;
        EditPhone = null;
        EditEmail = null;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = false;
    }



    private bool _isConfirmingDeleteTenant;
    public bool IsConfirmingDeleteTenant
    {
        get => _isConfirmingDeleteTenant;
        set => SetProperty(ref _isConfirmingDeleteTenant, value);
    }

    private bool _hasDeleteError;
    /// <summary>True when the deletion failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifier and not the record, which is no longer tracked after a reload.
    private int? _tenantToDeleteId;

    private void DeleteTenant(object? param)
    {
        if (param is Tenant tenant)
        {
            _tenantToDeleteId = tenant.Id;
            HasDeleteError = false;
            IsConfirmingDeleteTenant = true;
        }
    }

    private void ConfirmDeleteTenant()
    {
        if (_tenantToDeleteId is not int id) return;

        HasDeleteError = !_db.TryDelete<Tenant>(t => t.Id == id);
        if (HasDeleteError) return;

        if (SelectedTenant?.Id == id)
        {
            SelectedTenant = null;
        }

        CancelDeleteTenant();
        LoadTenants(_currentPropertyId);
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteTenant()
    {
        _tenantToDeleteId = null;
        HasDeleteError = false;
        IsConfirmingDeleteTenant = false;
    }
}
