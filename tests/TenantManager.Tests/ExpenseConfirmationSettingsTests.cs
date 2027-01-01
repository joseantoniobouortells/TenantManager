using System;
using System.IO;
using System.Linq;
using TenantManager.App.Data;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Tests;

/// <summary>Settings of the expense permission and refresh of Expenses and Dashboard.</summary>
[Collection("SettingsFile")]
public class ExpenseConfirmationSettingsTests : IDisposable
{
    private readonly string? _previousPath;
    private readonly string _dir;
    private readonly string _settingsPath;
    private readonly ExpenseFixture _f = new();

    public ExpenseConfirmationSettingsTests()
    {
        _previousPath = SettingsPersistence.SettingsFilePath;
        _dir = Path.Combine(Path.GetTempPath(), "tm-expense-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _settingsPath = Path.Combine(_dir, "settings.json");
        SettingsPersistence.SettingsFilePath = _settingsPath;
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousPath;
        _f.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static (bool, int) Stored()
    {
        var settings = SettingsPersistence.LoadSettings();
        return (settings.IsMcpExpenseWriteEnabled, settings.McpExpenseExpiryMinutes);
    }

    [Fact]
    public void An_old_settings_file_keeps_writing_disabled_and_15_minutes()
    {
        File.WriteAllText(_settingsPath, "{\"Theme\":\"Dark\",\"Language\":\"es\",\"IsMcpEnabled\":false,\"McpPort\":6001}");
        var options = new ExpenseRegistrationOptions();

        var viewModel = new SettingsViewModel(options);

        Assert.Equal((false, 15), Stored());
        Assert.Equal("Dark", SettingsPersistence.LoadSettings().Theme);
        Assert.False(viewModel.IsMcpExpenseWriteEnabled);
        Assert.Equal(15m, viewModel.McpExpenseExpiryMinutes);
        Assert.False(options.IsWriteEnabled);
        Assert.Equal(15, options.ExpiryMinutes);
    }

    [Fact]
    public void Changes_apply_at_once_and_survive_a_reload()
    {
        var options = new ExpenseRegistrationOptions();
        var viewModel = new SettingsViewModel(options);

        viewModel.IsMcpExpenseWriteEnabled = true;
        Assert.True(options.IsWriteEnabled);
        viewModel.McpExpenseExpiryMinutes = 42;
        Assert.Equal(42, options.ExpiryMinutes);

        Assert.Equal((true, 42), Stored());
        var reloaded = new SettingsViewModel(new ExpenseRegistrationOptions());
        Assert.True(reloaded.IsMcpExpenseWriteEnabled);
        Assert.Equal(42m, reloaded.McpExpenseExpiryMinutes);

        viewModel.IsMcpExpenseWriteEnabled = false;
        Assert.False(options.IsWriteEnabled);
        Assert.Equal((false, 42), Stored());
    }

    [Fact]
    public void The_permission_applies_even_if_the_settings_file_cannot_be_saved()
    {
        Directory.CreateDirectory(_settingsPath);
        var options = new ExpenseRegistrationOptions { IsWriteEnabled = true };
        var viewModel = new SettingsViewModel(options);

        viewModel.IsMcpExpenseWriteEnabled = true;
        viewModel.IsMcpExpenseWriteEnabled = false;

        Assert.False(options.IsWriteEnabled);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(60, 60)]
    [InlineData(0, null)]
    [InlineData(61, null)]
    [InlineData(-5, null)]
    public void Expiry_typed_in_Settings_stays_between_1_and_60(int typed, int? expected)
    {
        var options = new ExpenseRegistrationOptions();
        var viewModel = new SettingsViewModel(options);
        viewModel.McpExpenseExpiryMinutes = 30;

        viewModel.McpExpenseExpiryMinutes = typed;

        var value = (int)viewModel.McpExpenseExpiryMinutes;
        Assert.InRange(value, 1, 60);
        if (expected != null)
            Assert.Equal(expected, value);
        Assert.Equal(value, options.ExpiryMinutes);
        Assert.Equal(value, Stored().Item2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    [InlineData(-5)]
    public void An_out_of_range_expiry_in_the_file_is_not_used(int stored)
    {
        SettingsPersistence.SaveSettings(new AppSettings { McpExpenseExpiryMinutes = stored });
        var options = new ExpenseRegistrationOptions { ExpiryMinutes = stored };

        var viewModel = new SettingsViewModel(options);

        Assert.InRange(viewModel.McpExpenseExpiryMinutes, 1m, 60m);
        Assert.InRange(options.ExpiryMinutes, 1, 60);
    }

    // IsMcpEnabled is never changed: its setter starts the server.
    [Fact]
    public void Changing_other_settings_keeps_permission_and_expiry()
    {
        SettingsPersistence.SaveSettings(new AppSettings
        {
            Theme = "Light",
            Language = "en",
            IsMcpEnabled = false,
            IsMcpExpenseWriteEnabled = true,
            McpExpenseExpiryMinutes = 7
        });
        var viewModel = new SettingsViewModel(new ExpenseRegistrationOptions());

        var changes = new Action[]
        {
            () => viewModel.IsDark = true,
            () => viewModel.SelectedLanguage = viewModel.SupportedLanguages.Single(l => l.Code == "es"),
            () => viewModel.McpPort = 6002,
            () => viewModel.IsAiEnabled = true,
            () => viewModel.AiEndpoint = "http://ejemplo.invalid/v1",
            () => viewModel.AiModelName = "modelo-ficticio"
        };

        foreach (var change in changes)
        {
            change();
            Assert.Equal((true, 7), Stored());
        }
        Assert.Equal(6002, SettingsPersistence.LoadSettings().McpPort);
        Assert.False(SettingsPersistence.LoadSettings().IsMcpEnabled);
    }

    // ---- Expenses ----

    private ExpenseInvoiceListViewModel List()
    {
        var list = new ExpenseInvoiceListViewModel(_f.Open());
        list.LoadInvoices(_f.PropertyId);
        return list;
    }

    private void Register(decimal amount, int year = 2026, int month = 12, string concept = "Suministro Nimbo")
    {
        var proposal = _f.Await(_f.Single(amount: amount, year: year, month: month, concept: concept));
        _f.Coordinator.Accept(proposal.Id);
    }

    private static decimal[] Amounts(ExpenseInvoiceListViewModel list) => list.Invoices.Select(i => i.Amount).ToArray();

    [Fact]
    public void The_new_expense_appears_with_its_category_in_order_and_only_once()
    {
        _f.AddExpense(_f.PropertyId, "Gasto Enero", 10m, 2026, 1);
        _f.AddExpense(_f.PropertyId, "Gasto Marzo", 30m, 2026, 3);
        var list = List();

        Register(20.55m, 2026, 2);
        Register(40m, 2027, 1, "Suministro Cirro");
        list.AddNewInvoices(_f.PropertyId);
        list.AddNewInvoices(_f.PropertyId);

        Assert.Equal(new[] { 40m, 30m, 20.55m, 10m }, Amounts(list));
        Assert.All(list.Invoices, i => Assert.Equal("Electricidad", i.CategoryName));
        Assert.All(list.Invoices, i => Assert.True(i.IsChargeableToTenant));
        Assert.Equal(new[] { "Todos los años", "2027", "2026" }, list.FilterYears);
        Assert.True(list.CanExportCsv);
    }

    [Fact]
    public void The_chosen_sort_order_is_respected()
    {
        _f.AddExpense(_f.PropertyId, "Gasto A", 10m, 2026, 1);
        _f.AddExpense(_f.PropertyId, "Gasto B", 30m, 2026, 3);
        var list = List();
        list.SortCommand.Execute("Amount");

        Register(20m);
        list.AddNewInvoices(_f.PropertyId);

        Assert.Equal(new[] { 10m, 20m, 30m }, Amounts(list));
    }

    [Theory]
    [InlineData("category")]
    [InlineData("year")]
    [InlineData("search")]
    public void Filters_are_kept_and_hide_a_new_expense_that_does_not_match(string filter)
    {
        _f.Edit(db => db.ExpenseInvoices.Add(new App.Domain.ExpenseInvoice
        {
            PropertyId = _f.PropertyId, CategoryId = _f.NetId, Concept = "Fibra Boreal", Amount = 30m, Year = 2025, Month = 5
        }));
        var list = List();
        if (filter == "category")
            list.SelectedFilterCategory = list.FilterCategories.Single(c => c.Id == _f.NetId);
        else if (filter == "year")
            list.SelectedFilterYear = "2025";
        else
            list.SearchQuery = "Fibra";

        Register(45m);
        list.AddNewInvoices(_f.PropertyId);

        Assert.Equal(new[] { 30m }, Amounts(list));
        Assert.Equal(filter == "year" ? "2025" : "Todos los años", list.SelectedFilterYear);
        Assert.Equal(filter == "search" ? "Fibra" : string.Empty, list.SearchQuery);

        list.SearchQuery = string.Empty;
        list.SelectedFilterYear = "Todos los años";
        list.SelectedFilterCategory = list.FilterCategories.First();
        Assert.Equal(new[] { 45m, 30m }, Amounts(list));
    }

    [Fact]
    public void An_edit_in_progress_and_the_selection_are_kept_and_can_be_saved()
    {
        _f.AddExpense(_f.PropertyId, "Gasto Enero", 10m, 2026, 1);
        var list = List();
        var selected = list.Invoices.Single();
        list.SelectedInvoice = selected;
        list.EditConcept = "Concepto a medias";
        list.EditAmount = 12.34m;
        list.EditNotes = "Nota a medias";

        Register(45m);
        list.AddNewInvoices(_f.PropertyId);

        Assert.Same(selected, list.SelectedInvoice);
        Assert.True(list.IsEditing);
        Assert.Equal(("Concepto a medias", 12.34m, "Nota a medias"), (list.EditConcept, list.EditAmount, list.EditNotes));
        Assert.Equal(new[] { 45m, 10m }, Amounts(list));

        list.SaveInvoiceCommand.Execute(null);

        var expenses = _f.Expenses();
        Assert.Equal(2, expenses.Count);
        Assert.Equal(("Concepto a medias", 12.34m, "Nota a medias"),
            (expenses[0].Concept, expenses[0].Amount, expenses[0].Notes));
        Assert.Equal(("Suministro Nimbo", 45m), (expenses[1].Concept, expenses[1].Amount));
    }

    [Fact]
    public void A_new_expense_being_typed_is_kept_and_can_be_saved()
    {
        var list = List();
        list.NewInvoiceCommand.Execute(null);
        list.EditConcept = "Alta a medias";
        list.EditAmount = 9.99m;

        Register(45m);
        list.AddNewInvoices(_f.PropertyId);

        Assert.True(list.IsEditing);
        Assert.Equal(("Alta a medias", 9.99m), (list.EditConcept, list.EditAmount));

        list.SaveInvoiceCommand.Execute(null);

        Assert.Equal(new[] { 45m, 9.99m }, _f.Expenses().Select(e => e.Amount));
    }

    [Fact]
    public void Another_property_changes_nothing()
    {
        _f.AddExpense(_f.PropertyId, "Gasto Enero", 10m, 2026, 1);
        var list = List();
        _f.AddExpense(_f.OtherPropertyId, "Gasto Ajeno", 99m, 2026, 12);
        Register(45m);

        list.AddNewInvoices(_f.OtherPropertyId);
        list.AddNewInvoices(0);
        Assert.Equal(new[] { 10m }, Amounts(list));

        list.AddNewInvoices(_f.PropertyId);
        Assert.Equal(new[] { 45m, 10m }, Amounts(list));
    }

    // MainViewModel cannot be built here (it opens the real database), so this is the refresh that it calls.
    [Fact]
    public void Refreshing_the_dashboard_includes_the_registered_expense()
    {
        _f.AddExpense(_f.PropertyId, "Gasto Noviembre", 10m, 2026, 11);
        var dashboard = new DashboardViewModel(
            _f.Open(), () => new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        dashboard.Refresh(_f.PropertyId);
        Assert.Equal(10m, dashboard.TotalPeriodExpenses);

        Register(45.25m);
        dashboard.Refresh(_f.PropertyId);

        Assert.Equal(55.25m, dashboard.TotalPeriodExpenses);
    }
}
