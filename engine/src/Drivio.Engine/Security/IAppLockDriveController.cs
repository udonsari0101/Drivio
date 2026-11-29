namespace Drivio.Engine.Security;

/// <summary>What happened to the drives when the lock disconnected them.</summary>
public sealed record LockDisconnectResult
{
    /// <summary>A result in which nothing was touched.</summary>
    public static LockDisconnectResult None { get; } = new();

    /// <summary>The drives that were disconnected. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> Disconnected { get; init; } = [];

    /// <summary>The drives that should have been disconnected but stay connected. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> StillConnected { get; init; } = [];
}

/// <summary>
/// The drive manager as the application lock needs it: disconnecting every connected drive when the lock
/// says so, and connecting drives again after the unlock ("connect after unlock"). Implemented by the
/// engine's drive manager. These calls are the lock's own and are not refused because the application is
/// locked.
/// </summary>
public interface IAppLockDriveController
{
    /// <summary>
    /// Disconnects every connected drive (and stops the retries of reconnecting ones): pending uploads are
    /// left in the upload journal for the next connection, open handles become invalid.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait; the drives already disconnected stay so.</param>
    /// <returns>Which drives were disconnected and which could not be.</returns>
    ValueTask<LockDisconnectResult> DisconnectForLockAsync(CancellationToken cancellationToken);

    /// <summary>Starts connecting drives after the unlock; returns at once, the progress is reported by the drive events.</summary>
    /// <param name="driveIds">The drives; unknown ids and drives that are connected already are ignored.</param>
    void ConnectAfterUnlock(IReadOnlyList<Guid> driveIds);
}
