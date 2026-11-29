namespace Drivio.Vfs.Content;

/// <summary>
/// Keeps the cache from eating the cache disk: answers whether a number of bytes may still be written
/// (free space minus the reserve the cache never uses) and tells when free space falls below the warning
/// threshold. Free space is measured at most every half second and estimated in between.
/// </summary>
/// <remarks>Thread-safe.</remarks>
internal sealed class DiskSpaceGuard
{
    private static readonly TimeSpan MeasureInterval = TimeSpan.FromMilliseconds(500);

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly Func<string, long?> _probe;
    private readonly Lock _gate = new();
    private long _measuredAt;
    private long? _free;
    private bool _warned;

    public DiskSpaceGuard(string directory, TimeProvider time, Func<string, long?>? probe = null)
    {
        _directory = directory;
        _time = time;
        _probe = probe ?? ProbeFreeSpace;
    }

    public long MinFreeBytes { get; set; }

    public long WarningBytes { get; set; }

    /// <summary>Raised (outside any lock) once when free space drops below the warning threshold, with the free bytes.</summary>
    public event Action<long>? NearlyFull;

    /// <summary>The last measured free bytes; <see langword="null"/> when the disk cannot be measured.</summary>
    public long? FreeBytes
    {
        get
        {
            lock (_gate)
            {
                Refresh(force: false);
                return _free;
            }
        }
    }

    /// <summary>Tells whether <paramref name="bytes"/> more may be written, and books them when so.</summary>
    public bool TryReserve(long bytes)
    {
        bool allowed;
        long? afterwards;
        lock (_gate)
        {
            Refresh(force: false);
            if (_free is not { } free)
                return true;
            allowed = free - bytes >= MinFreeBytes;
            if (allowed)
                _free = free - bytes;
            afterwards = _free;
        }

        CheckWarning(afterwards);
        return allowed;
    }

    /// <summary>Measures now and raises the warning when due.</summary>
    public long? Check()
    {
        long? free;
        lock (_gate)
        {
            Refresh(force: true);
            free = _free;
        }

        CheckWarning(free);
        return free;
    }

    private void CheckWarning(long? free)
    {
        if (free is not { } value || WarningBytes <= 0)
            return;
        bool raise = false;
        lock (_gate)
        {
            if (value < WarningBytes && !_warned)
            {
                _warned = true;
                raise = true;
            }
            else if (value >= WarningBytes)
            {
                _warned = false;
            }
        }

        if (raise)
            NearlyFull?.Invoke(value);
    }

    private void Refresh(bool force)
    {
        long now = _time.GetTimestamp();
        if (!force && _measuredAt != 0 && _time.GetElapsedTime(_measuredAt, now) < MeasureInterval)
            return;
        _measuredAt = now;
        _free = _probe(_directory);
    }

    private static long? ProbeFreeSpace(string directory)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root))
                return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
