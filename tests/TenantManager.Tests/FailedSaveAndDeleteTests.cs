using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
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

// P-057: guardados y borrados que fallan, y borrado confirmado tras recargar o cambiar de vivienda.
// El fallo se provoca con un trigger RAISE(ABORT). Comparte colección porque Viviendas usa DefaultConnectionString.
[Collection("PropertyDefaultConnection")]
public class FailedSaveAndDeleteTests : IDisposable
{
    private FailureSection? _section;

    public void Dispose() => _section?.Dispose();

    private FailureSection Open(string name) => _section = name switch
    {
        "Habitaciones" => new RoomSection(),
        "Garajes" => new GarageSection(),
        "Inquilinos" => new TenantSection(),
        "Contratos" => new ContractSection(),
        "Prorrogas" => new ExtensionSection(),
        "Gastos" => new InvoiceSection(),
        "Categorias" => new CategorySection(),
        "Viviendas" => new PropertySection(),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    public static TheoryData<string> Saved => new()
        { "Habitaciones", "Garajes", "Inquilinos", "Contratos", "Prorrogas", "Gastos", "Categorias", "Viviendas" };

    // Categorías no tiene confirmación de borrado.
    public static TheoryData<string, bool> Reloaded
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var name in new[] { "Habitaciones", "Garajes", "Inquilinos", "Contratos", "Prorrogas", "Gastos", "Viviendas" })
            {
                data.Add(name, false);
                data.Add(name, true);
            }
            return data;
        }
    }

    public static TheoryData<string> PerProperty => new()
        { "Habitaciones", "Garajes", "Inquilinos", "Contratos", "Prorrogas", "Gastos", "Viviendas" };

    private static Exception? FailOn(FailureSection s, string operation, Action action)
    {
        s.Sql($"CREATE TRIGGER p057 BEFORE {operation} ON {s.Table} BEGIN SELECT RAISE(ABORT, 'p057'); END");
        var error = Record.Exception(action);
        s.Sql("DROP TRIGGER p057");
        return error;
    }

    // La otra acción se guarda y no arrastra nada más.
    private static void AssertOnlyOther(FailureSection s, Dictionary<int, string> before)
    {
        var after = s.Rows();
        Assert.Equal(before.Where(r => r.Key != s.OtherId).OrderBy(r => r.Key),
            after.Where(r => r.Key != s.OtherId).OrderBy(r => r.Key));
        Assert.NotEqual(before[s.OtherId], after.GetValueOrDefault(s.OtherId));
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedCreateThenCancelIsNotSavedByTheNextAction(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.StartNew();
        s.Type();

        FailOn(s, "INSERT", s.Save);
        s.CancelForm();
        s.OtherAction();

        AssertOnlyOther(s, before);
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedCreateThenRetryCreatesOnce(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.StartNew();
        s.Type();

        FailOn(s, "INSERT", s.Save);
        s.Save();

        var after = s.Rows();
        var created = after.Where(r => !before.ContainsKey(r.Key)).ToList();
        Assert.Single(created);
        Assert.Contains(s.Typed, created[0].Value);
        Assert.Equal(before.OrderBy(r => r.Key), after.Where(r => before.ContainsKey(r.Key)).OrderBy(r => r.Key));
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedEditThenCancelIsNotSavedByTheNextAction(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.StartEdit();
        s.Type();

        FailOn(s, "UPDATE", s.Save);
        s.CancelForm();
        s.OtherAction();

        AssertOnlyOther(s, before);
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedEditThenRetrySavesIt(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.StartEdit();
        s.Type();

        FailOn(s, "UPDATE", s.Save);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
        s.Save();

        var after = s.Rows();
        Assert.Equal(before.Count, after.Count);
        Assert.Contains(s.Typed, after[s.TargetId]);
        Assert.Equal(before.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key),
            after.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key));
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedDeleteThenCancelIsNotDeletedByTheNextAction(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.Delete();

        FailOn(s, "DELETE", s.Confirm);
        s.CancelDelete();
        s.OtherAction();

        AssertOnlyOther(s, before);
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedCreateKeepsTheFormAndDoesNotThrow(string name)
    {
        var s = Open(name);
        s.StartNew();
        s.Type();

        var error = FailOn(s, "INSERT", s.Save);

        Assert.Null(error);
        s.AssertFormKept();
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedEditKeepsTheFormAndDoesNotThrow(string name)
    {
        var s = Open(name);
        s.StartEdit();
        s.Type();

        var error = FailOn(s, "UPDATE", s.Save);

        Assert.Null(error);
        s.AssertFormKept();
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void FailedDeleteDeletesNothingAndDoesNotThrow(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.Delete();

        var error = FailOn(s, "DELETE", s.Confirm);

        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
        Assert.Null(error);
    }

    // clear: Avalonia pone a null la selección de una lista cuando se vacía con Clear().
    [Theory]
    [MemberData(nameof(Reloaded))]
    public void DeleteReloadConfirmDeletesOnce(string name, bool clear)
    {
        var s = Open(name);
        if (clear) s.SimulateListClear();
        var before = s.Rows();
        s.Delete();

        s.Reload();
        var error = Record.Exception(() =>
        {
            s.Confirm();
            s.Confirm();
        });

        Assert.Null(error);
        Assert.Equal(before.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
        Assert.False(s.Confirming);
        Assert.DoesNotContain(s.TargetId, s.Listed);
    }

    [Theory]
    [MemberData(nameof(Reloaded))]
    public void ConfirmingADeletedRecordClosesAndReloads(string name, bool reload)
    {
        var s = Open(name);
        s.Delete();
        s.DeleteOutside();
        var before = s.Rows();

        if (reload) s.Reload();
        var error = Record.Exception(s.Confirm);

        Assert.Null(error);
        Assert.False(s.Confirming);
        Assert.DoesNotContain(s.TargetId, s.Listed);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Theory]
    [MemberData(nameof(PerProperty))]
    public void ChangingPropertyClosesTheDeleteConfirmation(string name)
    {
        var s = Open(name);
        var before = s.Rows();
        s.Delete();

        s.ChangeProperty();
        var open = s.Confirming;
        var error = Record.Exception(s.Confirm);

        Assert.False(open, "La confirmación sigue abierta en otra vivienda");
        Assert.Null(error);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    // La vivienda que se borra puede ser o no la activa.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingTheActivePropertyCancelsThePendingPropertyDeletion(bool deletesTheActiveOne)
    {
        var s = Open("Viviendas");
        var vm = s.As<PropertyListViewModel>();
        vm.SetActiveProperty(deletesTheActiveOne ? s.TargetId : s.OtherId);
        var before = s.Rows();
        s.Delete();

        vm.SetActiveProperty(deletesTheActiveOne ? s.OtherId : s.TargetId);

        Assert.False(s.Confirming);
        s.Confirm();
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportingTheSameActivePropertyKeepsThePendingDeletion(bool reload)
    {
        var s = Open("Viviendas");
        var vm = s.As<PropertyListViewModel>();
        vm.SetActiveProperty(s.OtherId);
        var before = s.Rows();
        s.Delete();

        if (reload) vm.LoadPropertiesCommand.Execute(null);
        vm.SetActiveProperty(s.OtherId);

        Assert.True(s.Confirming);
        s.Confirm();
        s.Confirm();
        Assert.Equal(before.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
        Assert.False(s.Confirming);
    }

    // Recorrido completo con base y ajustes temporales: MainViewModel usa las rutas por defecto.
    [Fact]
    public void MainViewModelKeepsThePropertyDeletionOnRefreshAndCancelsItOnPropertyChange()
    {
        var connectionString = $"Data Source=p057-main-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var settingsPath = Path.Combine(Path.GetTempPath(), $"p057-{Guid.NewGuid():N}.json");
        var previousConnection = AppDbContext.DefaultConnectionString;
        var previousSettings = SettingsPersistence.SettingsFilePath;
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        try
        {
            AppDbContext.DefaultConnectionString = connectionString;
            SettingsPersistence.SettingsFilePath = settingsPath;
            using (var db = new AppDbContext(options))
            {
                db.Database.EnsureCreated();
                db.AddRange(new Property { Name = "Vivienda Inventada A" }, new Property { Name = "Vivienda Inventada B" },
                    new Property { Name = "Vivienda Inventada C" }, new Property { Name = "Vivienda Inventada D" });
                db.SaveChanges();
            }

            string[] Stored()
            {
                using var db = new AppDbContext(options);
                return db.Properties.AsNoTracking().OrderBy(p => p.Name).Select(p => p.Name).ToArray();
            }

            var main = new MainViewModel();
            var list = main.PropertyList;
            Property Listed(string letter) => list.Properties.Single(p => p.Name == $"Vivienda Inventada {letter}");
            Assert.Equal("Vivienda Inventada A", main.SelectedProperty!.Name);
            var remaining = new[] { "Vivienda Inventada A", "Vivienda Inventada B", "Vivienda Inventada D" };

            list.DeletePropertyCommand.Execute(Listed("C"));
            main.RefreshAll();
            main.RefreshAll();
            Assert.True(list.IsConfirmingDeleteProperty);
            list.ConfirmDeletePropertyCommand.Execute(null);
            list.ConfirmDeletePropertyCommand.Execute(null);
            Assert.Equal(remaining, Stored());

            list.DeletePropertyCommand.Execute(Listed("D"));
            main.SelectedProperty = main.Properties.Single(p => p.Name == "Vivienda Inventada B");
            Assert.False(list.IsConfirmingDeleteProperty);
            list.ConfirmDeletePropertyCommand.Execute(null);
            Assert.Equal(remaining, Stored());
        }
        finally
        {
            AppDbContext.DefaultConnectionString = previousConnection;
            SettingsPersistence.SettingsFilePath = previousSettings;
            File.Delete(settingsPath);
        }
    }

    // El formulario de una prórroga de A sigue abierto al cargar otra vivienda.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeleteAfterLoadingAnotherPropertyDoesNotDeleteTheExtension(bool selectItsContract)
    {
        var s = (ExtensionSection)Open("Prorrogas");
        var vm = s.As<ContractListViewModel>();
        if (selectItsContract)
        {
            var tenant = new Tenant { PropertyId = s.PropertyB, FullName = "Persona Inventada Delta" };
            using var db = s.NewContext();
            db.Add(tenant);
            db.SaveChanges();
            db.Add(new RentalContract { PropertyId = s.PropertyB, TenantId = tenant.Id, StartDate = DateTimeOffset.UnixEpoch });
            db.SaveChanges();
        }
        var before = s.Rows();
        s.StartEdit();

        vm.LoadContracts(s.PropertyB);
        if (selectItsContract) vm.SelectedItem = vm.Contracts.Single();
        vm.DeleteExtensionCommand.Execute(null);
        var confirming = s.Confirming;
        s.Confirm();

        Assert.False(confirming);
        Assert.Null(vm.SelectedExtension);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Fact]
    public void DeleteAfterChoosingAnotherContractDoesNotDeleteTheExtension()
    {
        var s = Open("Prorrogas");
        var vm = s.As<ContractListViewModel>();
        var before = s.Rows();
        s.StartEdit();
        var previous = vm.SelectedItem!.Contract.Id;

        // P-062: con la prórroga abierta no se puede cambiar de contrato.
        s.CancelForm();
        vm.SelectedItem = vm.Contracts.Single(c => c.Contract.Id != previous);
        Assert.NotEqual(previous, vm.SelectedItem!.Contract.Id);
        vm.DeleteExtensionCommand.Execute(null);
        s.Confirm();

        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Fact]
    public void DeletingTheChosenExtensionWithItsFormOpenDeletesOnlyIt()
    {
        var s = Open("Prorrogas");
        var before = s.Rows();
        s.StartEdit();
        s.Reload();
        s.Delete();
        s.Confirm();

        Assert.Equal(before.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Theory]
    [InlineData("Habitaciones", false)]
    [InlineData("Habitaciones", true)]
    [InlineData("Garajes", false)]
    [InlineData("Garajes", true)]
    public void FailedToggleNoticeClearsWhenAnotherPropertyIsLoaded(string name, bool formOpen)
    {
        var s = Open(name);
        if (formOpen) s.StartEdit();
        FailOn(s, "UPDATE", () => Toggle(s, name, s.TargetId));
        Assert.True(s.Flag("HasSaveError"));

        s.ChangeProperty();

        Assert.False(s.Flag("HasSaveError"));
    }

    [Fact]
    public void DeletingACategoryThatNoLongerExistsDoesNotThrow()
    {
        var s = Open("Categorias");
        s.Delete();
        s.DeleteOutside();
        var before = s.Rows();

        var error = Record.Exception(s.Confirm);

        Assert.Null(error);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    // Porcentajes por categoría: determinan el importe de las cuotas.

    public static TheoryData<string, bool> PercentageFailures
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var statement in new[]
                     {
                         "UPDATE ON RentalContracts", "INSERT ON ContractExpensePercentageOverrides",
                         "DELETE ON ContractExpensePercentageOverrides"
                     })
            {
                data.Add(statement, false);
                data.Add(statement, true);
            }
            return data;
        }
    }

    private ContractSection OpenContract() => (ContractSection)Open("Contratos");

    private static (int Category, decimal Percentage)[] StoredPercentages(ContractSection s)
    {
        using var db = s.NewContext();
        return db.ContractExpensePercentageOverrides.AsNoTracking().Where(o => o.RentalContractId == s.TargetId)
            .AsEnumerable().Select(o => (o.CategoryId, o.Percentage)).OrderBy(o => o.CategoryId).ToArray();
    }

    private static (int Category, decimal Percentage)[] FormPercentages(ContractListViewModel vm) =>
        vm.EditExpenseOverrides.Select(o => (o.CategoryId, o.Percentage)).OrderBy(o => o.CategoryId).ToArray();

    private static void Reopen(ContractSection s)
    {
        var vm = s.As<ContractListViewModel>();
        vm.SelectedItem = null;
        vm.SelectedItem = vm.Contracts.Single(c => c.Contract.Id == s.TargetId);
    }

    // Quita el porcentaje que había y añade otro: de otra categoría o de la misma.
    private static void ReplacePercentage(ContractSection s, bool sameCategory)
    {
        var vm = s.As<ContractListViewModel>();
        var original = StoredPercentages(s).Single().Category;
        s.StartEdit();
        s.Type();
        if (!sameCategory) return;

        vm.EditExpenseOverrides.Clear();
        vm.NewOverrideCategory = vm.AvailableExpenseCategories.Single(c => c.Id == original);
        vm.NewOverridePercentage = 12.5m;
        vm.AddExpenseOverrideCommand.Execute(null);
    }

    private static void FailStatement(FailureSection s, string statement, Action action)
    {
        s.Sql($"CREATE TRIGGER p057x BEFORE {statement} BEGIN SELECT RAISE(ABORT, 'p057'); END");
        var error = Record.Exception(action);
        s.Sql("DROP TRIGGER p057x");
        Assert.Null(error);
        Assert.True(s.Flag("HasSaveError"));
    }

    [Theory]
    [MemberData(nameof(PercentageFailures))]
    public void RetryingAFailedPercentageChangeStoresOnlyTheNewOne(string statement, bool sameCategory)
    {
        var s = OpenContract();
        var original = StoredPercentages(s);
        ReplacePercentage(s, sameCategory);
        var chosen = FormPercentages(s.As<ContractListViewModel>());

        FailStatement(s, statement, s.Save);
        Assert.Equal(original, StoredPercentages(s));
        Assert.Equal(chosen, FormPercentages(s.As<ContractListViewModel>()));
        s.Save();

        Assert.Equal(chosen, StoredPercentages(s));
        Assert.Equal(12.5m, Assert.Single(StoredPercentages(s)).Percentage);
        Reopen(s);
        Assert.Equal(chosen, FormPercentages(s.As<ContractListViewModel>()));
    }

    [Theory]
    [MemberData(nameof(PercentageFailures))]
    public void CancelledPercentageChangeIsNotSavedByTheNextAction(string statement, bool sameCategory)
    {
        var s = OpenContract();
        var original = StoredPercentages(s);
        var before = s.Rows();
        ReplacePercentage(s, sameCategory);

        FailStatement(s, statement, s.Save);
        s.CancelForm();
        s.OtherAction();

        Assert.Equal(original, StoredPercentages(s));
        Assert.Equal(before[s.TargetId], s.Rows()[s.TargetId]);
    }

    [Theory]
    [MemberData(nameof(PercentageFailures))]
    public void ReopeningAfterACancelledPercentageChangeShowsOnlyTheOriginal(string statement, bool sameCategory)
    {
        var s = OpenContract();
        var vm = s.As<ContractListViewModel>();
        var original = StoredPercentages(s);
        var before = s.Rows();
        ReplacePercentage(s, sameCategory);

        FailStatement(s, statement, s.Save);
        s.CancelForm();
        Reopen(s);

        Assert.Equal(original, FormPercentages(vm));
        s.Save();
        Assert.Equal(original, StoredPercentages(s));
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    private static int ChooseWithoutPercentages(ContractSection s, bool garage)
    {
        var vm = s.As<ContractListViewModel>();
        var spotId = 0;
        if (garage)
        {
            using var db = s.NewContext();
            var spot = new GarageSpot { PropertyId = db.RentalContracts.Find(s.TargetId)!.PropertyId, Name = "Plaza Ficticia C" };
            db.Add(spot);
            db.SaveChanges();
            spotId = spot.Id;
            s.Reload();
        }

        Reopen(s);
        vm.EditMonthlyRent = 333.33m;
        if (garage)
        {
            vm.IsGarageContract = true;
            vm.EditSelectedGarageSpot = vm.AvailableGarageSpots.Single(g => g.Id == spotId);
        }
        else
        {
            vm.EditExpensePaymentType = ExpensePaymentType.Fixed;
            vm.EditFixedExpenseAmount = 45.55m;
        }
        return spotId;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetryingAFailedChangeToFixedOrGarageStoresTheChoice(bool garage)
    {
        var s = OpenContract();
        var original = StoredPercentages(s);
        var spotId = ChooseWithoutPercentages(s, garage);

        FailStatement(s, "UPDATE ON RentalContracts", s.Save);
        Assert.Equal(original, StoredPercentages(s));
        s.Save();

        using var db = s.NewContext();
        var stored = db.RentalContracts.Include(c => c.ExpenseOverrides).AsNoTracking().Single(c => c.Id == s.TargetId);
        Assert.Empty(stored.ExpenseOverrides);
        Assert.Equal((333.33m, 0m), (stored.MonthlyRent, stored.VariableExpensePercentage));
        if (garage)
        {
            Assert.Equal((null, spotId), (stored.RoomId, stored.GarageSpotId));
            Assert.Equal((ExpensePaymentType.Variable, 0m), (stored.ExpensePaymentType, stored.FixedExpenseAmount));
        }
        else
        {
            Assert.Equal((ExpensePaymentType.Fixed, 45.55m), (stored.ExpensePaymentType, stored.FixedExpenseAmount));
            Assert.Null(stored.GarageSpotId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingAFailedChangeToFixedOrGarageKeepsThePercentages(bool garage)
    {
        var s = OpenContract();
        var vm = s.As<ContractListViewModel>();
        var original = StoredPercentages(s);
        var before = s.Rows();
        ChooseWithoutPercentages(s, garage);

        FailStatement(s, "UPDATE ON RentalContracts", s.Save);
        s.CancelForm();
        Reopen(s);
        Assert.Equal(original, FormPercentages(vm));
        s.CancelForm();
        s.OtherAction();

        Assert.Equal(original, StoredPercentages(s));
        Assert.Equal(before[s.TargetId], s.Rows()[s.TargetId]);
    }

    [Theory]
    [InlineData("DELETE ON RentalContracts")]
    [InlineData("DELETE ON ContractExpensePercentageOverrides")]
    public void FailedContractDeleteKeepsThePercentages(string statement)
    {
        var s = OpenContract();
        var vm = s.As<ContractListViewModel>();
        var original = StoredPercentages(s);
        var before = s.Rows();
        Reopen(s);
        s.Delete();

        s.Sql($"CREATE TRIGGER p057x BEFORE {statement} BEGIN SELECT RAISE(ABORT, 'p057'); END");
        s.Confirm();
        s.Sql("DROP TRIGGER p057x");
        Assert.True(s.Flag("HasDeleteError"));
        s.CancelDelete();
        Reopen(s);

        Assert.Equal(original, FormPercentages(vm));
        s.Save();
        Assert.Equal(original, StoredPercentages(s));
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    // Avisos.

    private static (string Save, string Delete) NoticesOf(string name) => name switch
    {
        "Prorrogas" => ("HasExtensionSaveError", "HasExtensionDeleteError"),
        "Categorias" => ("HasCategorySaveError", "HasCategoryDeleteError"),
        _ => ("HasSaveError", "HasDeleteError")
    };

    public static TheoryData<string, bool> SavedNewOrEdited
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var name in new[] { "Habitaciones", "Garajes", "Inquilinos", "Contratos", "Prorrogas", "Gastos", "Categorias", "Viviendas" })
            {
                data.Add(name, false);
                data.Add(name, true);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(SavedNewOrEdited))]
    public void SaveNoticeShowsOnFailureAndClearsOnRetry(string name, bool edit)
    {
        var s = FailASave(name, edit);

        s.Save();

        Assert.False(s.Flag(NoticesOf(name).Save));
    }

    [Theory]
    [MemberData(nameof(SavedNewOrEdited))]
    public void SaveNoticeClearsOnCancel(string name, bool edit)
    {
        var s = FailASave(name, edit);

        s.CancelForm();

        Assert.False(s.Flag(NoticesOf(name).Save));
    }

    private FailureSection FailASave(string name, bool edit)
    {
        var s = Open(name);
        var notice = NoticesOf(name).Save;
        if (edit) s.StartEdit();
        else s.StartNew();
        s.Type();
        Assert.False(s.Flag(notice));

        FailOn(s, edit ? "UPDATE" : "INSERT", s.Save);

        Assert.True(s.Flag(notice));
        return s;
    }

    [Theory]
    [MemberData(nameof(Saved))]
    public void DeleteNoticeShowsOnFailureAndClearsOnRetryAndCancel(string name)
    {
        var s = Open(name);
        var notice = NoticesOf(name).Delete;
        var confirmed = name != "Categorias";

        s.Delete();
        Assert.False(s.Flag(notice));
        FailOn(s, "DELETE", s.Confirm);
        Assert.True(s.Flag(notice));
        Assert.Equal(confirmed, s.Confirming);
        if (confirmed) s.CancelDelete();
        else s.CancelForm();
        Assert.False(s.Flag(notice));
        Assert.False(s.Confirming);

        s.Delete();
        FailOn(s, "DELETE", s.Confirm);
        Assert.True(s.Flag(notice));
        s.Confirm();
        Assert.False(s.Flag(notice));
        Assert.False(s.Confirming);
        Assert.DoesNotContain(s.TargetId, s.Rows().Keys);
    }

    [Fact]
    public void CategoryUsedInContractPercentagesIsNotDeleted()
    {
        var s = Open("Categorias");
        var vm = s.As<ExpenseInvoiceListViewModel>();
        using (var db = s.NewContext())
        {
            var propertyId = db.ExpenseInvoices.AsNoTracking().First().PropertyId;
            var tenant = new Tenant { PropertyId = propertyId, FullName = "Persona Ficticia Delta" };
            db.Add(tenant);
            db.SaveChanges();
            var contract = new RentalContract { PropertyId = propertyId, TenantId = tenant.Id };
            contract.ExpenseOverrides.Add(new ContractExpensePercentageOverride { CategoryId = s.TargetId, Percentage = 33.33m });
            db.Add(contract);
            db.SaveChanges();
        }
        var before = s.Rows();
        s.Delete();

        var error = Record.Exception(s.Confirm);

        Assert.Null(error);
        Assert.True(vm.HasCategoryDeleteError);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
        s.OtherAction();
        Assert.Contains(s.TargetId, s.Rows().Keys);
    }

    // Interruptores de activar y desactivar.

    private static bool ListedActive(FailureSection s, string name) => name switch
    {
        "Habitaciones" => s.As<RoomListViewModel>().Rooms.Single(r => r.Id == s.TargetId).IsActive,
        "Garajes" => s.As<GarageSpotListViewModel>().GarageSpots.Single(g => g.Id == s.TargetId).IsActive,
        _ => s.As<PropertyListViewModel>().Properties.Single(p => p.Id == s.TargetId).IsActive
    };

    private static void Toggle(FailureSection s, string name, int id)
    {
        if (name == "Habitaciones")
        {
            var vm = s.As<RoomListViewModel>();
            vm.ToggleRoomActiveCommand.Execute(vm.Rooms.Single(r => r.Id == id));
        }
        else if (name == "Garajes")
        {
            var vm = s.As<GarageSpotListViewModel>();
            vm.ToggleGarageSpotActiveCommand.Execute(vm.GarageSpots.Single(g => g.Id == id));
        }
        else
        {
            var vm = s.As<PropertyListViewModel>();
            vm.TogglePropertyActiveCommand.Execute(vm.Properties.Single(p => p.Id == id));
        }
    }

    [Theory]
    [InlineData("Habitaciones")]
    [InlineData("Garajes")]
    [InlineData("Viviendas")]
    public void FailedToggleKeepsTheStoredValueAndCanBeRepeated(string name)
    {
        var s = Open(name);
        var before = s.Rows();

        var error = FailOn(s, "UPDATE", () => Toggle(s, name, s.TargetId));

        Assert.Null(error);
        Assert.True(s.Flag("HasSaveError"));
        Assert.True(ListedActive(s, name));
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));

        // Otra acción que guarda no arrastra el interruptor fallido.
        Toggle(s, name, s.OtherId);
        AssertOnlyOther(s, before);
        Assert.False(s.Flag("HasSaveError"));

        Toggle(s, name, s.TargetId);
        Assert.False(ListedActive(s, name));
        Assert.EndsWith("|False", s.Rows()[s.TargetId]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SavingTheOpenPropertyFormAfterAFailedToggleUpdatesIt(bool toggleEdited, bool clear)
    {
        var s = Open("Viviendas");
        if (clear) s.SimulateListClear();
        var before = s.Rows();
        s.StartEdit();
        s.Type();

        FailOn(s, "UPDATE", () => Toggle(s, "Viviendas", toggleEdited ? s.TargetId : s.OtherId));
        s.AssertFormKept();
        s.Save();

        var after = s.Rows();
        Assert.Equal(before.Count, after.Count);
        Assert.Contains(s.Typed, after[s.TargetId]);
        Assert.EndsWith("|True", after[s.TargetId]);
        Assert.Equal(before.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key),
            after.Where(r => r.Key != s.TargetId).OrderBy(r => r.Key));
    }

    // Textos y vistas.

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
    [InlineData("SaveFailedNotice")]
    [InlineData("DeleteFailedNotice")]
    [InlineData("CategoryDeleteFailedNotice")]
    public void FailureNoticeExistsInBothLanguages(string key)
    {
        string Text(string language) => Assert.Single(AppFile("Assets", "i18n", language + ".axaml").Root!.Elements(),
            e => e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == key)).Value;

        Assert.False(string.IsNullOrWhiteSpace(Text("es")));
        Assert.False(string.IsNullOrWhiteSpace(Text("en")));
        Assert.NotEqual(Text("es"), Text("en"));
    }

    [Theory]
    [InlineData("RoomsView", "RoomList.HasSaveError", "SaveFailedNotice")]
    [InlineData("RoomsView", "RoomList.HasDeleteError", "DeleteFailedNotice")]
    [InlineData("GarageSpotsView", "GarageSpotList.HasSaveError", "SaveFailedNotice")]
    [InlineData("GarageSpotsView", "GarageSpotList.HasDeleteError", "DeleteFailedNotice")]
    [InlineData("TenantsView", "TenantList.HasSaveError", "SaveFailedNotice")]
    [InlineData("TenantsView", "TenantList.HasDeleteError", "DeleteFailedNotice")]
    [InlineData("ContractsView", "ContractList.HasSaveError", "SaveFailedNotice")]
    [InlineData("ContractsView", "ContractList.HasDeleteError", "DeleteFailedNotice")]
    [InlineData("ContractsView", "ContractList.HasExtensionSaveError", "SaveFailedNotice")]
    [InlineData("ContractsView", "ContractList.HasExtensionDeleteError", "DeleteFailedNotice")]
    [InlineData("ExpensesView", "ExpenseList.HasSaveError", "SaveFailedNotice")]
    [InlineData("ExpensesView", "ExpenseList.HasDeleteError", "DeleteFailedNotice")]
    [InlineData("ExpensesView", "ExpenseList.HasCategorySaveError", "SaveFailedNotice")]
    [InlineData("ExpensesView", "ExpenseList.HasCategoryDeleteError", "CategoryDeleteFailedNotice")]
    [InlineData("PropertiesView", "PropertyList.HasSaveError", "SaveFailedNotice")]
    [InlineData("PropertiesView", "PropertyList.HasDeleteError", "DeleteFailedNotice")]
    [InlineData("PaymentsView", "PaymentList.HasDeleteError", "DeleteFailedNotice")]
    public void ViewShowsTheNoticeBoundToItsFlag(string view, string flag, string key)
    {
        var notice = Assert.Single(AppFile("Views", view + ".axaml").Descendants(),
            e => (string?)e.Attribute("IsVisible") == $"{{Binding {flag}}}");

        Assert.Equal($"{{DynamicResource {key}}}", (string?)notice.Attribute("Text"));
    }
}

/// <summary>One list of the application over an in-memory SQLite database with fictitious data.</summary>
internal abstract class FailureSection : IDisposable
{
    protected static readonly DateTimeOffset Now = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _connection;
    private readonly List<IDisposable> _contexts = new();
    protected readonly DbContextOptions<AppDbContext> Options;
    protected readonly string ConnectionString = $"Data Source=p057-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    protected readonly int A, B;

    protected FailureSection()
    {
        _connection = new SqliteConnection(ConnectionString);
        _connection.Open();
        Options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using var db = new AppDbContext(Options);
        db.Database.EnsureCreated();
        var a = new Property { Name = "Vivienda Inventada Este" };
        var b = new Property { Name = "Vivienda Inventada Oeste" };
        db.AddRange(a, b);
        db.SaveChanges();
        (A, B) = (a.Id, b.Id);
    }

    public virtual void Dispose()
    {
        _contexts.ForEach(c => c.Dispose());
        _connection.Dispose();
    }

    public int TargetId { get; protected set; }
    public int OtherId { get; protected set; }

    public abstract string Table { get; }
    /// <summary>Text that a stored row has when it holds what <see cref="Type"/> wrote.</summary>
    public abstract string Typed { get; }
    public abstract Dictionary<int, string> Rows();
    public abstract void StartNew();
    public abstract void StartEdit();
    public abstract void Type();
    public abstract void Save();
    public abstract void CancelForm();
    public abstract void AssertFormKept();
    /// <summary>Another action that saves on the same context and changes only <see cref="OtherId"/>.</summary>
    public abstract void OtherAction();
    public abstract void Delete();
    public abstract void Confirm();
    public virtual void CancelDelete() { }
    public virtual bool Confirming => false;
    public virtual void Reload() { }
    public virtual void ChangeProperty() { }
    public virtual IEnumerable<int> Listed => Array.Empty<int>();
    public virtual void SimulateListClear() { }
    public abstract void DeleteOutside();

    private object ViewModel
    {
        get
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            return (GetType().GetField("_vm", flags) ?? GetType().GetField("Vm", flags))!.GetValue(this)!;
        }
    }

    public T As<T>() => (T)ViewModel;
    public bool Flag(string name) => (bool)ViewModel.GetType().GetProperty(name)!.GetValue(ViewModel)!;
    public AppDbContext NewContext() => new(Options);
    public int PropertyB => B;

    public void Sql(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    protected AppDbContext Context()
    {
        var db = new AppDbContext(Options);
        _contexts.Add(db);
        return db;
    }

    protected void Seed(params object[] entities)
    {
        using var db = new AppDbContext(Options);
        db.AddRange(entities);
        db.SaveChanges();
    }

    protected Dictionary<int, string> Read<T>(Func<T, int> id, Func<T, string> row) where T : class
    {
        using var db = new AppDbContext(Options);
        return db.Set<T>().AsNoTracking().ToList().ToDictionary(id, row);
    }

    protected void Remove<T>(int id) where T : class
    {
        using var db = new AppDbContext(Options);
        db.Remove(db.Set<T>().Find(id)!);
        db.SaveChanges();
    }

    protected static string Row(params object?[] values) =>
        string.Join("|", values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));

    protected static void OnReset<T>(ObservableCollection<T> list, Action action) =>
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) action();
        };

    // Los ViewModels sin constructor con contexto reciben el de SQLite en memoria.
    protected TViewModel Inject<TViewModel>(TViewModel vm) where TViewModel : class
    {
        typeof(TViewModel).GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, Context());
        return vm;
    }
}

internal sealed class RoomSection : FailureSection
{
    private readonly RoomListViewModel _vm;

    public RoomSection()
    {
        var target = new Room { PropertyId = A, Name = "Cuarto Ficticio A", BaseRent = 210.15m };
        var other = new Room { PropertyId = A, Name = "Cuarto Ficticio B", BaseRent = 0.01m };
        Seed(target, other);
        (TargetId, OtherId) = (target.Id, other.Id);
        _vm = Inject(new RoomListViewModel());
        _vm.LoadRooms(A);
    }

    public override string Table => "Rooms";
    public override string Typed => "Cuarto Cambiado|1234.57";
    public override Dictionary<int, string> Rows() =>
        Read<Room>(r => r.Id, r => Row(r.PropertyId, r.Name, r.BaseRent, r.Notes, r.IsActive));
    private Room Item(int id) => _vm.Rooms.Single(r => r.Id == id);
    public override void StartNew() => _vm.NewRoomCommand.Execute(null);
    public override void StartEdit() => _vm.SelectedRoom = Item(TargetId);
    public override void Type() => (_vm.EditName, _vm.EditBaseRent) = ("Cuarto Cambiado", 1234.57m);
    public override void Save() => _vm.SaveRoomCommand.Execute(null);
    public override void CancelForm() => _vm.CancelEditCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(_vm.IsEditing);
        Assert.Equal(("Cuarto Cambiado", 1234.57m), (_vm.EditName, _vm.EditBaseRent));
    }
    public override void OtherAction() => _vm.ToggleRoomActiveCommand.Execute(Item(OtherId));
    public override void Delete() => _vm.DeleteRoomCommand.Execute(Item(TargetId));
    public override void Confirm() => _vm.ConfirmDeleteRoomCommand.Execute(null);
    public override void CancelDelete() => _vm.CancelDeleteRoomCommand.Execute(null);
    public override bool Confirming => _vm.IsConfirmingDeleteRoom;
    public override void Reload() => _vm.LoadRooms(A);
    public override void ChangeProperty() => _vm.LoadRooms(B);
    public override IEnumerable<int> Listed => _vm.Rooms.Select(r => r.Id);
    public override void SimulateListClear() => OnReset(_vm.Rooms, () => _vm.SelectedRoom = null);
    public override void DeleteOutside() => Remove<Room>(TargetId);
}

internal sealed class GarageSection : FailureSection
{
    private readonly GarageSpotListViewModel _vm;

    public GarageSection()
    {
        var target = new GarageSpot { PropertyId = A, Name = "Plaza Ficticia A", BaseRent = 55.55m };
        var other = new GarageSpot { PropertyId = A, Name = "Plaza Ficticia B", BaseRent = 0.01m };
        Seed(target, other);
        (TargetId, OtherId) = (target.Id, other.Id);
        _vm = Inject(new GarageSpotListViewModel());
        _vm.LoadGarageSpots(A);
    }

    public override string Table => "GarageSpots";
    public override string Typed => "Plaza Cambiada|66.67";
    public override Dictionary<int, string> Rows() =>
        Read<GarageSpot>(s => s.Id, s => Row(s.PropertyId, s.Name, s.BaseRent, s.Notes, s.IsActive));
    private GarageSpot Item(int id) => _vm.GarageSpots.Single(s => s.Id == id);
    public override void StartNew() => _vm.NewGarageSpotCommand.Execute(null);
    public override void StartEdit() => _vm.SelectedGarageSpot = Item(TargetId);
    public override void Type() => (_vm.EditName, _vm.EditBaseRent) = ("Plaza Cambiada", 66.67m);
    public override void Save() => _vm.SaveGarageSpotCommand.Execute(null);
    public override void CancelForm() => _vm.CancelEditCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(_vm.IsEditing);
        Assert.Equal(("Plaza Cambiada", 66.67m), (_vm.EditName, _vm.EditBaseRent));
    }
    public override void OtherAction() => _vm.ToggleGarageSpotActiveCommand.Execute(Item(OtherId));
    public override void Delete() => _vm.DeleteGarageSpotCommand.Execute(Item(TargetId));
    public override void Confirm() => _vm.ConfirmDeleteGarageSpotCommand.Execute(null);
    public override void CancelDelete() => _vm.CancelDeleteGarageSpotCommand.Execute(null);
    public override bool Confirming => _vm.IsConfirmingDeleteGarageSpot;
    public override void Reload() => _vm.LoadGarageSpots(A);
    public override void ChangeProperty() => _vm.LoadGarageSpots(B);
    public override IEnumerable<int> Listed => _vm.GarageSpots.Select(s => s.Id);
    public override void SimulateListClear() => OnReset(_vm.GarageSpots, () => _vm.SelectedGarageSpot = null);
    public override void DeleteOutside() => Remove<GarageSpot>(TargetId);
}

internal sealed class TenantSection : FailureSection
{
    private readonly TenantListViewModel _vm;

    public TenantSection()
    {
        var target = new Tenant { PropertyId = A, FullName = "Persona Ficticia Alfa" };
        var other = new Tenant { PropertyId = A, FullName = "Persona Ficticia Beta" };
        Seed(target, other);
        (TargetId, OtherId) = (target.Id, other.Id);
        _vm = Inject(new TenantListViewModel());
        _vm.LoadTenants(A);
    }

    public override string Table => "Tenants";
    public override string Typed => "Persona Inventada Cambiada|000000000";
    public override Dictionary<int, string> Rows() =>
        Read<Tenant>(t => t.Id, t => Row(t.PropertyId, t.FullName, t.Phone, t.Email, t.Notes));
    private Tenant Item(int id) => _vm.Tenants.Single(t => t.Id == id);
    public override void StartNew() => _vm.NewTenantCommand.Execute(null);
    public override void StartEdit() => _vm.SelectedTenant = Item(TargetId);
    public override void Type() => (_vm.EditFullName, _vm.EditPhone) = ("Persona Inventada Cambiada", "000000000");
    public override void Save() => _vm.SaveTenantCommand.Execute(null);
    public override void CancelForm() => _vm.CancelEditCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(_vm.IsEditing);
        Assert.Equal(("Persona Inventada Cambiada", "000000000"), (_vm.EditFullName, _vm.EditPhone));
    }
    // Inquilinos no tiene botón de activar: la otra acción es borrar otra fila.
    public override void OtherAction()
    {
        _vm.DeleteTenantCommand.Execute(Item(OtherId));
        Confirm();
    }
    public override void Delete() => _vm.DeleteTenantCommand.Execute(Item(TargetId));
    public override void Confirm() => _vm.ConfirmDeleteTenantCommand.Execute(null);
    public override void CancelDelete() => _vm.CancelDeleteTenantCommand.Execute(null);
    public override bool Confirming => _vm.IsConfirmingDeleteTenant;
    public override void Reload() => _vm.LoadTenants(A);
    public override void ChangeProperty() => _vm.LoadTenants(B);
    public override IEnumerable<int> Listed => _vm.Tenants.Select(t => t.Id);
    public override void SimulateListClear() => OnReset(_vm.Tenants, () => _vm.SelectedTenant = null);
    public override void DeleteOutside() => Remove<Tenant>(TargetId);
}

internal abstract class ContractSectionBase : FailureSection
{
    protected readonly ContractListViewModel Vm;
    protected readonly int ContractId, OtherContractId, NewTenantId, NewCategoryId;

    protected ContractSectionBase()
    {
        var category = new ExpenseCategory { Name = "Suministro Inventado A", IsChargeable = true };
        var category2 = new ExpenseCategory { Name = "Suministro Inventado B", IsChargeable = true };
        var tenant = new Tenant { PropertyId = A, FullName = "Persona Ficticia Alfa" };
        var tenant2 = new Tenant { PropertyId = A, FullName = "Persona Ficticia Beta" };
        var tenant3 = new Tenant { PropertyId = A, FullName = "Persona Ficticia Gamma" };
        var room = new Room { PropertyId = A, Name = "Cuarto Ficticio A" };
        var room2 = new Room { PropertyId = A, Name = "Cuarto Ficticio B" };
        Seed(category, category2, tenant, tenant2, tenant3, room, room2);

        RentalContract Contract(int tenantId, int roomId) => new()
        {
            PropertyId = A, TenantId = tenantId, RoomId = roomId, StartDate = Now.AddMonths(-5), EndDate = Now.AddMonths(6),
            MonthlyRent = 300.25m, DepositAmount = 600.50m, PaymentDay = 5,
            ExpensePaymentType = ExpensePaymentType.Variable, VariableExpensePercentage = 50m
        };
        var contract = Contract(tenant.Id, room.Id);
        contract.ExpenseOverrides.Add(new ContractExpensePercentageOverride { CategoryId = category.Id, Percentage = 25m });
        var other = Contract(tenant2.Id, room2.Id);
        Seed(contract, other);
        (ContractId, OtherContractId, NewTenantId, NewCategoryId) = (contract.Id, other.Id, tenant3.Id, category2.Id);

        Vm = new ContractListViewModel(Context(), () => Now) { SelectedStatusFilter = ContractStatusFilter.All };
        Vm.LoadContracts(A);
    }

    protected ContractDisplayItem Contract(int id) => Vm.Contracts.Single(c => c.Contract.Id == id);
    public override void Reload() => Vm.LoadContracts(A);
    public override void ChangeProperty() => Vm.LoadContracts(B);
}

internal sealed class ContractSection : ContractSectionBase
{
    public ContractSection() => (TargetId, OtherId) = (ContractId, OtherContractId);

    public override string Table => "RentalContracts";
    public override string Typed => "333.33|Nota cambiada";

    // Incluye los porcentajes por categoría, que se guardan con el contrato.
    public override Dictionary<int, string> Rows()
    {
        using var db = new AppDbContext(Options);
        return db.RentalContracts.Include(c => c.ExpenseOverrides).AsNoTracking().ToList().ToDictionary(c => c.Id,
            c => Row(c.PropertyId, c.TenantId, c.RoomId, c.MonthlyRent, c.Notes,
                string.Join(",", c.ExpenseOverrides.OrderBy(o => o.CategoryId).Select(o => Row(o.CategoryId, o.Percentage)))));
    }

    public override void StartNew()
    {
        Vm.NewContractCommand.Execute(null);
        Vm.EditSelectedTenant = Vm.AvailableTenants.Single(t => t.Id == NewTenantId);
        (Vm.EditStartDate, Vm.EditEndDate) = (Now, Now.AddYears(1));
    }
    public override void StartEdit()
    {
        Vm.SelectedItem = Contract(TargetId);
        // También cambia los porcentajes: quita el que había y añade otro.
        Vm.EditExpenseOverrides.Clear();
    }
    public override void Type()
    {
        (Vm.EditMonthlyRent, Vm.EditNotes) = (333.33m, "Nota cambiada");
        Vm.NewOverrideCategory = Vm.AvailableExpenseCategories.Single(c => c.Id == NewCategoryId);
        Vm.NewOverridePercentage = 12.5m;
        Vm.AddExpenseOverrideCommand.Execute(null);
    }
    public override void Save() => Vm.SaveContractCommand.Execute(null);
    public override void CancelForm() => Vm.CancelEditCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(Vm.IsEditing);
        Assert.Equal((333.33m, "Nota cambiada"), (Vm.EditMonthlyRent, Vm.EditNotes));
        Assert.Equal(12.5m, Assert.Single(Vm.EditExpenseOverrides).Percentage);
    }
    public override void OtherAction()
    {
        Vm.DeleteContractCommand.Execute(Contract(OtherId));
        Confirm();
    }
    public override void Delete() => Vm.DeleteContractCommand.Execute(Contract(TargetId));
    public override void Confirm() => Vm.ConfirmDeleteContractCommand.Execute(null);
    public override void CancelDelete() => Vm.CancelDeleteContractCommand.Execute(null);
    public override bool Confirming => Vm.IsConfirmingDeleteContract;
    public override IEnumerable<int> Listed => Vm.Contracts.Select(c => c.Contract.Id);
    public override void SimulateListClear() => OnReset(Vm.Contracts, () => Vm.SelectedItem = null);
    public override void DeleteOutside() => Remove<RentalContract>(TargetId);
}

internal sealed class ExtensionSection : ContractSectionBase
{
    public ExtensionSection()
    {
        RentalContractExtension Extension(int year) => new()
        {
            PropertyId = A, RentalContractId = ContractId, StartDate = Now.AddYears(year), EndDate = Now.AddYears(year + 1),
            MonthlyRent = 310.10m, ExpensePaymentType = ExpensePaymentType.Fixed, FixedExpenseAmount = 20.05m
        };
        var target = Extension(1);
        var other = Extension(2);
        Seed(target, other);
        (TargetId, OtherId) = (target.Id, other.Id);
        Vm.LoadContracts(A);
        Vm.SelectedItem = Contract(ContractId);
    }

    public override string Table => "RentalContractExtensions";
    public override string Typed => "345.67|Nota cambiada";
    public override Dictionary<int, string> Rows() => Read<RentalContractExtension>(e => e.Id,
        e => Row(e.RentalContractId, e.StartDate, e.MonthlyRent, e.Notes));
    private RentalContractExtension Item(int id) => Vm.Extensions.Single(e => e.Id == id);
    public override void StartNew() => Vm.NewExtensionCommand.Execute(null);
    public override void StartEdit()
    {
        Vm.SelectedExtension = Item(TargetId);
        Vm.EditExtensionCommand.Execute(null);
    }
    public override void Type() => (Vm.ExtensionEditMonthlyRent, Vm.ExtensionEditNotes) = (345.67m, "Nota cambiada");
    public override void Save() => Vm.SaveExtensionCommand.Execute(null);
    public override void CancelForm() => Vm.CancelExtensionCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(Vm.IsEditingExtension);
        Assert.Equal((345.67m, "Nota cambiada"), (Vm.ExtensionEditMonthlyRent, Vm.ExtensionEditNotes));
    }
    public override void OtherAction()
    {
        Vm.SelectedExtension = Item(OtherId);
        Vm.DeleteExtensionCommand.Execute(null);
        Confirm();
    }
    public override void Delete()
    {
        Vm.SelectedExtension = Item(TargetId);
        Vm.DeleteExtensionCommand.Execute(null);
    }
    public override void Confirm() => Vm.ConfirmDeleteExtensionCommand.Execute(null);
    public override void CancelDelete() => Vm.CancelDeleteExtensionCommand.Execute(null);
    public override bool Confirming => Vm.IsConfirmingDeleteExtension;
    public override IEnumerable<int> Listed => Vm.Extensions.Select(e => e.Id);
    public override void SimulateListClear() => OnReset(Vm.Extensions, () => Vm.SelectedExtension = null);
    public override void DeleteOutside() => Remove<RentalContractExtension>(TargetId);
}

internal abstract class ExpenseSectionBase : FailureSection
{
    protected readonly ExpenseInvoiceListViewModel Vm;
    protected readonly int UsedCategoryId, FreeCategoryId, OtherCategoryId, InvoiceId, OtherInvoiceId;

    protected ExpenseSectionBase()
    {
        var used = new ExpenseCategory { Name = "Categoría Inventada A" };
        var free = new ExpenseCategory { Name = "Categoría Inventada B" };
        var other = new ExpenseCategory { Name = "Categoría Inventada C" };
        Seed(used, free, other);
        ExpenseInvoice Invoice(string concept) => new()
        {
            PropertyId = A, CategoryId = used.Id, Concept = concept, Year = 2026, Month = 3, Amount = 40.10m
        };
        var invoice = Invoice("Revisión ficticia A");
        var second = Invoice("Revisión ficticia B");
        Seed(invoice, second);
        (UsedCategoryId, FreeCategoryId, OtherCategoryId) = (used.Id, free.Id, other.Id);
        (InvoiceId, OtherInvoiceId) = (invoice.Id, second.Id);
        Vm = new ExpenseInvoiceListViewModel(Context());
        Vm.LoadInvoices(A);
    }
}

internal sealed class InvoiceSection : ExpenseSectionBase
{
    public InvoiceSection() => (TargetId, OtherId) = (InvoiceId, OtherInvoiceId);

    public override string Table => "ExpenseInvoices";
    public override string Typed => "Gasto Cambiado|99.99";
    public override Dictionary<int, string> Rows() => Read<ExpenseInvoice>(i => i.Id,
        i => Row(i.PropertyId, i.CategoryId, i.Concept, i.Amount, i.Year, i.Month));
    private ExpenseInvoice Item(int id) => Vm.Invoices.Single(i => i.Id == id);
    public override void StartNew() => Vm.NewInvoiceCommand.Execute(null);
    public override void StartEdit() => Vm.SelectedInvoice = Item(TargetId);
    public override void Type() => (Vm.EditConcept, Vm.EditAmount) = ("Gasto Cambiado", 99.99m);
    public override void Save() => Vm.SaveInvoiceCommand.Execute(null);
    public override void CancelForm() => Vm.CancelEditCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(Vm.IsEditing);
        Assert.Equal(("Gasto Cambiado", 99.99m), (Vm.EditConcept, Vm.EditAmount));
        Assert.NotNull(Vm.EditCategory);
    }
    public override void OtherAction()
    {
        Vm.DeleteInvoiceCommand.Execute(Item(OtherId));
        Confirm();
    }
    public override void Delete() => Vm.DeleteInvoiceCommand.Execute(Item(TargetId));
    public override void Confirm() => Vm.ConfirmDeleteInvoiceCommand.Execute(null);
    public override void CancelDelete() => Vm.CancelDeleteInvoiceCommand.Execute(null);
    public override bool Confirming => Vm.IsConfirmingDeleteInvoice;
    public override void Reload() => Vm.LoadInvoices(A);
    public override void ChangeProperty() => Vm.LoadInvoices(B);
    public override IEnumerable<int> Listed => Vm.Invoices.Select(i => i.Id);
    public override void SimulateListClear() => OnReset(Vm.Invoices, () => Vm.SelectedInvoice = null);
    public override void DeleteOutside() => Remove<ExpenseInvoice>(TargetId);
}

// Las categorías se borran sin confirmación.
internal sealed class CategorySection : ExpenseSectionBase
{
    public CategorySection() => (TargetId, OtherId) = (FreeCategoryId, OtherCategoryId);

    public override string Table => "ExpenseCategories";
    public override string Typed => "Categoría Cambiada|True";
    public override Dictionary<int, string> Rows() =>
        Read<ExpenseCategory>(c => c.Id, c => Row(c.Name, c.IsChargeable));
    private void Choose(int id) => Vm.EditCategory = Vm.AvailableCategories.Single(c => c.Id == id);
    public override void StartNew() => Vm.StartNewCategoryCommand.Execute(null);
    public override void StartEdit()
    {
        Choose(TargetId);
        Vm.StartEditCategoryCommand.Execute(null);
    }
    public override void Type() => (Vm.NewCategoryName, Vm.NewCategoryIsChargeable) = ("Categoría Cambiada", true);
    public override void Save() => Vm.SaveNewCategoryCommand.Execute(null);
    public override void CancelForm() => Vm.CancelNewCategoryCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(Vm.IsManagingCategory);
        Assert.Equal(("Categoría Cambiada", true), (Vm.NewCategoryName, Vm.NewCategoryIsChargeable));
    }
    public override void OtherAction()
    {
        Choose(OtherId);
        Vm.StartEditCategoryCommand.Execute(null);
        Vm.NewCategoryName = "Categoría Inventada D";
        Save();
    }
    public override void Delete() => Choose(TargetId);
    public override void Confirm() => Vm.DeleteCategoryCommand.Execute(null);
    public override void DeleteOutside() => Remove<ExpenseCategory>(TargetId);
}

internal sealed class PropertySection : FailureSection
{
    private readonly string? _previousConnectionString;
    private readonly PropertyListViewModel _vm;

    public PropertySection()
    {
        var target = new Property { Name = "Vivienda Inventada Norte" };
        var other = new Property { Name = "Vivienda Inventada Sur" };
        Seed(target, other);
        (TargetId, OtherId) = (target.Id, other.Id);
        // El ViewModel consulta en el constructor: necesita la base en memoria como conexión por defecto.
        _previousConnectionString = AppDbContext.DefaultConnectionString;
        AppDbContext.DefaultConnectionString = ConnectionString;
        _vm = new PropertyListViewModel(() => { });
        _vm.SetActiveProperty(A);
    }

    public override void Dispose()
    {
        AppDbContext.DefaultConnectionString = _previousConnectionString;
        base.Dispose();
    }

    public override string Table => "Properties";
    public override string Typed => "Vivienda Cambiada|Calle Imaginaria 2";
    public override Dictionary<int, string> Rows() =>
        Read<Property>(p => p.Id, p => Row(p.Name, p.Address, p.City, p.Notes, p.IsActive));
    private Property Item(int id) => _vm.Properties.Single(p => p.Id == id);
    public override void StartNew() => _vm.NewPropertyCommand.Execute(null);
    public override void StartEdit() => _vm.SelectedProperty = Item(TargetId);
    public override void Type() => (_vm.EditName, _vm.EditAddress) = ("Vivienda Cambiada", "Calle Imaginaria 2");
    public override void Save() => _vm.SavePropertyCommand.Execute(null);
    public override void CancelForm() => _vm.CancelEditCommand.Execute(null);
    public override void AssertFormKept()
    {
        Assert.True(_vm.IsEditing);
        Assert.Equal(("Vivienda Cambiada", "Calle Imaginaria 2"), (_vm.EditName, _vm.EditAddress));
    }
    public override void OtherAction() => _vm.TogglePropertyActiveCommand.Execute(Item(OtherId));
    public override void Delete() => _vm.DeletePropertyCommand.Execute(Item(TargetId));
    public override void Confirm() => _vm.ConfirmDeletePropertyCommand.Execute(null);
    public override void CancelDelete() => _vm.CancelDeletePropertyCommand.Execute(null);
    public override bool Confirming => _vm.IsConfirmingDeleteProperty;
    // Como tras RefreshAll: la misma vivienda activa se vuelve a indicar.
    public override void Reload()
    {
        _vm.LoadPropertiesCommand.Execute(null);
        _vm.SetActiveProperty(A);
    }
    public override void ChangeProperty() => _vm.SetActiveProperty(B);
    public override IEnumerable<int> Listed => _vm.Properties.Select(p => p.Id);
    public override void SimulateListClear() => OnReset(_vm.Properties, () => _vm.SelectedProperty = null);
    public override void DeleteOutside() => Remove<Property>(TargetId);
}
