using System.Collections.Concurrent;

namespace Drivio.Providers.PCloud;

/// <summary>A download link of the service: the content servers that hold the file and the path to ask them for.</summary>
/// <param name="Hosts">The content servers, best first.</param>
/// <param name="Path">The request path (starting with '/').</param>
/// <param name="ExpiresUtc">When the link stops working; <c>null</c> when the answer did not say.</param>
internal sealed record PCloudLink(IReadOnlyList<string> Hosts, string Path, DateTimeOffset? ExpiresUtc);

/// <summary>
/// Download links of file versions the caller pinned (<see cref="Drivio.Core.Storage.ReadOptions.IfVersion"/>),
/// so that the many ranged reads of one cached file do not each ask for a new link. A link is only reused
/// for the same file and the same version it was created for, and never close to its expiry.
/// </summary>
internal sealed class PCloudLinkCache
{
    private readonly ConcurrentDictionary<(long FileId, string Version), Entry> _entries = new();
    private readonly TimeProvider _clock;

    public PCloudLinkCache(TimeProvider clock) => _clock = clock;

    /// <summary>A usable link of the version, or <c>null</c>.</summary>
    public PCloudLink? TryGet(long fileId, string version)
    {
        if (_entries.TryGetValue((fileId, version), out Entry? entry))
        {
            if (entry.ValidUntilUtc > _clock.GetUtcNow())
            {
                return entry.Link;
            }

            _entries.TryRemove(new KeyValuePair<(long, string), Entry>((fileId, version), entry));
        }

        return null;
    }

    /// <summary>Keeps a link of a version.</summary>
    public void Set(long fileId, string version, PCloudLink link)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset until = now + PCloudConstants.LinkLifetime;
        if (link.ExpiresUtc is { } expires && expires - PCloudConstants.LinkExpiryMargin < until)
        {
            until = expires - PCloudConstants.LinkExpiryMargin;
        }

        if (until <= now)
        {
            return;
        }

        if (_entries.Count >= PCloudConstants.LinkCacheCapacity)
        {
            Prune(now);
        }

        _entries[(fileId, version)] = new Entry(link, until);
    }

    /// <summary>Forgets a link that turned out to be unusable.</summary>
    public void Remove(long fileId, string version) => _entries.TryRemove((fileId, version), out _);

    /// <summary>Forgets every link.</summary>
    public void Clear() => _entries.Clear();

    /// <summary>The number of links kept (tests).</summary>
    public int Count => _entries.Count;

    private void Prune(DateTimeOffset now)
    {
        foreach (KeyValuePair<(long, string), Entry> pair in _entries)
        {
            if (pair.Value.ValidUntilUtc <= now)
            {
                _entries.TryRemove(pair);
            }
        }

        if (_entries.Count >= PCloudConstants.LinkCacheCapacity)
        {
            // Still full of valid links: start over rather than grow without bound.
            _entries.Clear();
        }
    }

    private sealed record Entry(PCloudLink Link, DateTimeOffset ValidUntilUtc);
}
