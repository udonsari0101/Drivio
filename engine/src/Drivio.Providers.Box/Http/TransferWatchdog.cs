namespace Drivio.Providers.Box.Http;

/// <summary>
/// The drive's request time limit for transfers whose body takes long to send: the limit counts from the
/// last progress (a written block of the body, the start of the wait for the answer) instead of from the
/// start of the request, so that a slow but moving upload is never cut off while a stalled one is.
/// </summary>
internal sealed class TransferWatchdog : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly TimeSpan _timeout;
    private int _disposed;

    /// <summary>Creates the watchdog and arms it.</summary>
    /// <param name="timeout">The longest time without progress; <see cref="Timeout.InfiniteTimeSpan"/> or zero for none.</param>
    /// <param name="clock">The clock the limit runs on.</param>
    public TransferWatchdog(TimeSpan timeout, TimeProvider clock)
    {
        _timeout = timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan;
        _source = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock);
        Touch();
    }

    /// <summary>Cancelled when the limit passed without progress.</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Whether the limit passed.</summary>
    public bool Fired => _source.IsCancellationRequested;

    /// <summary>Records progress: the limit starts again.</summary>
    public void Touch()
    {
        if (_timeout == Timeout.InfiniteTimeSpan || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _source.CancelAfter(_timeout);
        }
        catch (ObjectDisposedException)
        {
            // The transfer ended while a progress callback was still running.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _source.Dispose();
        }
    }
}
