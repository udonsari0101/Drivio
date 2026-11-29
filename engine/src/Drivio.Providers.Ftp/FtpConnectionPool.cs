using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.Extensions.Logging;

namespace Drivio.Providers.Ftp;

/// <summary>One signed-in control connection of a drive.</summary>
internal sealed class FtpConnection(AsyncFtpClient client, FtpEndpoint endpoint, long generation)
{
    /// <summary>The client-library connection.</summary>
    public AsyncFtpClient Client { get; } = client;

    /// <summary>The address it is connected to.</summary>
    public FtpEndpoint Endpoint { get; } = endpoint;

    /// <summary>The pool generation it belongs to; a reconnect of the provider starts a new generation.</summary>
    public long Generation { get; } = generation;

    /// <summary>When the connection was last handed back (a <see cref="TimeProvider"/> time stamp).</summary>
    public long LastUsed { get; set; }

    /// <summary>Whether the session is in compressed transfer mode (<c>MODE Z</c>).</summary>
    public bool Compressed { get; set; }

    /// <summary>How many operations used the connection so far.</summary>
    public int Uses { get; set; }
}

/// <summary>
/// The use of one pooled connection by one operation. Disposing it hands the connection back: into the pool
/// when <see cref="MarkReusable"/> was called, closed otherwise - a connection whose state is unknown (a
/// time-out, a broken socket, a cancelled command, an abandoned transfer) is never used again.
/// </summary>
internal sealed class FtpLease : IAsyncDisposable
{
    private readonly FtpConnectionPool _pool;
    private readonly SemaphoreSlim _slots;
    private bool _reusable;
    private bool _broken;
    private int _released;

    internal FtpLease(FtpConnectionPool pool, FtpConnection connection, SemaphoreSlim slots, bool fromIdle)
    {
        _pool = pool;
        _slots = slots;
        Connection = connection;
        FromIdle = fromIdle;
    }

    /// <summary>The connection.</summary>
    public FtpConnection Connection { get; }

    /// <summary>The client of the connection.</summary>
    public AsyncFtpClient Client => Connection.Client;

    /// <summary>Whether the connection was taken from the idle pool (as opposed to opened for this lease).</summary>
    public bool FromIdle { get; }

    /// <summary>
    /// Declares the connection in step with the server, so that it may be reused - unless it was declared
    /// broken before: that cannot be undone.
    /// </summary>
    public void MarkReusable() => _reusable = !_broken;

    /// <summary>Declares the connection unusable for good (the default until <see cref="MarkReusable"/>).</summary>
    public void MarkBroken()
    {
        _broken = true;
        _reusable = false;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _pool.Return(Connection, _slots, _reusable);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The control connections of one drive: at most <see cref="Capacity"/> at a time, idle ones kept for
/// reuse, each used by one operation at a time. Thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// A connection taken from the pool after a pause is checked with <c>NOOP</c> first. A connection whose
/// state is unknown is closed, never reused; when that happens after an abandoned transfer a spare
/// connection is opened in the background so that the next ranged read does not wait for a sign-in.
/// </para>
/// <para>
/// When the server refuses a further connection ("too many connections") while others are open, the pool
/// lowers its capacity to what the server accepts and waits for a connection instead of failing.
/// </para>
/// </remarks>
internal sealed class FtpConnectionPool : IAsyncDisposable
{
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QuitTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Operations after which a TLS connection is closed and replaced: some servers break TLS sessions that
    /// carried too many commands, which the client library otherwise handles by reconnecting on its own.
    /// </summary>
    internal const int MaxTlsUses = 100;

    private readonly Func<long, CancellationToken, Task<FtpConnection>> _open;
    private readonly FtpClientBuilder _builder;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _probeAfter;
    private readonly object _gate = new();
    private readonly Stack<FtpConnection> _idle = new();
    private readonly CancellationTokenSource _shutdown = new();
    private SemaphoreSlim _slots;
    private int _capacity;
    private int _alive;
    private long _generation;
    private bool _disposed;

    /// <summary>Creates an empty pool.</summary>
    /// <param name="open">Opens a signed-in connection for the given generation.</param>
    /// <param name="builder">Closes connections.</param>
    /// <param name="capacity">Largest number of connections at a time.</param>
    /// <param name="probeAfter">Idle time after which a connection is checked before use.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="logger">The provider's logger.</param>
    public FtpConnectionPool(
        Func<long, CancellationToken, Task<FtpConnection>> open,
        FtpClientBuilder builder,
        int capacity,
        TimeSpan probeAfter,
        TimeProvider clock,
        ILogger logger)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _open = open;
        _builder = builder;
        _capacity = capacity;
        _probeAfter = probeAfter > TimeSpan.Zero ? probeAfter : TimeSpan.FromSeconds(30);
        _clock = clock;
        _logger = logger;
        _slots = new SemaphoreSlim(capacity, capacity);
    }

    /// <summary>The current largest number of connections at a time.</summary>
    public int Capacity
    {
        get
        {
            lock (_gate)
            {
                return _capacity;
            }
        }
    }

    /// <summary>The number of open connections, idle or in use.</summary>
    public int AliveCount
    {
        get
        {
            lock (_gate)
            {
                return _alive;
            }
        }
    }

    /// <summary>The number of idle connections.</summary>
    public int IdleCount
    {
        get
        {
            lock (_gate)
            {
                return _idle.Count;
            }
        }
    }

    /// <summary>The current generation; connections of older generations are closed when they come back.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// Starts a new generation after a (re)connect: idle connections are closed, connections in use are
    /// closed when they come back, and the capacity is restored. <paramref name="first"/> - the connection
    /// the connect used - becomes the first idle connection of the new generation.
    /// </summary>
    public long StartGeneration(int capacity, Func<long, FtpConnection> first)
    {
        ArgumentNullException.ThrowIfNull(first);
        List<FtpConnection> stale;
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = ++_generation;
            stale = [.. _idle];
            _idle.Clear();
            _alive -= stale.Count;
            _capacity = capacity;
            _slots = new SemaphoreSlim(capacity, capacity);
            FtpConnection connection = first(generation);
            connection.LastUsed = _clock.GetTimestamp();
            _idle.Push(connection);
            _alive++;
        }

        foreach (FtpConnection connection in stale)
        {
            _ = CloseAsync(connection, graceful: true);
        }

        return generation;
    }

    /// <summary>Takes a connection: an idle one when there is one, otherwise a new one.</summary>
    /// <exception cref="ObjectDisposedException">The pool was disposed.</exception>
    /// <exception cref="Exception">The failure of opening a connection, unmapped.</exception>
    public async Task<FtpLease> RentAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            SemaphoreSlim slots;
            long generation;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                slots = _slots;
                generation = _generation;
            }

            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            bool handedOut = false;
            try
            {
                while (TryTakeIdle(generation, out FtpConnection? idle))
                {
                    if (_clock.GetElapsedTime(idle.LastUsed) >= _probeAfter && !await ProbeAsync(idle, cancellationToken).ConfigureAwait(false))
                    {
                        Discard(idle, "no answer after a pause");
                        continue;
                    }

                    handedOut = true;
                    idle.Uses++;
                    return new FtpLease(this, idle, slots, fromIdle: true);
                }

                FtpConnection opened;
                try
                {
                    opened = await _open(generation, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsTooManyConnections(exception) && TryRetireSlot())
                {
                    // The slot stays taken for good: the server accepts no more connections than are open.
                    handedOut = true;
                    continue;
                }

                lock (_gate)
                {
                    _alive++;
                    if (_disposed || generation != _generation)
                    {
                        _alive--;
                        _ = CloseAsync(opened, graceful: true);
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        continue;
                    }
                }

                handedOut = true;
                opened.Uses++;
                return new FtpLease(this, opened, slots, fromIdle: false);
            }
            finally
            {
                if (!handedOut)
                {
                    slots.Release();
                }
            }
        }
    }

    /// <summary>
    /// Sends <c>NOOP</c> on idle connections that are not in use, closes the ones that do not answer, and,
    /// with <paramref name="force"/> or when no connection is open at all, opens one to prove the session
    /// still works.
    /// </summary>
    public async Task KeepAliveAsync(bool force, CancellationToken cancellationToken)
    {
        long generation;
        List<FtpConnection> idle;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
            idle = [.. _idle];
            _idle.Clear();
        }

        int checkedCount = 0;
        try
        {
            for (; checkedCount < idle.Count; checkedCount++)
            {
                FtpConnection connection = idle[checkedCount];
                if (connection.Generation != generation || force || !await ProbeAsync(connection, cancellationToken).ConfigureAwait(false))
                {
                    Discard(connection, force ? "refresh requested" : "no answer to keep-alive");
                }
                else
                {
                    ReturnIdle(connection);
                }
            }
        }
        finally
        {
            // Cancelled half-way: the connections not checked yet go back unchanged (the one being checked
            // was closed by the check itself).
            for (int i = checkedCount + 1; i < idle.Count; i++)
            {
                ReturnIdle(idle[i]);
            }
        }

        if (force || AliveCount == 0)
        {
            FtpLease lease = await RentAsync(cancellationToken).ConfigureAwait(false);
            lease.MarkReusable();
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens a spare connection in the background when none is idle and capacity is free, so that the next
    /// operation finds one ready. Failures are logged and otherwise ignored: the next operation reports them.
    /// </summary>
    public void WarmUp()
    {
        SemaphoreSlim slots;
        long generation;
        CancellationToken shutdown;
        lock (_gate)
        {
            if (_disposed || _idle.Count > 0)
            {
                return;
            }

            slots = _slots;
            generation = _generation;
            shutdown = _shutdown.Token;
        }

        if (!slots.Wait(0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            bool returned = false;
            try
            {
                FtpConnection connection = await _open(generation, shutdown).ConfigureAwait(false);
                lock (_gate)
                {
                    _alive++;
                }

                returned = true;
                Return(connection, slots, reusable: true);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                // The pool is closing.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                FtpLog.WarmUpFailed(_logger, exception);
            }
            finally
            {
                if (!returned)
                {
                    slots.Release();
                }
            }
        });
    }

    /// <summary>Hands a connection back. Called by <see cref="FtpLease"/> only.</summary>
    internal void Return(FtpConnection connection, SemaphoreSlim slots, bool reusable)
    {
        bool kept = false;
        lock (_gate)
        {
            bool worn = connection.Endpoint.Tls != FtpTlsMode.None && connection.Uses >= MaxTlsUses;
            if (reusable && !worn && !_disposed && connection.Generation == _generation)
            {
                connection.LastUsed = _clock.GetTimestamp();
                _idle.Push(connection);
                kept = true;
            }
            else
            {
                _alive--;
            }
        }

        if (!kept)
        {
            FtpLog.ConnectionDiscarded(_logger, reusable ? "retired or the drive reconnected" : "its state is unknown");
            _ = CloseAsync(connection, graceful: reusable);
        }

        try
        {
            slots.Release();
        }
        catch (SemaphoreFullException)
        {
            // A slot of a generation that was replaced; nothing waits on it any more.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        List<FtpConnection> idle;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            idle = [.. _idle];
            _idle.Clear();
            _alive -= idle.Count;
        }

        await _shutdown.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(idle.Select(connection => CloseAsync(connection, graceful: true))).ConfigureAwait(false);
        _shutdown.Dispose();
    }

    /// <summary>Whether a failure to open a connection says the server accepts no further connections.</summary>
    public static bool IsTooManyConnections(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            int code = FtpErrors.CodeOf(current);
            string message = current.Message;
            if (code == 421
                || ((code == 530 || code == 0) && (message.Contains("too many", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("maximum number of", StringComparison.OrdinalIgnoreCase))))
            {
                return code != 0 || current is FtpException;
            }
        }

        return false;
    }

    private bool TryTakeIdle(long generation, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FtpConnection? connection)
    {
        while (true)
        {
            FtpConnection? candidate;
            lock (_gate)
            {
                if (!_idle.TryPop(out candidate))
                {
                    connection = null;
                    return false;
                }
            }

            if (candidate.Generation != generation)
            {
                Discard(candidate, "the drive reconnected");
                continue;
            }

            if (_clock.GetElapsedTime(candidate.LastUsed) >= IdleLifetime)
            {
                Discard(candidate, "idle too long");
                continue;
            }

            if (!candidate.Client.IsConnected)
            {
                Discard(candidate, "closed by the server");
                continue;
            }

            connection = candidate;
            return true;
        }
    }

    private void ReturnIdle(FtpConnection connection)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _idle.Push(connection);
                return;
            }

            _alive--;
        }

        _ = CloseAsync(connection, graceful: true);
    }

    private bool TryRetireSlot()
    {
        int capacity;
        lock (_gate)
        {
            if (_alive == 0 || _capacity <= 1)
            {
                return false;
            }

            _capacity--;
            capacity = _capacity;
        }

        FtpLog.ConnectionLimitLowered(_logger, capacity);
        return true;
    }

    private void Discard(FtpConnection connection, string reason)
    {
        lock (_gate)
        {
            _alive--;
        }

        FtpLog.ConnectionDiscarded(_logger, reason);
        _ = CloseAsync(connection, graceful: false);
    }

    private async Task<bool> ProbeAsync(FtpConnection connection, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            FtpReply reply = await connection.Client.Execute("NOOP", timeout.Token).ConfigureAwait(false);
            if (reply.Success)
            {
                return true;
            }

            FtpLog.StaleConnection(_logger, null);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Discard(connection, "cancelled during a check");
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.StaleConnection(_logger, exception);
            return false;
        }
    }

    private async Task CloseAsync(FtpConnection connection, bool graceful)
    {
        try
        {
            if (graceful && connection.Client.IsConnected)
            {
                using var timeout = new CancellationTokenSource(QuitTimeout);
                await connection.Client.Disconnect(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(_logger, exception);
        }

        await _builder.CloseQuietlyAsync(connection.Client).ConfigureAwait(false);
    }
}
