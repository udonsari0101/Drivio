using Drivio.Core.Drives;
using Drivio.Core.Settings;

namespace Drivio.Service.Drives;

/// <summary>
/// The view of one owner's drive store that the owner's engine inside the service works with: every drive is
/// presented without "connect at program start", so that the engine connects nothing by itself when it
/// starts. The service decides what is connected at boot (<see cref="BootConnector"/>) and the owner's
/// per-user engine asks for the rest. Saving writes the option back as it was stored.
/// </summary>
/// <remarks>
/// The stored definitions keep every option exactly as the owner set it; only the engine's copy differs.
/// Thread-safe: calls are passed to the underlying store, which serialises them.
/// </remarks>
public sealed class WorkspaceDriveStore : IDriveStore
{
    private readonly IDriveStore _inner;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, bool> _connectAtStart = [];

    /// <summary>Creates the view.</summary>
    /// <param name="inner">The owner's store; must not be <see langword="null"/>.</param>
    public WorkspaceDriveStore(IDriveStore inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    /// <summary>The definitions as stored, by id, with the owner's own "connect at program start" (read from the last load or save).</summary>
    /// <param name="presented">A definition as the engine knows it; must not be <see langword="null"/>.</param>
    /// <returns>The definition with the stored option restored.</returns>
    public DriveDefinition ToStored(DriveDefinition presented)
    {
        ArgumentNullException.ThrowIfNull(presented);
        bool connectAtStart;
        lock (_gate)
        {
            if (!_connectAtStart.TryGetValue(presented.Id, out connectAtStart))
            {
                return presented;
            }
        }

        return presented with { Behavior = presented.Behavior with { ConnectAtStart = connectAtStart } };
    }

    /// <summary>
    /// Prepares a definition a caller registers for the engine: remembers its "connect at program start" for
    /// the next save and returns the copy the engine is given.
    /// </summary>
    /// <param name="stored">The definition as the owner set it; must not be <see langword="null"/>.</param>
    /// <returns>The engine's copy.</returns>
    public DriveDefinition Present(DriveDefinition stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        lock (_gate)
        {
            _connectAtStart[stored.Id] = stored.Behavior.ConnectAtStart;
        }

        return Mask(stored);
    }

    /// <inheritdoc />
    public async ValueTask<DriveStoreLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        DriveStoreLoadResult result = await _inner.LoadAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (DriveDefinition definition in result.Drives)
            {
                _connectAtStart[definition.Id] = definition.Behavior.ConnectAtStart;
            }
        }

        return result with { Drives = [.. result.Drives.Select(Mask)] };
    }

    /// <inheritdoc />
    public ValueTask<StoreError?> SaveAsync(IReadOnlyList<DriveDefinition> drives, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(drives);
        List<DriveDefinition> stored;
        lock (_gate)
        {
            stored = [.. drives.Select(ToStoredLocked)];
            HashSet<Guid> kept = [.. drives.Select(drive => drive.Id)];
            foreach (Guid removed in _connectAtStart.Keys.Where(id => !kept.Contains(id)).ToList())
            {
                _connectAtStart.Remove(removed);
            }
        }

        return _inner.SaveAsync(stored, cancellationToken);
    }

    private static DriveDefinition Mask(DriveDefinition definition) =>
        definition.Behavior.ConnectAtStart ? definition with { Behavior = definition.Behavior with { ConnectAtStart = false } } : definition;

    private DriveDefinition ToStoredLocked(DriveDefinition presented) =>
        _connectAtStart.TryGetValue(presented.Id, out bool connectAtStart)
            ? presented with { Behavior = presented.Behavior with { ConnectAtStart = connectAtStart } }
            : presented;
}
