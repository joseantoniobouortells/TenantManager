using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// P-055, Contratos y prórrogas: el formulario abierto sobrevive a las recargas y pertenece a su vivienda.
public class ContractEditAcrossReloadTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset Date(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly ContractListViewModel _vm;
    private int _a, _b, _tenant, _tenant2, _room, _room2, _garage, _contract, _otherContract, _extension, _category;

    public ContractEditAcrossReloadTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        Seed();
        _db = new AppDbContext(_options);
        _vm = new ContractListViewModel(_db, () => Now);
        _vm.SelectedStatusFilter = ContractStatusFilter.All;
        _vm.LoadContracts(_a);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private void Seed()
    {
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
        var a = new Property { Name = "Vivienda Inventada Este" };
        var b = new Property { Name = "Vivienda Inventada Oeste" };
        var category = new ExpenseCategory { Name = "Suministro Inventado", IsChargeable = true };
        db.AddRange(a, b, category);
        db.SaveChanges();
        var tenant = new Tenant { PropertyId = a.Id, FullName = "Persona Ficticia Alfa" };
        var tenant2 = new Tenant { PropertyId = a.Id, FullName = "Persona Ficticia Beta" };
        var tenantB = new Tenant { PropertyId = b.Id, FullName = "Persona Ficticia Gamma" };
        var room = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio A" };
        var room2 = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio B" };
        var roomB = new Room { PropertyId = b.Id, Name = "Cuarto Ficticio C" };
        var garage = new GarageSpot { PropertyId = a.Id, Name = "Plaza Ficticia A" };
        var garageB = new GarageSpot { PropertyId = b.Id, Name = "Plaza Ficticia C" };
        db.AddRange(tenant, tenant2, tenantB, room, room2, roomB, garage, garageB);
        db.SaveChanges();

        RentalContract Contract(int property, int tenantId, int roomId) => new()
        {
            PropertyId = property, TenantId = tenantId, RoomId = roomId, StartDate = Date(2026, 1, 1),
            EndDate = Date(2026, 12, 31), MonthlyRent = 300.25m, DepositAmount = 600.50m, PaymentDay = 5,
            ExpensePaymentType = ExpensePaymentType.Variable, VariableExpensePercentage = 50m, Notes = "nota inicial"
        };
        var contract = Contract(a.Id, tenant.Id, room.Id);
        contract.ExpenseOverrides.Add(new ContractExpensePercentageOverride { CategoryId = category.Id, Percentage = 25m });
        var otherContract = Contract(b.Id, tenantB.Id, roomB.Id);
        db.AddRange(contract, otherContract);
        db.SaveChanges();
        var extension = new RentalContractExtension
        {
            PropertyId = a.Id, RentalContractId = contract.Id, StartDate = Date(2027, 1, 1), EndDate = Date(2027, 6, 30),
            MonthlyRent = 310.10m, ExpensePaymentType = ExpensePaymentType.Variable, VariableExpensePercentage = 50m,
            Notes = "prórroga inicial"
        };
        db.Add(extension);
        db.SaveChanges();

        (_a, _b, _tenant, _tenant2) = (a.Id, b.Id, tenant.Id, tenant2.Id);
        (_room, _room2, _garage) = (room.Id, room2.Id, garage.Id);
        (_contract, _otherContract, _extension, _category) = (contract.Id, otherContract.Id, extension.Id, category.Id);
    }

    // Avalonia pone a null la selección de una lista o desplegable cuando se vacía con Clear().
    private void Controls(bool clear)
    {
        if (!clear) return;
        OnReset(_vm.Contracts, () => _vm.SelectedItem = null);
        OnReset(_vm.AvailableTenants, () => _vm.EditSelectedTenant = null);
        OnReset(_vm.AvailableRooms, () => _vm.EditSelectedRoom = null);
        OnReset(_vm.AvailableGarageSpots, () => _vm.EditSelectedGarageSpot = null);
        OnReset(_vm.AvailableExpenseCategories, () => _vm.NewOverrideCategory = null);
        OnReset(_vm.Extensions, () => _vm.SelectedExtension = null);
    }

    private static void OnReset<T>(ObservableCollection<T> list, Action action) =>
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) action();
        };

    private void Reload(int property) => _vm.LoadContracts(property);

    private void Select() => _vm.SelectedItem = _vm.Contracts.Single(c => c.Contract.Id == _contract);

    private void Type()
    {
        _vm.EditSelectedTenant = _vm.AvailableTenants.Single(t => t.Id == _tenant2);
        _vm.EditSelectedRoom = _vm.AvailableRooms.Single(r => r.Id == _room2);
        _vm.EditStartDate = Date(2026, 2, 17);
        _vm.EditEndDate = Date(2026, 11, 30);
        _vm.EditMonthlyRent = 612.37m;
        _vm.EditDepositAmount = 0.01m;
        _vm.EditPaymentDay = 17;
        _vm.EditVariableExpensePercentage = 33.33m;
        _vm.EditNotes = "nota cambiada";
        _vm.EditFilePath = "inventado.pdf";
        _vm.EditFileContent = new byte[] { 9, 8, 7 };
    }

    private void Save() => _vm.SaveContractCommand.Execute(null);

    private void AssertForm()
    {
        Assert.True(_vm.IsEditing, "El formulario debe seguir abierto");
        Assert.Equal(612.37m, _vm.EditMonthlyRent);
        Assert.Equal(0.01m, _vm.EditDepositAmount);
        Assert.Equal(17, _vm.EditPaymentDay);
        Assert.Equal(33.33m, _vm.EditVariableExpensePercentage);
        Assert.Equal("nota cambiada", _vm.EditNotes);
        Assert.Equal("inventado.pdf", _vm.EditFilePath);
        Assert.Equal(new byte[] { 9, 8, 7 }, _vm.EditFileContent);
        Assert.Equal(Date(2026, 2, 17), _vm.EditStartDate);
        Assert.Equal(Date(2026, 11, 30), _vm.EditEndDate);
    }

    private List<string> Stored()
    {
        using var other = new AppDbContext(_options);
        var contracts = other.RentalContracts.Include(c => c.ExpenseOverrides).AsNoTracking().ToList()
            .OrderBy(c => c.Id)
            .Select(c => FormattableString.Invariant(
                $"C{c.Id}|{c.PropertyId}|{c.TenantId}|{c.RoomId}|{c.GarageSpotId}|{c.StartDate:yyyy-MM-dd}|{c.EndDate:yyyy-MM-dd}|{c.MonthlyRent:0.00}|{c.DepositAmount:0.00}|{c.PaymentDay}|{c.ExpensePaymentType}|{c.VariableExpensePercentage:0.00}|{c.Notes}|{c.FilePath}|{c.FileContent?.Length}|")
                + string.Join(",", c.ExpenseOverrides.Select(o => FormattableString.Invariant($"{o.CategoryId}:{o.Percentage:0.00}"))));
        var extensions = other.RentalContractExtensions.AsNoTracking().ToList().OrderBy(e => e.Id)
            .Select(e => FormattableString.Invariant(
                $"E{e.Id}|{e.PropertyId}|{e.RentalContractId}|{e.StartDate:yyyy-MM-dd}|{e.EndDate:yyyy-MM-dd}|{e.MonthlyRent:0.00}|{e.ExpensePaymentType}|{e.FixedExpenseAmount:0.00}|{e.Notes}"));
        return contracts.Concat(extensions).ToList();
    }

    private string TypedContract(int id, bool withOverride) => FormattableString.Invariant(
        $"C{id}|{_a}|{_tenant2}|{_room2}||2026-02-17|2026-11-30|612.37|0.01|17|Variable|33.33|nota cambiada|inventado.pdf|3|")
        + (withOverride ? FormattableString.Invariant($"{_category}:25.00") : "");

    private void AssertOnlyEdited(List<string> before)
    {
        var expected = before.Select(r => r.StartsWith($"C{_contract}|") ? TypedContract(_contract, true) : r).ToList();
        Assert.Equal(expected, Stored());
    }

    private void AssertOnlyCreatedContract(List<string> before)
    {
        var added = Stored().Except(before).ToList();
        Assert.Equal(before.Count + 1, Stored().Count);
        var row = Assert.Single(added);
        Assert.Equal(TypedContract(int.Parse(row[1..row.IndexOf('|')]), false), row);
    }

    // ---- Contrato ----

    // 1
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditReloadSameSave(bool clear)
    {
        Controls(clear);
        Select();
        Type();
        var before = Stored();

        Reload(_a);
        Reload(_a);
        AssertForm();
        Assert.Equal(_tenant2, _vm.EditSelectedTenant?.Id);
        Assert.Equal(_room2, _vm.EditSelectedRoom?.Id);
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    // 1: la plaza elegida en el desplegable de un contrato de garaje.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GarageChoiceSurvivesReload(bool clear)
    {
        Controls(clear);
        Select();
        _vm.IsGarageContract = true;
        _vm.EditSelectedGarageSpot = _vm.AvailableGarageSpots.Single(g => g.Id == _garage);

        Reload(_a);

        Assert.True(_vm.IsGarageContract);
        Assert.Equal(_garage, _vm.EditSelectedGarageSpot?.Id);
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
        Select();
        Type();
        var before = Stored();

        Reload(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        Reload(_a);
        AssertForm();
        Save();
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    // 2: con otra vivienda cargada tampoco se escriben a medias los porcentajes por categoría.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingElsewhereDoesNotDeleteExpenseOverrides(bool clear)
    {
        Controls(clear);
        Select();
        _vm.RemoveExpenseOverrideCommand.Execute(_vm.EditExpenseOverrides.Single());
        var before = Stored();

        Reload(_b);
        Save();

        Assert.Equal(before, Stored());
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
        _vm.NewContractCommand.Execute(null);
        Type();
        var before = Stored();

        Reload(noProperty ? 0 : _b);
        Save();
        Assert.Equal(before, Stored());
        AssertForm();

        Reload(_a);
        AssertForm();
        Save();
        Save();

        AssertOnlyCreatedContract(before);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewReloadSameSave(bool clear)
    {
        Controls(clear);
        _vm.NewContractCommand.Execute(null);
        Type();
        var before = Stored();

        Reload(_a);
        AssertForm();
        Save();

        AssertOnlyCreatedContract(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingDeletedContractCreatesNothing(bool clear)
    {
        Controls(clear);
        Select();
        Type();
        using (var other = new AppDbContext(_options))
        {
            other.Remove(other.RentalContracts.Single(c => c.Id == _contract));
            other.SaveChanges();
        }
        var before = Stored();

        Reload(_a);
        var error = Record.Exception(Save);

        Assert.Null(error);
        Assert.Equal(before, Stored());
    }

    // 4
    [Fact]
    public void WithoutFormSaveAndCancelWriteNothing()
    {
        var before = Stored();

        Save();
        _vm.CancelEditCommand.Execute(null);
        _vm.SaveExtensionCommand.Execute(null);
        _vm.CancelExtensionCommand.Execute(null);

        Assert.Equal(before, Stored());
        Assert.False(_vm.IsEditing);
        Assert.False(_vm.IsEditingExtension);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlainEditAndCancelWork(bool clear)
    {
        Controls(clear);
        var before = Stored();
        Select();
        Type();
        _vm.CancelEditCommand.Execute(null);
        Assert.Equal(before, Stored());

        Select();
        Type();
        Save();

        AssertOnlyEdited(before);
        Assert.False(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutFormChangePropertyAndDeleteWork(bool clear)
    {
        Controls(clear);
        var before = Stored();

        Reload(_b);
        Assert.Equal(new[] { _otherContract }, _vm.Contracts.Select(c => c.Contract.Id));
        Assert.False(_vm.IsEditing);
        Assert.Equal(before, Stored());

        _vm.DeleteContractCommand.Execute(_vm.Contracts.Single());
        _vm.ConfirmDeleteContractCommand.Execute(null);

        Assert.Empty(_vm.Contracts);
        Assert.Equal(before.Where(r => !r.StartsWith($"C{_otherContract}|")), Stored());
    }

    // ---- Prórrogas ----

    private void OpenExtension()
    {
        Select();
        _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == _extension);
        _vm.EditExtensionCommand.Execute(null);
    }

    private void TypeExtension()
    {
        _vm.ExtensionEditStartDate = Date(2027, 2, 1);
        _vm.ExtensionEditEndDate = null;
        _vm.ExtensionEditMonthlyRent = 456.78m;
        _vm.ExtensionEditExpensePaymentType = ExpensePaymentType.Fixed;
        _vm.ExtensionEditFixedExpenseAmount = 12.34m;
        _vm.ExtensionEditNotes = "prórroga cambiada";
    }

    private void SaveExtension() => _vm.SaveExtensionCommand.Execute(null);

    private void AssertExtensionForm()
    {
        Assert.True(_vm.IsEditingExtension, "El formulario de prórroga debe seguir abierto");
        Assert.Equal(Date(2027, 2, 1), _vm.ExtensionEditStartDate);
        Assert.Null(_vm.ExtensionEditEndDate);
        Assert.Equal(456.78m, _vm.ExtensionEditMonthlyRent);
        Assert.Equal(ExpensePaymentType.Fixed, _vm.ExtensionEditExpensePaymentType);
        Assert.Equal(12.34m, _vm.ExtensionEditFixedExpenseAmount);
        Assert.Equal("prórroga cambiada", _vm.ExtensionEditNotes);
    }

    private string TypedExtension(int id) => FormattableString.Invariant(
        $"E{id}|{_a}|{_contract}|2027-02-01||456.78|Fixed|12.34|prórroga cambiada");

    private void AssertOnlyEditedExtension(List<string> before) =>
        Assert.Equal(before.Select(r => r.StartsWith($"E{_extension}|") ? TypedExtension(_extension) : r), Stored());

    private void AssertOnlyCreatedExtension(List<string> before)
    {
        var after = Stored();
        Assert.Equal(before.Count + 1, after.Count);
        var row = Assert.Single(after.Except(before));
        Assert.Equal(TypedExtension(int.Parse(row[1..row.IndexOf('|')])), row);
    }

    // 1
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExtensionEditReloadSameSave(bool clear)
    {
        Controls(clear);
        OpenExtension();
        TypeExtension();
        var before = Stored();

        Reload(_a);
        Reload(_a);
        AssertExtensionForm();
        SaveExtension();

        AssertOnlyEditedExtension(before);
        Assert.False(_vm.IsEditingExtension);
    }

    // 2
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExtensionEditChangePropertySaveReturnSave(bool clear, bool noProperty)
    {
        Controls(clear);
        OpenExtension();
        TypeExtension();
        var before = Stored();

        Reload(noProperty ? 0 : _b);
        SaveExtension();
        Assert.Equal(before, Stored());
        AssertExtensionForm();

        Reload(_a);
        AssertExtensionForm();
        SaveExtension();

        AssertOnlyEditedExtension(before);
        Assert.False(_vm.IsEditingExtension);
    }

    // 3
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExtensionNewChangePropertySaveReturnSave(bool clear, bool noProperty)
    {
        Controls(clear);
        Select();
        _vm.NewExtensionCommand.Execute(null);
        TypeExtension();
        var before = Stored();

        Reload(noProperty ? 0 : _b);
        SaveExtension();
        Assert.Equal(before, Stored());
        AssertExtensionForm();

        Reload(_a);
        AssertExtensionForm();
        SaveExtension();

        AssertOnlyCreatedExtension(before);
        Assert.False(_vm.IsEditingExtension);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingDeletedExtensionCreatesNothing(bool clear)
    {
        Controls(clear);
        OpenExtension();
        TypeExtension();
        using (var other = new AppDbContext(_options))
        {
            other.Remove(other.RentalContractExtensions.Single(e => e.Id == _extension));
            other.SaveChanges();
        }
        var before = Stored();

        Reload(_a);
        // Con el formulario cerrado no hay botón Guardar que pulsar.
        var error = Record.Exception(() => { if (_vm.IsEditingExtension) SaveExtension(); });

        Assert.Null(error);
        Assert.Equal(before, Stored());
    }

    // 4
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlainExtensionEditCreateCancelAndDeleteWork(bool clear)
    {
        Controls(clear);
        var before = Stored();

        OpenExtension();
        TypeExtension();
        _vm.CancelExtensionCommand.Execute(null);
        Assert.False(_vm.IsEditingExtension);
        Assert.Equal(before, Stored());

        _vm.EditExtensionCommand.Execute(null);
        if (!_vm.IsEditingExtension) OpenExtension();
        TypeExtension();
        SaveExtension();
        AssertOnlyEditedExtension(before);

        var edited = Stored();
        _vm.SelectedItem = null;
        Select();
        _vm.NewExtensionCommand.Execute(null);
        TypeExtension();
        SaveExtension();
        AssertOnlyCreatedExtension(edited);

        _vm.SelectedItem = null;
        Select();
        _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == _extension);
        _vm.DeleteExtensionCommand.Execute(null);
        _vm.ConfirmDeleteExtensionCommand.Execute(null);
        Assert.DoesNotContain(Stored(), r => r.StartsWith($"E{_extension}|"));
    }

    // ---- Aviso de formulario de otra vivienda ----

    [Theory]
    [InlineData("edit", false)]
    [InlineData("new", false)]
    [InlineData("editExtension", false)]
    [InlineData("newExtension", false)]
    [InlineData("edit", true)]
    [InlineData("new", true)]
    [InlineData("editExtension", true)]
    [InlineData("newExtension", true)]
    public void NoticeFollowsTheLoadedProperty(string kind, bool noProperty)
    {
        Controls(true);
        var notice = FormNotice.Bound(_vm, () => _vm.IsFormFromAnotherProperty);
        var other = noProperty ? 0 : _b;
        var extension = kind.EndsWith("Extension");
        void Open()
        {
            _vm.SelectedItem = null;
            if (kind == "new") _vm.NewContractCommand.Execute(null);
            else if (kind == "editExtension") OpenExtension();
            else Select();
            if (kind == "newExtension") _vm.NewExtensionCommand.Execute(null);
            if (extension) TypeExtension(); else Type();
        }
        void SaveForm() { if (extension) SaveExtension(); else Save(); }
        // P-060: el contrato no se cancela con la prórroga abierta, así que antes se cancela ella.
        void CancelForm()
        {
            if (_vm.IsEditingExtension) _vm.CancelExtensionCommand.Execute(null);
            _vm.CancelEditCommand.Execute(null);
        }

        Open();
        Assert.False(notice());
        Reload(other);
        Assert.True(notice());
        SaveForm();
        Assert.True(notice());
        Reload(_a);
        Assert.False(notice());
        Reload(other);
        Assert.True(notice());
        CancelForm();
        Assert.False(notice());

        Reload(_a);
        Open();
        Reload(other);
        Assert.True(notice());
        Reload(_a);
        SaveForm();
        Assert.False(notice());
        Assert.False(extension ? _vm.IsEditingExtension : _vm.IsEditing);
        if (extension) CancelForm();
        Reload(other);
        Assert.False(notice());
    }

    [Fact]
    public void ViewShowsTheNoticeInBothForms()
    {
        FormNotice.AssertView("ContractsView.axaml", "ContractList", 2);
        var panel = FormNotice.View("ContractsView.axaml").Descendants().Single(e =>
            (string?)e.Attribute("IsVisible") == "{Binding ContractList.IsExtensionPanelVisible}");
        Assert.Single(panel.Descendants(), e =>
            (string?)e.Attribute("Text") == "{DynamicResource FormFromAnotherPropertyNotice}");
    }

    // ---- Desplegables ----

    private void Deactivate(bool garage, int id)
    {
        using var other = new AppDbContext(_options);
        if (garage) other.GarageSpots.Single(g => g.Id == id).IsActive = false;
        else other.Rooms.Single(r => r.Id == id).IsActive = false;
        other.SaveChanges();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ChosenUnitDeactivatedWithTheFormOpenIsKept(bool clear, bool garage, bool newForm)
    {
        Controls(clear);
        if (newForm) _vm.NewContractCommand.Execute(null);
        else Select();
        Type();
        _vm.IsGarageContract = garage;
        if (garage) _vm.EditSelectedGarageSpot = _vm.AvailableGarageSpots.Single(g => g.Id == _garage);
        var unit = garage ? _garage : _room2;
        var before = Stored();

        Deactivate(garage, unit);
        Reload(_a);
        Reload(_b);
        Reload(_a);
        Assert.Equal(unit, garage ? _vm.EditSelectedGarageSpot?.Id : _vm.EditSelectedRoom?.Id);
        Save();

        Assert.False(_vm.IsEditing);
        var row = Assert.Single(Stored().Except(before));
        var fields = row.Split('|');
        Assert.Equal(garage ? "" : unit.ToString(), fields[3]);
        Assert.Equal(garage ? unit.ToString() : "", fields[4]);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ChoicesComeOnlyFromTheFormProperty(bool clear, bool newForm, bool noProperty)
    {
        Controls(clear);
        if (newForm) _vm.NewContractCommand.Execute(null);
        else Select();
        var tenants = _vm.AvailableTenants.Select(t => t.Id).ToList();
        var rooms = _vm.AvailableRooms.Select(r => r.Id).ToList();
        var garages = _vm.AvailableGarageSpots.Select(g => g.Id).ToList();
        Assert.Equal(new[] { _tenant, _tenant2 }, tenants);
        Assert.Equal(new[] { _room, _room2 }, rooms);
        Assert.Equal(new[] { _garage }, garages);

        Reload(noProperty ? 0 : _b);

        Assert.Equal(tenants, _vm.AvailableTenants.Select(t => t.Id));
        Assert.Equal(rooms, _vm.AvailableRooms.Select(r => r.Id));
        Assert.Equal(garages, _vm.AvailableGarageSpots.Select(g => g.Id));
    }

    // ---- Panel de prórrogas ----

    private int AddContractInA()
    {
        int id;
        using (var other = new AppDbContext(_options))
        {
            var contract = new RentalContract
            {
                PropertyId = _a, TenantId = _tenant2, RoomId = _room2, StartDate = Date(2026, 3, 1),
                EndDate = Date(2026, 10, 31), MonthlyRent = 199.99m, PaymentDay = 3
            };
            other.Add(contract);
            other.SaveChanges();
            id = contract.Id;
        }
        Reload(_a);
        return id;
    }

    private int AddExtension()
    {
        using var other = new AppDbContext(_options);
        var extension = new RentalContractExtension
        {
            PropertyId = _a, RentalContractId = _contract, StartDate = Date(2027, 7, 1), EndDate = Date(2027, 9, 30),
            MonthlyRent = 320.05m
        };
        other.Add(extension);
        other.SaveChanges();
        return extension.Id;
    }

    private void DeleteContractRow(int id)
    {
        _vm.DeleteContractCommand.Execute(_vm.Contracts.Single(c => c.Contract.Id == id));
        _vm.ConfirmDeleteContractCommand.Execute(null);
    }

    private void DeleteExtensionRow(int id)
    {
        _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == id);
        _vm.DeleteExtensionCommand.Execute(null);
        _vm.ConfirmDeleteExtensionCommand.Execute(null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExtensionFormSurvivesSearchFilterAndSort(bool clear, bool newExtension)
    {
        Controls(clear);
        if (newExtension)
        {
            Select();
            _vm.NewExtensionCommand.Execute(null);
        }
        else OpenExtension();
        TypeExtension();
        var before = Stored();

        _vm.SearchQuery = "texto que no aparece";
        AssertExtensionForm();
        Assert.True(_vm.IsExtensionPanelVisible);
        _vm.SearchQuery = string.Empty;
        _vm.SelectedStatusFilter = ContractStatusFilter.Expired;
        Assert.True(_vm.IsExtensionPanelVisible);
        _vm.SelectedStatusFilter = ContractStatusFilter.All;
        _vm.SortCommand.Execute("MonthlyRent");
        _vm.SortCommand.Execute("MonthlyRent");
        AssertExtensionForm();
        Assert.True(_vm.IsExtensionPanelVisible);
        SaveExtension();

        if (newExtension) AssertOnlyCreatedExtension(before);
        else AssertOnlyEditedExtension(before);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExtensionFormSurvivesDeletingAnother(bool clear, bool anotherContract)
    {
        Controls(clear);
        var another = anotherContract ? AddContractInA() : AddExtension();
        OpenExtension();
        TypeExtension();

        if (anotherContract) DeleteContractRow(another);
        else DeleteExtensionRow(another);
        var before = Stored();
        AssertExtensionForm();
        Assert.True(_vm.IsExtensionPanelVisible);
        SaveExtension();

        AssertOnlyEditedExtension(before);
    }

    [Fact]
    public void ExtensionPanelVisibility()
    {
        Controls(true);
        var shown = _vm.IsExtensionPanelVisible;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_vm.IsExtensionPanelVisible)) shown = _vm.IsExtensionPanelVisible;
        };
        void Expect(bool visible)
        {
            Assert.Equal(visible, _vm.IsExtensionPanelVisible);
            Assert.Equal(visible, shown);
        }

        Expect(false);
        Select();
        Expect(true);
        _vm.SearchQuery = "texto que no aparece";
        Expect(false);
        _vm.SearchQuery = string.Empty;
        OpenExtension();
        TypeExtension();
        Reload(_b);
        Expect(true);
        _vm.CancelExtensionCommand.Execute(null);
        Expect(false);
        Reload(_a);
        Expect(true);
        _vm.CancelEditCommand.Execute(null);
        Expect(false);
    }

    // ---- Contrato borrado, guardado sin cambios y estado tras guardar ----

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SavingDeletedContractWritesNoPercentages(bool clear, bool fromItsRow)
    {
        Controls(clear);
        Select();
        Type();
        _vm.RemoveExpenseOverrideCommand.Execute(_vm.EditExpenseOverrides.Single());
        _vm.NewOverrideCategory = _vm.AvailableExpenseCategories.Single();
        _vm.NewOverridePercentage = 12.5m;
        _vm.AddExpenseOverrideCommand.Execute(null);
        if (fromItsRow) DeleteContractRow(_contract);
        else
        {
            using var other = new AppDbContext(_options);
            other.Remove(other.RentalContracts.Single(c => c.Id == _contract));
            other.SaveChanges();
        }
        var before = Stored();

        Reload(_a);
        var error = Record.Exception(Save);

        Assert.Null(error);
        Assert.Equal(before, Stored());
        using var check = new AppDbContext(_options);
        Assert.Empty(check.ContractExpensePercentageOverrides);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void SaveWithoutChangesKeepsEverything(bool clear, bool reload, bool garage)
    {
        Controls(clear);
        var id = _contract;
        if (garage)
        {
            using var other = new AppDbContext(_options);
            var contract = other.RentalContracts.Single(c => c.Id == _contract);
            (contract.RoomId, contract.GarageSpotId, contract.VariableExpensePercentage) = (null, _garage, 0m);
            other.RemoveRange(other.ContractExpensePercentageOverrides);
            other.SaveChanges();
        }
        Reload(_a);
        var before = Stored();

        _vm.SelectedItem = _vm.Contracts.Single(c => c.Contract.Id == id);
        if (reload)
        {
            Reload(_b);
            Reload(_a);
        }
        Save();

        Assert.False(_vm.IsEditing);
        Assert.Equal(before, Stored());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AfterSavingNothingStaysSelected(bool clear, bool newForm)
    {
        Controls(clear);
        if (newForm) _vm.NewContractCommand.Execute(null);
        else Select();
        Type();

        Save();

        Assert.Null(_vm.SelectedItem);
        Assert.False(_vm.HasSelectedContract);
        Assert.False(_vm.IsExtensionPanelVisible);
        Assert.False(_vm.IsEditing);
        Assert.False(_vm.IsEditingExtension);
        Assert.Empty(_vm.Extensions);
    }
}
