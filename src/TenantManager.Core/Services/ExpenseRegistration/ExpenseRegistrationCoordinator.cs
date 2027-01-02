using System;
using System.Threading;
using TenantManager.App.Data;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Owned by the application. The MCP server only receives <see cref="Proposals"/>, a separate object that cannot
/// be cast to the interface that accepts proposals.
/// </summary>
public sealed class ExpenseRegistrationCoordinator : IExpenseConfirmationCoordinator
{
    public const int DefaultExpiryMinutes = 15;
    public const int MinExpiryMinutes = 1;
    public const int MaxExpiryMinutes = 60;

    private static readonly TimeSpan DiscardWait = TimeSpan.FromSeconds(5);

    private readonly object _saveLock = new();
    private readonly ExpenseProposalStore _store;
    private readonly ExpenseProposalBuilder _builder;
    private readonly ExpenseCommitService _commit;
    private readonly Func<bool> _isWriteEnabled;
    private readonly Func<int> _getExpiryMinutes;

    /// <param name="dbFactory">Creates a new writable context on each call. There is no default database.</param>
    /// <param name="isWriteEnabled">Current permission. Called from any thread, also while saving, so it must not wait for the UI thread.</param>
    /// <param name="getExpiryMinutes">Current expiry setting, limited to 1-60. Only affects new proposals.</param>
    /// <param name="mappingsFilePath">Bank column mappings; by default, the same file as the preview.</param>
    /// <param name="confirmationSlot">Shared with other coordinators to allow only one pending confirmation among all of them.</param>
    public ExpenseRegistrationCoordinator(
        Func<AppDbContext> dbFactory,
        ExpenseAuditLog audit,
        Func<bool> isWriteEnabled,
        Func<int> getExpiryMinutes,
        Func<DateTimeOffset>? clock = null,
        string? mappingsFilePath = null,
        ConfirmationSlot? confirmationSlot = null)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(isWriteEnabled);
        ArgumentNullException.ThrowIfNull(getExpiryMinutes);

        clock ??= () => DateTimeOffset.UtcNow;
        _isWriteEnabled = isWriteEnabled;
        _getExpiryMinutes = getExpiryMinutes;
        _store = new ExpenseProposalStore(clock, confirmationSlot);
        _builder = new ExpenseProposalBuilder(dbFactory, mappingsFilePath);
        _commit = new ExpenseCommitService(dbFactory, audit, isWriteEnabled, clock);
        Proposals = new ProposalCoordinator(this);
    }

    /// <summary>The only part that the MCP server receives.</summary>
    public IExpenseProposalCoordinator Proposals { get; }

    public event Action<ExpenseProposalStatus>? ConfirmationRequested;

    public ExpenseProposalStatus? GetPendingConfirmation() => _store.GetPending();

    public ExpenseRegistrationResult Accept(string proposalId)
    {
        // Claiming inside the lock makes a simultaneous accept wait and then receive the final state.
        lock (_saveLock)
        {
            var (claimed, current) = _store.TryBeginSave(proposalId);
            return claimed == null ? current : _store.CompleteSave(claimed.Id, _commit.Commit(claimed));
        }
    }

    public ExpenseRegistrationResult Reject(string proposalId) => _store.Reject(proposalId);

    public void DiscardAll()
    {
        _store.DiscardAll();
        if (Monitor.TryEnter(_saveLock, DiscardWait))
            Monitor.Exit(_saveLock);
    }

    private ExpenseRegistrationResult Propose(
        Func<(ExpenseProposalDraft? Draft, ExpenseRegistrationResult? Error)> build)
    {
        if (!_isWriteEnabled())
            return WriteDisabled();

        var (draft, error) = build();
        if (draft == null)
            return error!;

        var minutes = ExpenseRegistrationOptions.ClampExpiry(_getExpiryMinutes());
        return ExpenseRegistrationResult.Success(_store.Add(draft, TimeSpan.FromMinutes(minutes)));
    }

    private ExpenseRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed)
    {
        if (!_isWriteEnabled())
            return WriteDisabled();

        if (!userConfirmed)
        {
            return ExpenseRegistrationResult.Failure(
                ExpenseRegistrationErrorCodes.ConfirmationRequired,
                "Show the proposal to the user and set userConfirmed=true only after the user confirms it.");
        }

        var (result, started) = _store.RequestConfirmation(proposalId, digest);
        if (started)
            ConfirmationRequested?.Invoke(result.Status!);
        return result;
    }

    private static ExpenseRegistrationResult WriteDisabled() =>
        ExpenseRegistrationResult.Failure(
            ExpenseRegistrationErrorCodes.WriteDisabled, "Registering expenses through MCP is disabled in Settings.");

    private sealed class ProposalCoordinator : IExpenseProposalCoordinator
    {
        private readonly ExpenseRegistrationCoordinator _owner;

        public ProposalCoordinator(ExpenseRegistrationCoordinator owner) => _owner = owner;

        public ExpenseRegistrationResult ProposeStatement(StatementExpenseRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _owner.Propose(() => _owner._builder.BuildStatement(request));
        }

        public ExpenseRegistrationResult ProposeSingle(SingleExpenseRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _owner.Propose(() => _owner._builder.BuildSingle(request));
        }

        public ExpenseRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed) =>
            _owner.RequestRegistration(proposalId, digest, userConfirmed);

        public ExpenseRegistrationResult GetStatus(string proposalId) => _owner._store.Get(proposalId);
    }
}
