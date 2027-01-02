using System;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.App.ViewModels;

public class GarageSpotListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private GarageSpot? _editingGarageSpot;
    private GarageSpot? _selectedGarageSpot;
    private string _editName = string.Empty;
    private decimal _editBaseRent;
    private string? _editNotes;
    private bool _isEditing;
    private int _currentPropertyId;
    private int _formPropertyId;

    public GarageSpotListViewModel()
    {
        _db = new AppDbContext();
        GarageSpots = new ObservableCollection<GarageSpot>();

        LoadGarageSpotsCommand = new RelayCommand(_ => LoadGarageSpots(_currentPropertyId));
        NewGarageSpotCommand = new RelayCommand(_ => StartNewGarageSpot());
        EditGarageSpotCommand = new RelayCommand(_ => EditGarageSpot());
        SaveGarageSpotCommand = new RelayCommand(_ => SaveGarageSpot());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        ToggleGarageSpotActiveCommand = new RelayCommand(param => ToggleGarageSpotActive(param));
        DeleteGarageSpotCommand = new RelayCommand(param => DeleteGarageSpot(param));
        ConfirmDeleteGarageSpotCommand = new RelayCommand(_ => ConfirmDeleteGarageSpot());
        CancelDeleteGarageSpotCommand = new RelayCommand(_ => CancelDeleteGarageSpot());
    }

    public ObservableCollection<GarageSpot> GarageSpots { get; }

    public RelayCommand LoadGarageSpotsCommand { get; }
    public RelayCommand NewGarageSpotCommand { get; }
    public RelayCommand EditGarageSpotCommand { get; }
    public RelayCommand SaveGarageSpotCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand ToggleGarageSpotActiveCommand { get; }
    public RelayCommand DeleteGarageSpotCommand { get; }
    public RelayCommand ConfirmDeleteGarageSpotCommand { get; }
    public RelayCommand CancelDeleteGarageSpotCommand { get; }

    public GarageSpot? SelectedGarageSpot
    {
        get => _selectedGarageSpot;
        set
        {
            if (SetProperty(ref _selectedGarageSpot, value))
            {
                OnPropertyChanged(nameof(HasSelectedGarageSpot));
                // Reloading the list also sets null here, and that must not discard a pending deletion.
                if (_selectedGarageSpot != null)
                {
                    CancelDeleteGarageSpot();
                    EditGarageSpot();
                }
            }
        }
    }

    public bool HasSelectedGarageSpot => SelectedGarageSpot != null;

    public string EditName
    {
        get => _editName;
        set => SetProperty(ref _editName, value);
    }

    public decimal EditBaseRent
    {
        get => _editBaseRent;
        set => SetProperty(ref _editBaseRent, value);
    }

    public string? EditNotes
    {
        get => _editNotes;
        set => SetProperty(ref _editNotes, value);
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

    private bool _hasSaveError;
    /// <summary>True when the last save failed, either of the form or of the active switch of a row.</summary>
    public bool HasSaveError
    {
        get => _hasSaveError;
        private set => SetProperty(ref _hasSaveError, value);
    }

    public void LoadGarageSpots(int propertyId)
    {
        if (propertyId != _currentPropertyId)
        {
            CancelDeleteGarageSpot();
            // It may come from a row of the previous property, even with a form open.
            HasSaveError = false;
        }

        _currentPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        if (_currentPropertyId == 0) return;

        _db.ChangeTracker.Clear();
        GarageSpots.Clear();
        foreach (var spot in _db.GarageSpots.Where(s => s.PropertyId == propertyId).OrderBy(s => s.Name))
        {
            GarageSpots.Add(spot);
        }

        // An open form must save over the reloaded record: the previous one is no longer tracked.
        // If it is not in the list, the old one is kept so that saving does not create another garage spot.
        if (_editingGarageSpot != null)
            _editingGarageSpot = GarageSpots.FirstOrDefault(s => s.Id == _editingGarageSpot.Id) ?? _editingGarageSpot;
    }

    private void StartNewGarageSpot()
    {
        _editingGarageSpot = null;
        SetFormProperty(_currentPropertyId);
        EditName = string.Empty;
        EditBaseRent = 0;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = true;
    }

    private void EditGarageSpot()
    {
        if (SelectedGarageSpot == null)
            return;

        _editingGarageSpot = SelectedGarageSpot;
        SetFormProperty(_editingGarageSpot.PropertyId);
        EditName = _editingGarageSpot.Name;
        EditBaseRent = _editingGarageSpot.BaseRent;
        EditNotes = _editingGarageSpot.Notes;
        HasSaveError = false;
        IsEditing = true;
    }

    private void SaveGarageSpot()
    {
        // The form belongs to the property where it was opened: with another one loaded it stays open, unsaved.
        if (_formPropertyId != _currentPropertyId) return;

        if (string.IsNullOrWhiteSpace(EditName))
            return;

        if (_editingGarageSpot == null)
        {
            var spot = new GarageSpot
            {
                PropertyId = _currentPropertyId,
                Name = EditName.Trim(),
                BaseRent = EditBaseRent,
                Notes = EditNotes?.Trim(),
                IsActive = true
            };
            _db.GarageSpots.Add(spot);
        }
        else
        {
            _editingGarageSpot.Name = EditName.Trim();
            _editingGarageSpot.BaseRent = EditBaseRent;
            _editingGarageSpot.Notes = EditNotes?.Trim();
        }

        HasSaveError = !_db.TrySaveChanges();
        if (HasSaveError) return;

        LoadGarageSpots(_currentPropertyId);
        CancelEdit();
    }

    private void CancelEdit()
    {
        _editingGarageSpot = null;
        EditName = string.Empty;
        EditBaseRent = 0;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = false;
    }

    private void ToggleGarageSpotActive(object? parameter)
    {
        if (parameter is GarageSpot spot)
        {
            spot.IsActive = !spot.IsActive;
            HasSaveError = !_db.TrySaveChanges();
            // Also after a failure: the switch of the row has already moved and must show the stored value.
            LoadGarageSpots(_currentPropertyId);
        }
    }

    private bool _isConfirmingDeleteGarageSpot;
    public bool IsConfirmingDeleteGarageSpot
    {
        get => _isConfirmingDeleteGarageSpot;
        set => SetProperty(ref _isConfirmingDeleteGarageSpot, value);
    }

    private bool _hasDeleteError;
    /// <summary>True when the deletion failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifier and not the record, which is no longer tracked after a reload.
    private int? _garageSpotToDeleteId;

    private void DeleteGarageSpot(object? param)
    {
        if (param is GarageSpot spot)
        {
            _garageSpotToDeleteId = spot.Id;
            HasDeleteError = false;
            IsConfirmingDeleteGarageSpot = true;
        }
    }

    private void ConfirmDeleteGarageSpot()
    {
        if (_garageSpotToDeleteId is not int id) return;

        HasDeleteError = !_db.TryDelete<GarageSpot>(s => s.Id == id);
        if (HasDeleteError) return;

        if (SelectedGarageSpot?.Id == id)
        {
            SelectedGarageSpot = null;
        }

        CancelDeleteGarageSpot();
        LoadGarageSpots(_currentPropertyId);
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteGarageSpot()
    {
        _garageSpotToDeleteId = null;
        HasDeleteError = false;
        IsConfirmingDeleteGarageSpot = false;
    }
}
