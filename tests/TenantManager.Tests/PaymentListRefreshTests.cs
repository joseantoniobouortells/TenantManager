using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;

namespace TenantManager.Tests;

/// <summary>P-053: the Payments list when a payment is registered by another context.</summary>
public class PaymentListRefreshTests : IDisposable
{
    private readonly PaymentFixture _f = new();

    public void Dispose() => _f.Dispose();

    private MonthlyPaymentListViewModel List()
    {
        var list = new MonthlyPaymentListViewModel(_f.Db.Open(), _ => null);
        list.LoadPayments(_f.PropertyId);
        return list;
    }

    private static PaymentDisplayItem Item(MonthlyPaymentListViewModel list, int id) =>
        list.Payments.Single(p => p.Payment.Id == id);

    private static void Save(MonthlyPaymentListViewModel list) => list.SavePaymentCommand.Execute(null);

    [Fact]
    public void Refresh_keeps_the_open_form_selection_search_and_order_and_shows_the_new_payment()
    {
        var january = _f.AddPayment(1, 320m, PaymentStatus.Paid);
        var march = _f.AddPayment(3, 100.50m);
        var list = List();
        list.SortCommand.Execute("Month");
        list.SearchQuery = "2026";
        list.SelectedItem = Item(list, march);
        list.EditNotes = "Nota a medias";
        list.EditPaidAmount = 111.11m;

        _f.Register(_f.Request(25.25m, month: 2));
        list.RefreshPayments(_f.PropertyId);

        Assert.Equal(new[] { 1, 2, 3 }, list.Payments.Select(p => p.Payment.Month));
        Assert.Equal("2026", list.SearchQuery);
        Assert.Equal("▲", list.MonthSortIndicator);
        Assert.True(list.IsEditing);
        Assert.Equal(march, list.SelectedItem!.Payment.Id);
        Assert.Contains(list.SelectedItem, list.Payments);
        Assert.Equal(("Nota a medias", 111.11m), (list.EditNotes, list.EditPaidAmount));
        Assert.False(list.IsEditedPaymentChanged);
        Assert.DoesNotContain(list.PendingPayments, p => p.Year == 2026 && p.Month == 2);

        Save(list);

        Assert.False(list.IsEditing);
        Assert.Equal(new[] { 320m, 111.11m, 25.25m }, _f.Payments().Select(p => p.PaidAmount));
        Assert.Equal(january, _f.Payments()[0].Id);
    }

    [Fact]
    public void Refresh_of_another_property_or_none_changes_nothing()
    {
        var id = _f.AddPayment(3, 100m);
        var list = List();
        list.SelectedItem = Item(list, id);
        var before = Item(list, id);
        _f.Register(_f.Request(25m, month: 2));

        list.RefreshPayments(_f.Db.OtherPropertyId);
        list.RefreshPayments(0);

        Assert.Same(before, Assert.Single(list.Payments));
        Assert.True(list.IsEditing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_partial_completed_by_a_registration_is_not_overwritten_by_the_open_form(bool refreshed)
    {
        var id = _f.AddPayment(12, 100.10m);
        var list = List();
        list.SelectedItem = Item(list, id);
        list.EditNotes = "Nota escrita en el formulario";

        _f.Register(_f.Request(50.05m));
        var registered = _f.Snapshot();
        if (refreshed)
        {
            list.RefreshPayments(_f.PropertyId);
            Assert.True(list.IsEditedPaymentChanged);
        }
        Save(list);
        Save(list);

        Assert.Equal(registered, _f.Snapshot());
        Assert.True(list.IsEditing);
        Assert.True(list.IsEditedPaymentChanged);
        Assert.Equal("Nota escrita en el formulario", list.EditNotes);

        list.CancelEditCommand.Execute(null);
        Assert.False(list.IsEditedPaymentChanged);
        list.SelectedItem = Item(list, id);
        Assert.Equal(150.15m, list.EditPaidAmount);
        list.EditNotes = "Nota final";
        Save(list);

        Assert.False(list.IsEditing);
        var stored = Assert.Single(_f.Payments());
        Assert.Equal((150.15m, "Nota final"), (stored.PaidAmount, stored.Notes));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("new")]
    public void A_new_form_of_the_same_month_gives_an_error_without_duplicate_or_loss(string kind)
    {
        var list = List();
        if (kind == "pending")
        {
            list.RegisterPendingCommand.Execute(list.PendingPayments.Single(p => p.Year == 2026 && p.Month == 12));
        }
        else
        {
            list.NewPaymentCommand.Execute(null);
            list.EditYear = 2026;
            list.EditMonth = 12;
            list.EditSelectedTenant = list.AvailableTenants.Single(t => t.Id == _f.TenantId);
        }
        list.EditNotes = "Nota del formulario";

        _f.Register(_f.Request(50.05m));
        var registered = _f.Snapshot();
        list.RefreshPayments(_f.PropertyId);
        Save(list);

        Assert.Equal(registered, _f.Snapshot());
        Assert.True(list.IsEditing);
        Assert.True(list.HasSaveError);
        Assert.Equal("Nota del formulario", list.EditNotes);

        // The failed attempt leaves nothing behind that a later save could write.
        list.EditMonth = 11;
        Save(list);
        Assert.Equal(new[] { 12, 11 }, _f.Payments().Select(p => p.Month));
        Assert.Equal(registered.Single(), _f.Snapshot().First());
    }

    [Theory]
    [InlineData("UPDATE MonthlyPayments SET PaidDate = '2026-12-05 13:45:33.1234567'")]
    [InlineData("UPDATE MonthlyPayments SET PaidDate = NULL")]
    [InlineData("UPDATE MonthlyPayments SET PaidAmount = '320', ExpectedRentAmount = '320.00'")]
    [InlineData("UPDATE MonthlyPayments SET PaidAmount = '320.00', ExpectedRentAmount = '320.0', ExpectedExpenseAmount = '0'")]
    [InlineData("UPDATE MonthlyPayments SET PaidAmount = '100.5'")]
    [InlineData("UPDATE MonthlyPayments SET Notes = NULL")]
    [InlineData("UPDATE MonthlyPayments SET Notes = ''")]
    [InlineData("UPDATE MonthlyPayments SET Notes = '  con espacios  '")]
    [InlineData("UPDATE MonthlyPayments SET Status = 0")]
    [InlineData("UPDATE MonthlyPayments SET Status = 3")]
    [InlineData("UPDATE MonthlyPayments SET Status = 4")]
    public void Saving_without_external_changes_never_warns(string stored)
    {
        var id = _f.AddPayment(12, 100m, date: new DateTime(2026, 12, 3), notes: "Nota");
        _f.Db.Sql(stored);
        var list = List();

        // Directly, and after changing property and coming back.
        foreach (var switchProperty in new[] { false, true })
        {
            list.SelectedItem = Item(list, id);
            if (switchProperty)
            {
                list.LoadPayments(_f.Db.OtherPropertyId);
                list.LoadPayments(_f.PropertyId);
                list.RefreshPayments(_f.PropertyId);
            }
            Assert.False(list.IsEditedPaymentChanged);

            Save(list);

            Assert.False(list.IsEditedPaymentChanged);
            Assert.False(list.HasSaveError);
            Assert.False(list.IsEditing);
        }
    }

    [Fact]
    public void A_registration_made_while_another_property_was_shown_is_detected_on_return()
    {
        var id = _f.AddPayment(12, 100m);
        var list = List();
        list.SelectedItem = Item(list, id);
        list.LoadPayments(_f.Db.OtherPropertyId);

        _f.Register(_f.Request(50m));
        var registered = _f.Snapshot();
        list.RefreshPayments(_f.PropertyId);
        Save(list);
        Assert.Equal(registered, _f.Snapshot());

        list.LoadPayments(_f.PropertyId);
        Assert.True(list.IsEditedPaymentChanged);
        Save(list);
        Assert.Equal(registered, _f.Snapshot());
    }

    [Fact]
    public void A_registration_of_another_month_does_not_block_the_open_form()
    {
        var id = _f.AddPayment(11, 100m);
        var list = List();
        list.SelectedItem = Item(list, id);
        list.EditPaidAmount = 120.20m;

        _f.Register(_f.Request(50m));
        Save(list);

        Assert.False(list.IsEditedPaymentChanged);
        Assert.Equal(new[] { 120.20m, 50m }, _f.Payments().Select(p => p.PaidAmount));
    }

    [Fact]
    public void A_pending_delete_confirmation_is_cancelled_by_the_refresh()
    {
        var id = _f.AddPayment(12, 100m);
        var list = List();
        list.DeletePaymentCommand.Execute(Item(list, id));
        _f.Register(_f.Request(50m));

        list.RefreshPayments(_f.PropertyId);
        list.ConfirmDeletePaymentCommand.Execute(null);

        Assert.False(list.IsConfirmingDeletePayment);
        Assert.Equal(150m, Assert.Single(_f.Payments()).PaidAmount);
    }

    private const string SaveFailed = "No se ha podido guardar el pago. Inténtalo de nuevo.";
    private const string SaveFailedEnglish = "The payment could not be saved. Try again.";
    private const string Duplicate = "Ya existe un pago registrado para este inquilino en ese mes y año.";

    // A file in the fixture's temporary folder: two connections must compete for its lock. One second of timeout.
    private string ShortTimeout =>
        $"Data Source={Path.Combine(_f.Db.Dir, "test.db")};Pooling=False;Default Timeout=1";

    /// <summary>A list with an open form of the given kind, with values that have cents.</summary>
    private MonthlyPaymentListViewModel Form(string kind, Func<string, string?>? findText = null)
    {
        var id = kind == "edit" ? _f.AddPayment(12, 100.10m, date: new DateTime(2026, 12, 3), notes: "Nota") : 0;
        var list = new MonthlyPaymentListViewModel(new AppDbContext(ShortTimeout), findText);
        list.LoadPayments(_f.PropertyId);
        if (kind == "edit")
        {
            list.SelectedItem = Item(list, id);
        }
        else if (kind == "pending")
        {
            list.RegisterPendingCommand.Execute(list.PendingPayments.Single(p => p.Year == 2026 && p.Month == 12));
        }
        else
        {
            list.NewPaymentCommand.Execute(null);
            list.EditYear = 2026;
            list.EditMonth = 12;
            list.EditSelectedTenant = list.AvailableTenants.Single(t => t.Id == _f.TenantId);
        }
        list.EditPaidAmount = 123.45m;
        list.EditStatus = PaymentStatus.Partial;
        list.EditNotes = "Nota del formulario";
        return list;
    }

    private static object Values(MonthlyPaymentListViewModel list) => (
        list.EditSelectedTenant?.Id, list.EditYear, list.EditMonth, list.EditExpectedRentAmount,
        list.EditExpectedExpenseAmount, list.EditPaidAmount, list.EditStatus, list.EditPaidDate, list.EditNotes,
        list.IsEditingExisting, list.IsNewManualPayment, list.IsRegisteringPending);

    private static void AssertFailedKeepingForm(MonthlyPaymentListViewModel list, object values, string message)
    {
        Assert.Equal(message, list.SaveErrorMessage);
        Assert.True(list.HasSaveError);
        Assert.True(list.IsEditing);
        Assert.Equal(values, Values(list));
    }

    private void AssertSavedOnce(MonthlyPaymentListViewModel list)
    {
        Assert.False(list.IsEditing);
        Assert.False(list.HasSaveError);
        var stored = Assert.Single(_f.Payments());
        Assert.Equal((12, 123.45m, "Nota del formulario"), (stored.Month, stored.PaidAmount, stored.Notes));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("pending")]
    [InlineData("edit")]
    public void A_busy_database_keeps_the_form_and_a_later_save_does_not_duplicate(string kind)
    {
        var list = Form(kind);
        var values = Values(list);
        var before = _f.Snapshot();

        using (var other = new SqliteConnection(ShortTimeout))
        {
            other.Open();
            using var lockHolder = other.BeginTransaction(deferred: false);
            Save(list);
            AssertFailedKeepingForm(list, values, SaveFailed);
            Save(list);
            AssertFailedKeepingForm(list, values, SaveFailed);
        }
        Assert.Equal(before, _f.Snapshot());

        Save(list);

        AssertSavedOnce(list);
    }

    // The failure arrives when writing, after the form was copied to the entity.
    [Theory]
    [InlineData("new")]
    [InlineData("pending")]
    [InlineData("edit")]
    public void A_rejected_write_keeps_the_form_and_a_later_save_does_not_duplicate(string kind)
    {
        var list = Form(kind);
        var values = Values(list);
        var before = _f.Snapshot();
        RejectWrites();

        Save(list);

        AssertFailedKeepingForm(list, values, SaveFailed);
        Assert.Equal(before, _f.Snapshot());
        AllowWrites();
        Save(list);
        AssertSavedOnce(list);
    }

    [Fact]
    public void A_failed_edit_that_is_cancelled_is_not_written_by_a_later_delete()
    {
        var other = _f.AddPayment(11, 50.05m);
        var list = Form("edit");
        var kept = _f.Snapshot().Last();
        RejectWrites();
        Save(list);
        AllowWrites();
        list.CancelEditCommand.Execute(null);

        list.DeletePaymentCommand.Execute(Item(list, other));
        list.ConfirmDeletePaymentCommand.Execute(null);

        Assert.Equal(new[] { kept }, _f.Snapshot());
    }

    [Fact]
    public void A_failed_edit_that_is_cancelled_shows_the_stored_values_when_opened_again()
    {
        var list = Form("edit");
        var id = list.SelectedItem!.Payment.Id;
        RejectWrites();
        Save(list);
        AllowWrites();
        list.CancelEditCommand.Execute(null);

        list.SelectedItem = Item(list, id);

        Assert.Equal((100.10m, "Nota"), (list.EditPaidAmount, list.EditNotes));
    }

    [Fact]
    public void Saving_a_payment_deleted_elsewhere_fails_without_creating_another()
    {
        var other = _f.AddPayment(11, 50.05m);
        var list = Form("edit");
        var id = list.SelectedItem!.Payment.Id;
        var values = Values(list);
        _f.Db.Edit(db => db.MonthlyPayments.Remove(db.MonthlyPayments.Single(p => p.Id == id)));

        Save(list);
        AssertFailedKeepingForm(list, values, SaveFailed);
        Save(list);
        AssertFailedKeepingForm(list, values, SaveFailed);

        Assert.Equal(other, Assert.Single(_f.Payments()).Id);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("pending")]
    [InlineData("edit")]
    public void A_duplicate_month_keeps_the_previous_text(string kind)
    {
        // Also with a translator of another language: the duplicate text does not change.
        var list = Form(kind, key => key == "PaymentSaveFailedNotice" ? SaveFailedEnglish : null);
        if (kind == "edit")
        {
            _f.AddPayment(10, 10.01m);
            list.EditMonth = 10;
        }
        else
        {
            _f.AddPayment(12, 10.01m);
        }
        var values = Values(list);
        var before = _f.Snapshot();

        Save(list);

        AssertFailedKeepingForm(list, values, Duplicate);
        Assert.Equal(before, _f.Snapshot());
    }

    [Fact]
    public void The_failure_notice_uses_the_text_of_the_active_language()
    {
        var english = Texts("en");
        var list = Form("new", key => english.GetValueOrDefault(key));
        RejectWrites();

        Save(list);

        Assert.Equal(SaveFailedEnglish, list.SaveErrorMessage);
    }

    [Theory]
    [InlineData("es", SaveFailed)]
    [InlineData("en", SaveFailedEnglish)]
    public void The_failure_notice_is_in_both_dictionaries(string language, string text) =>
        Assert.Equal(text, Texts(language)["PaymentSaveFailedNotice"]);

    private void RejectWrites()
    {
        _f.Db.Sql("CREATE TRIGGER reject_insert BEFORE INSERT ON MonthlyPayments BEGIN SELECT RAISE(ABORT, 'rejected'); END");
        _f.Db.Sql("CREATE TRIGGER reject_update BEFORE UPDATE ON MonthlyPayments BEGIN SELECT RAISE(ABORT, 'rejected'); END");
    }

    private void AllowWrites()
    {
        _f.Db.Sql("DROP TRIGGER reject_insert");
        _f.Db.Sql("DROP TRIGGER reject_update");
    }

    private static Dictionary<string, string> Texts(string language)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "TenantManager.App", "Assets", "i18n", language + ".axaml");
            if (File.Exists(path))
                return XDocument.Load(path).Root!.Elements()
                    .Where(e => e.Attribute(x + "Key") != null)
                    .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value);
        }

        throw new FileNotFoundException($"Dictionary not found: {language}");
    }
}
