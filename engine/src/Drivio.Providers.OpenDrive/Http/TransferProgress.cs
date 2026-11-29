namespace Drivio.Providers.OpenDrive.Http;

/// <summary>
/// The cumulative byte count of one transfer, reported to the caller's progress sink at most every
/// <see cref="OpenDriveConstants.ProgressInterval"/>. Thread-safe. Reported values never decrease and never
/// exceed what was really sent.
/// </summary>
internal sealed class TransferProgress
{
    private readonly IProgress<long>? _sink;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _total;
    private long _reported = -1;
    private long _lastReport;

    public TransferProgress(IProgress<long>? sink, TimeProvider clock, long start = 0)
    {
        _sink = sink;
        _clock = clock;
        _total = start;
    }

    /// <summary>The bytes counted so far.</summary>
    public long Total
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    /// <summary>Adds sent bytes; a negative value takes back the bytes of an attempt that is repeated.</summary>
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
            if (_lastReport != 0 && _clock.GetElapsedTime(_lastReport, now) < OpenDriveConstants.ProgressInterval)
            {
                return;
            }

            _lastReport = now;
            Report();
        }
    }

    /// <summary>
    /// Sets the count to what the service confirmed, after an attempt whose bytes were refused or only partly
    /// kept. The sink keeps seeing the high-water mark.
    /// </summary>
    public void Set(long total)
    {
        lock (_gate)
        {
            _total = Math.Max(0, total);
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
        // A repeated attempt takes bytes back; the sink only ever sees the high-water mark.
        if (_total > _reported)
        {
            _reported = _total;
            _sink!.Report(_total);
        }
    }
}
