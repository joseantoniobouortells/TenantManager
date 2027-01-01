using System;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Current write permission and expiry, shared by Settings and the coordinator. They are kept in memory, so they can
/// be read from any thread without waiting and a change applies at once, even if the settings file cannot be saved.
/// </summary>
public sealed class ExpenseRegistrationOptions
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

    /// <summary>Values outside 1-60 are adjusted to the nearest limit.</summary>
    public int ExpiryMinutes
    {
        get => _expiryMinutes;
        set => _expiryMinutes = ClampExpiry(value);
    }

    /// <summary>Permanently disables writing when the application closes.</summary>
    public void Close() => _isClosed = true;

    public static int ClampExpiry(int minutes) => Math.Clamp(
        minutes, ExpenseRegistrationCoordinator.MinExpiryMinutes, ExpenseRegistrationCoordinator.MaxExpiryMinutes);
}
