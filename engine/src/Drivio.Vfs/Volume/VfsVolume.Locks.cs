using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;

namespace Drivio.Vfs.Volume;

/// <summary>
/// The server-side locks the volume holds: the in-memory table behind <see cref="GetHeldLocks"/>, the engine's
/// protected record (<see cref="VirtualVolumeRequest.LockStore"/>) and the release of locks an earlier session
/// left behind.
/// </summary>
internal sealed partial class VfsVolume
{
    private readonly Lock _heldLocksGate = new();
    private readonly Dictionary<ItemId, HeldItemLock> _heldLocks = [];
    private readonly IHeldLockStore? _lockStore;

    /// <inheritdoc/>
    public IReadOnlyList<HeldItemLock> GetHeldLocks()
    {
        lock (_heldLocksGate)
            return [.. _heldLocks.Values];
    }

    /// <summary>Notes a lock that was just taken or renewed, in memory and in the engine's record.</summary>
    private void RememberHeldLock(ItemId item, string path, FileLock held)
    {
        var record = new HeldItemLock { Item = item, Path = path, Token = held.Token, ExpiresUtc = held.ExpiresUtc };
        lock (_heldLocksGate)
            _heldLocks[item] = record;
        try
        {
            _lockStore?.Record(record);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The store logs its own failures; one that throws anyway must not break the open.
            _logger.LogError(ex, "The lock record of drive {DriveId} could not be written.", _driveId);
        }
    }

    /// <summary>Drops a lock that was released or is known to be gone.</summary>
    private void ForgetHeldLock(ItemId item)
    {
        lock (_heldLocksGate)
            _heldLocks.Remove(item);
        try
        {
            _lockStore?.Forget(item);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "The lock record of drive {DriveId} could not be updated.", _driveId);
        }
    }

    /// <summary>True when an unlock failure means the lock is no longer this drive's to release.</summary>
    private static bool LockIsGone(StorageException exception) =>
        exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.Conflict or StorageErrorKind.AccessDenied;

    /// <summary>
    /// Releases the locks an earlier session of the drive recorded and did not release (a crash or a forced
    /// disconnect): each is unlocked with its token and forgotten; a lock that is gone counts as released; one
    /// that cannot be released now (the storage cannot be reached) stays recorded for the next connection.
    /// </summary>
    /// <returns>How many records were settled.</returns>
    private async Task<int> ReleaseLeftoverLocksAsync(CancellationToken cancellationToken)
    {
        IHeldLockStore? store = _lockStore;
        if (store is null)
            return 0;

        IReadOnlyList<HeldItemLock> leftovers;
        try
        {
            leftovers = store.GetLeftovers();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "The lock records of drive {DriveId} could not be read.", _driveId);
            return 0;
        }

        if (leftovers.Count == 0)
            return 0;

        HashSet<ItemId> current;
        lock (_heldLocksGate)
            current = [.. _heldLocks.Keys];

        IFileLockOperations? locks = _provider.Current.GetFeature<IFileLockOperations>();
        int settled = 0;
        int kept = 0;
        foreach (HeldItemLock leftover in leftovers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.Contains(leftover.Item))
                continue;

            if (locks is null)
            {
                // The storage takes no locks any more (another provider after a reconnect): nothing is held.
                ForgetHeldLock(leftover.Item);
                settled++;
                continue;
            }

            try
            {
                await CallAsync((_, ct) => locks.UnlockAsync(leftover.Item, leftover.Token, ct), StorageContext.Lock, cancellationToken, retries: 1).ConfigureAwait(false);
                ForgetHeldLock(leftover.Item);
                settled++;
            }
            catch (StorageException ex) when (LockIsGone(ex))
            {
                ForgetHeldLock(leftover.Item);
                settled++;
            }
            catch (Exception ex) when (ex is StorageException or VfsException)
            {
                kept++;
                _logger.LogWarning("A lock left by an earlier session of drive {DriveId} could not be released now ({Type}); it is tried again at the next connection.", _driveId, ex.GetType().Name);
            }
        }

        if (settled > 0)
            _logger.LogInformation("Released {Count} locks left by an earlier session of drive {DriveId} ({Kept} kept for later).", settled, _driveId, kept);
        return settled;
    }
}
