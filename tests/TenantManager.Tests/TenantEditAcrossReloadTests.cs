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

// P-055, Inquilinos: el formulario abierto sobrevive a las recargas y pertenece a su vivienda.
public class TenantEditAcrossReloadTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly TenantListViewModel _vm;
    private readonly int _a, _b, _id, _sameId, _otherId;

    public TenantEditAcrossReloadTests()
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
            var tenant = new Tenant
            {
                PropertyId = a.Id, FullName = "Persona Ficticia Alfa", Phone = "000111", Email = "alfa@ejemplo.invalid",
                Notes = "nota inicial"
            };
            var same = new Tenant { PropertyId = a.Id, FullName = "Persona Ficticia Beta" };
            var other = new Tenant { PropertyId = b.Id, FullName = "Persona Ficticia Gamma" };
            seed.AddRange(tenant, same, other);
            seed.SaveChanges();
            (_a, _b, _id, _sameId, _otherId) = (a.Id, b.Id, tenant.Id, same.Id, other.Id);
        }

        _db = new AppDbContext(_options);
        _vm = new TenantListViewModel();
        // El ViewModel no admite inyectar el contexto: se sustituye por el de SQLite en memoria.
        typeof(TenantListViewModel).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_vm, _db);
        _vm.LoadTenants(_a);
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
        _vm.Tenants.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedTenant = null;
        };
    }

    private void StartEditing() => _vm.SelectedTenant = _vm.Tenants.Single(t => t.Id == _id);

    // El correo se deja vacío para cubrir el borrado de un valor.
    private void Type()
    {
        _vm.EditFullName = "Persona Inventada Cambiada";
        _vm.EditPhone = "999888";
        _vm.EditEmail = null;
        _vm.EditNotes = "nota cambiada";
    }

    private void Save() => _vm.SaveTenantCommand.Execute(null);

    private List<string> Stored()
    {
        using var other = new AppDbContext(_options);
        return other.Tenants.AsNoTracking().OrderBy(t => t.Id).ToList()
            .Select(t => Row(t.Id, t.PropertyId, t.FullName, t.Phone, t.Email, t.Notes)).ToList();
    }

    private static string Row(int id, int property, string name, string? phone, string? email, string? notes) =>
        $"{id}|{property}|{name}|{phone}|{email}|{notes}";

    private string Typed(int id) => Row(id, _a, "Persona Inventada Cambiada", "999888", null, "nota cambiada");

    private void AssertForm()
    {
        Assert.True(_vm.IsEditing, "El formulario debe seguir abierto");
        Assert.Equal("Persona Inventada Cambiada", _vm.EditFullName);
        Assert.Equal("999888", _vm.EditPhone);
        Assert.True(string.IsNullOrEmpty(_vm.EditEmail));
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

        _vm.LoadTenants(_a);
        _vm.LoadTenants(_a);
        AssertForm();
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    // 1, buscar u ordenar vacía la lista sin recargar la base.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditSearchAndSortSave(bool clear)
    {
        Controls(clear);
        StartEditing();
        Type();
        var before = Stored();

        _vm.SearchQuery = "texto que no aparece";
        _vm.SortCommand.Execute("Phone");
        AssertForm();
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

        _vm.DeleteTenantCommand.Execute(_vm.Tenants.Single(t => t.Id == _sameId));
        _vm.ConfirmDeleteTenantCommand.Execute(null);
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

        _vm.LoadTenants(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        _vm.LoadTenants(_a);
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
        _vm.NewTenantCommand.Execute(null);
        Type();
        var before = Stored();

        _vm.LoadTenants(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        _vm.LoadTenants(_a);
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
            other.Remove(other.Tenants.Single(t => t.Id == _id));
            other.SaveChanges();
        }
        var before = Stored();

        _vm.LoadTenants(_a);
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

        _vm.SelectedTenant = null;
        StartEditing();
        Type();
        Save();
        AssertOnlyEdited(before);

        var edited = Stored();
        _vm.NewTenantCommand.Execute(null);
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

        _vm.DeleteTenantCommand.Execute(_vm.Tenants.Single(t => t.Id == _sameId));
        _vm.ConfirmDeleteTenantCommand.Execute(null);

        Assert.Equal(new[] { _id }, _vm.Tenants.Select(t => t.Id));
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

        _vm.LoadTenants(_b);

        Assert.Equal(new[] { _otherId }, _vm.Tenants.Select(t => t.Id));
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
            if (newForm) _vm.NewTenantCommand.Execute(null);
            else { _vm.SelectedTenant = null; StartEditing(); }
            Type();
        }

        Open();
        Assert.False(notice());
        _vm.LoadTenants(other);
        Assert.True(notice());
        Save();
        Assert.True(notice());
        _vm.LoadTenants(_a);
        Assert.False(notice());
        _vm.LoadTenants(other);
        Assert.True(notice());
        _vm.CancelEditCommand.Execute(null);
        Assert.False(notice());

        _vm.LoadTenants(_a);
        Open();
        _vm.LoadTenants(other);
        Assert.True(notice());
        _vm.LoadTenants(_a);
        Save();
        Assert.False(_vm.IsEditing);
        Assert.False(notice());
        _vm.LoadTenants(other);
        Assert.False(notice());
    }

    [Fact]
    public void ViewShowsTheNotice() => FormNotice.AssertView("TenantsView.axaml", "TenantList", 1);
}
