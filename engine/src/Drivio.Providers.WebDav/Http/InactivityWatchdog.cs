namespace Drivio.Providers.WebDav.Http;

/// <summary>
/// The request time limit of the provider: cancels when nothing moved for the configured time. Each sign of
/// progress (a chunk of a body sent or received) restarts the clock, so a long transfer that keeps moving is
/// never cut off. Linked to the caller's token.
/// </summary>
internal sealed class InactivityWatchdog : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _caller;
    private readonly TimeSpan _timeout;
    private int _disposed;

    public InactivityWatchdog(TimeSpan timeout, CancellationToken caller)
    {
        _timeout = timeout;
        _caller = caller;
        _source = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _source.CancelAfter(timeout);
    }

    /// <summary>The token to pass to the transport: cancelled by the caller or by inactivity.</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Whether the watchdog (not the caller) cancelled.</summary>
    public bool Expired => _source.IsCancellationRequested && !_caller.IsCancellationRequested;

    /// <summary>Restarts the clock after progress.</summary>
    public void Kick()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _source.CancelAfter(_timeout);
            }
            catch (ObjectDisposedException)
            {
                // Disposed between the check and the call: the request is over.
            }
        }
    }

    /// <summary>Stops the clock (for example while the caller holds a stream it does not read).</summary>
    public void Pause()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _source.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // Over.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _source.Dispose();
        }
    }
}
