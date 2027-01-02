using System;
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

// P-054: aviso de formulario abierto en otra vivienda, en Pagos y en Gastos.
public class FormFromAnotherPropertyNoticeTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly int _a, _b;

    public FormFromAnotherPropertyNoticeTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        var a = new Property { Name = "Vivienda Inventada Este" };
        var b = new Property { Name = "Vivienda Inventada Oeste" };
        var category = new ExpenseCategory { Name = "Categoría Inventada", IsChargeable = true };
        _db.AddRange(a, b, category);
        _db.SaveChanges();
        (_a, _b) = (a.Id, b.Id);

        var tenant = new Tenant { FullName = "Persona Imaginaria", PropertyId = _a };
        _db.Tenants.Add(tenant);
        _db.SaveChanges();
        var month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        _db.RentalContracts.Add(new RentalContract
        {
            PropertyId = _a, TenantId = tenant.Id, StartDate = new DateTimeOffset(month.AddMonths(-3)),
            MonthlyRent = 275.55m
        });
        _db.MonthlyPayments.Add(new MonthlyPayment
        {
            PropertyId = _a, TenantId = tenant.Id, Year = month.AddMonths(-2).Year, Month = month.AddMonths(-2).Month,
            ExpectedRentAmount = 275.55m, PaidAmount = 275.55m, Status = PaymentStatus.Paid
        });
        _db.ExpenseInvoices.Add(new ExpenseInvoice
        {
            PropertyId = _a, CategoryId = category.Id, Concept = "Recibo inventado", Year = 2025, Month = 4, Amount = 12.34m
        });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // Lo que vería un enlace de la vista: solo cambia cuando llega PropertyChanged.
    private static Func<bool> Bound(ViewModelBase vm, Func<bool> read)
    {
        var shown = read();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "IsFormFromAnotherProperty") shown = read();
        };
        return () =>
        {
            Assert.Equal(read(), shown);
            return shown;
        };
    }

    private static void OpenPayment(MonthlyPaymentListViewModel vm, string kind)
    {
        if (kind == "new") vm.NewPaymentCommand.Execute(null);
        else if (kind == "pending") vm.RegisterPendingCommand.Execute(vm.PendingPayments.First());
        else vm.SelectedItem = vm.Payments.Single();
    }

    // Criterio 3, Pagos
    [Theory]
    [InlineData("new", false)]
    [InlineData("new", true)]
    [InlineData("pending", false)]
    [InlineData("pending", true)]
    [InlineData("edit", false)]
    [InlineData("edit", true)]
    public void PaymentsNoticeFollowsTheLoadedProperty(string kind, bool noProperty)
    {
        var vm = new MonthlyPaymentListViewModel(_db);
        var notice = Bound(vm, () => vm.IsFormFromAnotherProperty);
        var other = noProperty ? 0 : _b;
        vm.LoadPayments(_a);
        Assert.False(notice());

        OpenPayment(vm, kind);
        Assert.False(notice());
        vm.LoadPayments(other);
        Assert.True(notice());
        vm.SavePaymentCommand.Execute(null);
        Assert.True(notice());
        vm.LoadPayments(_a);
        Assert.False(notice());
        vm.LoadPayments(other);
        Assert.True(notice());
        vm.CancelEditCommand.Execute(null);
        Assert.False(notice());

        vm.LoadPayments(_a);
        OpenPayment(vm, kind);
        if (kind == "new") vm.EditSelectedTenant = vm.AvailableTenants.Single();
        vm.LoadPayments(other);
        vm.LoadPayments(_a);
        vm.SavePaymentCommand.Execute(null);
        Assert.False(vm.IsEditing);
        Assert.False(notice());
        vm.LoadPayments(other);
        Assert.False(notice());
    }

    [Fact]
    public void PaymentsNoticeDisappearsWhenAFormIsOpenedInTheLoadedProperty()
    {
        var vm = new MonthlyPaymentListViewModel(_db);
        var notice = Bound(vm, () => vm.IsFormFromAnotherProperty);
        vm.LoadPayments(_a);
        OpenPayment(vm, "edit");
        vm.LoadPayments(_b);
        Assert.True(notice());

        vm.NewPaymentCommand.Execute(null);

        Assert.False(notice());
    }

    // Criterio 3, Gastos
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExpensesNoticeFollowsTheLoadedProperty(bool newForm, bool noProperty)
    {
        var vm = new ExpenseInvoiceListViewModel(_db);
        var notice = Bound(vm, () => vm.IsFormFromAnotherProperty);
        var other = noProperty ? 0 : _b;
        vm.LoadInvoices(_a);
        Assert.False(notice());

        void Open()
        {
            if (newForm)
            {
                vm.NewInvoiceCommand.Execute(null);
                vm.EditConcept = "Gasto imaginario";
                vm.EditAmount = 0.07m;
            }
            else
            {
                vm.SelectedInvoice = null;
                vm.SelectedInvoice = vm.Invoices.First();
            }
        }

        Open();
        Assert.False(notice());
        vm.LoadInvoices(other);
        Assert.True(notice());
        vm.SaveInvoiceCommand.Execute(null);
        Assert.True(notice());
        vm.LoadInvoices(_a);
        Assert.False(notice());
        vm.LoadInvoices(other);
        Assert.True(notice());
        vm.CancelEditCommand.Execute(null);
        Assert.False(notice());

        vm.LoadInvoices(_a);
        Open();
        vm.LoadInvoices(other);
        Assert.True(notice());
        vm.LoadInvoices(_a);
        vm.SaveInvoiceCommand.Execute(null);
        Assert.False(vm.IsEditing);
        Assert.False(notice());
        vm.LoadInvoices(other);
        Assert.False(notice());
    }

    private static XDocument AppFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var path = Path.Combine(new[] { directory.FullName, "src", "TenantManager.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return XDocument.Load(path);
            directory = directory.Parent;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string NoticeText(string language) =>
        Assert.Single(AppFile("Assets", "i18n", language + ".axaml").Root!.Elements(), e =>
            e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "FormFromAnotherPropertyNotice")).Value;

    // Criterio 6
    [Fact]
    public void NoticeHasADifferentTextInEachLanguage()
    {
        var spanish = NoticeText("es");
        var english = NoticeText("en");

        Assert.False(string.IsNullOrWhiteSpace(spanish));
        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.NotEqual(spanish, english);
    }

    [Theory]
    [InlineData("PaymentsView.axaml", "PaymentList")]
    [InlineData("ExpensesView.axaml", "ExpenseList")]
    public void ViewShowsTheLocalizedNoticeBoundToItsList(string view, string list)
    {
        var notice = Assert.Single(AppFile("Views", view).Descendants(), e =>
            (string?)e.Attribute("Text") == "{DynamicResource FormFromAnotherPropertyNotice}");

        Assert.Equal($"{{Binding {list}.IsFormFromAnotherProperty}}", (string?)notice.Attribute("IsVisible"));
    }
}
