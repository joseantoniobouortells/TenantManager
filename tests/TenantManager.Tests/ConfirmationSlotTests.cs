using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TenantManager.App.Services;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;

namespace TenantManager.Tests;

/// <summary>P-053: one pending confirmation among expenses and payments.</summary>
public class ConfirmationSlotTests : IDisposable
{
    private const string InProgress = "confirmation_in_progress";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly PaymentFixture _f = new();
    private readonly ConfirmationSlot _slot = new();
    private readonly ExpenseRegistrationCoordinator _expenses;
    private readonly PaymentRegistrationCoordinator _payments;
    private int _next;

    public ConfirmationSlotTests()
    {
        _expenses = Expenses(_slot);
        _payments = Payments(_slot);
    }

    public void Dispose() => _f.Dispose();

    private ExpenseRegistrationCoordinator Expenses(ConfirmationSlot? slot) => new(
        _f.Db.Open, new ExpenseAuditLog(_f.Db.AuditPath), () => true, () => 15, () => _f.Db.Now,
        _f.Db.MappingsPath, confirmationSlot: slot);

    private PaymentRegistrationCoordinator Payments(ConfirmationSlot? slot) => new(
        _f.Db.Open, new PaymentAuditLog(_f.AuditPath), _f.Options, () => _f.Db.Now, confirmationSlot: slot);

    private sealed record Item(Func<string?> Request, Action Accept, Action Reject, Action Discard);

    private Item New(
        bool payment, ExpenseRegistrationCoordinator? expenses = null, PaymentRegistrationCoordinator? payments = null)
    {
        var n = _next++;
        if (payment)
        {
            var owner = payments ?? _payments;
            var result = owner.Proposals.Propose(_f.Request(10.01m, month: n % 12 + 1, year: 2025));
            Assert.True(result.Ok, PaymentFixture.Describe(result));
            var p = result.Status!.Proposal;
            return new Item(
                () => owner.Proposals.RequestRegistration(p.Id, p.Digest, true).ErrorCode,
                () => owner.Accept(p.Id), () => owner.Reject(p.Id), owner.DiscardAll);
        }
        else
        {
            var owner = expenses ?? _expenses;
            var result = owner.Proposals.ProposeSingle(
                _f.Db.Single(amount: 100.01m + n, concept: $"Cargo Ficticio {n}"));
            Assert.True(result.Ok, ExpenseFixture.Describe(result));
            var p = result.Status!.Proposal;
            return new Item(
                () => owner.Proposals.RequestRegistration(p.Id, p.Digest, true).ErrorCode,
                () => owner.Accept(p.Id), () => owner.Reject(p.Id), owner.DiscardAll);
        }
    }

    [Theory]
    [InlineData(false, "accept")]
    [InlineData(false, "reject")]
    [InlineData(false, "expire")]
    [InlineData(false, "discard")]
    [InlineData(true, "accept")]
    [InlineData(true, "reject")]
    [InlineData(true, "expire")]
    [InlineData(true, "discard")]
    public void A_pending_one_blocks_the_other_kind_until_it_ends(bool firstIsPayment, string end)
    {
        var first = New(firstIsPayment);
        Assert.Null(first.Request());
        var second = New(!firstIsPayment);
        Assert.Equal(InProgress, second.Request());

        switch (end)
        {
            case "accept": first.Accept(); break;
            case "reject": first.Reject(); break;
            case "discard": first.Discard(); break;
            default:
                _f.Db.Now = _f.Db.Now.AddMinutes(15);
                second = New(!firstIsPayment);
                break;
        }

        Assert.Null(second.Request());
        // The place now belongs to the second one: nothing of the first one can free it.
        first.Reject();
        Assert.Equal(InProgress, New(firstIsPayment).Request());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_in_progress_keeps_the_place_even_after_its_expiry(bool payment)
    {
        var first = New(payment);
        Assert.Null(first.Request());
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _f.Db.OnCommitting = () =>
        {
            saving.Set();
            release.Wait(Limit);
        };
        var accept = Task.Run(first.Accept);
        Assert.True(saving.Wait(Limit));

        _f.Db.Now = _f.Db.Now.AddMinutes(20);
        // Proposing only reads, so it works while the other save is held.
        var other = New(!payment);
        var during = other.Request();
        release.Set();
        await accept;

        Assert.Equal(InProgress, during);
        Assert.Null(other.Request());
    }

    [Fact]
    public async Task Of_many_simultaneous_requests_of_both_kinds_only_one_enters()
    {
        for (int round = 0; round < 10; round++)
        {
            var items = Enumerable.Range(0, 24).Select(i => New(i % 2 == 0)).ToList();
            using var start = new ManualResetEventSlim();
            var tasks = items.Select(item => Task.Run(() =>
            {
                start.Wait(Limit);
                return item.Request();
            })).ToList();
            start.Set();
            var results = await Task.WhenAll(tasks).WaitAsync(Limit);

            Assert.Single(results, r => r == null);
            Assert.Equal(23, results.Count(r => r == InProgress));
            var pending = (_expenses.GetPendingConfirmation() != null ? 1 : 0) +
                          (_payments.GetPendingConfirmation() != null ? 1 : 0);
            Assert.Equal(1, pending);
            items[Array.IndexOf(results, null)].Reject();
        }
    }

    [Fact]
    public void Without_the_shared_slot_expenses_work_as_before()
    {
        var expenses = Expenses(null);
        var payments = Payments(null);

        Assert.Null(New(true, payments: payments).Request());
        var first = New(false, expenses);
        Assert.Null(first.Request());
        var second = New(false, expenses);
        Assert.Equal(InProgress, second.Request());
        first.Reject();
        Assert.Null(second.Request());
    }

    [Fact]
    public void A_payment_window_that_cannot_be_opened_does_not_block_expenses()
    {
        _f.Db.Now = DateTimeOffset.UtcNow;
        _ = new PaymentConfirmationPresenter(
            _payments, a => a(), _ => throw new InvalidOperationException("no window"));

        Assert.Null(New(true).Request());

        Assert.Null(New(false).Request());
    }
}
