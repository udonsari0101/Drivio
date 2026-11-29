using System.Collections.Concurrent;

namespace Drivio.Providers.Premiumize;

/// <summary>A download link of a file and the version of the file it was made for.</summary>
/// <param name="Uri">The link. Confidential: it grants access to the content.</param>
/// <param name="Version">The version of the file (<see cref="Api.PremiumizeEntry.Version"/>).</param>
internal sealed record PremiumizeLink(Uri Uri, string? Version)
{
    /// <summary>Hides the link.</summary>
    public override string ToString() => $"PremiumizeLink {{ Version = {Version} }}";
}

/// <summary>
/// Download links by file id, so that the many ranged reads of one cached file do not each ask for the file's
/// details. The service never changes the content of a file in place (new content is a new file with a new
/// id), so a link stays right for its id as long as it works; it is reused for
/// <see cref="PremiumizeConstants.LinkLifetime"/> at most and dropped as soon as a content server refuses it.
/// </summary>
internal sealed class PremiumizeLinkCache
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public PremiumizeLinkCache(TimeProvider clock) => _clock = clock;

    /// <summary>The number of links kept (tests).</summary>
    public int Count => _entries.Count;

    /// <summary>A usable link of the file, or <c>null</c>.</summary>
    public PremiumizeLink? TryGet(string fileId)
    {
        if (_entries.TryGetValue(fileId, out Entry? entry))
        {
            if (entry.ValidUntilUtc > _clock.GetUtcNow())
            {
                return entry.Link;
            }

            _entries.TryRemove(new KeyValuePair<string, Entry>(fileId, entry));
        }

        return null;
    }

    /// <summary>Keeps a link of a file.</summary>
    public void Set(string fileId, PremiumizeLink link)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        if (_entries.Count >= PremiumizeConstants.LinkCacheCapacity)
        {
            Prune(now);
        }

        _entries[fileId] = new Entry(link, now + PremiumizeConstants.LinkLifetime);
    }

    /// <summary>Forgets the link of a file (it stopped working, or the file went away).</summary>
    public void Remove(string fileId) => _entries.TryRemove(fileId, out _);

    /// <summary>Forgets every link.</summary>
    public void Clear() => _entries.Clear();

    private void Prune(DateTimeOffset now)
    {
        foreach (KeyValuePair<string, Entry> pair in _entries)
        {
            if (pair.Value.ValidUntilUtc <= now)
            {
                _entries.TryRemove(pair);
            }
        }

        if (_entries.Count >= PremiumizeConstants.LinkCacheCapacity)
        {
            // Still full of valid links: start over rather than grow without bound.
            _entries.Clear();
        }
    }

    private sealed record Entry(PremiumizeLink Link, DateTimeOffset ValidUntilUtc);
}
