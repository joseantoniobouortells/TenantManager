using System;
using System.Threading;
using TenantManager.App.Data;
using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>
/// Owned by the application. An MCP client must only receive <see cref="Proposals"/>, a separate object that cannot be
/// cast to the interface that accepts proposals.
/// </summary>
public sealed class PaymentRegistrationCoordinator : IPaymentConfirmationCoordinator
{
    internal const string WriteDisabledMessage = "Registering payments through MCP is disabled.";

    private static readonly TimeSpan DiscardWait = TimeSpan.FromSeconds(5);

    private readonly object _saveLock = new();
    private readonly PaymentProposalStore _store;
    private readonly PaymentProposalBuilder _builder;
    private readonly PaymentCommitService _commit;
    private readonly PaymentRegistrationOptions _options;

    /// <param name="dbFactory">Creates a new writable context on each call. There is no default database.</param>
    /// <param name="options">Permission and expiry for payments; read on each operation.</param>
    /// <param name="confirmationSlot">Shared with other coordinators to allow only one pending confirmation among all of them.</param>
    public PaymentRegistrationCoordinator(
        Func<AppDbContext> dbFactory,
        PaymentAuditLog audit,
        PaymentRegistrationOptions options,
        Func<DateTimeOffset>? clock = null,
        ConfirmationSlot? confirmationSlot = null)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(options);

        clock ??= () => DateTimeOffset.UtcNow;
        _options = options;
        _store = new PaymentProposalStore(clock, confirmationSlot);
        _builder = new PaymentProposalBuilder(dbFactory, clock);
        _commit = new PaymentCommitService(dbFactory, audit, options, clock);
        Proposals = new ProposalCoordinator(this);
    }

    /// <summary>The only part that an MCP client may receive.</summary>
    public IPaymentProposalCoordinator Proposals { get; }

    public event Action<PaymentProposalStatus>? ConfirmationRequested;

    public PaymentProposalStatus? GetPendingConfirmation() => _store.GetPending();

    public PaymentRegistrationResult Accept(string proposalId)
    {
        // Claiming inside the lock makes a simultaneous accept wait and then receive the final state.
        lock (_saveLock)
        {
            var (claimed, current) = _store.TryBeginSave(proposalId);
            return claimed == null ? current : _store.CompleteSave(claimed.Id, _commit.Commit(claimed));
        }
    }

    public PaymentRegistrationResult Reject(string proposalId) => _store.Reject(proposalId);

    public void DiscardAll()
    {
        _store.DiscardAll();
        if (Monitor.TryEnter(_saveLock, DiscardWait))
            Monitor.Exit(_saveLock);
    }

    private PaymentRegistrationResult Propose(PaymentRequest request)
    {
        if (!_options.IsWriteEnabled)
            return WriteDisabled();

        var (details, error) = _builder.Build(request);
        return details == null
            ? error!
            : PaymentRegistrationResult.Success(_store.Add(details, TimeSpan.FromMinutes(_options.ExpiryMinutes)));
    }

    private PaymentRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed)
    {
        if (!_options.IsWriteEnabled)
            return WriteDisabled();

        if (!userConfirmed)
        {
            return PaymentRegistrationResult.Failure(
                PaymentRegistrationErrorCodes.ConfirmationRequired,
                "Show the proposal to the user and set userConfirmed=true only after the user confirms it.");
        }

        var (result, started) = _store.RequestConfirmation(proposalId, digest);
        if (started)
            ConfirmationRequested?.Invoke(result.Status!);
        return result;
    }

    private static PaymentRegistrationResult WriteDisabled() =>
        PaymentRegistrationResult.Failure(PaymentRegistrationErrorCodes.WriteDisabled, WriteDisabledMessage);

    private sealed class ProposalCoordinator : IPaymentProposalCoordinator
    {
        private readonly PaymentRegistrationCoordinator _owner;

        public ProposalCoordinator(PaymentRegistrationCoordinator owner) => _owner = owner;

        public PaymentRegistrationResult Propose(PaymentRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _owner.Propose(request);
        }

        public PaymentRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed) =>
            _owner.RequestRegistration(proposalId, digest, userConfirmed);

        public PaymentRegistrationResult GetStatus(string proposalId) => _owner._store.Get(proposalId);
    }
}
