using System;
using System.Collections.ObjectModel;
using System.Linq;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.App.ViewModels;

public class PropertyListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private readonly Action _onPropertiesChanged;
    
    private Property? _editingProperty;
    private Property? _selectedProperty;
    private bool _isEditing;
    private string _editName = string.Empty;
    private string? _editAddress;
    private string? _editCity;
    private string? _editPostalCode;
    private string? _editNotes;

    public PropertyListViewModel(Action onPropertiesChanged)
    {
        _db = new AppDbContext();
        _onPropertiesChanged = onPropertiesChanged;
        Properties = new ObservableCollection<Property>();

        LoadPropertiesCommand = new RelayCommand(_ => LoadProperties());
        NewPropertyCommand = new RelayCommand(_ => StartNewProperty());
        EditPropertyCommand = new RelayCommand(_ => EditProperty());
        SavePropertyCommand = new RelayCommand(_ => SaveProperty());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        TogglePropertyActiveCommand = new RelayCommand(param => TogglePropertyActive(param));
        DeletePropertyCommand = new RelayCommand(param => DeleteProperty(param));
        ConfirmDeletePropertyCommand = new RelayCommand(_ => ConfirmDeleteProperty());
        CancelDeletePropertyCommand = new RelayCommand(_ => CancelDeleteProperty());

        LoadProperties();
    }

    public ObservableCollection<Property> Properties { get; }

    public RelayCommand LoadPropertiesCommand { get; }
    public RelayCommand NewPropertyCommand { get; }
    public RelayCommand EditPropertyCommand { get; }
    public RelayCommand SavePropertyCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand TogglePropertyActiveCommand { get; }
    public RelayCommand DeletePropertyCommand { get; }
    public RelayCommand ConfirmDeletePropertyCommand { get; }
    public RelayCommand CancelDeletePropertyCommand { get; }

    public Property? SelectedProperty
    {
        get => _selectedProperty;
        set
        {
            if (SetProperty(ref _selectedProperty, value))
            {
                // Reloading the list also sets null here, and that must not discard a pending deletion.
                if (_selectedProperty != null)
                {
                    CancelDeleteProperty();
                    EditProperty();
                }
            }
        }
    }

    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    public string EditName
    {
        get => _editName;
        set => SetProperty(ref _editName, value);
    }

    public string? EditAddress
    {
        get => _editAddress;
        set => SetProperty(ref _editAddress, value);
    }

    public string? EditCity
    {
        get => _editCity;
        set => SetProperty(ref _editCity, value);
    }

    public string? EditPostalCode
    {
        get => _editPostalCode;
        set => SetProperty(ref _editPostalCode, value);
    }

    public string? EditNotes
    {
        get => _editNotes;
        set => SetProperty(ref _editNotes, value);
    }

    private bool _hasSaveError;
    /// <summary>True when the last save failed, either of the form or of the active switch of a row.</summary>
    public bool HasSaveError
    {
        get => _hasSaveError;
        private set => SetProperty(ref _hasSaveError, value);
    }

    public void LoadProperties()
    {
        _db.ChangeTracker.Clear();
        Properties.Clear();
        foreach (var property in _db.Properties.OrderBy(p => p.Name))
        {
            Properties.Add(property);
        }

        // The active switch and the deletion of a row reload the list with the form open, which must save over the
        // reloaded record. If it is not in the list, the old one is kept so that saving does not create another property.
        if (_editingProperty != null)
        {
            var reloaded = Properties.FirstOrDefault(p => p.Id == _editingProperty.Id);
            _editingProperty = reloaded ?? _editingProperty;

            // The property setter would open the form again and discard what was written.
            _selectedProperty = reloaded;
            OnPropertyChanged(nameof(SelectedProperty));
        }
    }

    private void StartNewProperty()
    {
        _editingProperty = null;
        EditName = string.Empty;
        EditAddress = null;
        EditCity = null;
        EditPostalCode = null;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = true;
    }

    private void EditProperty()
    {
        if (SelectedProperty == null)
            return;

        _editingProperty = SelectedProperty;
        EditName = _editingProperty.Name;
        EditAddress = _editingProperty.Address;
        EditCity = _editingProperty.City;
        EditPostalCode = _editingProperty.PostalCode;
        EditNotes = _editingProperty.Notes;
        HasSaveError = false;
        IsEditing = true;
    }

    private void SaveProperty()
    {
        if (string.IsNullOrWhiteSpace(EditName))
            return;

        if (_editingProperty == null)
        {
            var property = new Property
            {
                Name = EditName.Trim(),
                Address = EditAddress?.Trim(),
                City = EditCity?.Trim(),
                PostalCode = EditPostalCode?.Trim(),
                Notes = EditNotes?.Trim(),
                IsActive = true
            };
            _db.Properties.Add(property);
        }
        else
        {
            _editingProperty.Name = EditName.Trim();
            _editingProperty.Address = EditAddress?.Trim();
            _editingProperty.City = EditCity?.Trim();
            _editingProperty.PostalCode = EditPostalCode?.Trim();
            _editingProperty.Notes = EditNotes?.Trim();
        }

        HasSaveError = !_db.TrySaveChanges();
        if (HasSaveError) return;

        // Before reloading, which selects again the property of an open form.
        CancelEdit();
        LoadProperties();
        _onPropertiesChanged();
    }

    private void CancelEdit()
    {
        _editingProperty = null;
        EditName = string.Empty;
        EditAddress = null;
        EditCity = null;
        EditPostalCode = null;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = false;
    }

    private void TogglePropertyActive(object? parameter)
    {
        if (parameter is Property property)
        {
            property.IsActive = !property.IsActive;
            HasSaveError = !_db.TrySaveChanges();
            // Also after a failure: the switch of the row has already moved and must show the stored value.
            LoadProperties();
            if (HasSaveError) return;

            _onPropertiesChanged();
        }
    }

    private bool _isConfirmingDeleteProperty;
    public bool IsConfirmingDeleteProperty
    {
        get => _isConfirmingDeleteProperty;
        set => SetProperty(ref _isConfirmingDeleteProperty, value);
    }

    private bool _hasDeleteError;
    /// <summary>True when the deletion failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifier and not the record, which is no longer tracked after a reload.
    private int? _propertyToDeleteId;
    private int _activePropertyId;

    /// <summary>Tells which property is active in the application. Another one closes a pending deletion.</summary>
    public void SetActiveProperty(int propertyId)
    {
        // Every tab change and reload reports the same property again, and that must not discard it.
        if (propertyId == _activePropertyId) return;

        _activePropertyId = propertyId;
        CancelDeleteProperty();
    }

    private void DeleteProperty(object? param)
    {
        if (param is Property property)
        {
            _propertyToDeleteId = property.Id;
            HasDeleteError = false;
            IsConfirmingDeleteProperty = true;
        }
    }

    private void ConfirmDeleteProperty()
    {
        if (_propertyToDeleteId is not int id) return;

        HasDeleteError = !_db.TryDelete<Property>(p => p.Id == id);
        if (HasDeleteError) return;

        if (SelectedProperty?.Id == id)
        {
            SelectedProperty = null;
        }

        HasSaveError = false;
        if (_editingProperty?.Id == id) CancelEdit();
        CancelDeleteProperty();
        LoadProperties();
        _onPropertiesChanged();
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteProperty()
    {
        _propertyToDeleteId = null;
        HasDeleteError = false;
        IsConfirmingDeleteProperty = false;
    }
}
