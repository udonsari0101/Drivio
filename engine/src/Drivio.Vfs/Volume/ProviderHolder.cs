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
        Slot previous;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            previous = Volatile.Read(ref _current);
            if (ReferenceEquals(previous.Provider, provider))
                return;
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _current, next, previous), previous));
        previous.Retire();
        // Once the replacement is visible, its caller will dispose the old provider and tunnel.
        // Finish the handover even if the command is cancelled while old requests are draining.
        await previous.Drained.Task.ConfigureAwait(false);
    }

    /// <summary>A provider with its call count.</summary>
    internal sealed class Slot(IStorageProvider provider)
    {
        public int Leases;
        private readonly CancellationTokenSource _retirement = new();

        public IStorageProvider Provider { get; } = provider;

        public CancellationToken Retirement => _retirement.Token;

        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Retire()
        {
            _ = _retirement.CancelAsync();
            if (Volatile.Read(ref Leases) == 0)
                Drained.TrySetResult();
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref Leases) == 0 && _retirement.IsCancellationRequested)
                Drained.TrySetResult();
        }
    }

    /// <summary>One running call.</summary>
    internal readonly struct Lease(Slot slot) : IDisposable
    {
        public IStorageProvider Provider => slot.Provider;
        public CancellationToken Retirement => slot.Retirement;

        public void Dispose() => slot.Release();
    }
}
