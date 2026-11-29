using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Http;
using Drivio.Providers.WebDav.Protocol;

namespace Drivio.Providers.WebDav;

/// <summary>How a server lets clients set the modification time of an item.</summary>
internal enum TimeConvention
{
    /// <summary>It does not.</summary>
    None = 0,

    /// <summary>PROPPATCH of <c>{DAV:}lastmodified</c> in Unix seconds, and <c>X-OC-Mtime</c> with uploads (Nextcloud, ownCloud).</summary>
    UnixLastModified = 1,

    /// <summary>PROPPATCH of the <c>Win32LastModifiedTime</c> / <c>Win32CreationTime</c> properties (IIS and several NAS servers).</summary>
    Win32Properties = 2,
}

/// <summary>What was learned about the server at connect. Immutable; replaced at every connect.</summary>
internal sealed record WebDavServerProfile
{
    /// <summary>Product and version as detected, for diagnostics and the drive's details.</summary>
    public required string Description { get; init; }

    /// <summary>The DAV compliance classes of the OPTIONS answer ("1", "2", "3", ...).</summary>
    public required IReadOnlySet<string> DavClasses { get; init; }

    /// <summary>The server is IIS: names are not case-sensitive and follow Windows rules.</summary>
    public bool IsIis { get; init; }

    /// <summary>The drive's root is a Nextcloud / ownCloud files collection.</summary>
    public bool IsNextcloud { get; init; }

    /// <summary>The Nextcloud user id (may differ from the login name).</summary>
    public string? NextcloudUserId { get; init; }

    /// <summary>The decoded absolute path of the DAV root (<c>/remote.php/dav/</c>), for uploads.</summary>
    public string? DavRootPath { get; init; }

    /// <summary>Chunked uploads (Nextcloud chunking v2) are available and switched on.</summary>
    public bool ChunkedUploads { get; init; }

    /// <summary>Paginated listings (Nextcloud) may be asked for.</summary>
    public bool Pagination { get; init; }

    /// <summary>Names that differ by case are different items.</summary>
    public bool CaseSensitive { get; init; } = true;

    /// <summary>Class 2: LOCK and UNLOCK.</summary>
    public bool SupportsLocks { get; init; }

    /// <summary>Shared write locks are offered.</summary>
    public bool SharedLocks { get; init; }

    /// <summary>Quota properties were reported for the root.</summary>
    public bool QuotaReported { get; init; }

    /// <summary>How modification times can be set.</summary>
    public TimeConvention Times { get; init; }

    /// <summary>The server accepts changes.</summary>
    public bool Writable { get; init; } = true;

    /// <summary>The account's display name, when the server reported one.</summary>
    public string? AccountDisplayName { get; init; }

    /// <summary>The comparison of paths on this server.</summary>
    public StringComparison PathComparison => CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
}

/// <summary>
/// One established connection: the transport to the address that answered, the drive's root on that server
/// and the server profile. Immutable; replaced at every connect.
/// </summary>
internal sealed class WebDavSession
{
    public WebDavSession(WebDavTransport transport, string rootPath, WebDavServerProfile profile)
    {
        Transport = transport;
        RootPath = rootPath;
        Profile = profile;
        string server = transport.Address.ServerUri.AbsoluteUri.TrimEnd('/');
        RootUrlText = server + DavPath.Encode(rootPath);
        ServerUrlText = server;
    }

    public WebDavTransport Transport { get; }

    /// <summary>The decoded absolute path of the drive's root on the server; starts and ends with '/'.</summary>
    public string RootPath { get; }

    public WebDavServerProfile Profile { get; }

    /// <summary>The encoded URL of the root, ending with '/'.</summary>
    public string RootUrlText { get; }

    /// <summary><c>scheme://host:port</c> without trailing slash.</summary>
    public string ServerUrlText { get; }

    /// <summary>The URL of an item handle.</summary>
    public Uri Url(string handle) => new(RootUrlText + DavPath.Encode(handle.TrimStart('/')), UriKind.Absolute);

    /// <summary>The URL of a decoded absolute server path (outside the drive's root, for uploads).</summary>
    public Uri ServerUrl(string absolutePath) => new(ServerUrlText + DavPath.Encode(absolutePath), UriKind.Absolute);

    /// <summary>The decoded absolute server path of an item handle.</summary>
    public string ServerPath(string handle) => RootPath + handle.TrimStart('/');
}

/// <summary>A lease on the current session; returns the transport lease when disposed.</summary>
internal sealed class SessionLease : IDisposable
{
    private int _disposed;

    public SessionLease(WebDavSession session)
    {
        Session = session;
    }

    public WebDavSession Session { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Session.Transport.Release();
        }
    }
}

/// <summary>A lock taken through this provider instance.</summary>
internal sealed record HeldLock(string Token, string Handle, bool Deep, LockScope Scope, string? Owner, DateTimeOffset? ExpiresUtc);

/// <summary>
/// The locks this provider took, so that their tokens can be presented with every request the server would
/// otherwise refuse. Thread-safe. Tokens are never logged.
/// </summary>
internal sealed class LockRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, HeldLock> _byToken = new(StringComparer.Ordinal);

    public bool IsEmpty
    {
        get
        {
            lock (_sync)
            {
                return _byToken.Count == 0;
            }
        }
    }

    public void Add(HeldLock heldLock)
    {
        lock (_sync)
        {
            _byToken[heldLock.Token] = heldLock;
        }
    }

    public bool Contains(string token)
    {
        lock (_sync)
        {
            return _byToken.ContainsKey(token);
        }
    }

    public HeldLock? Get(string token)
    {
        lock (_sync)
        {
            return _byToken.TryGetValue(token, out HeldLock? heldLock) ? heldLock : null;
        }
    }

    public void Remove(string token)
    {
        lock (_sync)
        {
            _byToken.Remove(token);
        }
    }

    /// <summary>
    /// The locks that matter for a request on <paramref name="handle"/>: a lock on the item itself, a deep
    /// lock on a folder above it, and - for requests that remove or replace a folder - locks below it.
    /// </summary>
    public IReadOnlyList<HeldLock> Covering(string handle, bool includeBelow, StringComparison comparison)
    {
        lock (_sync)
        {
            if (_byToken.Count == 0)
            {
                return [];
            }

            var result = new List<HeldLock>();
            foreach (HeldLock heldLock in _byToken.Values)
            {
                if (DavPath.SamePath(heldLock.Handle, handle, comparison)
                    || (heldLock.Deep && DavPath.IsBelow(heldLock.Handle, DavPath.AsFile(handle), comparison))
                    || (includeBelow && DavPath.IsBelow(handle, heldLock.Handle, comparison)))
                {
                    result.Add(heldLock);
                }
            }

            return result;
        }
    }

    /// <summary>Forgets the locks rooted at an item (and below it), after the server dropped them with the item.</summary>
    public void ForgetAt(string handle, bool includeBelow, StringComparison comparison)
    {
        lock (_sync)
        {
            foreach (HeldLock heldLock in _byToken.Values.ToList())
            {
                if (DavPath.SamePath(heldLock.Handle, handle, comparison)
                    || (includeBelow && DavPath.IsBelow(handle, heldLock.Handle, comparison)))
                {
                    _byToken.Remove(heldLock.Token);
                }
            }
        }
    }
}
