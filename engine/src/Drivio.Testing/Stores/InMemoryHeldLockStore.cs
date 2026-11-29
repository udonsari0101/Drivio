using Drivio.Core.FileSystem;
using Drivio.Core.Storage;

namespace Drivio.Testing.Stores;

/// <summary>
/// An <see cref="IHeldLockStore"/> in memory: the records of one drive's server-side locks, keyed by item.
/// Records survive as long as the object, so a test can create a second volume session over the same store
/// to play "the next connection after a crash". Thread-safe.
/// </summary>
public sealed class InMemoryHeldLockStore : IHeldLockStore
{
    private readonly object _gate = new();
    private readonly Dictionary<ItemId, HeldItemLock> _locks = [];

    /// <summary>How many records were written (<see cref="Record"/>) so far.</summary>
    public int RecordCount { get; private set; }

    /// <summary>How many records were removed (<see cref="Forget"/> of a recorded item) so far.</summary>
    public int ForgetCount { get; private set; }

    /// <inheritdoc />
    public void Record(HeldItemLock held)
    {
        ArgumentNullException.ThrowIfNull(held);
        lock (_gate)
        {
            _locks[held.Item] = held;
            RecordCount++;
        }
    }

    /// <inheritdoc />
    public void Forget(ItemId item)
    {
        lock (_gate)
        {
            if (_locks.Remove(item))
            {
                ForgetCount++;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<HeldItemLock> GetLeftovers()
    {
        lock (_gate)
        {
            return [.. _locks.Values];
        }
    }
}
