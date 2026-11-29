using Drivio.Core.Drives;
using Drivio.Core.Engine;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// The seam through which the engine's drive manager hands public drives to the machine-wide service: the
/// service keeps and mounts them, the engine shows them in its list like any other drive and mirrors their
/// live state from <see cref="DriveChanged"/>. The Windows host supplies an implementation.
/// </summary>
/// <remarks>
/// Every member answers with a value: while no service answers, operations fail with
/// <see cref="ServiceRouting.ServiceUnavailable"/> (a "mount not possible" error that names the service as the
/// missing piece) and the drive stays in the engine's list. Thread-safe.
/// </remarks>
public interface IPublicDriveHost
{
    /// <summary>True while a service answers and serves this user.</summary>
    bool IsAvailable { get; }

    /// <summary>Raised for every change of a drive of the service's list that this user may see, on the bridge's event loop.</summary>
    event EventHandler<DriveChange>? DriveChanged;

    /// <summary>Registers a public drive with the service, or replaces its registration, with its secrets.</summary>
    /// <param name="definition">The drive; its scope must be public.</param>
    /// <param name="secrets">The drive's secrets; <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    ValueTask<DriveOperationResult> PutAsync(DriveDefinition definition, DriveSecrets? secrets, CancellationToken cancellationToken);

    /// <summary>Connects a public drive in the service on behalf of this user's session.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">How; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken);

    /// <summary>Disconnects a public drive in the service.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="options">How; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken);

    /// <summary>Removes a public drive from the service, with its secrets and cache.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="discardPendingUploads">Remove it even when changes were never uploaded.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The service's answer.</returns>
    ValueTask<DriveOperationResult> RemoveAsync(Guid driveId, bool discardPendingUploads, CancellationToken cancellationToken);
}
