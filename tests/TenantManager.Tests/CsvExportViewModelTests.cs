using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.Export;
using Xunit;

namespace TenantManager.Tests;

// Exportación de la lista visible desde Pagos y Gastos (P-037).
// En la colección SettingsFile porque una prueba cambia el idioma guardado en los ajustes.
[Collection("SettingsFile")]
public class CsvExportViewModelTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 3, 7);

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly string? _previousSettingsPath;
    private readonly string _tempDir;
    private readonly int _propertyId;
    private readonly int _otherPropertyId;

    public CsvExportViewModelTests()
    {
        _previousSettingsPath = SettingsPersistence.SettingsFilePath;
        _tempDir = Path.Combine(Path.GetTempPath(), "tm-csv-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SettingsPersistence.SettingsFilePath = Path.Combine(_tempDir, "settings.json");

        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        var property = new Property { Name = "Vivienda Ficticia A" };
        var other = new Property { Name = "Vivienda Ficticia B" };
        _db.Properties.AddRange(property, other);
        _db.SaveChanges();
        _propertyId = property.Id;
        _otherPropertyId = other.Id;
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousSettingsPath;
        _db.Dispose();
        _connection.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // Filas de datos (sin cabecera). Ningún valor de estas pruebas contiene el delimitador.
    private static List<string[]> Rows(CsvExportFile file) =>
        Encoding.UTF8.GetString(file.Content, 3, file.Content.Length - 3)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(line => line.Split(';'))
            .ToList();

    private static string Text(CsvExportFile file) => Encoding.UTF8.GetString(file.Content);

    private long TotalChanges()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT total_changes()";
        return (long)command.ExecuteScalar()!;
    }

    private void SeedPayments()
    {
        var brisa = new Tenant { PropertyId = _propertyId, FullName = "Brisa Ejemplar" };
        var nilo = new Tenant { PropertyId = _propertyId, FullName = "Nilo Inventado" };
        var other = new Tenant { PropertyId = _otherPropertyId, FullName = "Brisa Ajena" };
        _db.Tenants.AddRange(brisa, nilo, other);
        var room = new Room { PropertyId = _propertyId, Name = "Habitación Ficticia" };
        _db.Rooms.Add(room);
        _db.SaveChanges();

        // Un contrato de meses pasados sin cobrar genera cuotas pendientes.
        _db.RentalContracts.Add(new RentalContract
        {
            PropertyId = _propertyId, TenantId = brisa.Id, RoomId = room.Id,
            StartDate = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2025, 4, 30, 0, 0, 0, TimeSpan.Zero),
            MonthlyRent = 999m, PaymentDay = 1
        });

        MonthlyPayment Payment(int propertyId, int tenantId, int month, decimal rent) => new()
        {
            PropertyId = propertyId, TenantId = tenantId, Year = 2025, Month = month,
            ExpectedRentAmount = rent, PaidAmount = rent, Status = PaymentStatus.Paid,
            Notes = "nota-privada"
        };

        _db.MonthlyPayments.AddRange(
            Payment(_propertyId, brisa.Id, 1, 300.10m),
            Payment(_propertyId, nilo.Id, 1, 500.20m),
            Payment(_propertyId, brisa.Id, 2, 400.30m),
            Payment(_propertyId, 987654, 3, 100.40m),
            Payment(_otherPropertyId, other.Id, 1, 777m));
        _db.SaveChanges();
    }

    private void SeedExpenses()
    {
        var light = new ExpenseCategory { Name = "Categoría Luz", IsChargeable = true };
        var repair = new ExpenseCategory { Name = "Categoría Obras", IsChargeable = false };
        _db.ExpenseCategories.AddRange(light, repair);
        _db.SaveChanges();

        ExpenseInvoice Invoice(int propertyId, string concept, int categoryId, int year, int month, decimal amount) => new()
        {
            PropertyId = propertyId, Concept = concept, CategoryId = categoryId,
            Year = year, Month = month, Amount = amount,
            Notes = "nota-privada", FilePath = "/ficticio/ruta-reservada.pdf"
        };

        _db.ExpenseInvoices.AddRange(
            Invoice(_propertyId, "Recibo uno", light.Id, 2025, 1, 30.10m),
            Invoice(_propertyId, "Arreglo dos", repair.Id, 2025, 2, 10.20m),
            Invoice(_propertyId, "Recibo tres", light.Id, 2026, 1, 20.30m),
            Invoice(_otherPropertyId, "Recibo ajeno", light.Id, 2025, 1, 999m));
        _db.SaveChanges();
    }

    private MonthlyPaymentListViewModel LoadedPayments()
    {
        SeedPayments();
        var vm = new MonthlyPaymentListViewModel(_db);
        vm.LoadPayments(_propertyId);
        return vm;
    }

    private ExpenseInvoiceListViewModel LoadedExpenses()
    {
        SeedExpenses();
        var vm = new ExpenseInvoiceListViewModel(_db);
        vm.LoadInvoices(_propertyId);
        return vm;
    }

    private static void AssertMatchesVisible(MonthlyPaymentListViewModel vm)
    {
        var visible = vm.Payments
            .Select(p => $"{(p.IsTenantUnknown ? "" : p.TenantName)}|{p.Payment.Month}|{p.Payment.PaidAmount:0.00}".Replace('.', ','))
            .ToList();
        var exported = Rows(vm.CreateCsvExport(true, Today)).Select(r => $"{r[0]}|{r[2]}|{r[5]}").ToList();
        Assert.Equal(visible, exported);
    }

    // ─── Filas visibles y orden ─────────────────────────────────────────────

    [Fact]
    public void Payments_ExportOnlySavedRowsOfTheActiveProperty_WithoutPrivateData()
    {
        var vm = LoadedPayments();
        Assert.NotEmpty(vm.PendingPayments);

        var file = vm.CreateCsvExport(true, Today);
        var rows = Rows(file);

        Assert.Equal(4, rows.Count);
        AssertMatchesVisible(vm);
        var text = Text(file);
        Assert.DoesNotContain("999", text);
        Assert.DoesNotContain("Brisa Ajena", text);
        Assert.DoesNotContain("987654", text);
        Assert.DoesNotContain("nota-privada", text);
        Assert.Equal("", rows.Single(r => r[5] == "100,40")[0]);
    }

    [Theory]
    [InlineData("", "Tenant", 1, 4)]
    [InlineData("", "Tenant", 2, 4)]
    [InlineData("", "Total", 1, 4)]
    [InlineData("", "Total", 2, 4)]
    [InlineData("", "Month", 1, 4)]
    [InlineData("brisa", "Total", 1, 2)]
    [InlineData("NILO", "Year", 1, 1)]
    public void Payments_ExportFollowsSearchAndSort(string search, string column, int sortClicks, int expectedRows)
    {
        var vm = LoadedPayments();

        vm.SearchQuery = search;
        for (var i = 0; i < sortClicks; i++) vm.SortCommand.Execute(column);

        Assert.Equal(expectedRows, vm.Payments.Count);
        AssertMatchesVisible(vm);
    }

    [Fact]
    public void Payments_SortedByTotal_ExportInThatOrder()
    {
        var vm = LoadedPayments();

        vm.SearchQuery = "brisa";
        vm.SortCommand.Execute("Total");
        vm.SortCommand.Execute("Total");

        Assert.Equal(["400,30", "300,10"], Rows(vm.CreateCsvExport(true, Today)).Select(r => r[5]));
    }

    [Theory]
    [InlineData(null, null, "", new[] { "Recibo tres", "Arreglo dos", "Recibo uno" })]
    [InlineData(null, null, "recibo", new[] { "Recibo tres", "Recibo uno" })]
    [InlineData("Categoría Luz", null, "", new[] { "Recibo tres", "Recibo uno" })]
    [InlineData(null, "2025", "", new[] { "Arreglo dos", "Recibo uno" })]
    [InlineData("Categoría Luz", "2025", "recibo", new[] { "Recibo uno" })]
    public void Expenses_ExportFollowsFiltersAndSearch(string? category, string? year, string search, string[] expected)
    {
        var vm = LoadedExpenses();

        if (category != null) vm.SelectedFilterCategory = vm.FilterCategories.Single(c => c.Name == category);
        if (year != null) vm.SelectedFilterYear = year;
        vm.SearchQuery = search;
        var file = vm.CreateCsvExport(true, Today);

        Assert.Equal(expected, Rows(file).Select(r => r[0]));
        var text = Text(file);
        Assert.DoesNotContain("Recibo ajeno", text);
        Assert.DoesNotContain("nota-privada", text);
        Assert.DoesNotContain("ruta-reservada", text);
    }

    [Fact]
    public void Expenses_SortedByAmount_ExportInThatOrder_WithCategoryData()
    {
        var vm = LoadedExpenses();

        vm.SortCommand.Execute("Amount");
        var rows = Rows(vm.CreateCsvExport(true, Today));

        Assert.Equal(["10,20", "20,30", "30,10"], rows.Select(r => r[5]));
        Assert.Equal(["Arreglo dos", "Categoría Obras", "No", "2025", "2", "10,20", "Sí"], rows[0]);
        Assert.Equal("Sí", rows[1][2]);

        vm.SortCommand.Execute("Amount");

        Assert.Equal(["30,10", "20,30", "10,20"], Rows(vm.CreateCsvExport(true, Today)).Select(r => r[5]));
    }

    [Fact]
    public void ChangingTheActiveProperty_ExportsOnlyItsRows()
    {
        SeedPayments();
        SeedExpenses();
        var payments = new MonthlyPaymentListViewModel(_db);
        var expenses = new ExpenseInvoiceListViewModel(_db);
        payments.LoadPayments(_propertyId);
        expenses.LoadInvoices(_propertyId);

        payments.LoadPayments(_otherPropertyId);
        expenses.LoadInvoices(_otherPropertyId);

        Assert.Equal("Brisa Ajena", Assert.Single(Rows(payments.CreateCsvExport(true, Today)))[0]);
        Assert.Equal("Recibo ajeno", Assert.Single(Rows(expenses.CreateCsvExport(true, Today)))[0]);
    }

    // ─── Lista vacía, error y solo lectura ──────────────────────────────────

    [Fact]
    public void Payments_CanExportCsv_FollowsTheVisibleList_AndNotifies()
    {
        var vm = new MonthlyPaymentListViewModel(_db);
        Assert.False(vm.CanExportCsv);
        SeedPayments();
        var notified = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.CanExportCsv)) notified.Add(vm.CanExportCsv);
        };

        vm.LoadPayments(_propertyId);
        Assert.True(notified[^1]);
        vm.SearchQuery = "sin-resultados";
        Assert.False(notified[^1]);
        Assert.False(vm.CanExportCsv);
        vm.SearchQuery = "";
        Assert.True(notified[^1]);
        Assert.True(vm.CanExportCsv);
    }

    [Fact]
    public void Expenses_CanExportCsv_FollowsTheVisibleList_AndNotifies()
    {
        var vm = new ExpenseInvoiceListViewModel(_db);
        Assert.False(vm.CanExportCsv);
        SeedExpenses();
        var notified = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.CanExportCsv)) notified.Add(vm.CanExportCsv);
        };

        vm.LoadInvoices(_propertyId);
        Assert.True(notified[^1]);
        vm.SearchQuery = "sin-resultados";
        Assert.False(notified[^1]);
        Assert.False(vm.CanExportCsv);
        vm.SearchQuery = "";
        Assert.True(notified[^1]);
        Assert.True(vm.CanExportCsv);
    }

    [Fact]
    public void Payments_HasExportError_IsClearedByReloadingSearchingOrSorting()
    {
        var vm = LoadedPayments();

        Action[] changes =
        [
            () => vm.LoadPayments(_propertyId),
            () => vm.SearchQuery = "brisa",
            () => vm.SortCommand.Execute("Tenant")
        ];

        foreach (var change in changes)
        {
            vm.HasExportError = true;
            change();
            Assert.False(vm.HasExportError);
        }
    }

    [Fact]
    public void Expenses_HasExportError_IsClearedByReloadingOrFiltering()
    {
        var vm = LoadedExpenses();

        Action[] changes =
        [
            () => vm.LoadInvoices(_propertyId),
            () => vm.SearchQuery = "recibo",
            () => vm.SelectedFilterYear = "2025",
            () => vm.SelectedFilterCategory = vm.FilterCategories[1],
            () => vm.SortCommand.Execute("Concept")
        ];

        foreach (var change in changes)
        {
            vm.HasExportError = true;
            change();
            Assert.False(vm.HasExportError);
        }
    }

    [Fact]
    public void Exporting_DoesNotWriteToTheDatabase()
    {
        SeedPayments();
        SeedExpenses();
        var payments = new MonthlyPaymentListViewModel(_db);
        var expenses = new ExpenseInvoiceListViewModel(_db);
        payments.LoadPayments(_propertyId);
        expenses.LoadInvoices(_propertyId);
        var before = TotalChanges();

        payments.CreateCsvExport(true, Today);
        expenses.CreateCsvExport(false, Today);

        Assert.False(_db.ChangeTracker.HasChanges());
        _db.SaveChanges();
        Assert.Equal(before, TotalChanges());
    }

    // ─── Idioma de la aplicación ────────────────────────────────────────────

    [Theory]
    [InlineData("es", "Inquilino;", "Concepto;", "pagos_", "gastos_")]
    [InlineData("en", "Tenant,", "Concept,", "payments_", "expenses_")]
    public void WithoutExplicitLanguage_UsesTheApplicationLanguage(
        string language, string paymentHeader, string expenseHeader, string paymentName, string expenseName)
    {
        SettingsPersistence.SaveSettings(new AppSettings { Language = language });

        var payments = new MonthlyPaymentListViewModel(_db).CreateCsvExport(today: Today);
        var expenses = new ExpenseInvoiceListViewModel(_db).CreateCsvExport(today: Today);

        Assert.StartsWith(paymentHeader, Encoding.UTF8.GetString(payments.Content, 3, payments.Content.Length - 3));
        Assert.StartsWith(expenseHeader, Encoding.UTF8.GetString(expenses.Content, 3, expenses.Content.Length - 3));
        Assert.StartsWith(paymentName, payments.SuggestedFileName);
        Assert.StartsWith(expenseName, expenses.SuggestedFileName);
    }
}
