using System;
using System.Linq;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;

namespace TenantManager.Tests;

/// <summary>
/// P-059 rule 5: a payment form open in December while a payment of November is registered by MCP. Rent 320.00;
/// paying 400.25 in November leaves a credit of 80.25.
/// </summary>
public class PaymentFormBalanceRefreshTests : IDisposable
{
    private readonly PaymentFixture _f = new();
    private static readonly DateTimeOffset Typed = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

    public void Dispose() => _f.Dispose();

    private MonthlyPaymentListViewModel List()
    {
        var list = new MonthlyPaymentListViewModel(_f.Db.Open(), _ => null);
        list.LoadPayments(_f.PropertyId);
        return list;
    }

    private void Open(MonthlyPaymentListViewModel list, string kind)
    {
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
        Assert.Equal((0m, 320m), (list.EditPriorBalance, list.EditPaidAmount));
    }

    private void RegisterNovember() => _f.Register(_f.Request(400.25m, month: 11, allowExcess: true));

    [Theory]
    [InlineData("pending")]
    [InlineData("new")]
    public void A_typed_amount_and_the_rest_of_the_form_stay_while_the_balance_updates(string kind)
    {
        var list = List();
        Open(list, kind);
        list.EditStatus = PaymentStatus.Partial;
        list.EditPaidAmount = 111.11m;
        list.EditPaidDate = Typed;
        list.EditNotes = "Nota a medias";

        RegisterNovember();
        list.RefreshPayments(_f.PropertyId);

        Assert.True(list.IsEditing);
        Assert.Equal((80.25m, 80.25m, 239.75m),
            (list.EditPriorBalance, list.EditCreditAppliedAmount, list.EditSuggestedPaidAmount));
        Assert.Equal(111.11m, list.EditPaidAmount);
        Assert.Equal((Typed, "Nota a medias", PaymentStatus.Partial),
            (list.EditPaidDate!.Value, list.EditNotes, list.EditStatus));
        Assert.Equal((_f.TenantId, 2026m, 12m), (list.EditSelectedTenant!.Id, list.EditYear, list.EditMonth));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("new")]
    public void An_untouched_suggested_amount_follows_the_new_balance_and_is_saved_so(string kind)
    {
        var list = List();
        Open(list, kind);
        list.EditNotes = "Nota del formulario";

        RegisterNovember();
        list.RefreshPayments(_f.PropertyId);

        Assert.Equal((80.25m, 239.75m), (list.EditPriorBalance, list.EditPaidAmount));
        list.SavePaymentCommand.Execute(null);
        var december = Assert.Single(_f.Payments(), p => p.Month == 12);
        Assert.Equal((239.75m, "Nota del formulario"), (december.PaidAmount, december.Notes));
    }

    [Fact]
    public void An_existing_payment_keeps_its_amount_and_selection()
    {
        var id = _f.AddPayment(12, 100.10m);
        var list = List();
        list.SelectedItem = list.Payments.Single(p => p.Payment.Id == id);
        list.EditNotes = "Nota escrita";

        RegisterNovember();
        list.RefreshPayments(_f.PropertyId);

        Assert.Equal((80.25m, 100.10m, "Nota escrita"), (list.EditPriorBalance, list.EditPaidAmount, list.EditNotes));
        Assert.Equal(id, list.SelectedItem!.Payment.Id);
        Assert.False(list.IsEditedPaymentChanged);
    }

    [Fact]
    public void Completing_a_partial_of_an_earlier_month_replaces_the_old_debt_in_the_open_form()
    {
        _f.AddPayment(11, 100.10m);
        var list = List();
        list.RegisterPendingCommand.Execute(list.PendingPayments.Single(p => p.Year == 2026 && p.Month == 12));
        Assert.Equal(-219.90m, list.EditPriorBalance);
        list.EditPaidAmount = 111.11m;

        _f.Register(_f.Request(250.00m, month: 11, allowExcess: true));
        list.RefreshPayments(_f.PropertyId);

        Assert.Equal((30.10m, 111.11m), (list.EditPriorBalance, list.EditPaidAmount));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_another_property_loaded_the_form_balance_is_right_there_and_on_return(bool typed)
    {
        var list = List();
        Open(list, "pending");
        if (typed)
            list.EditPaidAmount = 111.11m;
        var amount = typed ? 111.11m : 239.75m;

        list.LoadPayments(_f.Db.OtherPropertyId);
        RegisterNovember();
        list.RefreshPayments(_f.PropertyId);
        list.LoadPayments(_f.Db.OtherPropertyId);

        Assert.True(list.IsFormFromAnotherProperty);
        Assert.Equal((80.25m, amount), (list.EditPriorBalance, list.EditPaidAmount));

        list.LoadPayments(_f.PropertyId);

        Assert.False(list.IsFormFromAnotherProperty);
        Assert.Equal((80.25m, amount), (list.EditPriorBalance, list.EditPaidAmount));
    }

    [Fact]
    public void Registering_the_edited_month_still_warns_and_keeps_what_was_written()
    {
        var id = _f.AddPayment(12, 100.10m);
        var list = List();
        list.SelectedItem = list.Payments.Single(p => p.Payment.Id == id);
        list.EditPaidAmount = 111.11m;

        _f.Register(_f.Request(50.05m));
        list.RefreshPayments(_f.PropertyId);

        Assert.True(list.IsEditedPaymentChanged);
        Assert.Equal(111.11m, list.EditPaidAmount);
    }
}
