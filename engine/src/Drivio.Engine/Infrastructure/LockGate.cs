using System.Globalization;
using Drivio.Core.Drives;
using Drivio.Core.Security;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The engine's view of the application lock: answers "may this guarded operation run now?" for every
/// service of the engine. The lock itself is implemented elsewhere and attached once it exists, so that the
/// drive manager can be built before the lock service that needs it.
/// </summary>
internal sealed class LockGate
{
    private IAppLock? _lock;

    /// <summary>Raised after the lock's state changed (forwarded from the attached lock).</summary>
    public event EventHandler<AppLockChangedEventArgs>? Changed;

    /// <summary>The attached lock, or <see langword="null"/> while none is attached (nothing is refused then).</summary>
    public IAppLock? Lock => Volatile.Read(ref _lock);

    /// <summary>The lock's state; <see cref="AppLockState.Disabled"/> while no lock is attached.</summary>
    public AppLockState State => Lock?.Status.State ?? AppLockState.Disabled;

    /// <summary>The lock's status; <see cref="AppLockStatus.Disabled"/> while no lock is attached.</summary>
    public AppLockStatus Status => Lock?.Status ?? AppLockStatus.Disabled;

    /// <summary>True while the application is locked or locked out.</summary>
    public bool IsLocked => State is AppLockState.Locked or AppLockState.LockedOut;

    /// <summary>Attaches the lock. Can be done once.</summary>
    public void Attach(IAppLock appLock)
    {
        ArgumentNullException.ThrowIfNull(appLock);
        if (Interlocked.CompareExchange(ref _lock, appLock, null) is not null)
        {
            throw new InvalidOperationException("A lock is already attached.");
        }

        appLock.Changed += OnLockChanged;
    }

    /// <summary>Detaches the event subscription of the attached lock.</summary>
    public void Detach()
    {
        if (Lock is { } appLock)
        {
            appLock.Changed -= OnLockChanged;
        }
    }

    /// <summary>Tells whether a guarded operation may run right now.</summary>
    public bool IsAllowed(GuardedOperation operation) => AppLockPolicy.IsAllowed(State, operation);

    /// <summary>The error a refused operation is answered with.</summary>
    public static EngineError Refusal(GuardedOperation operation, Guid? driveId = null) => new()
    {
        Kind = EngineErrorKind.AppLocked,
        Message = string.Create(CultureInfo.InvariantCulture, $"The application is locked; '{operation}' is refused."),
        DriveId = driveId,
    };

    /// <summary>Returns the refusal error when the operation is not allowed now, otherwise <see langword="null"/>.</summary>
    public EngineError? Check(GuardedOperation operation, Guid? driveId = null) =>
        IsAllowed(operation) ? null : Refusal(operation, driveId);

    /// <summary>Throws <see cref="Drivio.Core.Engine.EngineException"/> of kind <see cref="EngineErrorKind.AppLocked"/> when the operation is not allowed now.</summary>
    public void ThrowIfRefused(GuardedOperation operation)
    {
        if (!IsAllowed(operation))
        {
            throw new Drivio.Core.Engine.EngineException(Refusal(operation));
        }
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e) => Changed?.Invoke(this, e);
}
