using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// The connections of one drive. One connection carries many requests at once; the pool opens further
/// connections (up to its limit) when every open one already carries its share of transfers, so that the
/// parallel ranged reads of the file system spread over several channels. Lost connections are dropped and
/// replaced on demand; additional connections that stay idle are closed.
/// </summary>
/// <remarks>
/// Additional connections are opened silently, with the credentials and host keys already accepted. When
/// signing in needs the user (one-time codes), the pool stays at its one connection, and a lost connection
/// cannot be replaced without the user: the request fails and the engine reconnects the drive.
/// </remarks>
internal sealed class SftpConnectionPool : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<SftpConnection>> _open;
    private readonly Func<bool> _mayOpenSilently;
    private readonly int _maxConnections;
    private readonly int _transfersPerConnection;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly List<SftpConnection> _connections = [];
    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly ITimer _sweep;
    private long _growthBlockedUntil;
    private bool _disposed;

    public SftpConnectionPool(
        SftpConnection first,
        Func<CancellationToken, Task<SftpConnection>> open,
        Func<bool> mayOpenSilently,
        int maxConnections,
        int transfersPerConnection,
        TimeProvider clock,
        ILogger logger)
    {
        _connections.Add(first);
        _open = open;
        _mayOpenSilently = mayOpenSilently;
        _maxConnections = Math.Max(1, maxConnections);
        _transfersPerConnection = Math.Max(1, transfersPerConnection);
        _clock = clock;
        _logger = logger;
        _sweep = clock.CreateTimer(static state => ((SftpConnectionPool)state!).Sweep(), this, SftpDefaults.IdleSweepInterval, SftpDefaults.IdleSweepInterval);
    }

    /// <summary>The number of open connections.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _connections.Count;
            }
        }
    }

    /// <summary>Whether at least one connection is usable.</summary>
    public bool HasUsableConnection
    {
        get
        {
            lock (_gate)
            {
                return _connections.Exists(static connection => connection.IsUsable);
            }
        }
    }

    /// <summary>
    /// Takes a connection for one operation or transfer: the least busy one, or a new one when all carry their
    /// share and the pool may grow, or a replacement when none is usable.
    /// </summary>
    /// <exception cref="StorageException">No connection is usable and none can be opened.</exception>
    /// <exception cref="ObjectDisposedException">The pool was disposed.</exception>
    public async ValueTask<SftpLease> AcquireAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SftpConnection? best;
            bool wantMore;
            List<SftpConnection>? dropped = null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                dropped = RemoveUnusable();
                best = LeastBusy();
                wantMore = best is null
                    || (best.Active >= _transfersPerConnection
                        && _connections.Count < _maxConnections
                        && _clock.GetTimestamp() >= Volatile.Read(ref _growthBlockedUntil)
                        && _mayOpenSilently());
                if (best is not null && !wantMore)
                {
                    best.Active++;
                    Close(dropped);
                    return new SftpLease(this, best);
                }
            }

            Close(dropped);
            if (best is not null)
            {
                // Grow only when nobody else is opening a connection right now; otherwise share.
                if (!_opening.Wait(0))
                {
                    if (TryLease(best) is { } shared)
                    {
                        return shared;
                    }

                    continue;
                }
            }
            else
            {
                await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (best is null && TryLeaseAny() is { } replaced)
                {
                    return replaced;
                }

                SftpConnection fresh;
                try
                {
                    fresh = await _open(cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (best is not null)
                {
                    Volatile.Write(ref _growthBlockedUntil, _clock.GetTimestamp() + (long)(SftpDefaults.GrowthBackoff.TotalSeconds * _clock.TimestampFrequency));
                    SftpLog.PoolGrowthFailed(_logger, exception.Kind, Count);
                    if (TryLease(best) is { } fallback)
                    {
                        return fallback;
                    }

                    continue;
                }

                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _connections.Add(fresh);
                        fresh.Active++;
                        SftpLog.PoolGrew(_logger, _connections.Count);
                        return new SftpLease(this, fresh);
                    }
                }

                await fresh.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(SftpConnectionPool));
            }
            finally
            {
                _opening.Release();
            }
        }
    }

    /// <summary>Returns a connection; a lost one is closed when nobody uses it any more.</summary>
    internal void Release(SftpConnection connection)
    {
        bool close = false;
        lock (_gate)
        {
            connection.Active = Math.Max(0, connection.Active - 1);
            connection.LastUsedTimestamp = _clock.GetTimestamp();
            if (!connection.IsUsable && connection.Active == 0 && _connections.Remove(connection))
            {
                close = true;
            }
        }

        if (close)
        {
            SftpLog.ConnectionLost(_logger, connection.Endpoint.Display);
            _ = connection.DisposeAsync().AsTask();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        SftpConnection[] connections;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            connections = [.. _connections];
            _connections.Clear();
        }

        await _sweep.DisposeAsync().ConfigureAwait(false);
        foreach (SftpConnection connection in connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private SftpLease? TryLease(SftpConnection connection)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!connection.IsUsable || !_connections.Contains(connection))
            {
                return null;
            }

            connection.Active++;
            return new SftpLease(this, connection);
        }
    }

    private SftpLease? TryLeaseAny()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SftpConnection? best = LeastBusy();
            if (best is null)
            {
                return null;
            }

            best.Active++;
            return new SftpLease(this, best);
        }
    }

    private SftpConnection? LeastBusy()
    {
        SftpConnection? best = null;
        foreach (SftpConnection connection in _connections)
        {
            if (connection.IsUsable && (best is null || connection.Active < best.Active))
            {
                best = connection;
            }
        }

        return best;
    }

    private List<SftpConnection>? RemoveUnusable()
    {
        List<SftpConnection>? dropped = null;
        for (int i = _connections.Count - 1; i >= 0; i--)
        {
            SftpConnection connection = _connections[i];
            if (!connection.IsUsable && connection.Active == 0)
            {
                _connections.RemoveAt(i);
                (dropped ??= []).Add(connection);
            }
        }

        return dropped;
    }

    private void Close(List<SftpConnection>? dropped)
    {
        if (dropped is null)
        {
            return;
        }

        foreach (SftpConnection connection in dropped)
        {
            SftpLog.ConnectionLost(_logger, connection.Endpoint.Display);
            _ = connection.DisposeAsync().AsTask();
        }
    }

    private void Sweep()
    {
        List<SftpConnection>? idle = null;
        int remaining;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            List<SftpConnection>? dropped = RemoveUnusable();
            if (dropped is not null)
            {
                Close(dropped);
            }

            long now = _clock.GetTimestamp();
            bool keptOne = false;
            for (int i = 0; i < _connections.Count; i++)
            {
                SftpConnection connection = _connections[i];
                bool idleLongEnough = connection.Active == 0
                    && _clock.GetElapsedTime(connection.LastUsedTimestamp, now) >= SftpDefaults.IdleConnectionLifetime;
                if (!keptOne)
                {
                    // The first connection stays: it keeps the drive signed in.
                    keptOne = true;
                    continue;
                }

                if (idleLongEnough)
                {
                    (idle ??= []).Add(connection);
                }
            }

            if (idle is not null)
            {
                foreach (SftpConnection connection in idle)
                {
                    _connections.Remove(connection);
                }
            }

            remaining = _connections.Count;
        }

        if (idle is null)
        {
            return;
        }

        foreach (SftpConnection connection in idle)
        {
            SftpLog.IdleConnectionClosed(_logger, remaining);
            _ = connection.DisposeAsync().AsTask();
        }
    }
}

/// <summary>The use of one pooled connection by one operation; disposing returns it.</summary>
internal sealed class SftpLease : IDisposable
{
    private readonly SftpConnectionPool _pool;
    private int _released;

    public SftpLease(SftpConnectionPool pool, SftpConnection connection)
    {
        _pool = pool;
        Connection = connection;
    }

    /// <summary>The connection.</summary>
    public SftpConnection Connection { get; }

    /// <summary>Marks the connection as lost.</summary>
    public void MarkBroken() => Connection.MarkBroken();

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _pool.Release(Connection);
        }
    }
}
