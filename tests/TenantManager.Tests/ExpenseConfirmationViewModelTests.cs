using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TenantManager.App.Services;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.ExpenseRegistration;
using Codes = TenantManager.Core.Services.ExpenseRegistration.ExpenseRegistrationErrorCodes;

namespace TenantManager.Tests;

/// <summary>Real coordinator that counts the calls to Accept and lets a test act before them.</summary>
internal sealed class SpyConfirmationCoordinator(IExpenseConfirmationCoordinator inner) : IExpenseConfirmationCoordinator
{
    private int _acceptCalls;

    public int AcceptCalls => _acceptCalls;
    public Action? BeforeAccept;

    public event Action<ExpenseProposalStatus>? ConfirmationRequested
    {
        add => inner.ConfirmationRequested += value;
        remove => inner.ConfirmationRequested -= value;
    }

    public ExpenseProposalStatus? GetPendingConfirmation() => inner.GetPendingConfirmation();

    public ExpenseRegistrationResult Accept(string proposalId)
    {
        Interlocked.Increment(ref _acceptCalls);
        BeforeAccept?.Invoke();
        return inner.Accept(proposalId);
    }

    public ExpenseRegistrationResult Reject(string proposalId) => inner.Reject(proposalId);

    public void DiscardAll() => inner.DiscardAll();
}

public class ExpenseConfirmationViewModelTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly ExpenseFixture _f = new();
    private readonly SpyConfirmationCoordinator _spy;
    private readonly List<int> _changed = new();
    private int _closeRequests;

    public ExpenseConfirmationViewModelTests() => _spy = new SpyConfirmationCoordinator(_f.Coordinator);

    public void Dispose() => _f.Dispose();

    private ExpenseConfirmationViewModel View(ExpenseProposal proposal)
    {
        var vm = new ExpenseConfirmationViewModel(proposal, _spy, _changed.Add, () => _f.Now);
        vm.CloseRequested += () => _closeRequests++;
        return vm;
    }

    private ExpenseConfirmationViewModel Open(SingleExpenseRequest? request = null) => View(_f.Await(request));

    private ExpenseProposalState State(ExpenseProposal proposal) => _f.Client.GetStatus(proposal.Id).Status!.State;

    private static async Task WaitUntil(Func<bool> condition)
    {
        var end = DateTime.UtcNow + Limit;
        while (!condition() && DateTime.UtcNow < end)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private static void AssertFinished(ExpenseConfirmationViewModel vm, ExpenseProposalState? state, string key, string? detail)
    {
        Assert.True(vm.HasResult);
        Assert.False(vm.IsSaving);
        Assert.False(vm.CanAccept);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.True(vm.CloseCommand.CanExecute(null));
        Assert.Equal(state, vm.FinalState);
        Assert.Equal(state == ExpenseProposalState.Registered, vm.IsRegistered);
        Assert.Equal(key, vm.ResultTextKey);
        Assert.Equal(detail, vm.ResultDetailTextKey);
    }

    // ---- Accept, reject, close, expire, disable ----

    [Fact]
    public async Task Accepting_creates_the_expense_and_announces_the_property()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        Assert.False(vm.HasResult);
        Assert.True(vm.CanAccept);
        Assert.Empty(_f.Expenses());

        await vm.AcceptAsync();

        var expense = Assert.Single(_f.Expenses());
        Assert.Equal((_f.PropertyId, _f.PowerId, 2026, 12, 45.00m, "Suministro Nimbo"),
            (expense.PropertyId, expense.CategoryId, expense.Year, expense.Month, expense.Amount, expense.Concept));
        AssertFinished(vm, ExpenseProposalState.Registered, "ExpenseConfirmRegistered", null);
        Assert.False(vm.HasAuditWarning);
        Assert.Equal("ExpenseConfirmRowCreated", Assert.Single(vm.Rows).OutcomeTextKey);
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
        AssertFinished(vm, ExpenseProposalState.Rejected, "ExpenseConfirmRejected", null);
        Assert.Equal(ExpenseProposalState.Rejected, State(proposal));
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task Closing_after_registering_only_closes_and_keeps_the_result()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        await vm.AcceptAsync();

        vm.CloseCommand.Execute(null);
        vm.Reject();

        Assert.Equal(1, _closeRequests);
        AssertFinished(vm, ExpenseProposalState.Registered, "ExpenseConfirmRegistered", null);
        Assert.Equal(ExpenseProposalState.Registered, State(proposal));
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public async Task Expiring_with_the_window_open_disables_accepting()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        Assert.Equal("15:00", vm.TimeLeftText);

        _f.Now = _f.Now.AddSeconds(899);
        vm.Update();
        Assert.Equal("00:01", vm.TimeLeftText);
        Assert.True(vm.CanAccept);
        Assert.False(vm.HasResult);

        _f.Now = _f.Now.AddSeconds(1);
        vm.Update();
        vm.Update();
        await vm.AcceptAsync();
        vm.AcceptCommand.Execute(null);

        Assert.Equal("00:00", vm.TimeLeftText);
        AssertFinished(vm, ExpenseProposalState.Expired, "ExpenseConfirmExpired", "ExpenseConfirmExpiredDetail");
        Assert.Equal(ExpenseProposalState.Expired, State(proposal));
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task Clicking_after_expiry_without_a_previous_tick_writes_nothing()
    {
        var vm = Open();
        _f.Now = _f.Now.AddMinutes(16);

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Expired, "ExpenseConfirmExpired", "ExpenseConfirmExpiredDetail");
        Assert.Empty(_f.Expenses());
    }

    [Fact]
    public async Task Expiry_while_saving_registers_nothing()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        _f.OnStarted = () => _f.Now = proposal.ExpiresAt;

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Expired, "ExpenseConfirmExpired", "ExpenseConfirmExpiredDetail");
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabling_the_permission_before_the_save_writes_nothing(bool insideTransaction)
    {
        var vm = Open();
        if (insideTransaction)
            _f.OnStarted = () => _f.WriteEnabled = false;
        else
            _f.WriteEnabled = false;

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Conflict, "ExpenseConfirmConflict", "ExpenseConfirmWriteDisabledDetail");
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    // ---- Nothing but the accept command registers ----

    [Fact]
    public void Opening_ticking_expiring_and_closing_never_call_accept()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        for (int i = 0; i < 100; i++)
            vm.Update();
        vm.CloseCommand.Execute(null);

        var expiring = Open(_f.Single(amount: 46m));
        _f.Now = _f.Now.AddMinutes(15);
        expiring.Update();
        expiring.CloseCommand.Execute(null);

        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Expenses());
    }

    [Fact]
    public async Task The_accept_command_registers()
    {
        var vm = Open();

        vm.AcceptCommand.Execute(null);
        await WaitUntil(() => vm.HasResult);

        Assert.Equal(1, _spy.AcceptCalls);
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public async Task Double_click_registers_once()
    {
        var vm = Open();
        using var release = new ManualResetEventSlim();
        _f.OnCommitting = () => release.Wait(Limit);

        vm.AcceptCommand.Execute(null);
        vm.AcceptCommand.Execute(null);
        var third = vm.AcceptAsync();
        release.Set();
        await third;
        await WaitUntil(() => vm.HasResult);

        Assert.Equal(1, _spy.AcceptCalls);
        Assert.Single(_f.Expenses());
        Assert.Equal(new[] { _f.PropertyId }, _changed);
        AssertFinished(vm, ExpenseProposalState.Registered, "ExpenseConfirmRegistered", null);
    }

    [Fact]
    public async Task Closing_while_saving_does_not_reject_or_lose_the_result()
    {
        var proposal = _f.Await();
        var vm = View(proposal);
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _f.OnCommitting = () =>
        {
            saving.Set();
            release.Wait(Limit);
        };

        var accept = vm.AcceptAsync();
        Assert.True(saving.Wait(Limit));

        Assert.True(vm.IsSaving);
        Assert.False(vm.CanAccept);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.False(vm.CloseCommand.CanExecute(null));
        vm.CloseCommand.Execute(null);
        vm.Reject();
        _f.Now = _f.Now.AddMinutes(20);
        vm.Update();
        Assert.False(vm.HasResult);
        Assert.Equal(0, _closeRequests);

        release.Set();
        await accept;

        AssertFinished(vm, ExpenseProposalState.Registered, "ExpenseConfirmRegistered", null);
        Assert.Equal(ExpenseProposalState.Registered, State(proposal));
        Assert.Single(_f.Expenses());
    }

    // ---- Results ----

    [Theory]
    [InlineData("category_deleted", "ExpenseConfirmDataChangedDetail", "ExpenseConfirmRowCategoryChanged")]
    [InlineData("new_duplicate", "ExpenseConfirmDataChangedDetail", "ExpenseConfirmRowNewDuplicate")]
    [InlineData("property_renamed", "ExpenseConfirmPropertyChangedDetail", null)]
    public async Task Conflicts_show_their_reason_and_write_nothing(string change, string detail, string? rowKey)
    {
        var vm = Open();
        if (change == "new_duplicate")
            _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.00m, 2026, 12);
        else
            _f.Edit(db =>
            {
                if (change == "category_deleted")
                    db.ExpenseCategories.Remove(db.ExpenseCategories.Find(_f.PowerId)!);
                else
                    db.Properties.Find(_f.PropertyId)!.Name = "Vivienda Ficticia Cirro";
            });
        var before = _f.Expenses().Count;

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Conflict, "ExpenseConfirmConflict", detail);
        Assert.Equal(rowKey, vm.Rows.Single().OutcomeTextKey);
        Assert.Equal(before, _f.Expenses().Count);
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task A_failing_row_is_marked_and_nothing_is_saved()
    {
        var content = ExpenseFixture.Csv(
            ("02/12/2026", "Cargo Alfa", "-10,00", "EUR"),
            ("03/12/2026", "Cargo Beta", "-20,00", "EUR"));
        var rows = _f.Preview("lote.csv", content).Rows;
        var proposed = _f.ProposeStatement("lote.csv", content, rows.Select(r => _f.Select(r)).ToArray());
        Assert.True(proposed.Ok, ExpenseFixture.Describe(proposed));
        var vm = View(_f.Await(proposed.Status!.Proposal));
        _f.Sql("CREATE TRIGGER fail_second BEFORE INSERT ON ExpenseInvoices " +
               "WHEN (SELECT COUNT(*) FROM ExpenseInvoices) >= 1 BEGIN SELECT RAISE(ABORT, 'boom'); END");

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Failed, "ExpenseConfirmFailed", "ExpenseConfirmSaveFailedDetail");
        Assert.Equal(new[] { null, "ExpenseConfirmRowSaveFailed" }, vm.Rows.Select(r => r.OutcomeTextKey));
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task Without_audit_file_nothing_is_registered()
    {
        Directory.CreateDirectory(_f.AuditPath);
        var vm = Open();

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Failed, "ExpenseConfirmFailed", "ExpenseConfirmAuditUnavailableDetail");
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task Audit_failure_after_the_commit_is_registered_with_a_warning()
    {
        var vm = Open();
        _f.OnCommitted = () =>
        {
            File.Delete(_f.AuditPath);
            Directory.CreateDirectory(_f.AuditPath);
        };

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Registered, "ExpenseConfirmRegistered", null);
        Assert.True(vm.HasAuditWarning);
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public async Task An_unverifiable_commit_is_shown_as_uncertain_and_refreshes_the_views()
    {
        var vm = Open();
        _f.OnCommitted = () =>
        {
            _f.FactoryBroken = true;
            throw new InvalidOperationException("boom");
        };

        await vm.AcceptAsync();
        _f.FactoryBroken = false;
        _f.OnCommitted = null;
        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Uncertain, "ExpenseConfirmUncertain", "ExpenseConfirmUncertainDetail");
        Assert.Single(_f.Expenses());
        Assert.Equal(new[] { _f.PropertyId }, _changed);
    }

    [Fact]
    public async Task A_coordinator_that_throws_is_shown_as_uncertain()
    {
        var vm = Open();
        _spy.BeforeAccept = () => throw new InvalidOperationException("boom");

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Uncertain, "ExpenseConfirmUncertain", "ExpenseConfirmUncertainDetail");
        Assert.Empty(_f.Expenses());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_proposal_that_no_longer_exists_is_unavailable(bool discardedDuringAccept)
    {
        var vm = Open();
        if (discardedDuringAccept)
            _spy.BeforeAccept = _f.Coordinator.DiscardAll;
        else
            _f.Coordinator.DiscardAll();

        await vm.AcceptAsync();

        AssertFinished(vm, null, "ExpenseConfirmUnavailable", null);
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    [Fact]
    public async Task A_failing_refresh_does_not_hide_the_result()
    {
        var vm = new ExpenseConfirmationViewModel(
            _f.Await(), _spy, _ => throw new InvalidOperationException("boom"), () => _f.Now);

        await vm.AcceptAsync();

        AssertFinished(vm, ExpenseProposalState.Registered, "ExpenseConfirmRegistered", null);
        Assert.Single(_f.Expenses());
    }

    // ---- What the window shows ----

    private static T InCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture.Length == 0 ? CultureInfo.InvariantCulture : new CultureInfo(culture);
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("es-ES", "0,10 €", "0,20 €", "1.234,00 €", "1.234,30 €")]
    [InlineData("en-US", "0.10 €", "0.20 €", "1,234.00 €", "1,234.30 €")]
    public void Amounts_have_two_decimals_and_the_total_is_exact(
        string culture, string first, string second, string third, string total)
    {
        var content = ExpenseFixture.Csv(
            ("02/12/2026", "Cargo Alfa", "-0,10", "EUR"),
            ("03/12/2026", "Cargo Beta", "-0,2", "EUR"),
            ("04/12/2026", "Cargo Gamma", "-1234", "EUR"));
        var rows = _f.Preview("lote.csv", content).Rows;
        var proposed = _f.ProposeStatement("lote.csv", content, rows.Select(r => _f.Select(r)).ToArray());
        Assert.True(proposed.Ok, ExpenseFixture.Describe(proposed));

        var vm = InCulture(culture, () => View(_f.Await(proposed.Status!.Proposal)));

        Assert.Equal(new[] { first, second, third }, vm.Rows.Select(r => r.AmountText));
        Assert.Equal(total, vm.TotalText);
        Assert.Equal(3, vm.RowCount);
        Assert.True(vm.IsStatement);
        Assert.All(vm.Rows, r => Assert.Equal(("12/2026", "Electricidad"), (r.PeriodText, r.CategoryName)));
    }

    [Theory]
    [InlineData("Linea uno\r\nLinea dos\n\nLinea tres", "Linea uno Linea dos Linea tres")]
    [InlineData("Uno\u2028dos\u2029tres\u0085cuatro", "Uno dos tres cuatro")]
    [InlineData("Cargo\u0007\u001b[2J\u0000Nimbo", "Cargo [2J Nimbo")]
    [InlineData("Cargo \u202Eobmin\u202C\u200E\u200F\u2066x\u2069\u061C\u200B fin", "Cargo obminx fin")]
    public void Concepts_are_shown_in_one_line_without_control_or_direction_marks(string concept, string shown)
    {
        var vm = Open(_f.Single(concept: concept));

        Assert.Equal(shown, vm.Rows.Single().Concept);
        Assert.False(vm.IsStatement);
    }

    [Fact]
    public void A_200_character_concept_is_shown_whole()
    {
        var concept = new string('a', 199) + "Z";

        Assert.Equal(concept, Open(_f.Single(concept: concept)).Rows.Single().Concept);
    }

    [Theory]
    [InlineData("Suministro Nimbo", 12, "ExpenseConfirmDuplicateStrong", true)]
    [InlineData("Suministro Nimbo", 11, "ExpenseConfirmDuplicateModerate", true)]
    [InlineData("Fontaneria Delta", 12, "ExpenseConfirmDuplicateAmountOnly", false)]
    public void Duplicate_warnings_follow_their_strength(string existing, int month, string key, bool probable)
    {
        _f.AddExpense(_f.PropertyId, existing, 45.00m, 2026, month);

        var vm = InCulture("es-ES", () => Open(_f.Single(acceptDuplicate: probable)));

        var duplicate = Assert.Single(vm.Rows.Single().Duplicates);
        Assert.Equal(key, duplicate.TextKey);
        Assert.Equal(probable, duplicate.IsProbable);
        Assert.Equal(probable, vm.HasProbableDuplicates);
        Assert.Equal($"{month:00}/2026 · 45,00 € · {existing}", duplicate.Detail);
    }

    [Fact]
    public void Duplicates_inside_the_proposal_are_shown()
    {
        var content = ExpenseFixture.Csv(
            ("02/12/2026", "Cargo Alfa", "-10,00", "EUR"),
            ("02/12/2026", "Cargo Alfa", "-10,00", "EUR"));
        var rows = _f.Preview("lote.csv", content).Rows;
        var proposed = _f.ProposeStatement(
            "lote.csv", content, rows.Select(r => _f.Select(r, acceptDuplicate: true)).ToArray());
        Assert.True(proposed.Ok, ExpenseFixture.Describe(proposed));

        var vm = View(_f.Await(proposed.Status!.Proposal));

        Assert.True(vm.HasProbableDuplicates);
        Assert.All(vm.Rows, r =>
            Assert.Equal("ExpenseConfirmDuplicateInProposal", Assert.Single(r.Duplicates).TextKey));
    }

    // ---- Presenter ----

    // The presenter uses the real clock, so the proposals must not be already expired for it.
    private ExpenseProposal ProposeNow(decimal amount = 45m)
    {
        _f.Now = DateTimeOffset.UtcNow;
        return _f.Propose(_f.Single(amount: amount));
    }

    [Fact]
    public async Task Presenter_shows_the_window_without_registering_and_reports_the_property()
    {
        var shown = new List<ExpenseConfirmationViewModel>();
        var posted = new List<Action>();
        _ = new ExpenseConfirmationPresenter(_spy, posted.Add, shown.Add, _changed.Add);
        var proposal = _f.Await(ProposeNow());

        Assert.Empty(shown);
        Assert.Single(posted).Invoke();
        var vm = Assert.Single(shown);
        Assert.False(vm.HasResult);
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Equal(ExpenseProposalState.AwaitingConfirmation, State(proposal));
        Assert.Empty(_f.Expenses());

        await vm.AcceptAsync();

        Assert.Equal(new[] { _f.PropertyId }, _changed);
        Assert.Single(_f.Expenses());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Presenter_rejects_when_the_window_cannot_be_shown_and_the_next_one_can_be_requested(bool postFails)
    {
        var attempts = 0;
        _ = new ExpenseConfirmationPresenter(
            _spy,
            action =>
            {
                if (postFails) throw new InvalidOperationException("no dispatcher");
                action();
            },
            _ =>
            {
                attempts++;
                throw new InvalidOperationException("no window");
            },
            _changed.Add);

        var first = _f.Await(ProposeNow());
        Assert.Equal(ExpenseProposalState.Rejected, State(first));
        Assert.Null(_f.Coordinator.GetPendingConfirmation());

        var second = _f.Await(ProposeNow(46m));
        Assert.Equal(ExpenseProposalState.Rejected, State(second));
        Assert.Equal(postFails ? 0 : 2, attempts);
        Assert.Equal(0, _spy.AcceptCalls);
        Assert.Empty(_f.Expenses());
        Assert.Empty(_changed);
    }

    // ---- Closing the application: Options.Close() + DiscardAll(), without interface ----

    private (ExpenseRegistrationCoordinator Coordinator, ExpenseRegistrationOptions Options) Application()
    {
        var options = new ExpenseRegistrationOptions { IsWriteEnabled = true };
        var coordinator = new ExpenseRegistrationCoordinator(
            _f.Open,
            new ExpenseAuditLog(_f.AuditPath),
            () => options.IsWriteEnabled,
            () => options.ExpiryMinutes,
            () => _f.Now,
            _f.MappingsPath);
        return (coordinator, options);
    }

    private ExpenseProposal Pending(ExpenseRegistrationCoordinator coordinator, decimal amount = 45m)
    {
        var proposal = coordinator.Proposals.ProposeSingle(_f.Single(amount: amount)).Status!.Proposal;
        Assert.True(coordinator.Proposals.RequestRegistration(proposal.Id, proposal.Digest, true).Ok);
        return proposal;
    }

    private void AssertNoNewProposals(ExpenseRegistrationCoordinator coordinator, ExpenseRegistrationOptions options)
    {
        options.IsWriteEnabled = true;
        Assert.False(options.IsWriteEnabled);
        var proposed = coordinator.Proposals.ProposeSingle(_f.Single(amount: 77m));
        Assert.Equal(Codes.WriteDisabled, proposed.ErrorCode);
        Assert.Null(proposed.Status);
    }

    [Fact]
    public async Task Closing_discards_the_pending_proposal_and_the_open_window_cannot_accept()
    {
        var (coordinator, options) = Application();
        var idle = coordinator.Proposals.ProposeSingle(_f.Single(amount: 46m)).Status!.Proposal;
        var waiting = Pending(coordinator);
        var vm = new ExpenseConfirmationViewModel(waiting, coordinator, _changed.Add, () => _f.Now);

        options.Close();
        await Task.Run(coordinator.DiscardAll).WaitAsync(Limit);
        await vm.AcceptAsync();

        AssertFinished(vm, null, "ExpenseConfirmUnavailable", null);
        Assert.Null(coordinator.GetPendingConfirmation());
        Assert.Equal(Codes.ProposalNotFound, coordinator.Accept(waiting.Id).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, coordinator.Accept(idle.Id).ErrorCode);
        Assert.Equal(Codes.WriteDisabled,
            coordinator.Proposals.RequestRegistration(idle.Id, idle.Digest, true).ErrorCode);
        AssertNoNewProposals(coordinator, options);
        Assert.Empty(_f.Expenses());
    }

    [Fact]
    public void Accepting_between_Close_and_DiscardAll_writes_nothing()
    {
        var (coordinator, options) = Application();
        var waiting = Pending(coordinator);

        options.Close();
        var result = coordinator.Accept(waiting.Id);

        Assert.Equal(ExpenseProposalState.Conflict, result.Status!.State);
        Assert.Empty(_f.Expenses());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_does_not_block_on_a_held_save(bool afterTheChecks)
    {
        var (coordinator, options) = Application();
        var waiting = Pending(coordinator);
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Action hold = () =>
        {
            saving.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        if (afterTheChecks)
            _f.OnCommitting = hold;
        else
            _f.OnStarted = hold;

        var accept = Task.Run(() => coordinator.Accept(waiting.Id));
        Assert.True(saving.Wait(Limit));
        await Task.Run(options.Close).WaitAsync(Limit);
        // The save is still held: DiscardAll has to give up on its own.
        await Task.Run(coordinator.DiscardAll).WaitAsync(Limit);
        Assert.False(accept.IsCompleted);

        release.Set();
        var result = await accept.WaitAsync(Limit);
        _f.OnStarted = null;
        _f.OnCommitting = null;

        // Before its checks the save sees the application closing; past them it may end, but never halfway.
        if (afterTheChecks)
        {
            Assert.Equal(ExpenseProposalState.Registered, result.Status!.State);
            Assert.Single(_f.Expenses());
        }
        else
        {
            Assert.Equal(ExpenseProposalState.Conflict, result.Status!.State);
            Assert.Empty(_f.Expenses());
        }
        var count = _f.Expenses().Count;
        coordinator.Accept(waiting.Id);
        Assert.Equal(count, _f.Expenses().Count);
        AssertNoNewProposals(coordinator, options);
    }
}
