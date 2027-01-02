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

// P-062: valores de una prórroga nueva, alquiler 0, borrado del contrato y prórroga abierta.
public class ContractExtensionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset Date(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly ContractListViewModel _vm;
    private int _a, _contract, _other, _otherExtension, _looseExtension, _category;

    public ContractExtensionTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        Seed();
        _db = new AppDbContext(_options);
        _vm = new ContractListViewModel(_db, () => Now) { SelectedStatusFilter = ContractStatusFilter.All };
        // Como Avalonia: vaciar una lista pone a null su selección.
        _vm.Contracts.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedItem = null; };
        _vm.Extensions.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedExtension = null; };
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
        var a = new Property { Name = "Vivienda Inventada Levante" };
        var category = new ExpenseCategory { Name = "Suministro Inventado", IsChargeable = true };
        db.AddRange(a, category);
        db.SaveChanges();
        var tenant = new Tenant { PropertyId = a.Id, FullName = "Persona Ficticia Epsilon" };
        var tenant2 = new Tenant { PropertyId = a.Id, FullName = "Persona Ficticia Zeta" };
        var room = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio A" };
        var room2 = new Room { PropertyId = a.Id, Name = "Cuarto Ficticio B" };
        db.AddRange(tenant, tenant2, room, room2);
        db.SaveChanges();

        var contract = new RentalContract
        {
            PropertyId = a.Id, TenantId = tenant.Id, RoomId = room.Id, StartDate = Date(2026, 1, 17),
            EndDate = Date(2026, 12, 31), MonthlyRent = 12345.67m, PaymentDay = 5,
            ExpensePaymentType = ExpensePaymentType.Fixed, FixedExpenseAmount = 45.55m, VariableExpensePercentage = 33.33m
        };
        contract.ExpenseOverrides.Add(new ContractExpensePercentageOverride { CategoryId = category.Id, Percentage = 12.5m });
        var other = new RentalContract
        {
            PropertyId = a.Id, TenantId = tenant2.Id, RoomId = room2.Id, StartDate = Date(2026, 1, 1),
            EndDate = Date(2026, 12, 31), MonthlyRent = 250.01m, PaymentDay = 5
        };
        db.AddRange(contract, other);
        db.SaveChanges();

        var otherExtension = new RentalContractExtension
        {
            PropertyId = a.Id, RentalContractId = other.Id, StartDate = Date(2027, 1, 1), MonthlyRent = 260.02m
        };
        // Suelta: quedó de un borrado anterior.
        var loose = new RentalContractExtension
        {
            PropertyId = a.Id, RentalContractId = 9999, StartDate = Date(2025, 1, 1), MonthlyRent = 111.11m
        };
        db.AddRange(otherExtension, loose);
        db.SaveChanges();

        (_a, _contract, _other, _category) = (a.Id, contract.Id, other.Id, category.Id);
        (_otherExtension, _looseExtension) = (otherExtension.Id, loose.Id);
    }

    private ContractDisplayItem Row(int id) => _vm.Contracts.Single(c => c.Contract.Id == id);
    private void Select(int id) => _vm.SelectedItem = Row(id);

    private T Stored<T>(Func<AppDbContext, T> read)
    {
        using var db = new AppDbContext(_options);
        return read(db);
    }

    private int AddExtension(DateTimeOffset start, decimal rent, ExpensePaymentType type, decimal fixedAmount, decimal percentage) =>
        Stored(db =>
        {
            var extension = new RentalContractExtension
            {
                PropertyId = _a, RentalContractId = _contract, StartDate = start, EndDate = start.AddMonths(3).AddDays(-1),
                MonthlyRent = rent, ExpensePaymentType = type, FixedExpenseAmount = fixedAmount,
                VariableExpensePercentage = percentage
            };
            db.Add(extension);
            db.SaveChanges();
            return extension.Id;
        });

    private (decimal, ExpensePaymentType, decimal, decimal) FormTerms() => (_vm.ExtensionEditMonthlyRent,
        _vm.ExtensionEditExpensePaymentType, _vm.ExtensionEditFixedExpenseAmount, _vm.ExtensionEditVariableExpensePercentage);

    private void NewExtension() => _vm.NewExtensionCommand.Execute(null);
    private void SaveExtension() => _vm.SaveExtensionCommand.Execute(null);

    // ---- Regla 1: valores iniciales ----

    [Fact]
    public void NewExtensionCopiesTheStoredContractAndNotWhatIsWrittenInItsForm()
    {
        Select(_contract);
        _vm.EditMonthlyRent = 1.01m;
        _vm.EditExpensePaymentType = ExpensePaymentType.Variable;
        _vm.EditFixedExpenseAmount = 2.02m;
        _vm.EditVariableExpensePercentage = 3.03m;

        NewExtension();

        var (rent, type, fixedAmount, percentage) = FormTerms();
        Assert.Equal((12345.67m, ExpensePaymentType.Fixed, 45.55m, 33.33m), (rent, type, fixedAmount, percentage));
        Assert.False(_vm.IsExtensionRentZero);
        Assert.Equal(1.01m, _vm.EditMonthlyRent);

        SaveExtension();
        var saved = Stored(db => db.RentalContractExtensions.AsNoTracking().Single(e => e.RentalContractId == _contract));
        Assert.Equal((12345.67m, ExpensePaymentType.Fixed, 45.55m),
            (saved.MonthlyRent, saved.ExpensePaymentType, saved.FixedExpenseAmount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewExtensionCopiesTheExtensionThatStartsLast(bool lastInsertedFirst)
    {
        void Latest() => AddExtension(Date(2027, 7, 15), 777.77m, ExpensePaymentType.Variable, 0m, 100m);
        void Earlier() => AddExtension(Date(2027, 1, 1), 500.05m, ExpensePaymentType.Fixed, 60.06m, 0m);
        if (lastInsertedFirst) { Latest(); Earlier(); }
        else { Earlier(); Latest(); }
        _vm.LoadContracts(_a);
        Select(_contract);

        NewExtension();

        Assert.Equal((777.77m, ExpensePaymentType.Variable, 0m, 100m), FormTerms());
    }

    [Fact]
    public void EditingAnExtensionShowsItsOwnValues()
    {
        var earlier = AddExtension(Date(2027, 1, 1), 500.05m, ExpensePaymentType.Fixed, 60.06m, 0m);
        AddExtension(Date(2027, 7, 1), 777.77m, ExpensePaymentType.Variable, 0m, 100m);
        _vm.LoadContracts(_a);
        Select(_contract);

        _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == earlier);
        _vm.EditExtensionCommand.Execute(null);

        Assert.Equal((500.05m, ExpensePaymentType.Fixed, 60.06m, 0m), FormTerms());
    }

    // ---- Regla 2: alquiler 0 ----

    [Fact]
    public void RentZeroNoticeFollowsTheRentAndAllowsSaving()
    {
        Select(_contract);
        NewExtension();
        var notifications = 0;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(_vm.IsExtensionRentZero)) notifications++; };

        _vm.ExtensionEditMonthlyRent = 0m;
        Assert.True(_vm.IsExtensionRentZero);
        _vm.ExtensionEditMonthlyRent = 0.01m;
        Assert.False(_vm.IsExtensionRentZero);
        _vm.ExtensionEditMonthlyRent = 0.00m;
        Assert.True(_vm.IsExtensionRentZero);
        Assert.Equal(3, notifications);

        SaveExtension();

        Assert.False(_vm.IsEditingExtension);
        Assert.False(_vm.HasExtensionSaveError);
        Assert.Equal(0m, Stored(db => db.RentalContractExtensions.AsNoTracking().Single(e => e.RentalContractId == _contract).MonthlyRent));
    }

    // ---- Regla 4: borrar un contrato ----

    private (int[] Contracts, int[] Extensions, int Overrides) Data() => Stored(db => (
        db.RentalContracts.Select(c => c.Id).OrderBy(i => i).ToArray(),
        db.RentalContractExtensions.Select(e => e.Id).OrderBy(i => i).ToArray(),
        db.ContractExpensePercentageOverrides.Count()));

    private int[] SeedTwoExtensions()
    {
        var ids = new[]
        {
            AddExtension(Date(2027, 1, 1), 500.05m, ExpensePaymentType.Fixed, 60.06m, 0m),
            AddExtension(Date(2027, 7, 1), 0m, ExpensePaymentType.Variable, 0m, 100m)
        };
        _vm.LoadContracts(_a);
        return ids;
    }

    private void AssertOnlyContractDeleted()
    {
        var data = Data();
        Assert.Equal(new[] { _other }, data.Contracts);
        Assert.Equal(new[] { _otherExtension, _looseExtension }.OrderBy(i => i), data.Extensions);
        Assert.Equal(0, data.Overrides);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingAContractDeletesItsExtensionsAndNoOthers(bool fromTheForm)
    {
        SeedTwoExtensions();
        if (fromTheForm) Select(_contract);

        _vm.DeleteContractCommand.Execute(fromTheForm ? null : Row(_contract));
        Assert.True(_vm.ContractToDeleteHasExtensions);
        _vm.ConfirmDeleteContractCommand.Execute(null);

        Assert.False(_vm.HasDeleteError);
        Assert.False(_vm.IsConfirmingDeleteContract);
        AssertOnlyContractDeleted();
    }

    [Fact]
    public void ConfirmationMentionsExtensionsOnlyWhenThereAreSome()
    {
        _vm.DeleteContractCommand.Execute(Row(_contract));
        Assert.True(_vm.IsConfirmingDeleteContract);
        Assert.False(_vm.ContractToDeleteHasExtensions);
        _vm.CancelDeleteContractCommand.Execute(null);

        _vm.DeleteContractCommand.Execute(Row(_other));
        Assert.True(_vm.ContractToDeleteHasExtensions);
        _vm.CancelDeleteContractCommand.Execute(null);
        Assert.False(_vm.ContractToDeleteHasExtensions);

        _vm.DeleteContractCommand.Execute(Row(_contract));
        Assert.False(_vm.ContractToDeleteHasExtensions);
    }

    [Theory]
    [InlineData("RentalContracts")]
    [InlineData("RentalContractExtensions")]
    [InlineData("ContractExpensePercentageOverrides")]
    public void FailedContractDeleteDeletesNothingAndCanBeRetried(string table)
    {
        SeedTwoExtensions();
        Select(_contract);
        var before = Data();
        _db.Database.ExecuteSqlRaw(
            "CREATE TRIGGER p062 BEFORE DELETE ON " + table + " BEGIN SELECT RAISE(ABORT, 'p062'); END");
        _vm.DeleteContractCommand.Execute(Row(_contract));

        var error = Record.Exception(() => _vm.ConfirmDeleteContractCommand.Execute(null));

        Assert.Null(error);
        Assert.True(_vm.HasDeleteError);
        Assert.True(_vm.IsConfirmingDeleteContract);
        Assert.True(_vm.IsEditing);
        var after = Data();
        Assert.Equal(before.Contracts, after.Contracts);
        Assert.Equal(before.Extensions, after.Extensions);
        Assert.Equal(before.Overrides, after.Overrides);

        _db.Database.ExecuteSqlRaw("DROP TRIGGER p062");
        _vm.ConfirmDeleteContractCommand.Execute(null);

        Assert.False(_vm.HasDeleteError);
        Assert.False(_vm.IsConfirmingDeleteContract);
        AssertOnlyContractDeleted();
    }

    [Fact]
    public void CanceledFailedDeleteIsNotDoneByTheNextSave()
    {
        // Con gastos fijos, guardar el contrato quita sus porcentajes: aquí tiene que ser variable.
        Stored(db =>
        {
            db.RentalContracts.Single(c => c.Id == _contract).ExpensePaymentType = ExpensePaymentType.Variable;
            return db.SaveChanges();
        });
        var ids = SeedTwoExtensions();
        Select(_contract);
        var before = Data();
        _db.Database.ExecuteSqlRaw(
            "CREATE TRIGGER p062 BEFORE DELETE ON RentalContracts BEGIN SELECT RAISE(ABORT, 'p062'); END");
        _vm.DeleteContractCommand.Execute(Row(_contract));
        _vm.ConfirmDeleteContractCommand.Execute(null);
        _vm.CancelDeleteContractCommand.Execute(null);
        _db.Database.ExecuteSqlRaw("DROP TRIGGER p062");

        _vm.EditNotes = "nota escrita";
        _vm.SaveContractCommand.Execute(null);

        Assert.False(_vm.HasSaveError);
        var after = Data();
        Assert.Equal(before.Contracts, after.Contracts);
        Assert.Equal(before.Extensions, after.Extensions);
        Assert.Equal(before.Overrides, after.Overrides);
        Assert.Contains(ids[0], after.Extensions);
    }

    // ---- Regla 5: prórroga abierta ----

    private int? _edited;

    private void OpenAndType(bool newExtension)
    {
        if (!newExtension)
        {
            _edited = AddExtension(Date(2027, 1, 1), 500.05m, ExpensePaymentType.Fixed, 60.06m, 0m);
            _vm.LoadContracts(_a);
        }
        Select(_contract);
        if (newExtension) NewExtension();
        else
        {
            _vm.SelectedExtension = _vm.Extensions.Single(e => e.Id == _edited);
            _vm.EditExtensionCommand.Execute(null);
        }
        _vm.EditNotes = "nota del contrato";
        _vm.ExtensionEditStartDate = Date(2027, 2, 10);
        _vm.ExtensionEditMonthlyRent = 456.78m;
        _vm.ExtensionEditNotes = "prórroga escrita";
    }

    private void AssertFormsKept()
    {
        Assert.True(_vm.IsEditing);
        Assert.True(_vm.IsEditingExtension);
        Assert.True(_vm.IsExtensionPanelVisible);
        Assert.Equal("nota del contrato", _vm.EditNotes);
        Assert.Equal(Date(2027, 2, 10), _vm.ExtensionEditStartDate);
        Assert.Equal(456.78m, _vm.ExtensionEditMonthlyRent);
        Assert.Equal("prórroga escrita", _vm.ExtensionEditNotes);
    }

    private void Block(bool newContract)
    {
        if (newContract) _vm.NewContractCommand.Execute(null);
        else Select(_other);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NewContractAndChoosingAnotherOneKeepTheOpenExtension(bool newExtension, bool newContract)
    {
        OpenAndType(newExtension);

        Block(newContract);

        Assert.True(_vm.HasOpenExtensionNotice);
        AssertFormsKept();
        Assert.Equal(_contract, _vm.SelectedItem?.Contract.Id);
        Assert.All(_vm.Extensions, e => Assert.Equal(_contract, e.RentalContractId));

        SaveExtension();

        Assert.False(_vm.HasOpenExtensionNotice);
        var saved = Stored(db => db.RentalContractExtensions.AsNoTracking().Single(e => e.Notes == "prórroga escrita"));
        Assert.Equal((_contract, 456.78m), (saved.RentalContractId, saved.MonthlyRent));
        Assert.Equal(260.02m, Stored(db => db.RentalContractExtensions.AsNoTracking()
            .Single(e => e.RentalContractId == _other).MonthlyRent));
    }

    [Theory]
    [InlineData("reload")]
    [InlineData("search")]
    [InlineData("filter")]
    [InlineData("sort")]
    public void RebuildingTheListKeepsTheExtensionWithoutNotice(string how)
    {
        OpenAndType(true);

        if (how == "reload") _vm.LoadContracts(_a);
        else if (how == "search") _vm.SearchQuery = "Zeta";
        else if (how == "filter") _vm.SelectedStatusFilter = ContractStatusFilter.Expired;
        else _vm.Sort("MonthlyRent");

        Assert.False(_vm.HasOpenExtensionNotice);
        AssertFormsKept();

        SaveExtension();
        Assert.Equal(_contract, Stored(db => db.RentalContractExtensions.AsNoTracking()
            .Single(e => e.Notes == "prórroga escrita").RentalContractId));
    }

    [Fact]
    public void ChoosingAnotherContractWhileTheOwnOneIsNotListedLeavesNothingSelected()
    {
        OpenAndType(true);
        _vm.SearchQuery = "Zeta";

        Select(_other);

        Assert.True(_vm.HasOpenExtensionNotice);
        Assert.Null(_vm.SelectedItem);
        AssertFormsKept();
        SaveExtension();
        Assert.Equal(_contract, Stored(db => db.RentalContractExtensions.AsNoTracking()
            .Single(e => e.Notes == "prórroga escrita").RentalContractId));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AfterSavingOrCancelingTheExtensionBothActionsWork(bool save, bool newContract)
    {
        OpenAndType(true);
        Block(newContract);
        Assert.True(_vm.HasOpenExtensionNotice);

        if (save) SaveExtension();
        else _vm.CancelExtensionCommand.Execute(null);
        Assert.False(_vm.HasOpenExtensionNotice);
        Block(newContract);

        Assert.False(_vm.HasOpenExtensionNotice);
        Assert.False(_vm.IsEditingExtension);
        Assert.True(_vm.IsEditing);
        if (newContract)
        {
            Assert.Null(_vm.SelectedItem);
            Assert.Null(_vm.EditNotes);
            Assert.Equal(0m, _vm.EditMonthlyRent);
        }
        else
        {
            Assert.Equal(_other, _vm.SelectedItem?.Contract.Id);
            Assert.Equal(250.01m, _vm.EditMonthlyRent);
        }
    }

    // ---- Textos y vista (no comprueban tamaños) ----

    private static XDocument AppFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(new[] { directory.FullName, "src", "TenantManager.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    [Theory]
    [InlineData("ExtensionWithoutRentNotice")]
    [InlineData("DeleteContractExtensionsNotice")]
    [InlineData("OpenExtensionNotice")]
    public void NoticeTextExistsInBothLanguages(string key)
    {
        string Text(string language) => Assert.Single(AppFile("Assets", "i18n", language + ".axaml").Root!.Elements(),
            e => e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == key)).Value;

        Assert.False(string.IsNullOrWhiteSpace(Text("es")));
        Assert.False(string.IsNullOrWhiteSpace(Text("en")));
        Assert.NotEqual(Text("es"), Text("en"));
    }

    [Theory]
    [InlineData("ExtensionWithoutRentNotice", "IsExtensionRentZero")]
    [InlineData("DeleteContractExtensionsNotice", "ContractToDeleteHasExtensions")]
    public void ContractViewShowsTheNoticeBoundToItsFlag(string key, string flag)
    {
        var notice = Assert.Single(AppFile("Views", "ContractsView.axaml").Descendants(),
            e => (string?)e.Attribute("Text") == $"{{DynamicResource {key}}}");

        Assert.Equal($"{{Binding ContractList.{flag}}}", (string?)notice.Attribute("IsVisible"));
    }
}
