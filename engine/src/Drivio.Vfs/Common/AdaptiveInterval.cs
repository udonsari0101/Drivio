namespace Drivio.Vfs.Common;

/// <summary>
/// The "automatic" polling schedule of change detection: starts at the minimum, grows step by step while
/// polls find nothing, and falls back to the minimum when a change is found or a program starts using the
/// drive. With a fixed interval the value never moves.
/// </summary>
/// <remarks>Thread-safe.</remarks>
internal sealed class AdaptiveInterval
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _min;
    private readonly TimeSpan _max;
    private readonly TimeSpan? _fixed;
    private readonly double _growth;
    private TimeSpan _current;

    public AdaptiveInterval(TimeSpan min, TimeSpan max, TimeSpan? fixedInterval, double growth = 1.5)
    {
        if (min <= TimeSpan.Zero)
            min = TimeSpan.FromSeconds(1);
        if (max < min)
            max = min;
        _min = min;
        _max = max;
        _fixed = fixedInterval is { } value && value > TimeSpan.Zero ? value : null;
        _growth = growth < 1.0 ? 1.0 : growth;
        _current = _fixed ?? _min;
    }

    public TimeSpan Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    public TimeSpan Minimum => _fixed ?? _min;

    /// <summary>A poll found nothing: the interval grows towards the maximum.</summary>
    public TimeSpan OnQuiet()
    {
        lock (_gate)
        {
            if (_fixed is null)
            {
                double next = _current.TotalMilliseconds * _growth;
                _current = TimeSpan.FromMilliseconds(Math.Min(next, _max.TotalMilliseconds));
            }

            return _current;
        }
    }

    /// <summary>A change was found, or the drive came into use: back to the minimum.</summary>
    public TimeSpan Reset()
    {
        lock (_gate)
        {
            _current = _fixed ?? _min;
            return _current;
        }
    }
}
