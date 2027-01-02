using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

/// <summary>
/// Pagos: el estado se busca, se elige y se ordena en el idioma activo (P-049).
/// En la colección SettingsFile porque una prueba cambia el idioma guardado en los ajustes.
/// </summary>
[Collection("SettingsFile")]
public class PaymentStatusLanguageTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 3, 7);

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly string? _previousSettingsPath;
    private readonly string _tempDir;
    private readonly int _propertyId;
    private readonly int _tenantOneId;
    private readonly int _tenantTwoId;

    // Textos del idioma activo, como los ve el ViewModel.
    private readonly Dictionary<string, string> _texts = new();

    public PaymentStatusLanguageTests()
    {
        _previousSettingsPath = SettingsPersistence.SettingsFilePath;
        _tempDir = Path.Combine(Path.GetTempPath(), "tm-status-language-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SettingsPersistence.SettingsFilePath = Path.Combine(_tempDir, "settings.json");

        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        _db = new AppDbContext(_options);
        _db.Database.EnsureCreated();

        var property = new Property { Name = "Vivienda Ficticia" };
        _db.Properties.Add(property);
        _db.SaveChanges();
        _propertyId = property.Id;

        var one = new Tenant { PropertyId = _propertyId, FullName = "Persona Ficticia Uno" };
        var two = new Tenant { PropertyId = _propertyId, FullName = "Persona Ficticia Dos" };
        var room = new Room { PropertyId = _propertyId, Name = "Habitación Ficticia" };
        _db.AddRange(one, two, room);
        _db.SaveChanges();
        _tenantOneId = one.Id;
        _tenantTwoId = two.Id;

        foreach (var tenant in new[] { one, two })
        {
            _db.RentalContracts.Add(new RentalContract
            {
                PropertyId = _propertyId, TenantId = tenant.Id, RoomId = room.Id,
                StartDate = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                EndDate = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero),
                MonthlyRent = 320.45m, PaymentDay = 1
            });
        }

        _db.SaveChanges();
        UseLanguage("es");
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousSettingsPath;
        _db.Dispose();
        _connection.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ─── Regla 1: búsqueda ───────────────────────────────────────────────────

    [Theory]
    [InlineData("es", "PAGADO", PaymentStatus.Paid)]
    [InlineData("es", "págado", PaymentStatus.Paid)]
    [InlineData("es", "parcial", PaymentStatus.Partial)]
    [InlineData("es", "PÁRCIAL", PaymentStatus.Partial)]
    [InlineData("es", "paid", PaymentStatus.Paid)]
    [InlineData("es", "Partial", PaymentStatus.Partial)]
    [InlineData("en", "PAID", PaymentStatus.Paid)]
    [InlineData("en", "páid", PaymentStatus.Paid)]
    [InlineData("en", "Partial", PaymentStatus.Partial)]
    public void Search_FindsTranslatedAndInternalStatus(string language, string query, PaymentStatus expected)
    {
        UseLanguage(language);
        var vm = LoadedList();

        vm.SearchQuery = query;

        Assert.Equal(expected, Assert.Single(vm.Payments).Payment.Status);
    }

    [Theory]
    [InlineData("Pagado", PaymentStatus.Paid, "Paid")]
    [InlineData("parcial", PaymentStatus.Partial, "Partial")]
    public void LanguageChange_RepeatsTheActiveSearch(string spanish, PaymentStatus status, string internalName)
    {
        var vm = LoadedList();
        vm.SearchQuery = spanish;
        Assert.Single(vm.Payments);

        UseLanguage("en");
        vm.RefreshLanguage();
        Assert.Empty(vm.Payments);
        Assert.False(vm.CanExportCsv);

        vm.SearchQuery = internalName;
        Assert.Equal(status, Assert.Single(vm.Payments).Payment.Status);

        UseLanguage("es");
        vm.RefreshLanguage();
        Assert.Equal(status, Assert.Single(vm.Payments).Payment.Status);
        vm.SearchQuery = spanish;
        Assert.Equal(status, Assert.Single(vm.Payments).Payment.Status);
    }

    [Theory]
    [InlineData("ficticia uno", 1)]
    [InlineData("2025", 2)]
    [InlineData("4", 1)]
    [InlineData("", 2)]
    [InlineData("   ", 2)]
    [InlineData("sin coincidencia", 0)]
    public void Search_ByOtherFields_IsUnchanged(string query, int expected)
    {
        var vm = LoadedList();

        vm.SearchQuery = query;

        Assert.Equal(expected, vm.Payments.Count);
    }

    // ─── Regla 4: orden ──────────────────────────────────────────────────────

    [Fact]
    public void StatusSort_UsesVisibleTextInBothDirectionsAndFollowsLanguage()
    {
        // Textos ficticios que invierten el orden interno (Paid antes que Partial).
        _texts["PaymentPaidStatusText"] = "Zeta ficticia";
        _texts["PaymentPartialStatusText"] = "Alfa ficticia";
        var vm = LoadedList();

        vm.SortCommand.Execute("Status");
        Assert.Equal(new[] { PaymentStatus.Partial, PaymentStatus.Paid }, Statuses(vm));

        vm.SortCommand.Execute("Status");
        Assert.Equal(new[] { PaymentStatus.Paid, PaymentStatus.Partial }, Statuses(vm));

        _texts["PaymentPaidStatusText"] = "Alfa ficticia";
        _texts["PaymentPartialStatusText"] = "Zeta ficticia";
        vm.RefreshLanguage();
        Assert.Equal(new[] { PaymentStatus.Partial, PaymentStatus.Paid }, Statuses(vm));
        Assert.Equal("▼", vm.StatusSortIndicator);

        vm.SortCommand.Execute("Status");
        Assert.Equal(new[] { PaymentStatus.Paid, PaymentStatus.Partial }, Statuses(vm));
    }

    // ─── Regla 2: se guarda el mismo PaymentStatus ───────────────────────────

    [Theory]
    [InlineData("es", PaymentStatus.Paid)]
    [InlineData("es", PaymentStatus.Partial)]
    [InlineData("en", PaymentStatus.Paid)]
    [InlineData("en", PaymentStatus.Partial)]
    public void NewPayment_SavesSelectedStatus(string language, PaymentStatus status)
    {
        UseLanguage(language);
        var vm = LoadedList(seedPayments: false);
        StartNewPayment(vm);
        vm.EditStatus = status;

        vm.SavePaymentCommand.Execute(null);

        Assert.Equal(status, Assert.Single(Saved()).Status);
    }

    [Theory]
    [InlineData("es", PaymentStatus.Paid, PaymentStatus.Partial)]
    [InlineData("es", PaymentStatus.Partial, PaymentStatus.Paid)]
    [InlineData("en", PaymentStatus.Paid, PaymentStatus.Partial)]
    [InlineData("en", PaymentStatus.Partial, PaymentStatus.Paid)]
    public void EditedPayment_SavesSelectedStatus(string language, PaymentStatus from, PaymentStatus to)
    {
        UseLanguage(language);
        var vm = LoadedList();
        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Status == from);
        var id = vm.SelectedItem!.Payment.Id;
        vm.EditStatus = to;

        vm.SavePaymentCommand.Execute(null);

        Assert.Equal(to, Saved().Single(p => p.Id == id).Status);
    }

    [Fact]
    public void FormSelector_ShowsOneTranslatedTextPerStatus()
    {
        var combo = Assert.Single(XDocument.Load(AppFile("Views", "PaymentsView.axaml")).Descendants(), e =>
            (string?)e.Attribute("ItemsSource") == "{Binding PaymentList.AvailableStatuses}");
        Assert.Equal("{Binding PaymentList.EditStatus}", (string?)combo.Attribute("SelectedItem"));
        var cells = combo.Descendants().Where(e => e.Name.LocalName == "TextBlock").ToList();
        var converter = new EqualityConverter();
        var vm = LoadedList();

        Assert.Equal(Enum.GetValues<PaymentStatus>(), vm.AvailableStatuses);
        foreach (var status in vm.AvailableStatuses)
        {
            var shown = Assert.Single(cells, cell =>
            {
                var visibility = (string)cell.Attribute("IsVisible")!;
                var parameter = visibility.Split("ConverterParameter=")[1].TrimEnd('}');
                return converter.Convert(status, typeof(bool), parameter, CultureInfo.InvariantCulture) is true;
            });
            Assert.Equal($"{{DynamicResource Payment{status}StatusText}}", (string?)shown.Attribute("Text"));
        }
    }

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public void LanguageFiles_HaveATextForEveryStatus(string language)
    {
        var texts = LanguageTexts(language);

        foreach (var status in Enum.GetValues<PaymentStatus>())
            Assert.False(string.IsNullOrWhiteSpace(texts.GetValueOrDefault($"Payment{status}StatusText")));
    }

    // ─── Regla 3: la edición en curso no se pierde ───────────────────────────

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public void EditInProgress_SurvivesReloadAndLanguageChange(bool loadFirst, bool filteredOut, bool listClearsSelection)
    {
        var vm = LoadedList();
        // La lista de la vista anula la selección cuando se vacía la colección.
        if (listClearsSelection) ClearSelectionOnReset(vm);
        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Status == PaymentStatus.Paid);
        var id = vm.SelectedItem!.Payment.Id;
        ChangeForm(vm);
        if (filteredOut) vm.SearchQuery = "parcial";

        ReloadAndChangeLanguage(vm, loadFirst);

        AssertForm(vm);
        vm.SavePaymentCommand.Execute(null);

        var saved = Saved();
        Assert.Equal(2, saved.Count);
        AssertSaved(saved.Single(p => p.Id == id));
        Assert.False(vm.IsEditing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefreshLanguage_KeepsTheSelectedRow(bool listClearsSelection)
    {
        var vm = LoadedList();
        if (listClearsSelection) ClearSelectionOnReset(vm);
        var selected = vm.Payments.Single(p => p.Payment.Status == PaymentStatus.Paid);
        vm.SelectedItem = selected;
        ChangeForm(vm);

        UseLanguage("en");
        vm.RefreshLanguage();

        Assert.Same(selected, vm.SelectedItem);
        AssertForm(vm);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditedPaymentDeletedMeanwhile_IsNotRecreated(bool loadFirst)
    {
        var vm = LoadedList();
        vm.SelectedItem = vm.Payments.Single(p => p.Payment.Status == PaymentStatus.Paid);
        var id = vm.SelectedItem!.Payment.Id;
        ChangeForm(vm);
        using (var other = new AppDbContext(_options))
        {
            other.MonthlyPayments.Remove(other.MonthlyPayments.Single(p => p.Id == id));
            other.SaveChanges();
        }

        ReloadAndChangeLanguage(vm, loadFirst);
        var error = Record.Exception(() => vm.SavePaymentCommand.Execute(null));

        Assert.Null(error);
        Assert.Equal(PaymentStatus.Partial, Assert.Single(Saved()).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewPaymentBeingTyped_SurvivesReloadAndLanguageChange(bool loadFirst)
    {
        var vm = LoadedList(seedPayments: false);
        StartNewPayment(vm);
        ChangeForm(vm);

        ReloadAndChangeLanguage(vm, loadFirst);

        AssertForm(vm);
        Assert.True(vm.IsNewManualPayment);
        Assert.Equal(_tenantOneId, vm.EditSelectedTenant?.Id);
        Assert.Equal(2025, vm.EditYear);
        Assert.Equal(6, vm.EditMonth);
        vm.SavePaymentCommand.Execute(null);
        AssertSaved(Assert.Single(Saved()));
    }

    // ─── Regla 5: CSV ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, "Pagado", "Parcial")]
    [InlineData(false, "Paid", "Partial")]
    public void Csv_KeepsItsContentAndTexts(bool isSpanish, string paid, string partial)
    {
        UseLanguage(isSpanish ? "es" : "en");
        var vm = LoadedList();
        // Sin recursos se ordena por el nombre interno, como antes del cambio.
        var previous = new MonthlyPaymentListViewModel(_db, _ => null);
        previous.LoadPayments(_propertyId);
        foreach (var list in new[] { vm, previous })
        {
            list.SearchQuery = "2025";
            list.SortCommand.Execute("Status");
        }

        var content = vm.CreateCsvExport(isSpanish, Today).Content;

        Assert.Equal(previous.CreateCsvExport(isSpanish, Today).Content, content);
        var lines = Encoding.UTF8.GetString(content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains(paid, lines[1]);
        Assert.Contains(partial, lines[2]);

        // Un texto de pantalla distinto no llega al archivo.
        _texts["PaymentPaidStatusText"] = "Alfa ficticia";
        _texts["PaymentPartialStatusText"] = "Beta ficticia";
        vm.RefreshLanguage();
        Assert.Equal(content, vm.CreateCsvExport(isSpanish, Today).Content);
    }

    // ─── Aviso de cambio de idioma ───────────────────────────────────────────

    [Fact]
    public void LanguageChanged_IsRaisedOnceAfterTheNewLanguageIsSaved()
    {
        var settings = new SettingsViewModel();
        var target = settings.SupportedLanguages.First(l => l.Code != settings.SelectedLanguage.Code);
        var seen = new List<string>();
        settings.LanguageChanged += () => seen.Add(SettingsPersistence.LoadSettings().Language);

        settings.SelectedLanguage = target;
        settings.SelectedLanguage = target;

        Assert.Equal(new[] { target.Code }, seen);
    }

    // ─── Apoyo ───────────────────────────────────────────────────────────────

    private void UseLanguage(string language)
    {
        _texts.Clear();
        foreach (var (key, value) in LanguageTexts(language))
            _texts[key] = value;
    }

    private MonthlyPaymentListViewModel LoadedList(bool seedPayments = true)
    {
        if (seedPayments && !_db.MonthlyPayments.Any())
        {
            _db.MonthlyPayments.AddRange(
                new MonthlyPayment
                {
                    PropertyId = _propertyId, TenantId = _tenantOneId, Year = 2025, Month = 3,
                    ExpectedRentAmount = 320.45m, PaidAmount = 320.45m, Status = PaymentStatus.Paid
                },
                new MonthlyPayment
                {
                    PropertyId = _propertyId, TenantId = _tenantTwoId, Year = 2025, Month = 4,
                    ExpectedRentAmount = 320.45m, PaidAmount = 100.10m, Status = PaymentStatus.Partial
                });
            _db.SaveChanges();
        }

        var vm = new MonthlyPaymentListViewModel(_db, key => _texts.GetValueOrDefault(key));
        vm.LoadPayments(_propertyId);
        return vm;
    }

    private void StartNewPayment(MonthlyPaymentListViewModel vm)
    {
        vm.NewPaymentCommand.Execute(null);
        vm.EditYear = 2025;
        vm.EditMonth = 6;
        vm.EditSelectedTenant = vm.AvailableTenants.Single(t => t.Id == _tenantOneId);
    }

    private static readonly DateTimeOffset NewDate = new(new DateTime(2025, 7, 9));

    private static void ChangeForm(MonthlyPaymentListViewModel vm)
    {
        vm.EditStatus = PaymentStatus.Partial;
        vm.EditPaidAmount = 123.45m;
        vm.EditPaidDate = NewDate;
        vm.EditNotes = "Nota ficticia";
    }

    private static void AssertForm(MonthlyPaymentListViewModel vm)
    {
        Assert.True(vm.IsEditing);
        Assert.Equal(PaymentStatus.Partial, vm.EditStatus);
        Assert.Equal(123.45m, vm.EditPaidAmount);
        Assert.Equal(NewDate, vm.EditPaidDate);
        Assert.Equal("Nota ficticia", vm.EditNotes);
    }

    private static void AssertSaved(MonthlyPayment payment)
    {
        Assert.Equal(PaymentStatus.Partial, payment.Status);
        Assert.Equal(123.45m, payment.PaidAmount);
        Assert.Equal(NewDate.DateTime, payment.PaidDate);
        Assert.Equal("Nota ficticia", payment.Notes);
    }

    private void ReloadAndChangeLanguage(MonthlyPaymentListViewModel vm, bool loadFirst)
    {
        if (loadFirst) vm.LoadPayments(_propertyId);
        UseLanguage("en");
        vm.RefreshLanguage();
        if (!loadFirst) vm.LoadPayments(_propertyId);
    }

    private static void ClearSelectionOnReset(MonthlyPaymentListViewModel vm) =>
        vm.Payments.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) vm.SelectedItem = null;
        };

    private List<MonthlyPayment> Saved()
    {
        using var other = new AppDbContext(_options);
        return other.MonthlyPayments.AsNoTracking().ToList();
    }

    private static PaymentStatus[] Statuses(MonthlyPaymentListViewModel vm) =>
        vm.Payments.Select(p => p.Payment.Status).ToArray();

    private static Dictionary<string, string> LanguageTexts(string language)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(AppFile("Assets", "i18n", language + ".axaml")).Root!.Elements()
            .Where(e => e.Attribute(x + "Key") != null)
            .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value);
    }

    private static string AppFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(new[] { dir.FullName, "src", "TenantManager.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException($"App file not found: {string.Join('/', parts)}");
    }
}
