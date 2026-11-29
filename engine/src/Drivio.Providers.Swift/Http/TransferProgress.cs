namespace Drivio.Providers.Swift.Http;

/// <summary>
/// The cumulative byte count of one transfer, reported to the caller's progress sink at most every
/// <see cref="SwiftConstants.ProgressInterval"/>. Thread-safe: the parts of a large upload add to one
/// instance from several threads. Reported values never decrease.
/// </summary>
internal sealed class TransferProgress
{
    private readonly IProgress<long>? _sink;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long _total;
    private long _reported = -1;
    private long _lastReport;

    public TransferProgress(IProgress<long>? sink, TimeProvider clock)
    {
        _sink = sink;
        _clock = clock;
    }

    /// <summary>Adds sent bytes (a negative value takes back the bytes of an attempt that is repeated).</summary>
    public void Add(long delta)
    {
        lock (_gate)
        {
            _total = Math.Max(0, _total + delta);
            if (_sink is null)
            {
                return;
            }

            long now = _clock.GetTimestamp();
            if (_lastReport != 0 && _clock.GetElapsedTime(_lastReport, now) < SwiftConstants.ProgressInterval)
            {
                return;
            }

            _lastReport = now;
            Report();
        }
    }

    /// <summary>Reports the current count unless it was reported already.</summary>
    public void Flush()
    {
        if (_sink is null)
        {
            return;
        }

        lock (_gate)
        {
            Report();
        }
    }

    private void Report()
    {
        long value = Math.Max(_total, _reported);
        if (value != _reported)
        {
            _reported = value;
            _sink!.Report(value);
        }
    }
}
