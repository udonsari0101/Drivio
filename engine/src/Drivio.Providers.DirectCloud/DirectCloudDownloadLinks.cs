using System.Collections.Concurrent;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// Remembers the download address of a file for a short time, so that the many ranged reads the file system
/// makes of one file do not each ask the service for a new address. An address is valid for one minute
/// (documented); it is reused for <see cref="DirectCloudConstants.DownloadLinkReuse"/>, and a read that is
/// already running when it lapses keeps its connection.
/// </summary>
/// <remarks>Thread-safe. The addresses are signed and confidential: they are never logged.</remarks>
internal sealed class DirectCloudDownloadLinks
{
    private const int MaxEntries = 1024;

    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(long FileSeq, string Node), (Uri Address, DateTimeOffset Until)> _links = new();

    public DirectCloudDownloadLinks(TimeProvider clock)
    {
        _clock = clock;
    }

    /// <summary>The remembered address of a file, when it is still fresh.</summary>
    public Uri? TryGet(long fileSeq, string node)
    {
        if (_links.TryGetValue((fileSeq, node), out (Uri Address, DateTimeOffset Until) entry))
        {
            if (entry.Until > _clock.GetUtcNow())
            {
                return entry.Address;
            }

            _links.TryRemove((fileSeq, node), out _);
        }

        return null;
    }

    /// <summary>Remembers a fresh address.</summary>
    public void Set(long fileSeq, string node, Uri address)
    {
        if (_links.Count >= MaxEntries)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            foreach (KeyValuePair<(long FileSeq, string Node), (Uri Address, DateTimeOffset Until)> entry in _links)
            {
                if (entry.Value.Until <= now)
                {
                    _links.TryRemove(entry.Key, out _);
                }
            }

            if (_links.Count >= MaxEntries)
            {
                _links.Clear();
            }
        }

        _links[(fileSeq, node)] = (address, _clock.GetUtcNow() + DirectCloudConstants.DownloadLinkReuse);
    }

    /// <summary>Forgets the address of a file (its content changed, it moved or went away).</summary>
    public void Remove(long fileSeq, string node) => _links.TryRemove((fileSeq, node), out _);

    /// <summary>Forgets every address of files in a folder.</summary>
    public void RemoveFolder(string node)
    {
        foreach ((long FileSeq, string Node) key in _links.Keys)
        {
            if (key.Node.StartsWith(node, StringComparison.Ordinal))
            {
                _links.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Forgets everything.</summary>
    public void Clear() => _links.Clear();
}
