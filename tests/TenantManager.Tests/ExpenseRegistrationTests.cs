using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TenantManager.App.Data;
using TenantManager.Core.Services.ExpenseRegistration;
using Codes = TenantManager.Core.Services.ExpenseRegistration.ExpenseRegistrationErrorCodes;
using Reasons = TenantManager.Core.Services.ExpenseRegistration.ExpenseReasonCodes;

namespace TenantManager.Tests;

public class ExpenseRegistrationTests : IDisposable
{
    private readonly ExpenseFixture _f = new();

    public void Dispose() => _f.Dispose();

    private void AssertNotProposed(ExpenseRegistrationResult result, string errorCode)
    {
        Assert.False(result.Ok);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Null(result.Status);
    }

    private void AssertNothingRegistered(ExpenseRegistrationResult result, ExpenseProposalState state)
    {
        Assert.Equal(state, result.Status!.State);
        Assert.DoesNotContain(result.Status.Rows, r => r.Outcome == ExpenseRowOutcomeKind.Created || r.ExpenseInvoiceId != null);
        Assert.Empty(_f.Expenses());
    }

    [Fact]
    public void Single_expense_is_created_only_after_acceptance_with_its_category_period_and_amount()
    {
        var notified = new List<ExpenseProposalStatus>();
        _f.Coordinator.ConfirmationRequested += notified.Add;

        var proposal = _f.Propose();
        Assert.Equal(45.00m, proposal.Total);
        Assert.Equal(ExpenseProposalSource.Single, proposal.Source);
        Assert.Matches("^[0-9a-fA-F]{64}$", proposal.Digest);
        Assert.Equal(_f.Now.AddMinutes(15), proposal.ExpiresAt);
        Assert.Empty(_f.Expenses());

        _f.Await(proposal);
        _f.Await(proposal);
        Assert.Single(notified);
        Assert.Equal(proposal.Id, _f.Coordinator.GetPendingConfirmation()!.Proposal.Id);
        Assert.Empty(_f.Expenses());

        var accepted = _f.Coordinator.Accept(proposal.Id);

        var expense = Assert.Single(_f.Expenses());
        Assert.Equal((_f.PropertyId, _f.PowerId, 2026, 12, 45.00m, "Suministro Nimbo"),
            (expense.PropertyId, expense.CategoryId, expense.Year, expense.Month, expense.Amount, expense.Concept));
        Assert.Equal(ExpenseProposalState.Registered, accepted.Status!.State);
        var row = Assert.Single(accepted.Status.Rows);
        Assert.Equal((ExpenseRowOutcomeKind.Created, (int?)expense.Id), (row.Outcome, row.ExpenseInvoiceId));
        Assert.Null(accepted.Status.Warning);
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
    }

    [Fact]
    public void Repeating_request_and_acceptance_returns_the_same_identifiers_without_new_expenses()
    {
        var proposal = _f.Await();
        var id = _f.Coordinator.Accept(proposal.Id).Status!.Rows.Single().ExpenseInvoiceId;

        var again = new[]
        {
            _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true),
            _f.Coordinator.Accept(proposal.Id),
            _f.Coordinator.Reject(proposal.Id),
            _f.Client.GetStatus(proposal.Id)
        };

        Assert.All(again, r =>
        {
            Assert.Equal(ExpenseProposalState.Registered, r.Status!.State);
            Assert.Equal(id, r.Status.Rows.Single().ExpenseInvoiceId);
        });
        Assert.Single(_f.Expenses());
    }

    [Theory]
    [InlineData(1999, 12, false)]
    [InlineData(2000, 12, true)]
    [InlineData(2100, 12, true)]
    [InlineData(2101, 12, false)]
    [InlineData(2026, 0, false)]
    [InlineData(2026, 1, true)]
    [InlineData(2026, 12, true)]
    [InlineData(2026, 13, false)]
    public void Period_limits(int year, int month, bool valid)
    {
        var result = _f.Client.ProposeSingle(_f.Single(year: year, month: month));

        if (valid)
            Assert.True(result.Ok, ExpenseFixture.Describe(result));
        else
            AssertNotProposed(result, Codes.InvalidRows);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("len:200", true)]
    [InlineData("len:201", false)]
    public void Concept_limits(string? concept, bool valid)
    {
        if (concept?.StartsWith("len:") == true)
            concept = new string('x', int.Parse(concept[4..]));

        var result = _f.Client.ProposeSingle(_f.Single(concept: concept!));

        if (valid)
            Assert.True(result.Ok, ExpenseFixture.Describe(result));
        else
            AssertNotProposed(result, Codes.InvalidRows);
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("-45.00", false)]
    [InlineData("0.01", true)]
    [InlineData("10.001", false)]
    [InlineData("1234.56", true)]
    public void Amount_limits(string text, bool valid)
    {
        var amount = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

        var result = _f.Client.ProposeSingle(_f.Single(amount: amount));

        if (valid)
        {
            var proposal = _f.Await(result.Status!.Proposal);
            _f.Coordinator.Accept(proposal.Id);
            Assert.Equal(amount, Assert.Single(_f.Expenses()).Amount);
        }
        else
        {
            AssertNotProposed(result, Codes.InvalidRows);
        }
    }

    [Fact]
    public void Property_category_and_period_must_exist()
    {
        var requests = new[]
        {
            _f.Single() with { PropertyId = 9999 },
            _f.Single() with { PropertyId = _f.InactivePropertyId },
            _f.Single() with { CategoryId = 9999 },
            _f.Single() with { CategoryId = null },
            _f.Single() with { Year = null },
            _f.Single() with { Month = null }
        };

        Assert.All(requests, r => AssertNotProposed(_f.Client.ProposeSingle(r), Codes.InvalidRows));
        Assert.Empty(_f.Expenses());
    }

    [Fact]
    public void Writing_disabled_refuses_proposal_and_request()
    {
        var proposal = _f.Propose();
        _f.WriteEnabled = false;
        var opened = 0;
        _f.Coordinator.ConfirmationRequested += _ => opened++;

        AssertNotProposed(_f.Client.ProposeSingle(_f.Single()), Codes.WriteDisabled);
        AssertNotProposed(_f.ProposeStatement("a.csv", ExpenseFixture.Csv(("02/12/2026", "Cargo Nimbo", "-10,00", "EUR"))), Codes.WriteDisabled);
        var requested = _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true);

        Assert.Equal(Codes.WriteDisabled, requested.ErrorCode);
        Assert.Equal(0, opened);
        Assert.Empty(_f.Expenses());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Writing_disabled_when_accepting_registers_nothing(bool insideTransaction)
    {
        var proposal = _f.Await();
        if (insideTransaction)
            _f.OnStarted = () => _f.WriteEnabled = false;
        else
            _f.WriteEnabled = false;

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingRegistered(result, ExpenseProposalState.Conflict);
        Assert.Equal(Codes.WriteDisabled, result.Status!.ReasonCode);
    }

    [Fact]
    public void Request_needs_user_confirmation_the_same_digest_and_an_existing_proposal()
    {
        var proposal = _f.Propose();
        var other = _f.Propose(_f.Single(amount: 46m));
        var opened = 0;
        _f.Coordinator.ConfirmationRequested += _ => opened++;

        Assert.Equal(Codes.ConfirmationRequired, _f.Client.RequestRegistration(proposal.Id, proposal.Digest, false).ErrorCode);
        Assert.Equal(Codes.DigestMismatch, _f.Client.RequestRegistration(proposal.Id, other.Digest, true).ErrorCode);
        Assert.Equal(Codes.DigestMismatch, _f.Client.RequestRegistration(proposal.Id, "", true).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Client.RequestRegistration("missing", proposal.Digest, true).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Client.GetStatus("missing").ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Coordinator.Accept("missing").ErrorCode);

        var early = _f.Coordinator.Accept(proposal.Id);
        Assert.False(early.Ok);
        Assert.Equal(0, opened);
        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Empty(_f.Expenses());

        _f.Await(proposal);
        Assert.Equal(Codes.ConfirmationInProgress, _f.Client.RequestRegistration(other.Id, other.Digest, true).ErrorCode);
        Assert.Equal(ExpenseProposalState.Proposed, _f.Client.GetStatus(other.Id).Status!.State);
        Assert.Equal(1, opened);
    }

    [Fact]
    public void Different_content_gives_a_different_digest()
    {
        var digests = new[]
        {
            _f.Propose().Digest,
            _f.Propose(_f.Single(amount: 45.01m)).Digest,
            _f.Propose(_f.Single(month: 11)).Digest,
            _f.Propose(_f.Single(notes: "Nota ficticia")).Digest,
            _f.Propose(_f.Single(concept: "Suministro Cirro")).Digest
        };

        Assert.Equal(digests.Length, digests.Distinct().Count());
    }

    [Theory]
    [InlineData(899, true)]
    [InlineData(900, false)]
    public void Acceptance_is_possible_only_before_expiry(int seconds, bool accepted)
    {
        var proposal = _f.Await();
        _f.Now = _f.Now.AddSeconds(seconds);

        var result = _f.Coordinator.Accept(proposal.Id);

        if (accepted)
        {
            Assert.Equal(ExpenseProposalState.Registered, result.Status!.State);
            Assert.Single(_f.Expenses());
        }
        else
        {
            Assert.Equal(Codes.ProposalExpired, result.ErrorCode);
            AssertNothingRegistered(result, ExpenseProposalState.Expired);
            Assert.Null(_f.Coordinator.GetPendingConfirmation());
        }
    }

    [Fact]
    public void Expiry_reached_inside_the_transaction_registers_nothing()
    {
        var proposal = _f.Await();
        _f.OnStarted = () => _f.Now = proposal.ExpiresAt;

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingRegistered(result, ExpenseProposalState.Expired);
    }

    [Fact]
    public void Changing_the_expiry_setting_only_affects_new_proposals()
    {
        var old = _f.Propose();
        _f.ExpiryMinutes = 1;
        var fresh = _f.Propose(_f.Single(amount: 46m));

        Assert.Equal(_f.Now.AddMinutes(15), _f.Client.GetStatus(old.Id).Status!.Proposal.ExpiresAt);
        Assert.Equal(_f.Now.AddMinutes(1), fresh.ExpiresAt);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(60, 60)]
    [InlineData(61, 60)]
    public void Expiry_setting_is_limited_to_1_to_60_minutes(int setting, int minutes)
    {
        _f.ExpiryMinutes = setting;

        Assert.Equal(_f.Now.AddMinutes(minutes), _f.Propose().ExpiresAt);
    }

    [Fact]
    public void Expired_pending_proposal_lets_another_one_wait()
    {
        var first = _f.Await();
        _f.Now = _f.Now.AddMinutes(10);
        var second = _f.Propose(_f.Single(amount: 46m));
        _f.Now = _f.Now.AddMinutes(5);

        _f.Await(second);

        Assert.Equal(ExpenseProposalState.Expired, _f.Client.GetStatus(first.Id).Status!.State);
        Assert.Equal(second.Id, _f.Coordinator.GetPendingConfirmation()!.Proposal.Id);
    }

    [Fact]
    public void Rejected_proposal_writes_nothing_and_cannot_be_accepted()
    {
        var proposal = _f.Await();

        var rejected = _f.Coordinator.Reject(proposal.Id);
        var accepted = _f.Coordinator.Accept(proposal.Id);
        var requested = _f.Client.RequestRegistration(proposal.Id, proposal.Digest, true);

        AssertNothingRegistered(rejected, ExpenseProposalState.Rejected);
        Assert.Equal(ExpenseProposalState.Rejected, accepted.Status!.State);
        Assert.Equal(ExpenseProposalState.Rejected, requested.Status!.State);
        Assert.Empty(_f.Expenses());
    }

    [Theory]
    [InlineData("category_deleted")]
    [InlineData("category_renamed")]
    [InlineData("property_deactivated")]
    [InlineData("equal_expense_added")]
    public void Data_changed_after_the_proposal_is_a_conflict(string change)
    {
        var proposal = _f.Await();
        _f.Edit(db =>
        {
            switch (change)
            {
                case "category_deleted": db.ExpenseCategories.Remove(db.ExpenseCategories.Find(_f.PowerId)!); break;
                case "category_renamed": db.ExpenseCategories.Find(_f.PowerId)!.Name = "Otra"; break;
                case "property_deactivated": db.Properties.Find(_f.PropertyId)!.IsActive = false; break;
            }
        });
        if (change == "equal_expense_added")
            _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.00m, 2026, 12);
        var before = _f.Expenses().Count;

        var result = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(ExpenseProposalState.Conflict, result.Status!.State);
        Assert.Equal(ExpenseRowOutcomeKind.Conflict, result.Status.Rows.Single().Outcome);
        Assert.False(string.IsNullOrEmpty(result.Status.Rows.Single().ReasonCode));
        Assert.Equal(before, _f.Expenses().Count);
        Assert.Equal(ExpenseProposalState.Conflict, _f.Coordinator.Accept(proposal.Id).Status!.State);
        Assert.Equal(before, _f.Expenses().Count);
    }

    [Theory]
    [InlineData(2026, 12, true)]
    [InlineData(2026, 11, true)]
    [InlineData(2027, 1, true)]
    [InlineData(2026, 10, false)]
    public void Probable_duplicates_need_explicit_acceptance(int year, int month, bool probable)
    {
        _f.AddExpense(_f.PropertyId, "Suministro Nimbo", 45.00m, year, month);

        var result = _f.Client.ProposeSingle(_f.Single());

        if (!probable)
        {
            Assert.True(result.Ok, ExpenseFixture.Describe(result));
            return;
        }

        AssertNotProposed(result, Codes.DuplicateNotAccepted);
        var proposal = _f.Await(_f.Single(acceptDuplicate: true));
        Assert.Equal(ExpenseProposalState.Registered, _f.Coordinator.Accept(proposal.Id).Status!.State);
        Assert.Equal(2, _f.Expenses().Count);
    }

    [Fact]
    public void Amount_only_coincidence_warns_and_other_properties_do_not_interfere()
    {
        _f.AddExpense(_f.PropertyId, "Fontaneria Delta", 45.00m, 2026, 12);
        _f.AddExpense(_f.OtherPropertyId, "Suministro Nimbo", 45.00m, 2026, 12);

        var proposal = _f.Await();

        var match = Assert.Single(proposal.Rows.Single().Duplicates);
        Assert.Equal(TenantManager.Core.Services.BankImport.BankDuplicateMatchStrength.WeakAmountOnly, match.MatchStrength);
        _f.AddExpense(_f.OtherPropertyId, "Suministro Nimbo", 45.00m, 2026, 12);
        Assert.Equal(ExpenseProposalState.Registered, _f.Coordinator.Accept(proposal.Id).Status!.State);
    }

    [Fact]
    public void DiscardAll_removes_proposals_and_writes_nothing()
    {
        var proposed = _f.Propose(_f.Single(amount: 46m));
        var waiting = _f.Await();

        _f.Coordinator.DiscardAll();

        Assert.Null(_f.Coordinator.GetPendingConfirmation());
        Assert.Equal(Codes.ProposalNotFound, _f.Client.GetStatus(proposed.Id).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Client.GetStatus(waiting.Id).ErrorCode);
        Assert.Equal(Codes.ProposalNotFound, _f.Coordinator.Accept(waiting.Id).ErrorCode);
        Assert.Empty(_f.Expenses());
    }

    [Fact]
    public void Only_the_latest_100_final_states_are_kept()
    {
        var ids = new List<string>();
        for (int i = 0; i < 101; i++)
        {
            var proposal = _f.Await();
            _f.Coordinator.Reject(proposal.Id);
            ids.Add(proposal.Id);
        }

        Assert.Equal(Codes.ProposalNotFound, _f.Client.GetStatus(ids[0]).ErrorCode);
        Assert.All(ids.Skip(1), id => Assert.Equal(ExpenseProposalState.Rejected, _f.Client.GetStatus(id).Status!.State));
    }

    [Fact]
    public void A_row_failing_in_the_middle_of_the_batch_leaves_no_rows()
    {
        var content = ExpenseFixture.Csv(
            ("02/12/2026", "Cargo Alfa", "-10,00", "EUR"),
            ("03/12/2026", "Cargo Beta", "-20,00", "EUR"),
            ("04/12/2026", "Cargo Gamma", "-30,00", "EUR"));
        var rows = _f.Preview("lote.csv", content).Rows;
        var proposed = _f.ProposeStatement("lote.csv", content, rows.Select(r => _f.Select(r)).ToArray());
        Assert.True(proposed.Ok, ExpenseFixture.Describe(proposed));
        var proposal = _f.Await(proposed.Status!.Proposal);
        _f.Sql("CREATE TRIGGER fail_second BEFORE INSERT ON ExpenseInvoices " +
               "WHEN (SELECT COUNT(*) FROM ExpenseInvoices) >= 1 BEGIN SELECT RAISE(ABORT, 'boom'); END");

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingRegistered(result, ExpenseProposalState.Failed);
        Assert.Equal(
            new[] { ExpenseRowOutcomeKind.Skipped, ExpenseRowOutcomeKind.Error, ExpenseRowOutcomeKind.Skipped },
            result.Status!.Rows.Select(r => r.Outcome));
        Assert.All(result.Status.Rows, r => Assert.False(string.IsNullOrEmpty(r.ReasonCode)));
    }

    [Fact]
    public void Error_before_the_commit_is_failed()
    {
        var proposal = _f.Await();
        _f.OnCommitting = () => throw new InvalidOperationException("boom");

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingRegistered(result, ExpenseProposalState.Failed);
    }

    [Fact]
    public void Error_after_an_applied_commit_is_registered()
    {
        var proposal = _f.Await();
        _f.OnCommitted = () => throw new InvalidOperationException("boom");

        var result = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(ExpenseProposalState.Registered, result.Status!.State);
        Assert.Equal(Assert.Single(_f.Expenses()).Id, result.Status.Rows.Single().ExpenseInvoiceId);
    }

    [Fact]
    public void Unverifiable_commit_is_uncertain_and_is_never_inserted_again()
    {
        var proposal = _f.Await();
        _f.OnCommitted = () =>
        {
            _f.FactoryBroken = true;
            throw new InvalidOperationException("boom");
        };

        var result = _f.Coordinator.Accept(proposal.Id);
        _f.FactoryBroken = false;
        _f.OnCommitted = null;
        var again = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(ExpenseProposalState.Uncertain, result.Status!.State);
        Assert.DoesNotContain(result.Status.Rows, r => r.Outcome == ExpenseRowOutcomeKind.Created);
        Assert.Equal(ExpenseProposalState.Uncertain, again.Status!.State);
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public void Simultaneous_acceptances_create_the_expense_once()
    {
        for (int round = 0; round < 25; round++)
        {
            var proposal = _f.Await(_f.Single(amount: 100m + round));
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

            var expense = Assert.Single(_f.Expenses(), e => e.Amount == 100m + round);
            Assert.All(results, r =>
            {
                Assert.Equal(ExpenseProposalState.Registered, r.Status!.State);
                Assert.Equal(expense.Id, r.Status.Rows.Single().ExpenseInvoiceId);
            });
        }

        Assert.Equal(25, _f.Expenses().Count);
    }

    [Fact]
    public async Task Rejecting_and_accepting_at_once_ends_in_one_consistent_state()
    {
        for (int round = 0; round < 25; round++)
        {
            var proposal = _f.Await(_f.Single(amount: 200m + round));
            using var barrier = new Barrier(2);
            Task<ExpenseRegistrationResult> Run(Func<string, ExpenseRegistrationResult> action) =>
                Task.Factory.StartNew(() =>
                {
                    Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
                    return action(proposal.Id);
                }, TaskCreationOptions.LongRunning);

            var accept = Run(_f.Coordinator.Accept);
            var reject = Run(_f.Coordinator.Reject);
            await Task.WhenAll(accept, reject);

            var state = _f.Client.GetStatus(proposal.Id).Status!.State;
            var count = _f.Expenses().Count(e => e.Amount == 200m + round);
            Assert.True(
                (state, count) is (ExpenseProposalState.Registered, 1) or (ExpenseProposalState.Rejected, 0),
                $"{state} with {count} expenses");
        }
    }

    [Fact]
    public async Task While_saving_it_cannot_be_rejected_and_DiscardAll_waits_for_the_save()
    {
        var proposal = _f.Await();
        using var saving = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _f.OnCommitting = () =>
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

        Assert.NotEqual(ExpenseProposalState.Rejected, rejected.Status!.State);
        Assert.NotSame(discard, early);
        Assert.Equal(ExpenseProposalState.Registered, result.Status!.State);
        Assert.Single(_f.Expenses());
    }

    [Fact]
    public void The_object_given_to_the_client_cannot_accept()
    {
        Assert.False(_f.Coordinator.Proposals is IExpenseConfirmationCoordinator);
        Assert.IsNotType<ExpenseRegistrationCoordinator>(_f.Coordinator.Proposals);
        Assert.Equal(
            new[] { "GetStatus", "ProposeSingle", "ProposeStatement", "RequestRegistration" },
            typeof(IExpenseProposalCoordinator).GetMethods().Select(m => m.Name).Order());
    }

    // ---- Audit ----

    private static readonly string[] StartedFields = { "timeUtc", "entry", "propertyId", "digest", "source", "rowCount" };

    private static readonly string[] AllowedFields =
        StartedFields.Concat(new[] { "outcome", "expenseIds", "createdCount" }).ToArray();

    private List<JsonElement> AuditEntries(params string[] forbidden)
    {
        var text = File.ReadAllText(_f.AuditPath);
        Assert.EndsWith("\n", text);
        foreach (var value in forbidden)
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);

        var entries = text.TrimEnd('\n').Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();
        Assert.All(entries, e => Assert.All(e.EnumerateObject(), p => Assert.Contains(p.Name, AllowedFields)));
        return entries;
    }

    [Fact]
    public void Audit_of_success_failure_and_conflict_has_only_allowed_fields_and_no_expense_data()
    {
        var content = ExpenseFixture.Csv(("02/12/2026", "Zzbanco Secreto", "-9137,41", "EUR"));
        var row = _f.Preview("zzarchivo-privado.csv", content).Rows.Single();
        var statement = _f.ProposeStatement("zzarchivo-privado.csv", content, _f.Select(row, "Zzconcepto Extracto"));
        Assert.True(statement.Ok, ExpenseFixture.Describe(statement));
        _f.Coordinator.Accept(_f.Await(statement.Status!.Proposal).Id);

        var failing = _f.Await(_f.Single(8246.73m, "Zzconcepto Fallo", notes: "Zznota Reservada"));
        _f.OnCommitting = () => throw new InvalidOperationException("Zzconcepto en excepcion");
        _f.Coordinator.Accept(failing.Id);
        _f.OnCommitting = null;

        var conflicting = _f.Await(_f.Single(7355.19m, "Zzconcepto Conflicto", notes: "Zznota Reservada"));
        _f.Edit(db => db.Properties.Find(_f.PropertyId)!.IsActive = false);
        _f.Coordinator.Accept(conflicting.Id);

        var entries = AuditEntries(
            "zzconcepto", "zzbanco", "zznota", "zzarchivo", "Aurora", "Electricidad",
            "9137.41", "9137,41", "8246.73", "7355.19");
        Assert.Equal(6, entries.Count);
        var finished = entries.Where(e => e.TryGetProperty("outcome", out _)).ToList();
        Assert.Equal(new[] { "registered", "failed", "conflict" }, finished.Select(e => e.GetProperty("outcome").GetString()));
        Assert.Equal(
            _f.Expenses().Select(e => e.Id),
            finished[0].GetProperty("expenseIds").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Empty(finished[1].GetProperty("expenseIds").EnumerateArray());
        Assert.Equal("statement", entries[0].GetProperty("source").GetString());
        Assert.Equal(_f.PropertyId, entries[0].GetProperty("propertyId").GetInt32());
        Assert.Equal(statement.Status.Proposal.Digest, entries[0].GetProperty("digest").GetString());
        Assert.Equal(1, entries[0].GetProperty("rowCount").GetInt32());
        Assert.Equal(TimeSpan.Zero, entries[0].GetProperty("timeUtc").GetDateTimeOffset().Offset);
    }

    [Fact]
    public void Audit_file_is_readable_only_by_its_owner()
    {
        if (OperatingSystem.IsWindows())
            return;
        File.WriteAllText(_f.AuditPath, string.Empty);
        File.SetUnixFileMode(_f.AuditPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        _f.Coordinator.Accept(_f.Await().Id);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_f.AuditPath));
    }

    [Fact]
    public void Without_the_started_entry_nothing_is_registered()
    {
        Directory.CreateDirectory(_f.AuditPath);
        var proposal = _f.Await();

        var result = _f.Coordinator.Accept(proposal.Id);

        AssertNothingRegistered(result, ExpenseProposalState.Failed);
        Assert.Equal(Reasons.AuditUnavailable, result.Status!.ReasonCode);
    }

    [Fact]
    public void Failure_of_the_final_entry_keeps_registered_with_a_warning()
    {
        var proposal = _f.Await();
        _f.OnCommitted = () =>
        {
            File.Delete(_f.AuditPath);
            Directory.CreateDirectory(_f.AuditPath);
        };

        var result = _f.Coordinator.Accept(proposal.Id);

        Assert.Equal(ExpenseProposalState.Registered, result.Status!.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Status.Warning));
        Assert.Single(_f.Expenses());
    }
}

// Changes an environment variable and the static settings path.
[Collection("SettingsFile")]
public class ExpenseAuditPathTests
{
    [Fact]
    public void Default_path_is_next_to_settings_and_the_environment_variable_overrides_it()
    {
        var previousVariable = Environment.GetEnvironmentVariable(ExpenseAuditLog.AuditFileEnvVar);
        var previousSettings = SettingsPersistence.SettingsFilePath;
        var dir = Path.Combine(Path.GetTempPath(), "tm-expense-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            SettingsPersistence.SettingsFilePath = Path.Combine(dir, "settings.json");
            Environment.SetEnvironmentVariable(ExpenseAuditLog.AuditFileEnvVar, null);
            Assert.Equal(Path.Combine(dir, "expense-registration-audit.jsonl"), ExpenseAuditLog.GetDefaultFilePath());

            var overridden = Path.Combine(dir, "otro", "registro.jsonl");
            Environment.SetEnvironmentVariable("TENANTMANAGER_EXPENSE_AUDIT_FILE", overridden);
            Assert.Equal(overridden, ExpenseAuditLog.GetDefaultFilePath());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExpenseAuditLog.AuditFileEnvVar, previousVariable);
            SettingsPersistence.SettingsFilePath = previousSettings;
        }
    }
}
