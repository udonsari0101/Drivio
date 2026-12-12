using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>An engine error that ends a connect attempt.</summary>
internal sealed class ConnectFailure : Exception
{
    public ConnectFailure(EngineError error)
        : base(error.Message.Length > 0 ? error.Message : error.Kind.ToString())
    {
        Error = error;
    }

    public EngineError Error { get; }
}

/// <summary>
/// Counts the active time of a connect: the time limit runs while the engine works and stands still while
/// the user is asked something.
/// </summary>
internal sealed class ConnectWatchdog : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Action _onExpired;
    private TimeSpan _remaining;
    private long _startedAt;
    private ITimer? _timer;
    private int _pauses;
    private bool _disposed;

    public ConnectWatchdog(TimeProvider time, TimeSpan limit, Action onExpired)
    {
        _time = time;
        _remaining = limit;
        _onExpired = onExpired;
    }

    public void Start()
    {
        lock (_gate)
        {
            Arm();
        }
    }

    /// <summary>The user is asked something: the limit stands still.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_disposed || _pauses++ > 0)
            {
                return;
            }

            _remaining -= _time.GetElapsedTime(_startedAt);
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>The user answered: the limit runs on.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed || _pauses == 0 || --_pauses > 0)
            {
                return;
            }

            Arm();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Arm()
    {
        if (_disposed)
        {
            return;
        }

        _startedAt = _time.GetTimestamp();
        _timer?.Dispose();
        _timer = _time.CreateTimer(_ => _onExpired(), null, _remaining < TimeSpan.Zero ? TimeSpan.Zero : _remaining, Timeout.InfiniteTimeSpan);
    }
}

/// <summary>One connect attempt of a drive, from the request to its end.</summary>
internal sealed class ConnectAttempt : IDisposable
{
    public ConnectAttempt(DriveConnectOptions options, bool forceSignIn, bool fromReconnect)
    {
        Options = options;
        ForceSignIn = forceSignIn;
        FromReconnect = fromReconnect;
    }

    public DriveConnectOptions Options { get; }

    public bool Interactive => Options.Interactive;

    public bool ForceSignIn { get; }

    public bool FromReconnect { get; }

    public CancellationTokenSource Cancellation { get; } = new();

    public TaskCompletionSource<DriveOperationResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The user cancelled the attempt (no error is shown).</summary>
    public volatile bool UserCancelled;

    /// <summary>The time limit of the attempt passed.</summary>
    public volatile bool WatchdogFired;

    /// <summary>A disconnect took over: the attempt only cleans up after itself.</summary>
    public volatile bool Superseded;

    /// <summary>An interactive sign-in already ran inside this attempt.</summary>
    public bool SignedIn { get; set; }

    /// <summary>An account switch cannot take over a mounted volume with open handles or pending writes.</summary>
    public bool PreserveConnectionOnFailure { get; set; }

    /// <summary>The interactions of this attempt that have not ended yet (guarded by the runtime's lock).</summary>
    public HashSet<Guid> SeenInteractions { get; } = [];

    public ConnectWatchdog? Watchdog { get; set; }

    public IStorageProvider? Provider { get; set; }

    public IDriveTunnelLease? Tunnel { get; set; }

    public IVirtualVolumeSession? Session { get; set; }

    public IMountedVolume? Mounted { get; set; }

    public bool CapacityPendingAtMount { get; set; }

    public void Dispose()
    {
        Watchdog?.Dispose();
        Cancellation.Dispose();
    }
}

/// <summary>What a connected drive consists of: the provider, the volume and the mount, and the work around them.</summary>
internal sealed class DriveConnection
{
    public DriveConnection(
        IStorageProvider provider,
        IVirtualVolumeSession session,
        IMountedVolume mounted,
        ProviderDescriptor descriptor,
        EffectiveDriveOptions effective)
    {
        Provider = provider;
        Session = session;
        Mounted = mounted;
        Descriptor = descriptor;
        Effective = effective;
    }

    public IStorageProvider Provider { get; set; }

    public IDriveTunnelLease? Tunnel { get; set; }

    internal Guid ShareLinkScope { get; } = Guid.NewGuid();

    public IVirtualVolumeSession Session { get; }

    public IMountedVolume Mounted { get; }

    public ProviderDescriptor Descriptor { get; }

    public EffectiveDriveOptions Effective { get; set; }

    /// <summary>The account identity observed when the mounted volume last connected.</summary>
    public AccountInfo? Account { get; set; }

    /// <summary>The provider location used when this mounted volume was established.</summary>
    public DriveDefinition? MountedDefinition { get; set; }


    public CancellationTokenSource Lifetime { get; private set; } = new();

    public List<IDisposable> Subscriptions { get; } = [];

    public ITimer? HealthTimer { get; set; }

    // Protected by DriveRuntime._sync. Reconnect reuses the mount but replaces its provider.
    public IStorageProvider? HealthProvider;
    public bool ForceHealthPending;

    public volatile bool Unmounting;

    public volatile bool Dismounted;

    /// <summary>True while the volume is still visible to programs.</summary>
    public bool IsLive => !Dismounted && Mounted.State is MountState.Mounted or MountState.Mounting;

    /// <summary>Stops the periodic work around the connection (health check) and cancels what is running.</summary>
    public void StopWork()
    {
        HealthTimer?.Dispose();
        HealthTimer = null;
        try
        {
            Lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Lets the periodic work run again (an unmount was refused and the drive stays connected).</summary>
    public void RestartWork()
    {
        CancellationTokenSource previous = Lifetime;
        Lifetime = new CancellationTokenSource();
        previous.Dispose();
    }

    /// <summary>Ends the event subscriptions on the mount.</summary>
    public void ReleaseSubscriptions()
    {
        foreach (IDisposable subscription in Subscriptions)
        {
            subscription.Dispose();
        }

        Subscriptions.Clear();
    }
}

/// <summary>A "retry now" request made while a drive waits for its next automatic attempt.</summary>
internal sealed class RetryRequest
{
    public RetryRequest(DriveConnectOptions options, bool forceSignIn)
    {
        Options = options;
        ForceSignIn = forceSignIn;
    }

    public DriveConnectOptions Options { get; }

    public bool ForceSignIn { get; }

    public TaskCompletionSource<DriveOperationResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>The automatic retries of one drive.</summary>
internal sealed class ReconnectLoop
{
    private readonly object _gate = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RetryRequest? _request;

    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>The number of automatic attempts made so far.</summary>
    public int Attempt { get; set; }

    /// <summary>A wait the storage itself demanded for the next attempt.</summary>
    public TimeSpan? DemandedDelay { get; set; }

    public Task Task { get; set; } = Task.CompletedTask;

    /// <summary>Ends the current wait at once.</summary>
    public void Wake()
    {
        lock (_gate)
        {
            _wake.TrySetResult();
        }
    }

    /// <summary>Starts the next attempt at once, with the options of a user's request.</summary>
    public Task<DriveOperationResult> RetryNow(DriveConnectOptions options, bool forceSignIn)
    {
        lock (_gate)
        {
            _request ??= new RetryRequest(options, forceSignIn);
            _wake.TrySetResult();
            return _request.Completion.Task;
        }
    }

    /// <summary>Waits for the delay (or without limit), for a wake-up or for the end of the loop.</summary>
    public async Task WaitAsync(TimeSpan? delay, TimeProvider time)
    {
        Task wake;
        lock (_gate)
        {
            if (_request is not null)
            {
                return;
            }

            wake = _wake.Task;
        }

        CancellationToken token = Cancellation.Token;
        if (delay is { } wait)
        {
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task delayTask = Task.Delay(wait, time, delayCancellation.Token);
            await Task.WhenAny(delayTask, wake).ConfigureAwait(false);
            await delayCancellation.CancelAsync().ConfigureAwait(false);
        }
        else
        {
            await wake.WaitAsync(token).ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (_wake.Task.IsCompleted)
            {
                _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    /// <summary>Takes the "retry now" request that started this attempt, if any.</summary>
    public RetryRequest? TakeRequest()
    {
        lock (_gate)
        {
            RetryRequest? request = _request;
            _request = null;
            return request;
        }
    }

    /// <summary>Stops the loop and answers a waiting request.</summary>
    public void Stop(DriveOperationResult answer)
    {
        try
        {
            Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        TakeRequest()?.Completion.TrySetResult(answer);
        Wake();
    }
}

/// <summary>Records what a provider learned while connecting with the drive's definition.</summary>
internal sealed class LearnedSettingsSink : IProviderSettingsSink
{
    private readonly DriveRuntime _runtime;

    public LearnedSettingsSink(DriveRuntime runtime) => _runtime = runtime;

    public void Set(string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _runtime.Learn(key, value);
    }
}

/// <summary>Reports progress synchronously on the reporting thread.</summary>
internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public InlineProgress(Action<T> handler) => _handler = handler;

    public void Report(T value) => _handler(value);
}
