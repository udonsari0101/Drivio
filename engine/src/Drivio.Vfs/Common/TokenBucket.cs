namespace Drivio.Vfs.Common;

/// <summary>
/// A token bucket that caps the throughput of every transfer in one direction of one drive. All streams of
/// that direction share the bucket, so the cap holds for their sum. Tokens are bytes; a caller takes what it
/// is about to move and waits when the bucket is in debt. The bucket allows a small burst (a tenth of a
/// second of traffic) so that the first chunk of a transfer does not wait.
/// </summary>
/// <remarks>Thread-safe. A rate of zero or less means "unlimited": <see cref="AcquireAsync"/> returns at once.</remarks>
internal sealed class TokenBucket
{
    private const long MinBurstBytes = 16 * 1024;

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private long _ratePerSecond;
    private double _tokens;
    private long _lastRefill;

    public TokenBucket(long? bytesPerSecond, TimeProvider timeProvider)
    {
        _time = timeProvider;
        _lastRefill = timeProvider.GetTimestamp();
        SetRate(bytesPerSecond);
        _tokens = Burst;
    }

    /// <summary>The current cap in bytes per second; 0 for unlimited.</summary>
    public long RatePerSecond
    {
        get
        {
            lock (_gate)
                return _ratePerSecond;
        }
    }

    public bool IsLimited => RatePerSecond > 0;

    /// <summary>Changes the cap; <see langword="null"/> or not above zero removes it.</summary>
    public void SetRate(long? bytesPerSecond)
    {
        lock (_gate)
        {
            _ratePerSecond = bytesPerSecond is > 0 ? bytesPerSecond.Value : 0;
            _tokens = Math.Min(_tokens, Burst);
            _lastRefill = _time.GetTimestamp();
        }
    }

    private double Burst => Math.Max(MinBurstBytes, _ratePerSecond / 10.0);

    /// <summary>Takes <paramref name="bytes"/> tokens, waiting while the bucket is in debt.</summary>
    public ValueTask AcquireAsync(long bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
            return ValueTask.CompletedTask;

        TimeSpan wait;
        lock (_gate)
        {
            if (_ratePerSecond <= 0)
                return ValueTask.CompletedTask;

            Refill();
            _tokens -= bytes;
            if (_tokens >= 0)
                return ValueTask.CompletedTask;

            wait = TimeSpan.FromSeconds(-_tokens / _ratePerSecond);
        }

        return WaitAsync(wait, bytes, cancellationToken);
    }

    private async ValueTask WaitAsync(TimeSpan wait, long bytes, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Bytes that will not move are not owed.
            lock (_gate)
                _tokens = Math.Min(Burst, _tokens + bytes);
            throw;
        }
    }

    private void Refill()
    {
        long now = _time.GetTimestamp();
        double elapsedSeconds = _time.GetElapsedTime(_lastRefill, now).TotalSeconds;
        _lastRefill = now;
        if (elapsedSeconds > 0)
            _tokens = Math.Min(Burst, _tokens + (elapsedSeconds * _ratePerSecond));
    }
}
