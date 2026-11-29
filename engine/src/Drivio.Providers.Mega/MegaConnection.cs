using System.Collections.Concurrent;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Session;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

/// <summary>
/// What one successful connect produced: the HTTP clients, the command interface with the session, the
/// signed-in account and the copy of its node tree; plus the per-connection caches (download addresses,
/// the last wait address of the change stream).
/// </summary>
internal sealed class MegaConnection : IDisposable
{
    private readonly ConcurrentDictionary<string, (Uri Address, DateTimeOffset Expires)> _downloads = new(StringComparer.Ordinal);
    private readonly Lock _waitGate = new();
    private (string Sequence, Uri Address)? _wait;
    private int _disposed;

    public MegaConnection(MegaHttp http, MegaApi api, MegaSession session, MegaTree tree, MegaSignInKind how)
    {
        Http = http;
        Api = api;
        Session = session;
        Tree = tree;
        How = how;
    }

    public MegaHttp Http { get; }

    public MegaApi Api { get; }

    public MegaSession Session { get; }

    public MegaTree Tree { get; }

    /// <summary>How the session was obtained.</summary>
    public MegaSignInKind How { get; }

    /// <summary>Serialises catching the tree up with the change stream.</summary>
    public SemaphoreSlim SyncGate { get; } = new(1, 1);

    /// <summary>A cached download address of a file that is still fresh, or <c>null</c>.</summary>
    public Uri? GetDownloadAddress(string handle, DateTimeOffset now) =>
        _downloads.TryGetValue(handle, out (Uri Address, DateTimeOffset Expires) entry) && entry.Expires > now ? entry.Address : null;

    /// <summary>Caches a download address.</summary>
    public void SetDownloadAddress(string handle, Uri address, DateTimeOffset expires) => _downloads[handle] = (address, expires);

    /// <summary>Forgets the download address of a file.</summary>
    public void ForgetDownloadAddress(string handle) => _downloads.TryRemove(handle, out _);

    /// <summary>The wait address the stream named for a position, when it is the last one seen.</summary>
    public Uri? GetWaitAddress(string sequence)
    {
        lock (_waitGate)
        {
            return _wait is { } wait && string.Equals(wait.Sequence, sequence, StringComparison.Ordinal) ? wait.Address : null;
        }
    }

    /// <summary>Remembers the wait address the stream named for a position; <c>null</c> forgets it.</summary>
    public void SetWaitAddress(string sequence, Uri? address)
    {
        lock (_waitGate)
        {
            _wait = address is null ? null : (sequence, address);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The gate is not disposed: a call that is still running may release it (it holds no wait handle).
        Http.Dispose();
        _downloads.Clear();
    }
}
