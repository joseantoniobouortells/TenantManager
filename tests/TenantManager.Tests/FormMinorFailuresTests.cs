using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

// P-060: fallos menores de los formularios de contratos y de la notificación de alquiler pendiente.
public class FormMinorFailuresTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset Date(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly ContractListViewModel _vm;
    private int _a, _b, _tenant, _room, _room2, _garage, _garage2, _contract, _other, _extension;

    public FormMinorFailuresTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        Seed();
        _db = new AppDbContext(_options);
        _vm = new ContractListViewModel(_db, () => Now) { SelectedStatusFilter = ContractStatusFilter.All };
        // Como Avalonia: vaciar una lista pone a null su selección.
        _vm.Contracts.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedItem = null; };
        _vm.AvailableRooms.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) _vm.EditSelectedRoom = null; };
        _vm.AvailableGarageSpots.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) _vm.EditSelectedGarageSpot = null; };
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
        var a = new Property { Name = "Vivienda Inventada Norte" };
        var b = new Property { Name = "Vivienda Inventada Sur" };
        db.AddRange(a, b);
        db.SaveChanges();
        var tenant = new Tenant { PropertyId = a.Id, FullName = "Persona Ficticia Delta" };
        var room = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio A" };
        var room2 = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio B" };
        var garage = new GarageSpot { PropertyId = a.Id, Name = "Plaza Ficticia A" };
        var garage2 = new GarageSpot { PropertyId = a.Id, Name = "Plaza Ficticia B" };
        db.AddRange(tenant, room, room2, garage, garage2);
        db.SaveChanges();

        RentalContract Contract(int roomId) => new()
        {
            PropertyId = a.Id, TenantId = tenant.Id, RoomId = roomId, StartDate = Date(2026, 1, 1),
            EndDate = Date(2026, 12, 31), MonthlyRent = 300.25m, DepositAmount = 600.50m, PaymentDay = 17
        };
        var contract = Contract(room.Id);
        var other = Contract(room2.Id);
        db.AddRange(contract, other);
        db.SaveChanges();
        var extension = new RentalContractExtension
        {
            PropertyId = a.Id, RentalContractId = contract.Id, StartDate = Date(2027, 1, 1), EndDate = Date(2027, 6, 30),
            MonthlyRent = 310.10m
        };
        db.Add(extension);
        db.SaveChanges();

        (_a, _b, _tenant) = (a.Id, b.Id, tenant.Id);
        (_room, _room2, _garage, _garage2) = (room.Id, room2.Id, garage.Id, garage2.Id);
        (_contract, _other, _extension) = (contract.Id, other.Id, extension.Id);
    }

    private ContractDisplayItem Row(int id) => _vm.Contracts.Single(c => c.Contract.Id == id);
    private void Select(int id) => _vm.SelectedItem = Row(id);

    private T Stored<T>(Func<AppDbContext, T> read)
    {
        using var db = new AppDbContext(_options);
        return read(db);
    }

    private int[] ContractIds() => Stored(db => db.RentalContracts.Select(c => c.Id).OrderBy(i => i).ToArray());
    private RentalContract StoredContract(int id) => Stored(db => db.RentalContracts.AsNoTracking().Single(c => c.Id == id));

    private void PressFormDelete() => _vm.DeleteContractCommand.Execute(null);
    private void Confirm() => _vm.ConfirmDeleteContractCommand.Execute(null);
    private void Save() => _vm.SaveContractCommand.Execute(null);
    private void Cancel() => _vm.CancelEditCommand.Execute(null);

    // ---- Regla 1: «Borrar» del formulario ----

    [Fact]
    public void FormDeleteAsksAndDeletesTheOpenContract()
    {
        Select(_contract);

        PressFormDelete();

        Assert.True(_vm.IsConfirmingDeleteContract);
        Assert.Equal(new[] { _contract, _other }, ContractIds());
        Confirm();
        Assert.Equal(new[] { _other }, ContractIds());
        Assert.False(_vm.IsEditing);
        Assert.False(_vm.IsConfirmingDeleteContract);
        Assert.Null(_vm.SelectedItem);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormDeleteDoesNothingWithANewContract(bool afterEditing)
    {
        if (afterEditing) Select(_contract);
        _vm.NewContractCommand.Execute(null);

        PressFormDelete();
        Assert.False(_vm.IsConfirmingDeleteContract);
        Confirm();

        Assert.Equal(new[] { _contract, _other }, ContractIds());
        Assert.True(_vm.IsEditing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormDeleteDoesNothingWithAnotherPropertyLoaded(bool noProperty)
    {
        Select(_contract);
        _vm.LoadContracts(noProperty ? 0 : _b);

        PressFormDelete();
        Assert.False(_vm.IsConfirmingDeleteContract);
        Confirm();

        Assert.Equal(new[] { _contract, _other }, ContractIds());
        Assert.True(_vm.IsEditing);
    }

    [Fact]
    public void CancelingTheConfirmationKeepsWhatWasWritten()
    {
        Select(_contract);
        _vm.EditMonthlyRent = 412.07m;
        _vm.EditNotes = "nota escrita";
        PressFormDelete();

        _vm.CancelDeleteContractCommand.Execute(null);

        Assert.False(_vm.IsConfirmingDeleteContract);
        Assert.True(_vm.IsEditing);
        Assert.Equal(412.07m, _vm.EditMonthlyRent);
        Assert.Equal("nota escrita", _vm.EditNotes);
        Assert.Equal(new[] { _contract, _other }, ContractIds());
    }

    [Fact]
    public void FormDeleteWithAnOpenExtensionClosesBothForms()
    {
        Select(_contract);
        _vm.NewExtensionCommand.Execute(null);
        Save(); // Con el aviso a la vista.
        PressFormDelete();

        Confirm();

        Assert.Equal(new[] { _other }, ContractIds());
        Assert.False(_vm.IsEditing);
        Assert.False(_vm.IsEditingExtension);
        Assert.False(_vm.HasOpenExtensionNotice);
        Assert.False(_vm.IsExtensionPanelVisible);
    }

    [Fact]
    public void FailedFormDeleteKeepsTheFormOpen()
    {
        _db.Database.ExecuteSqlRaw(
            "CREATE TRIGGER no_delete BEFORE DELETE ON RentalContracts BEGIN SELECT RAISE(ABORT, 'inventado'); END");
        Select(_contract);
        _vm.EditMonthlyRent = 412.07m;
        PressFormDelete();

        Confirm();

        Assert.True(_vm.HasDeleteError);
        Assert.True(_vm.IsConfirmingDeleteContract);
        Assert.True(_vm.IsEditing);
        Assert.Equal(412.07m, _vm.EditMonthlyRent);
        Assert.Equal(new[] { _contract, _other }, ContractIds());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingAnotherRowKeepsTheOpenForm(bool newForm)
    {
        if (newForm) _vm.NewContractCommand.Execute(null);
        else Select(_contract);
        _vm.EditMonthlyRent = 412.07m;
        _vm.EditNotes = "nota escrita";

        _vm.DeleteContractCommand.Execute(Row(_other));
        Confirm();

        Assert.Equal(new[] { _contract }, ContractIds());
        Assert.True(_vm.IsEditing);
        Assert.Equal(412.07m, _vm.EditMonthlyRent);
        Assert.Equal("nota escrita", _vm.EditNotes);
    }

    [Fact]
    public void TheFormDeleteButtonSendsNoParameter()
    {
        var buttons = AppFile("Views", "ContractsView.axaml").Descendants().Where(e =>
            (string?)e.Attribute("Command") == "{Binding ContractList.DeleteContractCommand}").ToList();

        Assert.Null(Assert.Single(buttons).Attribute("CommandParameter"));
    }

    // ---- Regla 2: habitación o plaza ya inactiva ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InactiveUnitOfTheContractIsKeptAndNotOfferedToANewOne(bool garage)
    {
        var unit = garage ? _garage : _room;
        Stored(db =>
        {
            if (garage)
            {
                var contract = db.RentalContracts.Single(c => c.Id == _contract);
                (contract.RoomId, contract.GarageSpotId) = (null, _garage);
                db.GarageSpots.Single(g => g.Id == _garage).IsActive = false;
            }
            else db.Rooms.Single(r => r.Id == _room).IsActive = false;
            return db.SaveChanges();
        });
        _vm.LoadContracts(_a);
        int? Chosen() => garage ? _vm.EditSelectedGarageSpot?.Id : _vm.EditSelectedRoom?.Id;
        int? Saved() => garage ? StoredContract(_contract).GarageSpotId : StoredContract(_contract).RoomId;

        Select(_contract);
        Assert.Equal(unit, Chosen());
        _vm.EditMonthlyRent = 333.33m;
        Save();

        Assert.False(_vm.IsEditing);
        Assert.Equal(333.33m, StoredContract(_contract).MonthlyRent);
        Assert.Equal(unit, Saved());

        _vm.LoadContracts(_b);
        _vm.LoadContracts(_a);
        Select(_contract);
        Assert.Equal(unit, Chosen());
        Assert.Equal(unit, Saved());

        _vm.NewContractCommand.Execute(null);
        void NotOffered()
        {
            if (garage) Assert.Equal(new[] { _garage2 }, _vm.AvailableGarageSpots.Select(g => g.Id));
            else Assert.Equal(new[] { _room2 }, _vm.AvailableRooms.Select(r => r.Id));
        }
        NotOffered();
        _vm.LoadContracts(_a);
        NotOffered();
    }

    // ---- Regla 3: día de pago ----

    [Theory]
    [InlineData("open")]
    [InlineData("cancel")]
    [InlineData("save")]
    public void NewContractStartsOnPaymentDayOne(string afterOpening)
    {
        Select(_contract);
        Assert.Equal(17, _vm.EditPaymentDay);
        if (afterOpening == "cancel") Cancel();
        if (afterOpening == "save") Save();

        _vm.NewContractCommand.Execute(null);

        Assert.Equal(1, _vm.EditPaymentDay);
        _vm.EditEndDate = Date(2026, 12, 31);
        Save();
        var created = ContractIds().Except(new[] { _contract, _other }).Single();
        Assert.Equal(1, StoredContract(created).PaymentDay);
    }

    // ---- Regla 5: prórroga abierta ----

    private void OpenExtension(bool newExtension)
    {
        Select(_contract);
        if (!newExtension)
        {
            _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == _extension);
            _vm.EditExtensionCommand.Execute(null);
        }
        else _vm.NewExtensionCommand.Execute(null);
        _vm.EditMonthlyRent = 412.07m;
        _vm.EditNotes = "nota escrita";
        _vm.ExtensionEditMonthlyRent = 456.78m;
        _vm.ExtensionEditNotes = "prórroga escrita";
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SavingOrCancelingWithAnOpenExtensionKeepsBothForms(bool newExtension, bool save)
    {
        OpenExtension(newExtension);
        var notified = false;
        _vm.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(_vm.HasOpenExtensionNotice);

        if (save) Save(); else Cancel();

        Assert.True(_vm.HasOpenExtensionNotice);
        Assert.True(notified);
        Assert.True(_vm.IsEditing);
        Assert.True(_vm.IsEditingExtension);
        Assert.Equal(412.07m, _vm.EditMonthlyRent);
        Assert.Equal("nota escrita", _vm.EditNotes);
        Assert.Equal(456.78m, _vm.ExtensionEditMonthlyRent);
        Assert.Equal("prórroga escrita", _vm.ExtensionEditNotes);
        Assert.Equal(300.25m, StoredContract(_contract).MonthlyRent);
        Assert.Null(StoredContract(_contract).Notes);
        Assert.Equal(310.10m, Stored(db => db.RentalContractExtensions.AsNoTracking().Single().MonthlyRent));
    }

    [Theory]
    [InlineData("save", false)]
    [InlineData("save", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    [InlineData("delete", false)]
    public void FinishingTheExtensionRemovesTheNoticeAndUnblocksTheContract(string how, bool newExtension)
    {
        foreach (var save in new[] { true, false })
        {
            OpenExtension(newExtension && save);
            Save();
            Assert.True(_vm.HasOpenExtensionNotice);

            if (how == "save") _vm.SaveExtensionCommand.Execute(null);
            else if (how == "cancel") _vm.CancelExtensionCommand.Execute(null);
            else if (_vm.Extensions.Any(e => e.Id == _extension))
            {
                _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == _extension);
                _vm.DeleteExtensionCommand.Execute(null);
                _vm.ConfirmDeleteExtensionCommand.Execute(null);
            }

            Assert.False(_vm.IsEditingExtension);
            Assert.False(_vm.HasOpenExtensionNotice);
            Assert.True(_vm.IsEditing);
            if (save) Save(); else Cancel();
            Assert.False(_vm.IsEditing);
            Assert.False(_vm.HasOpenExtensionNotice);
            if (how == "delete") break; // Solo hay una prórroga que borrar.
        }

        Assert.Equal(412.07m, StoredContract(_contract).MonthlyRent);
    }

    [Fact]
    public void CancelingTheContractAfterDeletingTheExtensionWorks()
    {
        OpenExtension(false);
        Cancel();
        _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == _extension);
        _vm.DeleteExtensionCommand.Execute(null);
        _vm.ConfirmDeleteExtensionCommand.Execute(null);
        Assert.False(_vm.HasOpenExtensionNotice);

        Cancel();

        Assert.False(_vm.IsEditing);
        Assert.Equal(300.25m, StoredContract(_contract).MonthlyRent);
    }

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public void OpenExtensionNoticeHasItsOwnText(string language)
    {
        string Text(string file) => Assert.Single(AppFile("Assets", "i18n", file + ".axaml").Root!.Elements(), e =>
            e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "OpenExtensionNotice")).Value;

        Assert.False(string.IsNullOrWhiteSpace(Text(language)));
        Assert.NotEqual(Text("es"), Text("en"));
    }

    [Fact]
    public void ContractViewShowsTheOpenExtensionNotice()
    {
        var notice = Assert.Single(AppFile("Views", "ContractsView.axaml").Descendants(), e =>
            (string?)e.Attribute("Text") == "{DynamicResource OpenExtensionNotice}");

        Assert.Equal("{Binding ContractList.HasOpenExtensionNotice}", (string?)notice.Attribute("IsVisible"));
    }

    // ---- Regla 6: la notificación abre Pagos ----

    [Fact]
    public void PendingRentNotificationOpensThePaymentsTab()
    {
        var tab = Assert.Single(AppFile("MainWindow.axaml").Descendants(), e =>
            e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "PaymentsTabItem"));
        Assert.Equal("TabItem", tab.Name.LocalName);
        Assert.Equal("{DynamicResource PaymentsTab}", (string?)tab.Attribute("Header"));
        Assert.Equal("PaymentsView", Assert.Single(tab.Elements()).Name.LocalName);

        var code = File.ReadAllText(AppPath("MainWindow.axaml.cs"));
        Assert.Contains("tabControl.SelectedItem = this.FindControl<TabItem>(\"PaymentsTabItem\");", code);
        Assert.DoesNotContain("tabControl.SelectedIndex", code);
    }

    private static string AppPath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var path = Path.Combine(new[] { directory.FullName, "src", "TenantManager.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return path;
            directory = directory.Parent;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static XDocument AppFile(params string[] parts) => XDocument.Load(AppPath(parts));
}
