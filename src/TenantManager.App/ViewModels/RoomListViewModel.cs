using System;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.App.ViewModels;

public class RoomListViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private Room? _editingRoom;
    private Room? _selectedRoom;
    private string _editName = string.Empty;
    private decimal _editBaseRent;
    private string? _editNotes;
    private bool _isEditing;
    private int _currentPropertyId;
    private int _formPropertyId;

    public RoomListViewModel()
    {
        _db = new AppDbContext();
        Rooms = new ObservableCollection<Room>();

        LoadRoomsCommand = new RelayCommand(_ => LoadRooms(_currentPropertyId));
        NewRoomCommand = new RelayCommand(_ => StartNewRoom());
        EditRoomCommand = new RelayCommand(_ => EditRoom());
        SaveRoomCommand = new RelayCommand(_ => SaveRoom());
        CancelEditCommand = new RelayCommand(_ => CancelEdit());
        ToggleRoomActiveCommand = new RelayCommand(param => ToggleRoomActive(param));
        DeleteRoomCommand = new RelayCommand(param => DeleteRoom(param));
        ConfirmDeleteRoomCommand = new RelayCommand(_ => ConfirmDeleteRoom());
        CancelDeleteRoomCommand = new RelayCommand(_ => CancelDeleteRoom());
    }

    public ObservableCollection<Room> Rooms { get; }

    public RelayCommand LoadRoomsCommand { get; }
    public RelayCommand NewRoomCommand { get; }
    public RelayCommand EditRoomCommand { get; }
    public RelayCommand SaveRoomCommand { get; }
    public RelayCommand CancelEditCommand { get; }
    public RelayCommand ToggleRoomActiveCommand { get; }
    public RelayCommand DeleteRoomCommand { get; }
    public RelayCommand ConfirmDeleteRoomCommand { get; }
    public RelayCommand CancelDeleteRoomCommand { get; }



    public Room? SelectedRoom
    {
        get => _selectedRoom;
        set
        {
            if (SetProperty(ref _selectedRoom, value))
            {
                OnPropertyChanged(nameof(HasSelectedRoom));
                // Reloading the list also sets null here, and that must not discard a pending deletion.
                if (_selectedRoom != null)
                {
                    CancelDeleteRoom();
                    EditRoom();
                }
            }
        }
    }

    public bool HasSelectedRoom => SelectedRoom != null;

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

    public void LoadRooms(int propertyId)
    {
        if (propertyId != _currentPropertyId)
        {
            CancelDeleteRoom();
            // It may come from a row of the previous property, even with a form open.
            HasSaveError = false;
        }

        _currentPropertyId = propertyId;
        OnPropertyChanged(nameof(IsFormFromAnotherProperty));
        if (_currentPropertyId == 0) return;

        _db.ChangeTracker.Clear();
        Rooms.Clear();
        foreach (var room in _db.Rooms.Where(r => r.PropertyId == propertyId).OrderBy(r => r.Name))
        {
            Rooms.Add(room);
        }

        // An open form must save over the reloaded record: the previous one is no longer tracked.
        // If it is not in the list, the old one is kept so that saving does not create another room.
        if (_editingRoom != null)
            _editingRoom = Rooms.FirstOrDefault(r => r.Id == _editingRoom.Id) ?? _editingRoom;
    }

    private void StartNewRoom()
    {
        _editingRoom = null;
        SetFormProperty(_currentPropertyId);
        EditName = string.Empty;
        EditBaseRent = 0;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = true;
    }

    private void EditRoom()
    {
        if (SelectedRoom == null)
            return;

        _editingRoom = SelectedRoom;
        SetFormProperty(_editingRoom.PropertyId);
        EditName = _editingRoom.Name;
        EditBaseRent = _editingRoom.BaseRent;
        EditNotes = _editingRoom.Notes;
        HasSaveError = false;
        IsEditing = true;
    }

    private void SaveRoom()
    {
        // The form belongs to the property where it was opened: with another one loaded it stays open, unsaved.
        if (_formPropertyId != _currentPropertyId) return;

        if (string.IsNullOrWhiteSpace(EditName))
            return;

        if (_editingRoom == null)
        {
            var room = new Room
            {
                PropertyId = _currentPropertyId,
                Name = EditName.Trim(),
                BaseRent = EditBaseRent,
                Notes = EditNotes?.Trim(),
                IsActive = true
            };
            _db.Rooms.Add(room);
        }
        else
        {
            _editingRoom.Name = EditName.Trim();
            _editingRoom.BaseRent = EditBaseRent;
            _editingRoom.Notes = EditNotes?.Trim();
        }

        HasSaveError = !_db.TrySaveChanges();
        if (HasSaveError) return;

        LoadRooms(_currentPropertyId);
        CancelEdit();
    }

    private void CancelEdit()
    {
        _editingRoom = null;
        EditName = string.Empty;
        EditBaseRent = 0;
        EditNotes = null;
        HasSaveError = false;
        IsEditing = false;
    }

    private void ToggleRoomActive(object? parameter)
    {
        if (parameter is Room room)
        {
            room.IsActive = !room.IsActive;
            HasSaveError = !_db.TrySaveChanges();
            // Also after a failure: the switch of the row has already moved and must show the stored value.
            LoadRooms(_currentPropertyId);
        }
    }

    private bool _isConfirmingDeleteRoom;
    public bool IsConfirmingDeleteRoom
    {
        get => _isConfirmingDeleteRoom;
        set => SetProperty(ref _isConfirmingDeleteRoom, value);
    }

    private bool _hasDeleteError;
    /// <summary>True when the deletion failed. The confirmation stays open to try again.</summary>
    public bool HasDeleteError
    {
        get => _hasDeleteError;
        private set => SetProperty(ref _hasDeleteError, value);
    }

    // The identifier and not the record, which is no longer tracked after a reload.
    private int? _roomToDeleteId;

    private void DeleteRoom(object? param)
    {
        if (param is Room room)
        {
            _roomToDeleteId = room.Id;
            HasDeleteError = false;
            IsConfirmingDeleteRoom = true;
        }
    }

    private void ConfirmDeleteRoom()
    {
        if (_roomToDeleteId is not int id) return;

        HasDeleteError = !_db.TryDelete<Room>(r => r.Id == id);
        if (HasDeleteError) return;

        if (SelectedRoom?.Id == id)
        {
            SelectedRoom = null;
        }

        CancelDeleteRoom();
        LoadRooms(_currentPropertyId);
    }

    /// <summary>Closes the confirmation without deleting.</summary>
    private void CancelDeleteRoom()
    {
        _roomToDeleteId = null;
        HasDeleteError = false;
        IsConfirmingDeleteRoom = false;
    }
}
