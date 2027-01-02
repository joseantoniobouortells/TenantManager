using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// Cambia AppDbContext.DefaultConnectionString, que es estática: no puede correr en paralelo.
[CollectionDefinition("PropertyDefaultConnection", DisableParallelization = true)]
public class PropertyDefaultConnectionCollection
{
}

// P-055, Viviendas. MainViewModel.RefreshAll no recarga PropertyList; solo lo hacen sus propios botones.
[Collection("PropertyDefaultConnection")]
public class PropertyEditAcrossReloadTests : IDisposable
{
    private readonly string? _previousConnectionString;
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly PropertyListViewModel _vm;
    private readonly int _id, _otherId;
    private int _notifications;

    public PropertyEditAcrossReloadTests()
    {
        // El ViewModel crea su propio contexto y consulta en el constructor: base en memoria compartida.
        var connectionString = $"Data Source=p055-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _previousConnectionString = AppDbContext.DefaultConnectionString;
        AppDbContext.DefaultConnectionString = connectionString;
        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using (var seed = new AppDbContext(_options))
        {
            seed.Database.EnsureCreated();
            var a = new Property
            {
                Name = "Vivienda Inventada Este", Address = "Calle Ficticia 1", City = "Villa Inventada",
                PostalCode = "00000", Notes = "nota inicial"
            };
            var b = new Property { Name = "Vivienda Inventada Oeste" };
            seed.AddRange(a, b);
            seed.SaveChanges();
            (_id, _otherId) = (a.Id, b.Id);
        }

        _vm = new PropertyListViewModel(() => _notifications++);
    }

    public void Dispose()
    {
        AppDbContext.DefaultConnectionString = _previousConnectionString;
        _connection.Dispose();
    }

    private void Controls(bool clear)
    {
        if (!clear) return;
        _vm.Properties.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedProperty = null;
        };
    }

    private void StartEditing() => _vm.SelectedProperty = _vm.Properties.Single(p => p.Id == _id);

    private void Type()
    {
        _vm.EditName = "Vivienda Cambiada";
        _vm.EditAddress = "Calle Imaginaria 2";
        _vm.EditCity = null;
        _vm.EditPostalCode = "11111";
        _vm.EditNotes = "nota cambiada";
    }

    private void Save() => _vm.SavePropertyCommand.Execute(null);

    private List<string> Stored()
    {
        using var other = new AppDbContext(_options);
        return other.Properties.AsNoTracking().OrderBy(p => p.Id).ToList()
            .Select(p => Row(p.Id, p.Name, p.Address, p.City, p.PostalCode, p.Notes, p.IsActive)).ToList();
    }

    private static string Row(int id, string name, string? address, string? city, string? code, string? notes, bool active) =>
        $"{id}|{name}|{address}|{city}|{code}|{notes}|{active}";

    private static string Typed(int id) =>
        Row(id, "Vivienda Cambiada", "Calle Imaginaria 2", null, "11111", "nota cambiada", true);

    private void AssertForm()
    {
        Assert.True(_vm.IsEditing, "El formulario debe seguir abierto");
        Assert.Equal("Vivienda Cambiada", _vm.EditName);
        Assert.Equal("Calle Imaginaria 2", _vm.EditAddress);
        Assert.True(string.IsNullOrEmpty(_vm.EditCity));
        Assert.Equal("11111", _vm.EditPostalCode);
        Assert.Equal("nota cambiada", _vm.EditNotes);
    }

    private void AssertOnlyEdited(List<string> before)
    {
        var expected = before.Select(r => r.StartsWith($"{_id}|") ? Typed(_id) : r).ToList();
        Assert.Equal(expected, Stored());
    }

    // Lo que ocurre hoy en la aplicación al cambiar de pestaña o de vivienda: PropertyList no se recarga.
    [Fact]
    public void EditWithoutReloadIsSaved()
    {
        StartEditing();
        Type();
        var before = Stored();

        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
        Assert.Equal(1, _notifications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewReloadSaveCreatesOnce(bool clear)
    {
        Controls(clear);
        _vm.NewPropertyCommand.Execute(null);
        Type();
        var before = Stored();

        _vm.LoadPropertiesCommand.Execute(null);
        AssertForm();
        Save();
        Save();

        var after = Stored();
        Assert.Equal(before.Count + 1, after.Count);
        Assert.Equal(Typed(int.Parse(after[^1].Split('|')[0])), after[^1]);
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
            other.Remove(other.Properties.Single(p => p.Id == _id));
            other.SaveChanges();
        }
        var before = Stored();

        _vm.LoadPropertiesCommand.Execute(null);
        var error = Record.Exception(Save);

        Assert.Null(error);
        Assert.Equal(before, Stored());
    }

    // 4: sin formulario abierto
    [Fact]
    public void WithoutFormSaveAndCancelWriteNothing()
    {
        var before = Stored();

        Save();
        _vm.CancelEditCommand.Execute(null);

        Assert.Equal(before, Stored());
        Assert.False(_vm.IsEditing);
    }

    [Fact]
    public void WithoutFormDeleteWorks()
    {
        _vm.DeletePropertyCommand.Execute(_vm.Properties.Single(p => p.Id == _otherId));
        _vm.ConfirmDeletePropertyCommand.Execute(null);

        Assert.Equal(new[] { _id }, _vm.Properties.Select(p => p.Id));
        Assert.Single(Stored());
        Assert.False(_vm.IsEditing);
    }

    // P-060, regla 4: activar, desactivar o borrar otra vivienda con el formulario abierto.
    private void ActOnOther(string action)
    {
        var other = _vm.Properties.Single(p => p.Id == _otherId);
        if (action == "delete")
        {
            _vm.DeletePropertyCommand.Execute(other);
            _vm.ConfirmDeletePropertyCommand.Execute(null);
            return;
        }

        _vm.TogglePropertyActiveCommand.Execute(other);
        if (action == "reactivate")
            _vm.TogglePropertyActiveCommand.Execute(_vm.Properties.Single(p => p.Id == _otherId));
    }

    [Theory]
    [InlineData("deactivate", false)]
    [InlineData("deactivate", true)]
    [InlineData("reactivate", false)]
    [InlineData("reactivate", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public void ActingOnAnotherPropertyKeepsTheEditForm(string action, bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();

        ActOnOther(action);

        AssertForm();
        var before = Stored();
        Save();
        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
        if (clear) Assert.Null(_vm.SelectedProperty);
    }

    [Theory]
    [InlineData("deactivate", false)]
    [InlineData("deactivate", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public void ActingOnAnotherPropertyKeepsTheNewForm(string action, bool clear)
    {
        Controls(clear);
        _vm.NewPropertyCommand.Execute(null);
        Type();

        ActOnOther(action);

        AssertForm();
        var before = Stored();
        Save();
        var after = Stored();
        Assert.Equal(before.Count + 1, after.Count);
        Assert.Equal(before, after.Take(before.Count));
        Assert.Equal(Typed(int.Parse(after[^1].Split('|')[0])), after[^1]);
        Assert.False(_vm.IsEditing);
        if (clear) Assert.Null(_vm.SelectedProperty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingTheEditedPropertyClosesTheForm(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();

        _vm.DeletePropertyCommand.Execute(_vm.Properties.Single(p => p.Id == _id));
        _vm.ConfirmDeletePropertyCommand.Execute(null);
        Save();

        Assert.False(_vm.IsEditing);
        Assert.Null(_vm.SelectedProperty);
        Assert.StartsWith($"{_otherId}|", Assert.Single(Stored()));
    }

    [Fact]
    public void CancelWritesNothing()
    {
        var before = Stored();
        StartEditing();
        Type();

        _vm.CancelEditCommand.Execute(null);

        Assert.Equal(before, Stored());
        Assert.False(_vm.IsEditing);
    }
}
