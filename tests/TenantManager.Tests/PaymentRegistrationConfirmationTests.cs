using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TenantManager.App.Domain;
using TenantManager.Core.Services.PaymentRegistration;
using Codes = TenantManager.Core.Services.PaymentRegistration.PaymentRegistrationErrorCodes;
using Reasons = TenantManager.Core.Services.PaymentRegistration.PaymentReasonCodes;
using State = TenantManager.Core.Services.PaymentRegistration.PaymentProposalState;

namespace TenantManager.Tests;

/// <summary>Rules 7, 8 and 9 of P-052: confirmation, conflicts, failures and audit.</summary>
public class PaymentRegistrationConfirmationTests : IDisposable
{
    private readonly PaymentFixture _f = new();

    public void Dispose() => _f.Dispose();

    private void AssertNothingSaved(PaymentRegistrationResult result, State state, List<string> before)
    {
        Assert.True(result.Status?.State == state, PaymentFixture.Describe(result));
        Assert.Null(result.Status!.PaymentId);
        Assert.Equal(before, _f.Snapshot());
    }

    // ---- Confirmation ----

    [Fact]
    public void Nothing_is_saved_until_the_application_accepts_and_repetitions_do_not_save_again()
    {
        var notified = new List<PaymentProposalStatus>();
        _f.Coordinator.ConfirmationRequested += notified.Add;
        var proposal = _f.Propose();
        Assert.Matches("^[0-9a-f]{64}$", proposal.Digest);
        Assert.Equal(_f.Db.Now.AddMinutes(15), proposal.ExpiresAt);

        _f.Await(proposal);
        _f.Await(proposal);
        Assert.Single(notified);
        Assert.Equal(proposal.Id, _f.Coordinator.GetPendingConfirmation()!.Proposal.Id);
        Assert.Empty(_f.Payments());

        var accepted = _f.Coordinator.Accept(proposal.Id);
        var id = Assert.Single(_f.Payments()).Id;
        var again = new[]
        {
            accepted,
            _f.Coordinator.Accept(proposal.Id),
            _f.Coordinator.Reject(proposal.Id),
            _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true),
            _f.Client.GetStatus(proposal.Id)
        };

        Assert.All(again, r => Assert.Equal((State.Registered, (int?)id), (r.Status!.State, r.Status.PaymentId)));
        Assert.Single(_f.Payments());
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
    }

    [Fact]
    public void A_used_proposal_does_not_add_the_amount_twice_to_a_partial_month()
    {
        _f.AddPayment(12, 100m);
        var proposal = _f.Await(_f.Request(50m));

        _f.Coordinator.Accept(proposal.Id);
        _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(150m, Assert.Single(_f.Payments()).PaidAmount);
    }

    [Fact]
    public void Permission_is_disabled_by_default_and_independent()
    {
        var options = new PaymentRegistrationOptions();
        Assert.False(options.IsWriteEnabled);
        options.IsWriteEnabled = true;
        options.Close();
        options.IsWriteEnabled = true;
        Assert.False(options.IsWriteEnabled);

        _f.Options.IsWriteEnabled = false;
        var result = _f.Client.Propose(_f.Request());
        Assert.Equal((false, Codes.WriteDisabled), (result.Ok, result.ErrorCode));
        Assert.Null(result.Status);
    }

    [Theory]
    [InlineData("before_request")]
    [InlineData("before_accept")]
    [InlineData("inside_transaction")]
    public void Permission_withdrawn_in_between_saves_nothing(string when)
    {
        var proposal = _f.Propose();
        if (when == "before_request")
        {
            _f.Options.IsWriteEnabled = false;
            Assert.Equal(Codes.WriteDisabled, _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true).ErrorCode);
            Assert.Null(_f.Coordinator.GetPendingConfirmation());
            Assert.Empty(_f.Payments());
            return;
        }

        _f.Await(proposal);
        if (when == "before_accept")
            _f.Options.Close();
        else
            _f.Db.OnStarted = () => _f.Options.IsWriteEnabled = false;

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Conflict, new List<string>());
        Assert.Equal(Codes.WriteDisabled, result.Status!.ReasonCode);
    }

    [Fact]
    public void Request_needs_user_confirmation_the_same_digest_and_an_existing_proposal()
    {
        var proposal = _f.Propose();
        var other = _f.Propose(_f.Request(100m));
        Assert.NotEqual(proposal.Digest, other.Digest);

        Assert.Equal(Codes.ConfirmationRequired, _f.Client.RequestRegistration(proposal.Id, proposal.Digest, false).ErrorCode);
        Assert.Equal(Codes.DigestMismatch, _f.Client.RequestRegistration(proposal.Id, other.Digest, true).ErrorCode);
        Assert.Equal(Codes.DigestMismatch, _f.Client.RequestRegistration(proposal.Id, "", true).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Client.RequestRegistration("missing", proposal.Digest, true).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Client.GetStatus("missing").ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Coordinator.Accept("missing").ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Coordinator.Reject("missing").ErrorCode);
        Assert.Equal(Codes.ConfirmationRequired, _f.Coordinator.Accept(proposal.Id).ErrorCode);
        Assert.Empty(_f.Payments());

        _f.Await(proposal);
        Assert.Equal(Codes.ConfirmationInProgress, _f.Client.RequestRegistration(other.Id, other.Digest, true).ErrorCode);
        Assert.Equal(State.Proposed, _f.Client.GetStatus(other.Id).Status!.State);
    }

    [Theory]
    [InlineData(899, true)]
    [InlineData(900, false)]
    public void Acceptance_is_possible_only_before_expiry(int seconds, bool accepted)
    {
        var proposal = _f.Await();
        _f.Db.Now = _f.Db.Now.AddSeconds(seconds);

        var result = _f.Coordinator.Accept(proposal.Id);

        if (accepted)
        {
            Assert.Equal(State.Registered, result.Status!.State);
            Assert.Single(_f.Payments());
            return;
        }
        Assert.Equal(Codes.ProposalExpired, result.ErrorCode);
        AssertNothingSaved(result, State.Expired, new List<string>());
        Assert.Equal(Codes.ProposalExpired, _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true).ErrorCode);
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
    }

    [Fact]
    public void Expiry_reached_inside_the_transaction_saves_nothing()
    {
        var proposal = _f.Await();
        _f.Db.OnStarted = () => _f.Db.Now = proposal.ExpiresAt;

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Expired, new List<string>());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(60, 60)]
    [InlineData(61, 60)]
    public void Expiry_setting_is_limited_and_affects_only_new_proposals(int setting, int minutes)
    {
        var old = _f.Propose();
        _f.Options.ExpiryMinutes = setting;

        Assert.Equal(_f.Db.Now.AddMinutes(minutes), _f.Propose().ExpiresAt);
        Assert.Equal(_f.Db.Now.AddMinutes(15), _f.Client.GetStatus(old.Id).Status!.Proposal.ExpiresAt);
    }

    [Fact]
    public void Rejected_proposal_cannot_be_accepted()
    {
        var proposal = _f.Await();

        var rejected = _f.Coordinator.Reject(proposal.Id);

        AssertNothingSaved(rejected, State.Rejected, new List<string>());
        Assert.Equal(Reasons.RejectedByUser, rejected.Status!.ReasonCode);
        Assert.Equal(State.Rejected, _f.Coordinator.Accept(proposal.Id).Status!.State);
        Assert.Equal(State.Rejected, _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true).Status!.State);
        Assert.Empty(_f.Payments());
    }

    [Fact]
    public void DiscardAll_removes_every_proposal_and_saves_nothing()
    {
        var proposed = _f.Propose(_f.Request(100m));
        var waiting = _f.Await();

        _f.Coordinator.DiscardAll();

        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Equal(Codes.ProposalNotFound, _f.Client.GetStatus(proposed.Id).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Coordinator.Accept(waiting.Id).ErrorCode);
        Assert.Empty(_f.Payments());
    }

    [Fact]
    public void The_object_given_to_the_client_cannot_accept()
    {
        Assert.False(_f.Coordinator.Proposals is IPaymentConfirmationCoordinator);
        Assert.IsNotType<PaymentRegistrationCoordinator>(_f.Coordinator.Proposals);
        Assert.Equal(
            new[] { "GetStatus", "Propose", "RequestRegistration" },
            typeof(IPaymentProposalCoordinator).GetMethods().Select(m => m.Name).Order());
    }

    // ---- Concurrency ----

    [Fact]
    public void Simultaneous_acceptances_of_one_proposal_add_the_amount_once()
    {
        var id = _f.AddPayment(12, 0.01m);
        for (int round = 1; round <= 20; round++)
        {
            var proposal = _f.Await(_f.Request(1m));
            using var barrier = new Barrier(4);

            var results = Enumerable.Range(0, 4)
                .Select(_ => Task.Factory.StartNew(() =>
                {
                    Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
                    return _f.Coordinator.Accept(proposal.Id);
                }, TaskCreationOptions.LongRunning))
                .ToArray()
                .Select(t => t.GetAwaiter().GetResult())
                .ToList();

            Assert.All(results, r => Assert.Equal((State.Registered, (int?)id), (r.Status!.State, r.Status.PaymentId)));
            Assert.Equal(0.01m + round, Assert.Single(_f.Payments()).PaidAmount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_proposals_of_the_same_month_accepted_at_once_save_only_one(bool existing)
    {
        // Two coordinators: only one proposal per coordinator can await confirmation.
        var second = _f.NewCoordinator();
        for (int round = 0; round < 10; round++)
        {
            int month = round + 1;
            if (existing)
                _f.AddPayment(month, 1m, year: 2025);
            var a = _f.Await(_f.Request(100m, month: month, year: 2025, allowExcess: true));
            var b = second.Proposals.Propose(_f.Request(70m, month: month, year: 2025, allowExcess: true)).Status!.Proposal;
            Assert.True(second.Proposals.RequestRegistration(b.Id, b.Digest, true).Ok);
            using var barrier = new Barrier(2);
            Task<PaymentRegistrationResult> Run(PaymentRegistrationCoordinator c, string id) =>
                Task.Factory.StartNew(() =>
                {
                    Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
                    return c.Accept(id);
                }, TaskCreationOptions.LongRunning);

            var tasks = new[] { Run(_f.Coordinator, a.Id), Run(second, b.Id) };
            var results = tasks.Select(t => t.GetAwaiter().GetResult()).ToList();

            Assert.Equal(
                new[] { State.Registered, State.Conflict },
                results.Select(r => r.Status!.State).Order());
            var payment = Assert.Single(_f.Payments(), p => p.Year == 2025 && p.Month == month);
            var winner = results[0].Status!.State == State.Registered ? 100m : 70m;
            Assert.Equal((existing ? 1m : 0m) + winner, payment.PaidAmount);
        }
    }

    [Fact]
    public async Task While_saving_it_cannot_be_rejected_and_DiscardAll_waits()
    {
        var proposal = _f.Await();
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _f.Db.OnCommitting = () =>
        {
            saving.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var accept = Task.Run(() => _f.Coordinator.Accept(proposal.Id));
        Assert.True(saving.Wait(TimeSpan.FromSeconds(10)));
        var rejected = _f.Coordinator.Reject(proposal.Id);
        var discard = Task.Run(_f.Coordinator.DiscardAll);
        var early = await Task.WhenAny(discard, Task.Delay(300));
        release.Set();
        var result = await accept;
        await discard;

        Assert.NotEqual(State.Rejected, rejected.Status!.State);
        Assert.NotSame(discard, early);
        Assert.Equal(State.Registered, result.Status!.State);
        Assert.Single(_f.Payments());
    }

    // ---- Conflicts ----

    [Theory]
    [InlineData("payment_added", Reasons.PaymentChanged)]
    [InlineData("payment_paid", Codes.AlreadyPaid)]
    [InlineData("contract_rent", Reasons.ContractChanged)]
    [InlineData("contract_end", Reasons.ContractChanged)]
    [InlineData("extension_added", Reasons.ContractChanged)]
    [InlineData("contract_removed", Codes.NoContract)]
    [InlineData("credit_added", Reasons.CreditChanged)]
    [InlineData("property_renamed", Reasons.PropertyChanged)]
    [InlineData("property_deactivated", Codes.PropertyInactive)]
    [InlineData("tenant_renamed", Reasons.TenantChanged)]
    [InlineData("tenant_moved", Codes.TenantNotFound)]
    [InlineData("tenant_removed", Codes.TenantNotFound)]
    public void Data_changed_after_the_proposal_saves_nothing(string change, string reason)
    {
        var proposal = _f.Await(_f.Request(100m));
        switch (change)
        {
            case "payment_added": _f.AddPayment(12, 10m); break;
            case "payment_paid": _f.AddPayment(12, 320m, PaymentStatus.Paid); break;
            case "credit_added": _f.AddPayment(11, 340m, PaymentStatus.Paid); break;
            case "contract_rent": _f.Contract(c => c.MonthlyRent = 320.01m); break;
            case "contract_end": _f.Contract(c => c.EndDate = PaymentFixture.Day(2026, 12, 31)); break;
            case "contract_removed": _f.Db.Edit(db => db.RentalContracts.Remove(db.RentalContracts.Find(_f.ContractId)!)); break;
            case "extension_added":
                _f.Db.Edit(db => db.RentalContractExtensions.Add(new RentalContractExtension
                {
                    RentalContractId = _f.ContractId,
                    PropertyId = _f.PropertyId,
                    StartDate = PaymentFixture.Day(2026, 12, 1),
                    MonthlyRent = 320m,
                    ExpensePaymentType = ExpensePaymentType.Fixed
                }));
                break;
            case "property_renamed": _f.Db.Edit(db => db.Properties.Find(_f.PropertyId)!.Name = "Vivienda Ficticia Cenit"); break;
            case "property_deactivated": _f.Db.Edit(db => db.Properties.Find(_f.PropertyId)!.IsActive = false); break;
            case "tenant_renamed": _f.Db.Edit(db => db.Tenants.Find(_f.TenantId)!.FullName = "Persona Ficticia Vega"); break;
            case "tenant_moved": _f.Db.Edit(db => db.Tenants.Find(_f.TenantId)!.PropertyId = _f.Db.OtherPropertyId); break;
            case "tenant_removed": _f.Db.Edit(db => db.Tenants.Remove(db.Tenants.Find(_f.TenantId)!)); break;
        }
        var before = _f.Snapshot();

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Conflict, before);
        Assert.Equal(reason, result.Status!.ReasonCode);
        Assert.Equal(State.Conflict, _f.Coordinator.Accept(proposal.Id).Status!.State);
        Assert.Equal(before, _f.Snapshot());
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("notes")]
    [InlineData("date")]
    [InlineData("expected")]
    [InlineData("deleted")]
    public void A_changed_partial_record_saves_nothing(string change)
    {
        var id = _f.AddPayment(12, 100m);
        var proposal = _f.Await(_f.Request(50m));
        _f.Db.Edit(db =>
        {
            var p = db.MonthlyPayments.Find(id)!;
            switch (change)
            {
                case "amount": p.PaidAmount = 100.01m; break;
                case "notes": p.Notes = "Nota ficticia nueva"; break;
                case "date": p.PaidDate = new DateTime(2026, 12, 2); break;
                case "expected": p.ExpectedExpenseAmount = 5m; break;
                case "deleted": db.MonthlyPayments.Remove(p); break;
            }
        });
        var before = _f.Snapshot();

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Conflict, before);
        Assert.Equal(Reasons.PaymentChanged, result.Status!.ReasonCode);
    }

    [Fact]
    public void A_new_invoice_changes_the_expected_amount_of_a_new_payment()
    {
        _f.Contract(c =>
        {
            c.ExpensePaymentType = ExpensePaymentType.Variable;
            c.VariableExpensePercentage = 25m;
        });
        var proposal = _f.Await(_f.Request(100m));
        _f.Db.AddExpense(_f.PropertyId, "Suministro Nimbo", 40.02m, 2026, 12);

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Conflict, new List<string>());
        Assert.Equal(Reasons.ExpectedAmountChanged, result.Status!.ReasonCode);
    }

    // ---- Failures ----

    [Theory]
    [InlineData(false, "write")]
    [InlineData(true, "write")]
    [InlineData(false, "commit")]
    [InlineData(true, "commit")]
    public void A_failed_save_or_commit_leaves_nothing_half_done(bool existing, string failure)
    {
        if (existing)
            _f.AddPayment(12, 100m, notes: "Nota ficticia");
        var proposal = _f.Await(_f.Request(50m, notes: "Otra"));
        var before = _f.Snapshot();
        if (failure == "write")
            _f.Db.Sql($"CREATE TRIGGER boom BEFORE {(existing ? "UPDATE" : "INSERT")} ON MonthlyPayments BEGIN SELECT RAISE(ABORT, 'boom'); END");
        else
            _f.Db.OnCommitting = () => throw new InvalidOperationException("boom");

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Failed, before);
        Assert.Equal(Reasons.SaveFailed, result.Status!.ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_error_after_an_applied_commit_is_registered(bool existing)
    {
        if (existing)
            _f.AddPayment(12, 100m);
        var proposal = _f.Await(_f.Request(50m));
        _f.Db.OnCommitted = () => throw new InvalidOperationException("boom");

        var result = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(State.Registered, result.Status!.State);
        Assert.Equal(Assert.Single(_f.Payments()).Id, result.Status.PaymentId);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("modified")]
    public void An_unverifiable_commit_is_uncertain_and_is_not_repeated(string how)
    {
        _f.AddPayment(12, 100m);
        var proposal = _f.Await(_f.Request(50m));
        _f.Db.OnCommitted = () =>
        {
            _f.Db.OnCommitted = null;
            if (how == "unreadable")
                _f.Db.FactoryBroken = true;
            else
                _f.Db.Sql("UPDATE MonthlyPayments SET Notes = 'Cambio ficticio posterior'");
            throw new InvalidOperationException("boom");
        };

        var result = _f.Coordinator.Accept(proposal.Id);
        _f.Db.FactoryBroken = false;
        var again = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(State.Uncertain, result.Status!.State);
        Assert.Null(result.Status.PaymentId);
        Assert.Equal(State.Uncertain, again.Status!.State);
        Assert.Equal(150m, Assert.Single(_f.Payments()).PaidAmount);
    }

    [Fact]
    public void An_unreadable_database_refuses_the_proposal()
    {
        _f.Db.FactoryBroken = true;

        var result = _f.Client.Propose(_f.Request());

        Assert.Equal((false, Codes.WriteUnavailable), (result.Ok, result.ErrorCode));
        Assert.Null(result.Status);
    }

    // ---- Audit ----

    [Fact]
    public void Without_a_writable_audit_nothing_is_saved()
    {
        Directory.CreateDirectory(_f.AuditPath);
        var proposal = _f.Await();

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingSaved(result, State.Failed, new List<string>());
        Assert.Equal(Reasons.AuditUnavailable, result.Status!.ReasonCode);
    }

    [Fact]
    public void A_failure_of_the_final_audit_entry_keeps_the_payment_with_a_warning()
    {
        var proposal = _f.Await();
        _f.Db.OnCommitted = () =>
        {
            File.Delete(_f.AuditPath);
            Directory.CreateDirectory(_f.AuditPath);
        };

        var result = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(State.Registered, result.Status!.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Status.Warning));
        Assert.Single(_f.Payments());
    }

    [Fact]
    public void Audit_has_no_names_notes_or_amounts_and_is_owner_only()
    {
        _f.AddPayment(12, 91.37m, notes: "Zznota Anterior");
        _f.Register(_f.Request(82.46m, notes: "Zznota Reservada"));
        var failing = _f.Await(_f.Request(73.55m, month: 11, notes: "Zznota Fallo"));
        _f.Db.OnCommitting = () => throw new InvalidOperationException("Zzexcepcion Lumen");
        _f.Coordinator.Accept(failing.Id);
        _f.Db.OnCommitting = null;
        var conflicting = _f.Await(_f.Request(64.19m, month: 10, notes: "Zznota Conflicto"));
        _f.Db.Edit(db => db.Properties.Find(_f.PropertyId)!.IsActive = false);
        _f.Coordinator.Accept(conflicting.Id);

        var text = File.ReadAllText(_f.AuditPath);
        foreach (var forbidden in new[] { "zznota", "zzexcepcion", "Lumen", "Aurora", "91.37", "82.46", "73.55", "64.19", "173.83" })
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);

        var entries = text.TrimEnd('\n').Split('\n').Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        Assert.Equal(6, entries.Count);
        var allowed = new[] { "timeUtc", "entry", "propertyId", "existingPaymentId", "digest", "outcome", "reasonCode", "paymentId" };
        Assert.All(entries, e => Assert.All(e.EnumerateObject(), p => Assert.Contains(p.Name, allowed)));
        Assert.Equal(
            new[] { "registered", "failed", "conflict" },
            entries.Where(e => e.TryGetProperty("outcome", out _)).Select(e => e.GetProperty("outcome").GetString()));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_f.AuditPath));
    }
}
