using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TenantManager.App.Domain;
using TenantManager.App.Services;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.PaymentRegistration;
using State = TenantManager.Core.Services.PaymentRegistration.PaymentProposalState;

namespace TenantManager.Tests;

/// <summary>Real coordinator that counts the calls to Accept and lets a test act before them.</summary>
internal sealed class SpyPaymentCoordinator(IPaymentConfirmationCoordinator inner) : IPaymentConfirmationCoordinator
{
    private int _acceptCalls;

    public int AcceptCalls => _acceptCalls;

    public event Action<PaymentProposalStatus>? ConfirmationRequested
    {
        add => inner.ConfirmationRequested += value;
        remove => inner.ConfirmationRequested -= value;
    }

    public PaymentProposalStatus? GetPendingConfirmation() => inner.GetPendingConfirmation();

    public PaymentRegistrationResult Accept(string proposalId)
    {
        Interlocked.Increment(ref _acceptCalls);
        return inner.Accept(proposalId);
    }

    public PaymentRegistrationResult Reject(string proposalId) => inner.Reject(proposalId);

    public void DiscardAll() => inner.DiscardAll();
}

/// <summary>P-053: confirmation window of a payment, without interface.</summary>
public class PaymentConfirmationViewModelTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly PaymentFixture _f = new();
    private readonly SpyPaymentCoordinator _spy;
    private readonly List<int> _changed = new();
    private int _closeRequests;

    public PaymentConfirmationViewModelTests() => _spy = new SpyPaymentCoordinator(_f.Coordinator);

    public void Dispose() => _f.Dispose();

    private PaymentConfirmationViewModel View(PaymentProposal proposal)
    {
        var vm = new PaymentConfirmationViewModel(proposal, _spy, _changed.Add, () => _f.Db.Now);
        vm.CloseRequested += () => _closeRequests++;
        return vm;
    }

    private PaymentConfirmationViewModel Open(PaymentRequest? request = null) => View(_f.Await(request));

    private State StateOf(PaymentProposal proposal) => _f.Client.GetStatus(proposal.Id).Status!.State;

    private static async Task WaitUntil(Func<bool> condition)
    {
        var end = DateTime.UtcNow + Limit;
        while (!condition() && DateTime.UtcNow < end)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private static void AssertFinished(PaymentConfirmationViewModel vm, State? state, string key, string? detail)
    {
        Assert.True(vm.HasResult);
        Assert.False(vm.IsSaving);
        Assert.False(vm.IsCountingDown);
        Assert.False(vm.CanAccept);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.True(vm.CloseCommand.CanExecute(null));
        Assert.Equal("CloseButton", vm.CloseTextKey);
        Assert.Equal(state, vm.FinalState);
        Assert.Equal(state == State.Registered, vm.IsRegistered);
        Assert.Equal(key, vm.ResultTextKey);
        Assert.Equal(detail, vm.ResultDetailTextKey);
    }

    // ---- Accept, reject, close, expire, disable ----

    [Fact]
    public async Task Accepting_saves_the_payment_once_and_announces_the_property()
    {
        var vm = Open();
        Assert.False(vm.HasResult);
        Assert.True(vm.CanAccept);
        Assert.Equal("CancelButton", vm.CloseTextKey);
        Assert.Empty(_f.Payments());

        await vm.AcceptAsync();

        var payment = Assert.Single(_f.Payments());
        Assert.Equal((_f.PropertyId, _f.TenantId, 2026, 12, 320m, PaymentStatus.Paid),
            (payment.PropertyId, payment.TenantId, payment.Year, payment.Month, payment.PaidAmount, payment.Status));
        AssertFinished(vm, State.Registered, "PaymentConfirmRegistered", null);
        Assert.False(vm.HasAuditWarning);
        Assert.Equal(new[] { _f.PropertyId }, _changed);
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("close")]
    public async Task Rejecting_or_closing_writes_nothing_and_cannot_be_accepted_later(string how)
    {
        var proposal = _f.Await();
        var vm = View(proposal);

        if (how == "reject")
            vm.Reject();
        else
            vm.CloseCommand.Execute(null);
        await vm.AcceptAsync();
        vm.AcceptCommand.Execute(null);

        Assert.Equal(how == "close" ? 1 : 0, _closeRequests);
        AssertFinished(vm, State.Rejected, "PaymentConfirmRejected", null);
        Assert.Equal(State.Rejected, StateOf(proposal));
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Payments());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task Expiring_with_the_window_open_disables_accepting()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        Assert.Equal("15:00", vm.TimeLeftText);

        _f.Db.Now = _f.Db.Now.AddSeconds(899);
        vm.Update();
        Assert.Equal("00:01", vm.TimeLeftText);
        Assert.True(vm.CanAccept);

        _f.Db.Now = _f.Db.Now.AddSeconds(1);
        vm.Update();
        await vm.AcceptAsync();

        Assert.Equal("00:00", vm.TimeLeftText);
        AssertFinished(vm, State.Expired, "PaymentConfirmExpired", "PaymentConfirmExpiredDetail");
        Assert.Equal(State.Expired, StateOf(proposal));
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Payments());
        Assert.Empty(_changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_the_permission_before_the_save_writes_nothing(bool insideTransaction)
    {
        var vm = Open();
        if (insideTransaction)
            _f.Db.OnStarted = () => _f.Options.IsWriteEnabled = false;
        else
            _f.Options.IsWriteEnabled = false;

        await vm.AcceptAsync();

        AssertFinished(vm, State.Conflict, "PaymentConfirmConflict", "PaymentConfirmWriteDisabledDetail");
        Assert.Empty(_f.Payments());
        Assert.Empty(_changed);
    }

    [Theory]
    [InlineData("manual_payment", "PaymentConfirmPaymentChangedDetail")]
    [InlineData("property_renamed", "PaymentConfirmPropertyChangedDetail")]
    [InlineData("rent", "PaymentConfirmDataChangedDetail")]
    public async Task Conflicts_show_their_reason_and_keep_the_stored_data(string change, string detail)
    {
        var vm = Open(_f.Request(100m));
        if (change == "manual_payment")
            _f.AddPayment(12, 55.55m);
        else if (change == "rent")
            _f.Contract(c => c.MonthlyRent = 330m);
        else
            _f.Db.Edit(db => db.Properties.Find(_f.PropertyId)!.Name = "Vivienda Ficticia Cirro");
        var before = _f.Snapshot();

        await vm.AcceptAsync();

        AssertFinished(vm, State.Conflict, "PaymentConfirmConflict", detail);
        Assert.Equal(before, _f.Snapshot());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task A_failing_save_is_shown_and_nothing_is_saved()
    {
        var vm = Open();
        _f.Db.Sql("CREATE TRIGGER fail_payment BEFORE INSERT ON MonthlyPayments BEGIN SELECT RAISE(ABORT, 'boom'); END");

        await vm.AcceptAsync();

        AssertFinished(vm, State.Failed, "PaymentConfirmFailed", "PaymentConfirmSaveFailedDetail");
        Assert.Empty(_f.Payments());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task Without_audit_file_nothing_is_registered()
    {
        Directory.CreateDirectory(_f.AuditPath);
        var vm = Open();

        await vm.AcceptAsync();

        AssertFinished(vm, State.Failed, "PaymentConfirmFailed", "PaymentConfirmAuditUnavailableDetail");
        Assert.Empty(_f.Payments());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task An_unverifiable_commit_is_uncertain_and_refreshes_the_views()
    {
        var vm = Open();
        _f.Db.OnCommitted = () =>
        {
            _f.Db.FactoryBroken = true;
            throw new InvalidOperationException("boom");
        };

        await vm.AcceptAsync();
        _f.Db.FactoryBroken = false;
        _f.Db.OnCommitted = null;
        await vm.AcceptAsync();

        AssertFinished(vm, State.Uncertain, "PaymentConfirmUncertain", "PaymentConfirmUncertainDetail");
        Assert.Single(_f.Payments());
        Assert.Equal(new[] { _f.PropertyId }, _changed);
    }

    [Fact]
    public async Task A_discarded_proposal_is_unavailable()
    {
        var vm = Open();
        _f.Coordinator.DiscardAll();

        await vm.AcceptAsync();

        AssertFinished(vm, null, "PaymentConfirmUnavailable", null);
        Assert.Empty(_f.Payments());
    }

    [Fact]
    public async Task A_failing_refresh_does_not_hide_the_result()
    {
        var vm = new PaymentConfirmationViewModel(
            _f.Await(), _spy, _ => throw new InvalidOperationException("boom"), () => _f.Db.Now);

        await vm.AcceptAsync();

        AssertFinished(vm, State.Registered, "PaymentConfirmRegistered", null);
        Assert.Single(_f.Payments());
    }

    [Fact]
    public async Task Double_click_registers_once()
    {
        var vm = Open(_f.Request(100.01m));
        using var release = new ManualResetEventSlim();
        _f.Db.OnCommitting = () => release.Wait(Limit);

        vm.AcceptCommand.Execute(null);
        vm.AcceptCommand.Execute(null);
        var third = vm.AcceptAsync();
        release.Set();
        await third;
        await WaitUntil(() => vm.HasResult);

        Assert.Equal(1, _spy.AcceptCalls);
        Assert.Equal(100.01m, Assert.Single(_f.Payments()).PaidAmount);
        Assert.Equal(new[] { _f.PropertyId }, _changed);
    }

    [Fact]
    public async Task Closing_while_saving_does_not_reject_or_lose_the_result()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _f.Db.OnCommitting = () =>
        {
            saving.Set();
            release.Wait(Limit);
        };

        var accept = vm.AcceptAsync();
        Assert.True(saving.Wait(Limit));
        Assert.False(vm.CloseCommand.CanExecute(null));
        vm.CloseCommand.Execute(null);
        vm.Reject();
        _f.Db.Now = _f.Db.Now.AddMinutes(20);
        vm.Update();
        Assert.False(vm.HasResult);
        Assert.Equal(0, _closeRequests);
        release.Set();
        await accept;

        AssertFinished(vm, State.Registered, "PaymentConfirmRegistered", null);
        Assert.Equal(State.Registered, StateOf(proposal));
        Assert.Single(_f.Payments());
    }

    // ---- What the window shows ----

    private static T InCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("es-ES", ",")]
    [InlineData("en-US", ".")]
    public void A_partial_month_with_cents_shows_amounts_before_and_after(string culture, string d)
    {
        _f.AddPayment(12, 100.10m, date: new DateTime(2026, 12, 3));

        var (vm, date, dateBefore) = InCulture(culture, () => (
            Open(_f.Request(50.05m)),
            new DateOnly(2026, 12, 28).ToString("d", CultureInfo.CurrentCulture),
            new DateOnly(2026, 12, 3).ToString("d", CultureInfo.CurrentCulture)));

        string E(string whole, string cents) => $"{whole}{d}{cents} €";
        Assert.Equal(
            (E("50", "05"), E("100", "10"), E("150", "15"), E("219", "90"), E("169", "85")),
            (vm.AmountText, vm.PaidBeforeText, vm.PaidAfterText, vm.PendingBeforeText, vm.PendingAfterText));
        Assert.Equal((E("320", "00"), E("0", "00"), E("320", "00"), E("0", "00")),
            (vm.ExpectedRentText, vm.ExpectedExpenseText, vm.ExpectedText, vm.CreditAppliedText));
        Assert.Equal(("PaymentPartialStatusText", "PaymentPartialStatusText"),
            (vm.StatusBeforeTextKey, vm.StatusAfterTextKey));
        Assert.Equal((date, dateBefore), (vm.PaidDateText, vm.PaidDateBeforeText));
        Assert.Equal("12/2026", vm.PeriodText);
        Assert.Equal(("Vivienda Ficticia Aurora", "Persona Ficticia Lumen"), (vm.PropertyName, vm.TenantName));
        Assert.False(vm.HasExcess);
        Assert.Equal((string.Empty, false), (vm.NotesText, vm.IsNoteAdded));
    }

    [Fact]
    public void Credit_of_a_previous_month_and_the_excess_are_shown()
    {
        _f.AddPayment(11, 400m, PaymentStatus.Paid);

        var vm = InCulture("es-ES", () => Open(_f.Request(1240.25m, allowExcess: true)));

        Assert.Equal("80,00 €", vm.CreditAppliedText);
        Assert.Equal("240,00 €", vm.PendingBeforeText);
        Assert.Equal("0,00 €", vm.PendingAfterText);
        Assert.True(vm.HasExcess);
        Assert.Equal("1.000,25 €", vm.ExcessText);
        Assert.Equal(("PaymentConfirmStatusPending", "PaymentPaidStatusText"),
            (vm.StatusBeforeTextKey, vm.StatusAfterTextKey));
        Assert.Equal(string.Empty, vm.PaidDateBeforeText);
    }

    [Fact]
    public async Task Long_notes_are_shown_whole_and_match_what_is_saved()
    {
        var stored = "Primera linea guardada\nSegunda " + new string('x', 600) + " fin";
        var added = "Nota nueva " + new string('y', 300) + " Z";
        _f.AddPayment(12, 10m, notes: stored);
        var vm = Open(_f.Request(20m, notes: added));

        Assert.Equal(stored + "\n" + added, vm.NotesText);
        Assert.True(vm.IsNoteAdded);

        await vm.AcceptAsync();
        Assert.Equal(vm.NotesText, Assert.Single(_f.Payments()).Notes);
    }

    // ---- Presenter ----

    // The presenter uses the real clock, so the proposals must not be already expired for it.
    private PaymentProposal ProposeNow(decimal amount = 320m)
    {
        _f.Db.Now = DateTimeOffset.UtcNow;
        return _f.Propose(_f.Request(amount));
    }

    [Fact]
    public async Task Presenter_shows_the_window_without_registering()
    {
        var shown = new List<PaymentConfirmationViewModel>();
        var posted = new List<Action>();
        _ = new PaymentConfirmationPresenter(_spy, posted.Add, shown.Add, _changed.Add);
        var proposal = _f.Await(ProposeNow());

        Assert.Empty(shown);
        Assert.Single(posted).Invoke();
        var vm = Assert.Single(shown);
        Assert.False(vm.HasResult);
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Equal(State.AwaitingConfirmation, StateOf(proposal));
        Assert.Empty(_f.Payments());

        await vm.AcceptAsync();
        Assert.Equal(new[] { _f.PropertyId }, _changed);
        Assert.Single(_f.Payments());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Presenter_rejects_when_the_window_cannot_be_shown(bool postFails)
    {
        _ = new PaymentConfirmationPresenter(
            _spy,
            action =>
            {
                if (postFails) throw new InvalidOperationException("no dispatcher");
                action();
            },
            _ => throw new InvalidOperationException("no window"),
            _changed.Add);

        var first = _f.Await(ProposeNow());
        Assert.Equal(State.Rejected, StateOf(first));
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        var second = _f.Await(ProposeNow(46m));
        Assert.Equal(State.Rejected, StateOf(second));
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Payments());
    }

    // ---- Closing the application: Options.Close() + DiscardAll(), without interface ----

    [Fact]
    public async Task After_closing_nothing_can_be_proposed_or_accepted()
    {
        var idle = _f.Propose(_f.Request(10m));
        var vm = Open();

        _f.Options.Close();
        _f.Options.IsWriteEnabled = true;
        await Task.Run(_f.Coordinator.DiscardAll).WaitAsync(Limit);
        await vm.AcceptAsync();

        AssertFinished(vm, null, "PaymentConfirmUnavailable", null);
        Assert.False(_f.Options.IsWriteEnabled);
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Equal(PaymentRegistrationErrorCodes.ProposalNotFound, _f.Client.GetStatus(idle.Id).ErrorCode);
        Assert.Equal(PaymentRegistrationErrorCodes.WriteDisabled, _f.Client.Propose(_f.Request(11m)).ErrorCode);
        Assert.Empty(_f.Payments());
    }
}
