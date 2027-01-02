using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// P-055, Habitaciones: el formulario abierto sobrevive a las recargas y pertenece a su vivienda.
// MainViewModel.RefreshAll llama a LoadRooms(SelectedProperty.Id) al cambiar de pestaña o de vivienda.
public class RoomEditAcrossReloadTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly RoomListViewModel _vm;
    private readonly int _a, _b, _id, _sameId, _otherId;

    public RoomEditAcrossReloadTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using (var seed = new AppDbContext(_options))
        {
            seed.Database.EnsureCreated();
            var a = new Property { Name = "Vivienda Inventada Este" };
            var b = new Property { Name = "Vivienda Inventada Oeste" };
            seed.AddRange(a, b);
            seed.SaveChanges();
            var room = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio A", BaseRent = 210.15m, Notes = "nota inicial" };
            var same = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio B", BaseRent = 0.01m };
            var other = new Room { PropertyId = b.Id, Name = "Cuarto Ficticio C", BaseRent = 330.33m };
            seed.AddRange(room, same, other);
            seed.SaveChanges();
            (_a, _b, _id, _sameId, _otherId) = (a.Id, b.Id, room.Id, same.Id, other.Id);
        }

        _db = new AppDbContext(_options);
        _vm = new RoomListViewModel();
        // El ViewModel no admite inyectar el contexto: se sustituye por el de SQLite en memoria.
        typeof(RoomListViewModel).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_vm, _db);
        _vm.LoadRooms(_a);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // Avalonia pone a null la selección de una lista cuando se vacía con Clear().
    private void Controls(bool clear)
    {
        if (!clear) return;
        _vm.Rooms.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedRoom = null;
        };
    }

    private void StartEditing() => _vm.SelectedRoom = _vm.Rooms.Single(r => r.Id == _id);

    private void Type()
    {
        _vm.EditName = "Cuarto Cambiado";
        _vm.EditBaseRent = 1234.57m;
        _vm.EditNotes = "nota cambiada";
    }

    private void Save() => _vm.SaveRoomCommand.Execute(null);

    private List<string> Stored()
    {
        using var other = new AppDbContext(_options);
        return other.Rooms.AsNoTracking().OrderBy(r => r.Id).ToList()
            .Select(r => Row(r.Id, r.PropertyId, r.Name, r.BaseRent, r.Notes)).ToList();
    }

    private static string Row(int id, int property, string name, decimal rent, string? notes) =>
        FormattableString.Invariant($"{id}|{property}|{name}|{rent:0.00}|{notes}");

    private string Typed(int id) => Row(id, _a, "Cuarto Cambiado", 1234.57m, "nota cambiada");

    private void AssertForm()
    {
        Assert.True(_vm.IsEditing, "El formulario debe seguir abierto");
        Assert.Equal("Cuarto Cambiado", _vm.EditName);
        Assert.Equal(1234.57m, _vm.EditBaseRent);
        Assert.Equal("nota cambiada", _vm.EditNotes);
    }

    // Solo cambia el registro editado.
    private void AssertOnlyEdited(List<string> before)
    {
        var expected = before.Select(r => r.StartsWith($"{_id}|") ? Typed(_id) : r).ToList();
        Assert.Equal(expected, Stored());
    }

    private void AssertOnlyCreated(List<string> before)
    {
        var after = Stored();
        Assert.Equal(before.Count + 1, after.Count);
        Assert.Equal(before, after.Take(before.Count));
        var id = int.Parse(after[^1].Split('|')[0]);
        Assert.Equal(Typed(id), after[^1]);
    }

    // 1
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditReloadSameSave(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();
        var before = Stored();

        _vm.LoadRooms(_a);
        _vm.LoadRooms(_a);
        AssertForm();
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    // 1, botón Actualizar
    [Fact]
    public void EditRefreshButtonSave()
    {
        StartEditing();
        Type();
        var before = Stored();

        _vm.LoadRoomsCommand.Execute(null);
        Save();

        AssertOnlyEdited(before);
    }

    // 1, recarga provocada por los botones de otra fila
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditThenToggleAnotherRowThenSave(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();

        _vm.ToggleRoomActiveCommand.Execute(_vm.Rooms.Single(r => r.Id == _sameId));
        var before = Stored();
        Save();

        AssertOnlyEdited(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditThenDeleteAnotherRowThenSave(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();

        _vm.DeleteRoomCommand.Execute(_vm.Rooms.Single(r => r.Id == _sameId));
        _vm.ConfirmDeleteRoomCommand.Execute(null);
        var before = Stored();
        Save();

        AssertOnlyEdited(before);
    }

    // 2
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EditChangePropertySaveReturnSave(bool clear, bool noProperty)
    {
        Controls(clear);
        StartEditing();
        Type();
        var before = Stored();

        _vm.LoadRooms(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        _vm.LoadRooms(_a);
        AssertForm();
        Save();
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    // 3
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NewChangePropertySaveReturnSave(bool clear, bool noProperty)
    {
        Controls(clear);
        _vm.NewRoomCommand.Execute(null);
        Type();
        var before = Stored();

        _vm.LoadRooms(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        _vm.LoadRooms(_a);
        AssertForm();
        Save();
        Save();

        AssertOnlyCreated(before);
        Assert.False(_vm.IsEditing);
    }

    // Registro borrado entretanto: no se crea otro.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingDeletedRecordCreatesNothing(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();
        using (var other = new AppDbContext(_options))
        {
            other.Remove(other.Rooms.Single(r => r.Id == _id));
            other.SaveChanges();
        }
        var before = Stored();

        _vm.LoadRooms(_a);
        var error = Record.Exception(Save);

        Assert.Null(error);
        Assert.Equal(before, Stored());
    }

    // 4: sin formulario abierto y sin recargar
    [Fact]
    public void WithoutFormSaveAndCancelWriteNothing()
    {
        var before = Stored();

        Save();
        _vm.CancelEditCommand.Execute(null);

        Assert.Equal(before, Stored());
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlainEditCreateAndCancelWork(bool clear)
    {
        Controls(clear);
        var before = Stored();
        StartEditing();
        Type();
        _vm.CancelEditCommand.Execute(null);
        Assert.Equal(before, Stored());
        Assert.False(_vm.IsEditing);

        _vm.SelectedRoom = null;
        StartEditing();
        Type();
        Save();
        AssertOnlyEdited(before);

        var edited = Stored();
        _vm.NewRoomCommand.Execute(null);
        Type();
        Save();
        AssertOnlyCreated(edited);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutFormDeleteWorks(bool clear)
    {
        Controls(clear);

        _vm.DeleteRoomCommand.Execute(_vm.Rooms.Single(r => r.Id == _sameId));
        _vm.ConfirmDeleteRoomCommand.Execute(null);

        Assert.Equal(new[] { _id }, _vm.Rooms.Select(r => r.Id));
        Assert.Equal(2, Stored().Count);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutFormChangePropertyWorks(bool clear)
    {
        Controls(clear);
        var before = Stored();

        _vm.LoadRooms(_b);

        Assert.Equal(new[] { _otherId }, _vm.Rooms.Select(r => r.Id));
        Assert.False(_vm.IsEditing);
        Assert.Equal(before, Stored());
    }

    // Aviso de formulario de otra vivienda.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NoticeFollowsTheLoadedProperty(bool newForm, bool noProperty)
    {
        var notice = FormNotice.Bound(_vm, () => _vm.IsFormFromAnotherProperty);
        var other = noProperty ? 0 : _b;
        void Open()
        {
            if (newForm) _vm.NewRoomCommand.Execute(null);
            else { _vm.SelectedRoom = null; StartEditing(); }
            Type();
        }

        Open();
        Assert.False(notice());
        _vm.LoadRooms(other);
        Assert.True(notice());
        Save();
        Assert.True(notice());
        _vm.LoadRooms(_a);
        Assert.False(notice());
        _vm.LoadRooms(other);
        Assert.True(notice());
        _vm.CancelEditCommand.Execute(null);
        Assert.False(notice());

        _vm.LoadRooms(_a);
        Open();
        _vm.LoadRooms(other);
        Assert.True(notice());
        _vm.LoadRooms(_a);
        Save();
        Assert.False(_vm.IsEditing);
        Assert.False(notice());
        _vm.LoadRooms(other);
        Assert.False(notice());
    }

    [Fact]
    public void ViewShowsTheNotice() => FormNotice.AssertView("RoomsView.axaml", "RoomList", 1);
}

// Aviso FormFromAnotherPropertyNotice: lo que ve un enlace de la vista y el enlace mismo.
internal static class FormNotice
{
    // El valor mostrado solo cambia cuando llega PropertyChanged.
    public static Func<bool> Bound(ViewModelBase vm, Func<bool> read)
    {
        var shown = read();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "IsFormFromAnotherProperty") shown = read();
        };
        return () =>
        {
            Assert.Equal(read(), shown);
            return shown;
        };
    }

    public static XDocument View(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "TenantManager.App", "Views", name);
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException(name);
    }

    public static void AssertView(string view, string list, int count)
    {
        var notices = View(view).Descendants()
            .Where(e => (string?)e.Attribute("Text") == "{DynamicResource FormFromAnotherPropertyNotice}").ToList();

        Assert.Equal(count, notices.Count);
        Assert.All(notices, n =>
            Assert.Equal($"{{Binding {list}.IsFormFromAnotherProperty}}", (string?)n.Attribute("IsVisible")));
    }
}
