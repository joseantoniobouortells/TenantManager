using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// P-055, Garajes: el formulario abierto sobrevive a las recargas y pertenece a su vivienda.
public class GarageSpotEditAcrossReloadTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly GarageSpotListViewModel _vm;
    private readonly int _a, _b, _id, _sameId, _otherId;

    public GarageSpotEditAcrossReloadTests()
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
            var spot = new GarageSpot { PropertyId = a.Id, Name = "Plaza Ficticia A", BaseRent = 55.15m, Notes = "nota inicial" };
            var same = new GarageSpot { PropertyId = a.Id, Name = "Plaza Ficticia B", BaseRent = 0.01m };
            var other = new GarageSpot { PropertyId = b.Id, Name = "Plaza Ficticia C", BaseRent = 66.66m };
            seed.AddRange(spot, same, other);
            seed.SaveChanges();
            (_a, _b, _id, _sameId, _otherId) = (a.Id, b.Id, spot.Id, same.Id, other.Id);
        }

        _db = new AppDbContext(_options);
        _vm = new GarageSpotListViewModel();
        // El ViewModel no admite inyectar el contexto: se sustituye por el de SQLite en memoria.
        typeof(GarageSpotListViewModel).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_vm, _db);
        _vm.LoadGarageSpots(_a);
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
        _vm.GarageSpots.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedGarageSpot = null;
        };
    }

    private void StartEditing() => _vm.SelectedGarageSpot = _vm.GarageSpots.Single(s => s.Id == _id);

    private void Type()
    {
        _vm.EditName = "Plaza Cambiada";
        _vm.EditBaseRent = 98.57m;
        _vm.EditNotes = "nota cambiada";
    }

    private void Save() => _vm.SaveGarageSpotCommand.Execute(null);

    private List<string> Stored()
    {
        using var other = new AppDbContext(_options);
        return other.GarageSpots.AsNoTracking().OrderBy(s => s.Id).ToList()
            .Select(s => Row(s.Id, s.PropertyId, s.Name, s.BaseRent, s.Notes)).ToList();
    }

    private static string Row(int id, int property, string name, decimal rent, string? notes) =>
        FormattableString.Invariant($"{id}|{property}|{name}|{rent:0.00}|{notes}");

    private string Typed(int id) => Row(id, _a, "Plaza Cambiada", 98.57m, "nota cambiada");

    private void AssertForm()
    {
        Assert.True(_vm.IsEditing, "El formulario debe seguir abierto");
        Assert.Equal("Plaza Cambiada", _vm.EditName);
        Assert.Equal(98.57m, _vm.EditBaseRent);
        Assert.Equal("nota cambiada", _vm.EditNotes);
    }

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

        _vm.LoadGarageSpots(_a);
        _vm.LoadGarageSpots(_a);
        AssertForm();
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    [Fact]
    public void EditRefreshButtonSave()
    {
        StartEditing();
        Type();
        var before = Stored();

        _vm.LoadGarageSpotsCommand.Execute(null);
        Save();

        AssertOnlyEdited(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditThenToggleAnotherRowThenSave(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();

        _vm.ToggleGarageSpotActiveCommand.Execute(_vm.GarageSpots.Single(s => s.Id == _sameId));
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

        _vm.DeleteGarageSpotCommand.Execute(_vm.GarageSpots.Single(s => s.Id == _sameId));
        _vm.ConfirmDeleteGarageSpotCommand.Execute(null);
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

        _vm.LoadGarageSpots(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        _vm.LoadGarageSpots(_a);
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
        _vm.NewGarageSpotCommand.Execute(null);
        Type();
        var before = Stored();

        _vm.LoadGarageSpots(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        _vm.LoadGarageSpots(_a);
        AssertForm();
        Save();
        Save();

        AssertOnlyCreated(before);
        Assert.False(_vm.IsEditing);
    }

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
            other.Remove(other.GarageSpots.Single(s => s.Id == _id));
            other.SaveChanges();
        }
        var before = Stored();

        _vm.LoadGarageSpots(_a);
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

        _vm.SelectedGarageSpot = null;
        StartEditing();
        Type();
        Save();
        AssertOnlyEdited(before);

        var edited = Stored();
        _vm.NewGarageSpotCommand.Execute(null);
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

        _vm.DeleteGarageSpotCommand.Execute(_vm.GarageSpots.Single(s => s.Id == _sameId));
        _vm.ConfirmDeleteGarageSpotCommand.Execute(null);

        Assert.Equal(new[] { _id }, _vm.GarageSpots.Select(s => s.Id));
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

        _vm.LoadGarageSpots(_b);

        Assert.Equal(new[] { _otherId }, _vm.GarageSpots.Select(s => s.Id));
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
            if (newForm) _vm.NewGarageSpotCommand.Execute(null);
            else { _vm.SelectedGarageSpot = null; StartEditing(); }
            Type();
        }

        Open();
        Assert.False(notice());
        _vm.LoadGarageSpots(other);
        Assert.True(notice());
        Save();
        Assert.True(notice());
        _vm.LoadGarageSpots(_a);
        Assert.False(notice());
        _vm.LoadGarageSpots(other);
        Assert.True(notice());
        _vm.CancelEditCommand.Execute(null);
        Assert.False(notice());

        _vm.LoadGarageSpots(_a);
        Open();
        _vm.LoadGarageSpots(other);
        Assert.True(notice());
        _vm.LoadGarageSpots(_a);
        Save();
        Assert.False(_vm.IsEditing);
        Assert.False(notice());
        _vm.LoadGarageSpots(other);
        Assert.False(notice());
    }

    [Fact]
    public void ViewShowsTheNotice() => FormNotice.AssertView("GarageSpotsView.axaml", "GarageSpotList", 1);
}
