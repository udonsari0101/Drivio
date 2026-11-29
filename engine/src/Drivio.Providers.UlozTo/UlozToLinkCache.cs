using System.Collections.Concurrent;

namespace Drivio.Providers.UlozTo;

/// <summary>A download link of one file, with the digest the service reported with it. Confidential (the address carries a token).</summary>
/// <param name="Address">The download address.</param>
/// <param name="ExpiresUtc">When the service said the link stops working.</param>
/// <param name="Md5">The MD5 digest of the content, lower-case hexadecimal; <c>null</c> when not reported.</param>
internal sealed record UlozToLink(Uri Address, DateTimeOffset ExpiresUtc, string? Md5)
{
    /// <summary>Hides the address.</summary>
    public override string ToString() => $"UlozToLink {{ ExpiresUtc = {ExpiresUtc:O} }}";
}

/// <summary>
/// The download links of the files read recently, by file slug, so that the many ranged reads of one file
/// share one link, and the MD5 digests that came with links or uploads. The content of a slug never
/// changes, so a link stays right for its slug until it expires. Thread-safe; bounded.
/// </summary>
internal sealed class UlozToLinkCache
{
    private readonly ConcurrentDictionary<string, UlozToLink> _links = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _digests = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public UlozToLinkCache(TimeProvider clock) => _clock = clock;

    /// <summary>A link of the file that is still good for a while, or <c>null</c>.</summary>
    public UlozToLink? TryGet(string slug)
    {
        if (_links.TryGetValue(slug, out UlozToLink? link) && link.ExpiresUtc - UlozToConstants.LinkExpiryMargin > _clock.GetUtcNow())
        {
            return link;
        }

        return null;
    }

    /// <summary>Keeps a link, capped at <see cref="UlozToConstants.MaxLinkReuse"/>.</summary>
    public UlozToLink Set(string slug, UlozToLink link)
    {
        DateTimeOffset cap = _clock.GetUtcNow() + UlozToConstants.MaxLinkReuse;
        UlozToLink kept = link.ExpiresUtc > cap ? link with { ExpiresUtc = cap } : link;
        if (_links.Count >= UlozToConstants.LinkCacheCapacity)
        {
            Prune();
        }

        _links[slug] = kept;
        if (link.Md5 is { } md5)
        {
            SetDigest(slug, md5);
        }

        return kept;
    }

    /// <summary>Forgets the link of a file (it stopped working, or the file was deleted).</summary>
    public void Remove(string slug)
    {
        _links.TryRemove(slug, out _);
        _digests.TryRemove(slug, out _);
    }

    /// <summary>Forgets the link only (the digest of the slug stays right).</summary>
    public void RemoveLink(string slug) => _links.TryRemove(slug, out _);

    /// <summary>The MD5 digest of a file's content when it is known.</summary>
    public string? GetDigest(string slug) => _digests.TryGetValue(slug, out string? md5) ? md5 : null;

    /// <summary>Remembers the MD5 digest of a file's content.</summary>
    public void SetDigest(string slug, string md5)
    {
        if (_digests.Count >= UlozToConstants.LinkCacheCapacity * 4)
        {
            _digests.Clear();
        }

        _digests[slug] = md5.ToLowerInvariant();
    }

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        _links.Clear();
        _digests.Clear();
    }

    private void Prune()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (KeyValuePair<string, UlozToLink> entry in _links)
        {
            if (entry.Value.ExpiresUtc - UlozToConstants.LinkExpiryMargin <= now)
            {
                _links.TryRemove(entry.Key, out _);
            }
        }

        if (_links.Count >= UlozToConstants.LinkCacheCapacity)
        {
            _links.Clear();
        }
    }
}
