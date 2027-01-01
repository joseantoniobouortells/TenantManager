using TenantManager.Core.Services.ExpenseRegistration;

namespace TenantManager.Core.Services.PaymentRegistration;

/// <summary>
/// Permission and expiry for payments, independent of the ones for expenses. They are kept in memory, so they can be
/// read from any thread without waiting and a change applies at once.
/// </summary>
public sealed class PaymentRegistrationOptions
{
    private volatile bool _isWriteEnabled;
    private volatile bool _isClosed;
    private volatile int _expiryMinutes = ExpenseRegistrationCoordinator.DefaultExpiryMinutes;

    /// <summary>Disabled by default, and always false after <see cref="Close"/>.</summary>
    public bool IsWriteEnabled
    {
        get => _isWriteEnabled && !_isClosed;
        set => _isWriteEnabled = value;
    }

    /// <summary>Same limits as expenses, 1-60. Only affects new proposals.</summary>
    public int ExpiryMinutes
    {
        get => _expiryMinutes;
        set => _expiryMinutes = ExpenseRegistrationOptions.ClampExpiry(value);
    }

    /// <summary>Permanently disables writing when the application closes.</summary>
    public void Close() => _isClosed = true;
}
