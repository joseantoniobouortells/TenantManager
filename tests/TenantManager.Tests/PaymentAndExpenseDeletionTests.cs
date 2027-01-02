using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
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

// P-061, regla 2: borrado de uno o varios pagos con confirmación.
public class PaymentDeletionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly MonthlyPaymentListViewModel _vm;
    private readonly int _a, _b, _first, _second, _third, _elsewhere, _tenantWithoutPayments;

    public PaymentDeletionTests()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using (var db = new AppDbContext(_options))
        {
            db.Database.EnsureCreated();
            var a = new Property { Name = "Vivienda Supuesta Uno" };
            var b = new Property { Name = "Vivienda Supuesta Dos" };
            db.AddRange(a, b);
            db.SaveChanges();
            var tenant = new Tenant { PropertyId = a.Id, FullName = "Persona Supuesta Uno" };
            var free = new Tenant { PropertyId = a.Id, FullName = "Persona Supuesta Dos" };
            var other = new Tenant { PropertyId = b.Id, FullName = "Persona Supuesta Tres" };
            db.AddRange(tenant, free, other);
            db.SaveChanges();

            MonthlyPayment Payment(int property, int tenantId, int month, decimal paid) => new()
            {
                PropertyId = property, TenantId = tenantId, Year = 2025, Month = month, ExpectedRentAmount = 300.25m,
                PaidAmount = paid, Status = PaymentStatus.Paid, PaidDate = new DateTime(2025, month, 3)
            };
            var first = Payment(a.Id, tenant.Id, 1, 310.32m);
            var second = Payment(a.Id, tenant.Id, 2, 300.25m);
            var third = Payment(a.Id, tenant.Id, 3, 280.10m);
            var elsewhere = Payment(b.Id, other.Id, 1, 300.25m);
            db.AddRange(first, second, third, elsewhere);
            // El formulario de un pago nuevo solo ofrece inquilinos con contrato.
            db.Add(new RentalContract
            {
                PropertyId = a.Id, TenantId = free.Id, StartDate = new DateTimeOffset(new DateTime(2025, 1, 1)),
                MonthlyRent = 150.15m
            });
            db.SaveChanges();
            (_a, _b, _tenantWithoutPayments) = (a.Id, b.Id, free.Id);
            (_first, _second, _third, _elsewhere) = (first.Id, second.Id, third.Id, elsewhere.Id);
        }

        _db = new AppDbContext(_options);
        _vm = new MonthlyPaymentListViewModel(_db);
        _vm.LoadPayments(_a);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private PaymentDisplayItem Item(int id) => _vm.Payments.Single(p => p.Payment.Id == id);

    private int[] Stored()
    {
        using var db = new AppDbContext(_options);
        return db.MonthlyPayments.AsNoTracking().Select(p => p.Id).OrderBy(id => id).ToArray();
    }

    private int[] All => new[] { _first, _second, _third, _elsewhere };

    private void Sql(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Confirm() => _vm.ConfirmDeletePaymentCommand.Execute(null);

    // "fila": botón de la fila; "supr": tecla Supr o Retroceso, que llama a DeletePayments.
    private int[] Ask(string way)
    {
        switch (way)
        {
            case "fila":
                _vm.DeletePaymentCommand.Execute(Item(_second));
                return new[] { _second };
            case "supr":
                _vm.DeletePayments(new[] { Item(_second) });
                return new[] { _second };
            default:
                _vm.DeletePayments(new[] { Item(_first), Item(_third) });
                return new[] { _first, _third };
        }
    }

    public static TheoryData<string> Ways => new() { "fila", "supr", "varios" };

    [Theory]
    [MemberData(nameof(Ways))]
    public void NothingIsDeletedUntilConfirmed(string way)
    {
        var chosen = Ask(way);

        Assert.True(_vm.IsConfirmingDeletePayment);
        Assert.False(_vm.IsMainContentEnabled);
        Assert.Equal(chosen.Length, _vm.PaymentsToDeleteCount);
        Assert.Equal(All, Stored());

        Confirm();
        Confirm();

        Assert.Equal(All.Except(chosen), Stored());
        Assert.False(_vm.IsConfirmingDeletePayment);
        Assert.False(_vm.HasDeleteError);
        Assert.DoesNotContain(_vm.Payments, p => chosen.Contains(p.Payment.Id));
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void CancellingDeletesNothing(string way)
    {
        Ask(way);

        _vm.CancelDeletePaymentCommand.Execute(null);
        Confirm();

        Assert.False(_vm.IsConfirmingDeletePayment);
        Assert.Equal(All, Stored());
    }

    [Fact]
    public void AnEmptySelectionAsksNothing()
    {
        _vm.DeletePayments(Array.Empty<PaymentDisplayItem>());

        Assert.False(_vm.IsConfirmingDeletePayment);
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void ConfirmingAfterReloadingTheSamePropertyDeletes(string way)
    {
        _vm.Payments.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) _vm.SelectedItem = null;
        };
        var chosen = Ask(way);

        _vm.LoadPayments(_a);
        Assert.True(_vm.IsConfirmingDeletePayment);
        var error = Record.Exception(Confirm);

        Assert.Null(error);
        Assert.Equal(All.Except(chosen), Stored());
    }

    [Theory]
    [InlineData("fila", false)]
    [InlineData("fila", true)]
    [InlineData("varios", false)]
    [InlineData("varios", true)]
    public void ChangingPropertyClosesTheConfirmation(string way, bool noProperty)
    {
        Ask(way);

        _vm.LoadPayments(noProperty ? 0 : _b);
        Assert.False(_vm.IsConfirmingDeletePayment);
        Confirm();
        _vm.LoadPayments(_a);
        Confirm();

        Assert.Equal(All, Stored());
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void SelectingAnotherRowClosesTheConfirmation(string way)
    {
        Ask(way);

        _vm.SelectedItem = Item(_third);
        Assert.False(_vm.IsConfirmingDeletePayment);
        Confirm();

        Assert.Equal(All, Stored());
    }

    [Theory]
    [MemberData(nameof(Ways))]
    public void RefreshingThePaymentsClosesTheConfirmation(string way)
    {
        Ask(way);

        _vm.RefreshPayments(_a);
        Assert.False(_vm.IsConfirmingDeletePayment);
        Confirm();

        Assert.Equal(All, Stored());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailureOnOneOfSeveralDeletesNoneAndCanBeRetried(bool formOpenOnOneOfThem)
    {
        if (formOpenOnOneOfThem)
        {
            _vm.SelectedItem = Item(_first);
            _vm.EditNotes = "nota sin guardar";
        }
        _vm.DeletePayments(new[] { Item(_first), Item(_second), Item(_third) });
        Sql($"CREATE TRIGGER p061 BEFORE DELETE ON MonthlyPayments WHEN OLD.Id = {_second} BEGIN SELECT RAISE(ABORT, 'p061'); END");

        var error = Record.Exception(Confirm);
        Sql("DROP TRIGGER p061");

        Assert.Null(error);
        Assert.Equal(All, Stored());
        Assert.True(_vm.HasDeleteError);
        Assert.True(_vm.IsConfirmingDeletePayment);
        Assert.Equal(3, _vm.PaymentsToDeleteCount);
        Assert.Equal(formOpenOnOneOfThem, _vm.IsEditing);
        if (formOpenOnOneOfThem) Assert.Equal("nota sin guardar", _vm.EditNotes);
        Assert.All(_db.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Unchanged, e.State));
        Assert.Equal(0, _db.SaveChanges());
        Assert.Equal(All, Stored());

        Confirm();

        Assert.Equal(new[] { _elsewhere }, Stored());
        Assert.False(_vm.HasDeleteError);
        Assert.False(_vm.IsConfirmingDeletePayment);
        Assert.False(_vm.IsEditing);
    }

    [Fact]
    public void CancellingAfterAFailureClearsTheNoticeAndALaterSaveDeletesNothing()
    {
        _vm.DeletePayments(new[] { Item(_first), Item(_second) });
        Sql("CREATE TRIGGER p061 BEFORE DELETE ON MonthlyPayments BEGIN SELECT RAISE(ABORT, 'p061'); END");
        Confirm();
        Sql("DROP TRIGGER p061");

        _vm.CancelDeletePaymentCommand.Execute(null);
        Assert.False(_vm.HasDeleteError);

        // Otra acción que guarda en el mismo contexto.
        _vm.SelectedItem = Item(_third);
        _vm.EditNotes = "guardado posterior";
        _vm.SavePaymentCommand.Execute(null);

        Assert.Equal(All, Stored());
        using var db = new AppDbContext(_options);
        Assert.Equal("guardado posterior", db.MonthlyPayments.Find(_third)!.Notes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PaymentsAlreadyDeletedElsewhereGiveNoError(bool all, bool reload)
    {
        _vm.DeletePayments(new[] { Item(_first), Item(_second) });
        using (var db = new AppDbContext(_options))
        {
            db.Remove(db.MonthlyPayments.Find(_first)!);
            if (all) db.Remove(db.MonthlyPayments.Find(_second)!);
            db.SaveChanges();
        }
        if (reload) _vm.LoadPayments(_a);

        var error = Record.Exception(Confirm);

        Assert.Null(error);
        Assert.False(_vm.HasDeleteError);
        Assert.False(_vm.IsConfirmingDeletePayment);
        Assert.Equal(new[] { _third, _elsewhere }, Stored());
        Assert.Equal(new[] { _third }, _vm.Payments.Select(p => p.Payment.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingOtherPaymentsKeepsTheTypedForm(bool newPayment)
    {
        if (newPayment)
        {
            _vm.NewPaymentCommand.Execute(null);
            _vm.EditSelectedTenant = _vm.AvailableTenants.Single(t => t.Id == _tenantWithoutPayments);
        }
        else
        {
            _vm.SelectedItem = Item(_first);
        }
        _vm.EditPaidAmount = 123.45m;
        _vm.EditNotes = "escrito a mano";

        _vm.DeletePayments(new[] { Item(_second), Item(_third) });
        Confirm();

        Assert.Equal(new[] { _first, _elsewhere }, Stored());
        Assert.True(_vm.IsEditing);
        Assert.Equal(123.45m, _vm.EditPaidAmount);
        Assert.Equal("escrito a mano", _vm.EditNotes);

        _vm.SavePaymentCommand.Execute(null);

        Assert.False(_vm.IsEditing);
        using var db = new AppDbContext(_options);
        var saved = db.MonthlyPayments.AsNoTracking().Single(p => p.Notes == "escrito a mano");
        Assert.Equal(123.45m, saved.PaidAmount);
        if (!newPayment) Assert.Equal(_first, saved.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingTheEditedPaymentClosesItsForm(bool amongSeveral)
    {
        _vm.SelectedItem = Item(_second);
        var items = amongSeveral ? new[] { Item(_first), Item(_second) } : new[] { Item(_second) };
        var chosen = items.Select(i => i.Payment.Id).ToArray();

        _vm.DeletePayments(items);
        Confirm();

        Assert.False(_vm.IsEditing);
        Assert.Null(_vm.SelectedItem);
        _vm.SavePaymentCommand.Execute(null);
        Assert.Equal(All.Except(chosen), Stored());
    }

    // TryDelete con varias coincidencias, una y ninguna.

    [Fact]
    public void TryDeleteRemovesEveryMatchAndOnlyThem()
    {
        using var db = new AppDbContext(_options);

        Assert.True(db.TryDelete<MonthlyPayment>(p => p.PropertyId == _a && p.Month >= 2));

        Assert.Equal(new[] { _first, _elsewhere }, Stored());
    }

    [Fact]
    public void TryDeleteRemovesASingleMatch()
    {
        using var db = new AppDbContext(_options);

        Assert.True(db.TryDelete<MonthlyPayment>(p => p.Id == _second));

        Assert.Equal(new[] { _first, _third, _elsewhere }, Stored());
    }

    [Fact]
    public void TryDeleteWithoutMatchesSucceedsAndDeletesNothing()
    {
        using var db = new AppDbContext(_options);

        Assert.True(db.TryDelete<MonthlyPayment>(p => p.Id == -1));

        Assert.Equal(All, Stored());
    }

    [Fact]
    public void TryDeleteThatFailsOnOneMatchDeletesNoneAndLeavesNothingPending()
    {
        using var db = new AppDbContext(_options);
        var tracked = db.MonthlyPayments.ToList();
        Sql($"CREATE TRIGGER p061 BEFORE DELETE ON MonthlyPayments WHEN OLD.Id = {_third} BEGIN SELECT RAISE(ABORT, 'p061'); END");

        Assert.False(db.TryDelete<MonthlyPayment>(p => p.PropertyId == _a));
        Sql("DROP TRIGGER p061");

        Assert.Equal(All, Stored());
        Assert.All(tracked, p => Assert.Equal(EntityState.Unchanged, db.Entry(p).State));
        Assert.Equal(0, db.SaveChanges());
    }
}

// P-061, reglas 3 a 5: formulario de Gastos, formulario de categoría y avisos.
public class ExpenseDeletionAndCategoryTests : IDisposable
{
    private readonly List<IDisposable> _sections = new();

    public void Dispose() => _sections.ForEach(s => s.Dispose());

    private (InvoiceSection Section, ExpenseInvoiceListViewModel Vm) Invoices()
    {
        var section = new InvoiceSection();
        _sections.Add(section);
        return (section, section.As<ExpenseInvoiceListViewModel>());
    }

    private (CategorySection Section, ExpenseInvoiceListViewModel Vm) Categories()
    {
        var section = new CategorySection();
        _sections.Add(section);
        return (section, section.As<ExpenseInvoiceListViewModel>());
    }

    private static void FormButton(ExpenseInvoiceListViewModel vm) => vm.DeleteInvoiceCommand.Execute(null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFormButtonAsksAndDeletesTheOpenExpense(bool reload)
    {
        var (s, vm) = Invoices();
        s.SimulateListClear();
        var before = s.Rows();
        s.StartEdit();
        if (reload) s.Reload();

        FormButton(vm);

        Assert.True(vm.IsConfirmingDeleteInvoice);
        Assert.Equal(before.Count, s.Rows().Count);
        s.Confirm();
        Assert.Equal(before.Keys.Where(id => id != s.TargetId).OrderBy(id => id), s.Rows().Keys.OrderBy(id => id));
        Assert.False(vm.IsConfirmingDeleteInvoice);
        Assert.False(vm.IsEditing);
    }

    [Fact]
    public void CancellingTheFormButtonKeepsWhatWasTyped()
    {
        var (s, vm) = Invoices();
        var before = s.Rows();
        s.StartEdit();
        s.Type();

        FormButton(vm);
        s.CancelDelete();
        s.Confirm();

        s.AssertFormKept();
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Theory]
    [InlineData("nuevo")]
    [InlineData("nuevo tras editar")]
    [InlineData("otra vivienda")]
    [InlineData("formulario cerrado")]
    [InlineData("sin abrir")]
    public void TheFormButtonDoesNothingWithoutAStoredExpenseOfTheLoadedProperty(string situation)
    {
        var (s, vm) = Invoices();
        var before = s.Rows();
        switch (situation)
        {
            case "nuevo":
                s.StartNew();
                break;
            case "nuevo tras editar":
                s.StartEdit();
                s.StartNew();
                break;
            case "otra vivienda":
                s.StartEdit();
                s.ChangeProperty();
                break;
            case "formulario cerrado":
                s.StartEdit();
                s.CancelForm();
                break;
        }

        FormButton(vm);

        Assert.False(vm.IsConfirmingDeleteInvoice);
        s.Confirm();
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Fact]
    public void ChangingPropertyClosesTheConfirmationOfTheFormButton()
    {
        var (s, vm) = Invoices();
        var before = s.Rows();
        s.StartEdit();
        FormButton(vm);

        s.ChangeProperty();
        Assert.False(vm.IsConfirmingDeleteInvoice);
        s.Confirm();

        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));
    }

    [Fact]
    public void IsEditingExistingCategoryFollowsTheOpenFormAndNotifies()
    {
        var (s, vm) = Categories();
        var changes = new List<string?>();
        ((INotifyPropertyChanged)vm).PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        s.StartNew();
        Assert.False(vm.IsEditingExistingCategory);
        s.CancelForm();

        s.StartEdit();
        Assert.True(vm.IsEditingExistingCategory);
        Assert.Contains(nameof(vm.IsEditingExistingCategory), changes);
        Assert.Contains(nameof(vm.CategoryOverlayTitle), changes);
        s.CancelForm();

        changes.Clear();
        s.StartNew();
        Assert.False(vm.IsEditingExistingCategory);
        Assert.Contains(nameof(vm.IsEditingExistingCategory), changes);
        Assert.Contains(nameof(vm.CategoryOverlayTitle), changes);
    }

    [Theory]
    [InlineData("cerrar")]
    [InlineData("editar de nuevo")]
    [InlineData("crear")]
    public void TheCategoryInUseNoticeShowsItsCountAndClears(string then)
    {
        var (s, vm) = Categories();
        var before = s.Rows();
        vm.EditCategory = vm.AvailableCategories.Single(c => c.Name == "Categoría Inventada A");
        vm.StartEditCategoryCommand.Execute(null);

        vm.DeleteCategoryCommand.Execute(null);

        Assert.True(vm.HasCategoryInUseError);
        Assert.Equal(2, vm.CategoryUsageCount);
        Assert.False(vm.HasCategoryDeleteError);
        Assert.True(vm.IsManagingCategory);
        Assert.Equal(before.OrderBy(r => r.Key), s.Rows().OrderBy(r => r.Key));

        if (then == "cerrar") vm.CancelNewCategoryCommand.Execute(null);
        else if (then == "editar de nuevo") vm.StartEditCategoryCommand.Execute(null);
        else vm.StartNewCategoryCommand.Execute(null);

        Assert.False(vm.HasCategoryInUseError);
        Assert.Equal(0, vm.CategoryUsageCount);
    }

    private static XDocument AppFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(new[] { directory.FullName, "src", "TenantManager.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string Text(string language, string key) => Assert.Single(
        AppFile("Assets", "i18n", language + ".axaml").Root!.Elements(),
        e => e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == key)).Value;

    [Theory]
    [InlineData("CategoryInUseNotice")]
    [InlineData("CategoryUsageCountLabel")]
    [InlineData("PaymentsToDeleteLabel")]
    [InlineData("CategoryDeleteFailedNotice")]
    public void TheNewTextsExistInBothLanguages(string key)
    {
        Assert.False(string.IsNullOrWhiteSpace(Text("es", key)));
        Assert.False(string.IsNullOrWhiteSpace(Text("en", key)));
        Assert.NotEqual(Text("es", key), Text("en", key));
    }

    // El aviso presenta la causa como posible, no como comprobada.
    [Theory]
    [InlineData("es", "puede que")]
    [InlineData("en", "may be")]
    public void TheCategoryFailureNoticeDoesNotStateACause(string language, string hedge) =>
        Assert.Contains(hedge, Text(language, "CategoryDeleteFailedNotice"));

    [Fact]
    public void TheCategoryDeleteButtonBindsAnExistingProperty()
    {
        var button = Assert.Single(AppFile("Views", "ExpensesView.axaml").Descendants(),
            e => (string?)e.Attribute("Command") == "{Binding ExpenseList.DeleteCategoryCommand}");

        Assert.Equal("{Binding ExpenseList.IsEditingExistingCategory}", (string?)button.Attribute("IsVisible"));
        Assert.Equal(typeof(bool),
            typeof(ExpenseInvoiceListViewModel).GetProperty("IsEditingExistingCategory")?.PropertyType);
    }

    [Theory]
    [InlineData("ExpensesView", "ExpenseList.HasCategoryInUseError", typeof(ExpenseInvoiceListViewModel))]
    [InlineData("ExpensesView", "ExpenseList.CategoryUsageCount", typeof(ExpenseInvoiceListViewModel))]
    [InlineData("PaymentsView", "PaymentList.PaymentsToDeleteCount", typeof(MonthlyPaymentListViewModel))]
    [InlineData("PaymentsView", "PaymentList.HasDeleteError", typeof(MonthlyPaymentListViewModel))]
    public void TheViewBindsAnExistingProperty(string view, string property, Type type)
    {
        Assert.Contains(AppFile("Views", view + ".axaml").Descendants().Attributes(),
            a => a.Value == $"{{Binding {property}}}");
        Assert.NotNull(type.GetProperty(property.Split('.')[1]));
    }
}
