using Fsp;
using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Mount.WinFsp.Adapter;
using Drivio.Mount.WinFsp.Interop;
using Drivio.Mount.WinFsp.Windows;

namespace Drivio.Mount.WinFsp;

/// <summary>A volume mounted by <see cref="WinFspVolumeMounter"/>.</summary>
internal sealed class MountedVolume : IMountedVolume
{
    private static readonly TimeSpan QuiesceLimit = TimeSpan.FromSeconds(5);

    /// <summary>How long a polite unmount waits for the driver to close opens whose programs already closed them.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);

    private readonly WinFspVolumeMounter _mounter;
    private readonly VolumeAdapter _adapter;
    private readonly FileSystemHost _host;
    private readonly ILogger _logger;
    private readonly IShellNotifier _shell;
    private readonly MountJournal _journal;
    private readonly TimeProvider _time;
    private readonly TimeSpan _checkInterval;
    private readonly SemaphoreSlim _unmountGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _watchdogStop = new();
    private readonly int _processId;

    private MountState _state = MountState.Mounting;
    private MountPointInfo _mountPoint;
    private ChangeNotifier? _notifier;
    private IDisposable? _subscription;
    private DisplayLabelWatcher? _labelWatcher;
    private ShellRegistrationRecord _registrations;
    private FileAttributes? _recreateFolderAttributes;
    private Task? _watchdog;
    private bool _announced;
    private int _lost;
    private int _disposed;

    /// <summary>Creates the object of a mount whose dispatcher is running.</summary>
    /// <param name="mounter">The mounter.</param>
    /// <param name="volume">The volume served.</param>
    /// <param name="request">The request.</param>
    /// <param name="adapter">The adapter.</param>
    /// <param name="host">The driver host.</param>
    /// <param name="mountPoint">Where the volume is mounted.</param>
    /// <param name="shell">The shell notifier.</param>
    /// <param name="journal">The mount journal.</param>
    /// <param name="time">The clock.</param>
    /// <param name="checkInterval">How often the mount point is checked.</param>
    /// <param name="processId">The current process id (journal entries).</param>
    /// <param name="logger">The logger.</param>
    public MountedVolume(
        WinFspVolumeMounter mounter,
        IVirtualVolume volume,
        MountRequest request,
        VolumeAdapter adapter,
        FileSystemHost host,
        MountPointInfo mountPoint,
        IShellNotifier shell,
        MountJournal journal,
        TimeProvider time,
        TimeSpan checkInterval,
        int processId,
        ILogger logger)
    {
        _mounter = mounter;
        Volume = volume;
        Request = request;
        _adapter = adapter;
        _host = host;
        _mountPoint = mountPoint;
        _shell = shell;
        _journal = journal;
        _time = time;
        _checkInterval = checkInterval;
        _processId = processId;
        _logger = logger;
        _registrations = new ShellRegistrationRecord { DriveId = request.DriveId };
    }

    /// <inheritdoc/>
    public Guid DriveId => Request.DriveId;

    /// <inheritdoc/>
    public IVirtualVolume Volume { get; }

    /// <summary>The request the mount was made with.</summary>
    public MountRequest Request { get; }

    /// <inheritdoc/>
    public MountState State
    {
        get
        {
            lock (_stateGate)
                return _state;
        }
    }

    /// <inheritdoc/>
    public MountPointInfo MountPoint
    {
        get
        {
            lock (_stateGate)
                return _mountPoint;
        }
    }

    /// <inheritdoc/>
    public MountOptions Options => Request.Options;

    /// <inheritdoc/>
    public DateTimeOffset MountedAt { get; private set; }

    /// <inheritdoc/>
    public void NotifyCapacityChanged()
    {
        if (State == MountState.Mounted)
            _shell.RefreshMountProperties(MountPoint.RootPath);
    }

    /// <summary>The adapter (tests and diagnostics).</summary>
    internal VolumeAdapter Adapter => _adapter;

    /// <summary>The change pump, once subscribed (tests and diagnostics).</summary>
    internal ChangeNotifier? Notifier => _notifier;

    /// <summary>The shell registrations made by the mount.</summary>
    internal ShellRegistrationRecord Registrations => _registrations;

    /// <inheritdoc/>
    public event EventHandler<MountStateChangedEventArgs>? StateChanged;

    /// <inheritdoc/>
    public event EventHandler<DismountedEventArgs>? Dismounted;

    /// <inheritdoc/>
    public event EventHandler<DisplayLabelChangedEventArgs>? DisplayLabelChanged;

    /// <inheritdoc/>
    public MountStatistics GetStatistics() => _adapter.GetStatistics();

    // ================================================================== set-up steps (called by the mounter)

    /// <summary>Records the folder attributes to restore after the mount ends.</summary>
    /// <param name="attributes">The attributes of the folder that existed before the mount.</param>
    internal void SetRecreateFolder(FileAttributes? attributes) => _recreateFolderAttributes = attributes;

    /// <summary>Writes the mount into the journal.</summary>
    internal void WriteJournal(DateTime processStartUtc)
    {
        MountPointInfo point = MountPoint;
        _journal.Upsert(new MountJournalEntry
        {
            DriveId = DriveId,
            ProcessId = _processId,
            ProcessStartUtc = processStartUtc,
            Letter = point.Letter,
            FolderPath = point.FolderPath,
            DeviceTarget = point.DevicePath,
            RecreateFolderAttributes = _recreateFolderAttributes,
            Registrations = _registrations.IsEmpty ? null : _registrations,
        });
    }

    /// <summary>Registers icon and label as the request asks; failures become warnings.</summary>
    /// <param name="warnings">Receives the warnings.</param>
    internal void RegisterPresentation(List<MountError> warnings)
    {
        ShellPresentation shell = Options.Shell;
        MountPointInfo point = MountPoint;
        if (point.Letter is not { } letter)
            return;

        if (shell.Icon is { } icon)
        {
            try
            {
                _registrations = ShellRegistrations.RegisterIcon(_registrations, letter, icon);
            }
            catch (IOException ex)
            {
                warnings.Add(MountErrors.Create(MountErrorKind.ShellPresentationFailed, ex.Message));
            }
        }

        if (Options.Appearance == MountAppearance.NetworkDrive && Options.UncPrefix is { } prefix)
        {
            string label = shell.DisplayLabel ?? _adapter.CurrentLabel;
            if (shell.RegisterLabel)
            {
                try
                {
                    _registrations = ShellRegistrations.RegisterLabel(_registrations, prefix, label);
                }
                catch (IOException ex)
                {
                    warnings.Add(MountErrors.Create(MountErrorKind.ShellPresentationFailed, ex.Message));
                }
            }

            if (shell.WatchDisplayLabel)
            {
                string key = ShellRegistrations.LabelKey(prefix);
                string? known = _registrations.LabelKey is not null ? _registrations.LabelValue : ShellRegistrations.ReadLabel(key);
                _labelWatcher = DisplayLabelWatcher.Start(key, known, OnDisplayLabelChanged, _logger);
            }
        }
    }

    /// <summary>Waits until the volume answers through its mount point, at most the probe time.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>True when the volume answered.</returns>
    internal async Task<bool> WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        string root = MountPoint.RootPath;
        long deadline = _time.GetTimestamp();
        TimeSpan limit = Options.Timeouts.VolumeReadyProbe;
        while (true)
        {
            TimeSpan remaining = limit - _time.GetElapsedTime(deadline);
            int error;
            try
            {
                error = await Task.Run(() => Win32.TryGetVolumeInformation(root, out _), CancellationToken.None)
                    .WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _time, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                error = NativeMethods.ERROR_NOT_READY;
            }

            if (error == 0)
                return true;
            if (_time.GetElapsedTime(deadline) >= limit)
            {
                Log.VolumeNotAnswering(_logger, error);
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), _time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Announces the drive to the shell.</summary>
    /// <param name="cancellationToken">Bounds the wait.</param>
    /// <returns>A task.</returns>
    internal async Task AnnounceAsync(CancellationToken cancellationToken)
    {
        MountPointInfo point = MountPoint;
        await _shell.AnnounceArrivalAsync(point.RootPath, point.Letter, point.UncPrefix is not null, cancellationToken).ConfigureAwait(false);
        _announced = true;
        if (_registrations.IconLetter is not null)
            _shell.RefreshMountProperties(point.RootPath);
    }

    /// <summary>Subscribes to the volume's changes for the life of the mount.</summary>
    internal void SubscribeChanges()
    {
        _notifier = new ChangeNotifier(_adapter, _logger);
        _subscription = Volume.SubscribeChanges(_notifier);
    }

    /// <summary>Makes the mount usable: state, time stamp, watchdog.</summary>
    internal void Activate()
    {
        lock (_stateGate)
            _state = MountState.Mounted;
        MountedAt = _time.GetUtcNow();
        _adapter.DispatcherStoppedHandler = normally =>
        {
            if (!normally)
                OnLost(UnmountReason.DriverStopped, MountErrors.Create(MountErrorKind.DriverFailure, "The driver stopped serving the volume."));
        };
        _watchdog = Task.Run(() => WatchAsync(_watchdogStop.Token));
    }

    /// <summary>Undoes a mount that did not complete. Never throws.</summary>
    /// <param name="volumeWasMounted">True when the volume had received the mounted call.</param>
    /// <returns>A task.</returns>
    internal async Task AbandonAsync(bool volumeWasMounted)
    {
        var warnings = new List<MountError>();
        await TearDownAsync(UnmountReason.MountFailed, sessionEnding: false, Options.Timeouts.Unmount, warnings, notifyVolume: volumeWasMounted).ConfigureAwait(false);
        lock (_stateGate)
            _state = MountState.Unmounted;
    }

    // ================================================================== unmount

    /// <summary>
    /// The volume's usage and the number of its open handles, for the in-use check of a polite unmount. An open
    /// whose program just closed its handle (cleanup arrived) stays referenced by Windows until the driver sends
    /// its close, usually a few milliseconds later (the system cache lets go of the file); an unmount requested
    /// right after a program finished must not be refused because of it. Such opens are waited for a little
    /// (<see cref="CloseGrace"/>). One that is still not closed after that is counted: Windows keeps it for a
    /// reason the adapter cannot see, such as a program's memory-mapped view of the file.
    /// </summary>
    private async Task<(VolumeUsage Usage, int OpenHandles)> GetUsageAfterPendingClosesAsync(CancellationToken cancellationToken)
    {
        long started = Environment.TickCount64;
        while (true)
        {
            (int programs, int awaitingClose) = _adapter.CountDescriptors();
            VolumeUsage usage = Volume.GetUsage();

            // Waiting helps only while no program holds a handle and something is still on its way to the close
            // (in the driver, or in the volume, which counts a handle until its close has run to the end).
            bool closing = awaitingClose > 0 || usage.OpenHandles > 0;
            if (programs > 0 || !closing || Environment.TickCount64 - started >= (long)CloseGrace.TotalMilliseconds)
                return (usage, Math.Max(usage.OpenHandles, programs + awaitingClose));
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async ValueTask<UnmountResult> UnmountAsync(UnmountOptions? options, CancellationToken cancellationToken)
    {
        options ??= UnmountOptions.Default;
        try
        {
            await _unmountGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new UnmountResult
            {
                Outcome = UnmountOutcome.Failed,
                Error = MountErrors.Create(MountErrorKind.Cancelled, "The unmount was cancelled while another one was running."),
            };
        }

        try
        {
            MountState state = State;
            if (state is MountState.Unmounted or MountState.Dismounted)
                return new UnmountResult { Outcome = UnmountOutcome.AlreadyUnmounted };
            if (state == MountState.Unmounting)
            {
                return new UnmountResult
                {
                    Outcome = UnmountOutcome.Failed,
                    Error = MountErrors.Create(MountErrorKind.Timeout, "An earlier unmount is still waiting for the driver."),
                };
            }

            if (options.FlushTimeout is { } flushTimeout)
            {
                using var flushLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                flushLimit.CancelAfter(flushTimeout);
                try
                {
                    VfsResult flushed = await Volume.FlushAsync(flushLimit.Token).ConfigureAwait(false);
                    if (!flushed.IsSuccess)
                        Log.FlushBeforeUnmount(_logger, flushed.Status);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Log.FlushBeforeUnmount(_logger, VfsStatus.Cancelled);
                }
            }

            if (!options.Force)
            {
                (VolumeUsage usage, int openHandles) = await GetUsageAfterPendingClosesAsync(cancellationToken).ConfigureAwait(false);
                if (openHandles > 0 || !usage.IsIdle)
                {
                    return new UnmountResult
                    {
                        Outcome = UnmountOutcome.RefusedInUse,
                        Usage = usage with { OpenHandles = openHandles },
                    };
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            SetState(MountState.Unmounting);
            var warnings = new List<MountError>();
            bool sessionEnding = options.Reason == UnmountReason.SessionEnding;
            bool released = await TearDownAsync(options.Reason, sessionEnding, Options.Timeouts.Unmount, warnings, notifyVolume: true).ConfigureAwait(false);
            if (!released)
            {
                return new UnmountResult
                {
                    Outcome = UnmountOutcome.Failed,
                    Error = MountErrors.Create(MountErrorKind.Timeout, "The driver did not release the volume in time."),
                    Warnings = warnings,
                };
            }

            SetState(MountState.Unmounted);
            _mounter.Forget(this);
            Log.Unmounted(_logger, DriveId, options.Reason);
            return new UnmountResult { Outcome = UnmountOutcome.Unmounted, Warnings = warnings };
        }
        catch (OperationCanceledException)
        {
            return new UnmountResult
            {
                Outcome = UnmountOutcome.Failed,
                Error = MountErrors.Create(MountErrorKind.Cancelled, "The unmount was cancelled before the volume was detached."),
            };
        }
        finally
        {
            _unmountGate.Release();
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SessionMapping>> RefreshSessionMappingsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MountPointInfo point = MountPoint;
        if (State != MountState.Mounted || point.Letter is not { } letter || point.DevicePath is not { } device)
            return ValueTask.FromResult(point.Sessions);

        string name = Win32.DeviceName(letter);
        string? current = Win32.QueryDosDevice(name);
        SessionMapping mapping;
        if (string.Equals(current, device, StringComparison.OrdinalIgnoreCase))
        {
            mapping = new SessionMapping { Kind = SessionKind(point), WindowsSessionId = SessionIdOf(point), Succeeded = true, AlreadyPresent = true };
        }
        else if (current is null)
        {
            int error = Win32.DefineRawDosDevice(name, device);
            mapping = new SessionMapping { Kind = SessionKind(point), WindowsSessionId = SessionIdOf(point), Succeeded = error == 0, Win32Error = error == 0 ? null : error };
        }
        else
        {
            mapping = new SessionMapping { Kind = SessionKind(point), WindowsSessionId = SessionIdOf(point), Succeeded = false, Win32Error = NativeMethods.ERROR_ALREADY_ASSIGNED };
        }

        IReadOnlyList<SessionMapping> sessions = [mapping];
        lock (_stateGate)
            _mountPoint = _mountPoint with { Sessions = sessions };
        return ValueTask.FromResult(sessions);
    }

    /// <inheritdoc/>
    public async ValueTask RefreshShellAsync(string? path, CancellationToken cancellationToken)
    {
        if (State != MountState.Mounted)
            return;

        string root = MountPoint.RootPath;
        if (path is null || VfsPath.IsRoot(path))
        {
            await _shell.RefreshWindowsBelowAsync(root, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!VfsPath.IsWellFormed(path))
            return;
        _shell.RefreshFolder(root + path[1..]);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (State is MountState.Mounted or MountState.Mounting)
                await UnmountAsync(new UnmountOptions { Force = true }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DisposeFailed(_logger, ex);
        }
        finally
        {
            await _watchdogStop.CancelAsync().ConfigureAwait(false);
            if (State is MountState.Unmounted or MountState.Dismounted)
                _adapter.ReleaseResources();
        }
    }

    // ================================================================== loss without request

    private void OnLost(UnmountReason reason, MountError error)
    {
        if (Interlocked.Exchange(ref _lost, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            await _unmountGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (State != MountState.Mounted)
                    return;

                Log.MountLost(_logger, DriveId, reason);
                var warnings = new List<MountError>();
                await TearDownAsync(reason, reason == UnmountReason.SessionEnding, Options.Timeouts.Unmount, warnings, notifyVolume: true).ConfigureAwait(false);
                SetState(MountState.Dismounted);
                _mounter.Forget(this);
                Raise(Dismounted, new DismountedEventArgs(reason, error), nameof(Dismounted));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.DisposeFailed(_logger, ex);
            }
            finally
            {
                _unmountGate.Release();
            }
        });
    }

    private async Task WatchAsync(CancellationToken stop)
    {
        try
        {
            using var timer = new PeriodicTimer(_checkInterval, _time);
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                if (State != MountState.Mounted)
                    continue;
                if (!IsMountPointPresent())
                {
                    OnLost(UnmountReason.MountPointRemoved, MountErrors.Create(MountErrorKind.Unknown, "The mount point was removed by something else."));
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The mount ended.
        }
    }

    /// <summary>Checks that the letter or folder still leads to the volume.</summary>
    /// <returns><see langword="true"/> when the mount point is intact.</returns>
    internal bool IsMountPointPresent()
    {
        MountPointInfo point = MountPoint;
        if (point.Letter is { } letter)
        {
            string? target = Win32.QueryDosDevice(Win32.DeviceName(letter));
            return target is not null && (point.DevicePath is null || string.Equals(target, point.DevicePath, StringComparison.OrdinalIgnoreCase));
        }

        if (point.FolderPath is { } folder)
        {
            try
            {
                var info = new DirectoryInfo(folder);
                return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return true;
    }

    // ================================================================== tear-down

    /// <summary>
    /// The common end of a mount: stops the watchers, closes windows, stops the dispatcher and detaches the
    /// volume, removes registrations, restores the folder and tells the volume. Never throws.
    /// </summary>
    /// <returns>False when the driver did not release the volume within <paramref name="unmountLimit"/>; the rest then completes in the background.</returns>
    private async Task<bool> TearDownAsync(UnmountReason reason, bool sessionEnding, TimeSpan unmountLimit, List<MountError> warnings, bool notifyVolume)
    {
        await _watchdogStop.CancelAsync().ConfigureAwait(false);
        _labelWatcher?.Dispose();
        _labelWatcher = null;

        try
        {
            _subscription?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DisposeFailed(_logger, ex);
        }

        _subscription = null;
        if (_notifier is not null)
        {
            await _notifier.DisposeAsync().ConfigureAwait(false);
            _notifier = null;
        }

        MountPointInfo point = MountPoint;
        if (!sessionEnding && _announced && Options.Shell.CloseExplorerWindowsOnUnmount)
        {
            try
            {
                int closed = await _shell.CloseWindowsBelowAsync(point.RootPath, CancellationToken.None).ConfigureAwait(false);
                if (closed > 0)
                    Log.WindowsClosed(_logger, closed);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.DisposeFailed(_logger, ex);
            }
        }

        await _adapter.QuiesceAsync(unmountLimit < QuiesceLimit ? unmountLimit : QuiesceLimit).ConfigureAwait(false);

        Task detach = RunDetached(() => _host.Unmount());
        bool released;
        try
        {
            await detach.WaitAsync(unmountLimit).ConfigureAwait(false);
            released = true;
        }
        catch (TimeoutException)
        {
            released = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DisposeFailed(_logger, ex);
            released = true;
        }

        if (!released)
        {
            Log.UnmountTimedOut(_logger, DriveId);
            _ = detach.ContinueWith(
                async _ =>
                {
                    await FinishTearDownAsync(reason, sessionEnding, point, [], notifyVolume).ConfigureAwait(false);
                    SetState(MountState.Unmounted);
                    _mounter.Forget(this);
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
            return false;
        }

        await FinishTearDownAsync(reason, sessionEnding, point, warnings, notifyVolume).ConfigureAwait(false);
        return true;
    }

    private async Task FinishTearDownAsync(UnmountReason reason, bool sessionEnding, MountPointInfo point, List<MountError> warnings, bool notifyVolume)
    {
        await _adapter.DisposeRemainingDescriptorsAsync().ConfigureAwait(false);

        if (!sessionEnding && _announced && Options.Shell.AnnounceUnmount)
        {
            try
            {
                await _shell.AnnounceRemovalAsync(point.RootPath, point.Letter, point.UncPrefix is not null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.DisposeFailed(_logger, ex);
            }
        }

        if (!_registrations.IsEmpty && Options.Shell.RemoveRegistrationsOnUnmount)
        {
            foreach (string failure in ShellRegistrations.Remove(_registrations, _logger))
                warnings.Add(MountErrors.Create(MountErrorKind.ShellPresentationFailed, failure));
            _registrations = new ShellRegistrationRecord { DriveId = DriveId };
        }

        if (point.FolderPath is { } folder && _recreateFolderAttributes is { } attributes)
        {
            if (FolderMountPoint.Restore(folder, attributes) is { } problem)
                warnings.Add(MountErrors.Create(MountErrorKind.Unknown, "The mount folder could not be created again: " + problem));
        }

        _journal.Remove(entry => entry.DriveId == DriveId && entry.ProcessId == _processId);

        if (notifyVolume)
        {
            try
            {
                await Volume.OnUnmountedAsync(reason).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.VolumeUnmountCallbackFailed(_logger, ex);
            }
        }
    }

    private static Task RunDetached(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Drivio unmount",
        };
        thread.Start();
        return completion.Task;
    }

    // ================================================================== events

    private void SetState(MountState next)
    {
        MountState previous;
        lock (_stateGate)
        {
            previous = _state;
            if (previous == next)
                return;
            _state = next;
        }

        Raise(StateChanged, new MountStateChangedEventArgs(previous, next), nameof(StateChanged));
    }

    private void OnDisplayLabelChanged(string label) =>
        Raise(DisplayLabelChanged, new DisplayLabelChangedEventArgs(label), nameof(DisplayLabelChanged));

    private void Raise<TArgs>(EventHandler<TArgs>? handlers, TArgs args, string name)
        where TArgs : EventArgs
    {
        if (handlers is null)
            return;

        foreach (EventHandler<TArgs> handler in handlers.GetInvocationList().Cast<EventHandler<TArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.EventHandlerFailed(_logger, name, ex);
            }
        }
    }

    private static LogonSessionKind SessionKind(MountPointInfo point) =>
        point.Sessions.Count > 0 ? point.Sessions[0].Kind : LogonSessionKind.Current;

    private static int? SessionIdOf(MountPointInfo point) =>
        point.Sessions.Count > 0 ? point.Sessions[0].WindowsSessionId : null;
}
