using Drivio.Core.Storage;

namespace Drivio.Vfs.Volume;

/// <summary>
/// Holds the provider a volume talks to and counts the calls running on it, so that the provider can be
/// replaced after a reconnect and the old one handed back only when nothing uses it any more.
/// </summary>
/// <remarks>Thread-safe.</remarks>
internal sealed class ProviderHolder
{
    private Slot _current;

    public ProviderHolder(IStorageProvider provider)
    {
        _current = new Slot(provider);
    }

    public IStorageProvider Current => Volatile.Read(ref _current).Provider;

    /// <summary>Takes a lease on the current provider; dispose it when the call ended.</summary>
    public Lease Acquire()
    {
        while (true)
        {
            Slot slot = Volatile.Read(ref _current);
            Interlocked.Increment(ref slot.Leases);
            if (ReferenceEquals(slot, Volatile.Read(ref _current)))
                return new Lease(slot);
            slot.Release();
        }
    }

    /// <summary>Makes <paramref name="provider"/> current and waits until no call runs on the previous one.</summary>
    public async Task ReplaceAsync(IStorageProvider provider, CancellationToken cancellationToken)
    {
        var next = new Slot(provider);
        Slot previous = Interlocked.Exchange(ref _current, next);
        if (ReferenceEquals(previous.Provider, provider))
            return;
        previous.Retire();
        await previous.Drained.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A provider with its call count.</summary>
    internal sealed class Slot(IStorageProvider provider)
    {
        public int Leases;
        private int _retired;

        public IStorageProvider Provider { get; } = provider;

        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Retire()
        {
            Volatile.Write(ref _retired, 1);
            if (Volatile.Read(ref Leases) == 0)
                Drained.TrySetResult();
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref Leases) == 0 && Volatile.Read(ref _retired) == 1)
                Drained.TrySetResult();
        }
    }

    /// <summary>One running call.</summary>
    internal readonly struct Lease(Slot slot) : IDisposable
    {
        public IStorageProvider Provider => slot.Provider;

        public void Dispose() => slot.Release();
    }
}
