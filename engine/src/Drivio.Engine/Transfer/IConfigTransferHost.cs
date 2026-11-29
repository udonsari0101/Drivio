using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;

namespace Drivio.Engine.Transfer;

/// <summary>What the removal of the existing drives before a replace-all import did.</summary>
public sealed record ImportRemovalResult
{
    /// <summary>The drives that were disconnected (when connected) and removed with their secrets and caches. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> Removed { get; init; } = [];

    /// <summary>The drives that could not be removed and are still there. Never <see langword="null"/>.</summary>
    public IReadOnlyList<Guid> Failed { get; init; } = [];

    /// <summary>True when every drive asked for was removed.</summary>
    public bool Succeeded => Failed.Count == 0;
}

/// <summary>
/// The drive side of export and import, implemented by the engine's drive manager: the stored drives, the
/// machine's letters, the capability profile, the places where drives are mounted, and the two changes an
/// import makes. These calls are made only while the application is unlocked; the drive events they cause
/// reach every client as usual.
/// </summary>
public interface IConfigTransferHost
{
    /// <summary>The capability profile of this machine, for the notes about options that cannot be honoured; <see langword="null"/> skips those notes.</summary>
    ICapabilityProfile? Capabilities { get; }

    /// <summary>Returns the stored drive definitions in list order.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The definitions. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<DriveDefinition>> GetDriveDefinitionsAsync(CancellationToken cancellationToken);

    /// <summary>Returns the state of the machine's drive letters.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The letters, or <see langword="null"/> when they cannot be determined (only letters named by drives then count as taken).</returns>
    ValueTask<IReadOnlyList<DriveLetterInfo>?> GetDriveLettersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns the roots of the drives this product has mounted now: drive letters (<c>R:\</c>), mount folders
    /// and the network paths of network-drive mounts (<c>\\server\share</c>).
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The roots. Never <see langword="null"/>.</returns>
    ValueTask<IReadOnlyList<string>> GetMountedRootsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Removes drives as the drive manager's removal does: disconnects a connected drive (pending uploads are
    /// discarded - the user confirmed the replacement), deletes its definition, secrets and cache.
    /// </summary>
    /// <param name="driveIds">The drives to remove.</param>
    /// <param name="progress">Receives the number of drives handled so far; may be <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels between drives; drives already removed stay removed.</param>
    /// <returns>Which drives were removed and which could not be.</returns>
    ValueTask<ImportRemovalResult> RemoveDrivesAsync(IReadOnlyList<Guid> driveIds, IProgress<int>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Stores an imported drive, disconnected, at the end of the list. Unlike adding a drive from the form,
    /// a storage kind this build cannot use is accepted (the drive is listed and cannot be connected), and the
    /// connection form is not checked. Its secrets were stored under its id before the call.
    /// </summary>
    /// <param name="definition">The normalised definition with the id, name, letter and position the import assigned.</param>
    /// <param name="cancellationToken">Cancels the call before the drive is stored.</param>
    /// <returns><see langword="null"/> when the drive is stored; otherwise the failure.</returns>
    ValueTask<EngineError?> AddImportedDriveAsync(DriveDefinition definition, CancellationToken cancellationToken);
}
