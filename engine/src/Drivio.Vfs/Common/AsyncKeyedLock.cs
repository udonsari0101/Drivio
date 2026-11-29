namespace Drivio.Vfs.Common;

/// <summary>
/// A registry of asynchronous locks keyed by text: operations on the same key are serialised, operations on
/// different keys never wait for each other. Entries exist only while somebody holds or waits for them.
/// </summary>
internal sealed class AsyncKeyedLock
{
    private readonly Dictionary<string, Entry> _entries;
    private readonly Lock _gate = new();

    public AsyncKeyedLock(StringComparer comparer)
    {
        _entries = new Dictionary<string, Entry>(comparer);
    }

    public int ActiveKeys
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>Acquires the lock of one key.</summary>
    public async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        Entry entry = Reference(key);
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(key, entry, holding: false);
            throw;
        }

        return new Releaser(this, key, entry);
    }

    /// <summary>Acquires the locks of several keys in a stable order (no deadlock between two callers).</summary>
    public async ValueTask<IDisposable> AcquireManyAsync(IEnumerable<string> keys, StringComparer comparer, CancellationToken cancellationToken)
    {
        string[] ordered = keys.Distinct(comparer).Order(StringComparer.Ordinal).ToArray();
        var held = new List<IDisposable>(ordered.Length);
        try
        {
            foreach (string key in ordered)
                held.Add(await AcquireAsync(key, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            for (int i = held.Count - 1; i >= 0; i--)
                held[i].Dispose();
            throw;
        }

        return new Composite(held);
    }

    private Entry Reference(string key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            entry.References++;
            return entry;
        }
    }

    private void Release(string key, Entry entry, bool holding)
    {
        lock (_gate)
        {
            if (holding)
                entry.Semaphore.Release();
            if (--entry.References == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed class Releaser(AsyncKeyedLock owner, string key, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Release(key, entry, holding: true);
        }
    }

    private sealed class Composite(List<IDisposable> parts) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            for (int i = parts.Count - 1; i >= 0; i--)
                parts[i].Dispose();
        }
    }
}
