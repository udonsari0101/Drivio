using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Engine;
using Drivio.Ipc;
using Drivio.Shell.Dispatch;
using Drivio.Shell.Pipes;

namespace Drivio.Shell;

/// <summary>
/// Serves the shell channel of an engine's drives: one pipe per mounted drive whose Explorer integration is
/// on (<see cref="ShellMethods"/> on top of the engine surface), and the content of the drives' marker files
/// (<see cref="Markers"/>), published while a drive's pipe listens.
/// </summary>
/// <remarks>
/// <para><b>Which drives.</b> A drive is served while it is mounted - also while it is reconnecting or waits
/// for a sign-in - and the integration is on for it: the application-wide switch
/// (<see cref="QuickOperationSettings.Enabled"/>) and the drive's own option
/// (<see cref="DriveAdvancedOptions.QuickOperations"/>). Switching either off withdraws the marker at once and
/// closes the pipe; a running operation gets <see cref="ShellChannelOptions.StopGrace"/> to finish.</para>
/// <para><b>Capabilities.</b> What a drive offers is asked from the engine
/// (<see cref="IDriveItemService.GetStateAsync"/> on the drive's root) whenever the drive or the settings
/// change, and on every <see cref="ShellMethods.GetCapabilities"/> request. While the engine cannot say - the
/// drive is reconnecting, the application is locked - the last known answer stays published; a drive the
/// engine never described gets a conservative answer built from its status. The published record always
/// announces a custom menu, because the engine composes drive commands (refresh, disconnect, connect again)
/// for every drive.</para>
/// <para><b>Order.</b> Changes are applied one at a time on a background loop in the order the engine raised
/// them; the engine's events never wait for a pipe to start or stop.</para>
/// </remarks>
public sealed class ShellChannelHost : IAsyncDisposable
{
    private readonly IDrivioEngine _engine;
    private readonly ShellChannelOptions _options;
    private readonly ILogger _logger;
    private readonly Channel<WorkItem> _work = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<Guid, ServedDrive> _served = [];
    private readonly ConcurrentDictionary<Guid, string> _pipeNames = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly EventHandler<EngineEventArgs<DriveChange>> _onDriveChanged;
    private readonly EventHandler<AppSettingsChangedEventArgs> _onSettingsChanged;
    private Task _loop = Task.CompletedTask;
    private int _disposed;

    private ShellChannelHost(IDrivioEngine engine, ShellChannelOptions options)
    {
        _engine = engine;
        _options = options;
        _logger = options.LoggerFactory.CreateLogger<ShellChannelHost>();
        Markers = options.Markers ?? new ShellMarkerSource();
        _onDriveChanged = OnDriveChanged;
        _onSettingsChanged = OnSettingsChanged;
    }

    /// <summary>The content of the drives' marker files; hand it to the volumes (<see cref="ShellVolumeFactory"/>).</summary>
    public ShellMarkerSource Markers { get; }

    /// <summary>The drives whose pipe listens now.</summary>
    public IReadOnlyCollection<Guid> ServedDrives => [.. _pipeNames.Keys];

    /// <summary>Starts serving the drives of an engine: subscribes to its changes and schedules the first look at its drives.</summary>
    /// <param name="engine">The engine; must not be <see langword="null"/>. The host does not own it.</param>
    /// <param name="options">How to serve; must not be <see langword="null"/>.</param>
    /// <returns>The running host. Dispose it before the engine.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An entry of <see cref="ShellChannelOptions.AdditionalPipeUsers"/> is not a security identifier.</exception>
    public static ShellChannelHost Start(IDrivioEngine engine, ShellChannelOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.LoggerFactory);
        ArgumentNullException.ThrowIfNull(options.AdditionalPipeUsers);

        // The further users are checked now, not when the first drive's pipe is created.
        _ = ShellPipeServer.CreateSecurity(options);
        var host = new ShellChannelHost(engine, options);
        engine.Drives.DriveChanged += host._onDriveChanged;
        engine.Settings.Changed += host._onSettingsChanged;
        host._work.Writer.TryWrite(WorkItem.Rescan);
        host._loop = Task.Run(host.RunLoopAsync);
        ShellLog.HostStarted(host._logger);
        return host;
    }

    /// <summary>The name of the pipe a drive is served on now.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>The pipe name without the pipe prefix, or <see langword="null"/> when the drive is not served.</returns>
    public string? GetPipeName(Guid driveId) => _pipeNames.TryGetValue(driveId, out string? name) ? name : null;

    /// <summary>Asks the host to look at every drive again (for example after the engine finished starting).</summary>
    public void Refresh() => _work.Writer.TryWrite(WorkItem.Rescan);

    /// <summary>Waits until every change raised before the call has been applied.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the changes are applied, or at once when the host is stopped.</returns>
    public async Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_work.Writer.TryWrite(WorkItem.ForBarrier(barrier)))
        {
            return;
        }

        await barrier.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Withdraws every marker, stops listening and closes every pipe (running requests get the grace period of the options).</summary>
    /// <returns>A task that completes when nothing of the host is left.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _engine.Drives.DriveChanged -= _onDriveChanged;
        _engine.Settings.Changed -= _onSettingsChanged;
        _work.Writer.TryComplete();
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        while (_work.Reader.TryRead(out WorkItem? leftover))
        {
            leftover.Barrier?.TrySetResult();
        }

        foreach (ServedDrive drive in _served.Values.ToArray())
        {
            await StopAsync(drive).ConfigureAwait(false);
        }

        _stopping.Dispose();
        ShellLog.HostStopped(_logger);
    }

    private void OnDriveChanged(object? sender, EngineEventArgs<DriveChange> e)
    {
        DriveChange change = e.Data;
        _work.Writer.TryWrite(change.Kind is DriveChangeKind.Reset or DriveChangeKind.Reordered || change.DriveId == Guid.Empty
            ? WorkItem.Rescan
            : WorkItem.ForDrive(change.DriveId));
    }

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        if ((e.ChangedSections & SettingsSections.QuickOperations) != 0)
        {
            _work.Writer.TryWrite(WorkItem.Rescan);
        }
    }

    private async Task RunLoopAsync()
    {
        CancellationToken stopping = _stopping.Token;
        try
        {
            await foreach (WorkItem item in _work.Reader.ReadAllAsync(stopping).ConfigureAwait(false))
            {
                if (item.Barrier is { } barrier)
                {
                    barrier.TrySetResult();
                    continue;
                }

                try
                {
                    if (item.DriveId is { } driveId)
                    {
                        await ReconcileAsync(driveId, await TryGetDriveAsync(driveId, stopping).ConfigureAwait(false), stopping).ConfigureAwait(false);
                    }
                    else
                    {
                        await RescanAsync(stopping).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ShellLog.ReconcileFailed(_logger, item.DriveId ?? Guid.Empty, exception);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async Task<DriveSnapshot?> TryGetDriveAsync(Guid driveId, CancellationToken cancellationToken)
    {
        try
        {
            return await _engine.Drives.GetDriveAsync(driveId, cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            ShellLog.DriveScanFailed(_logger, exception);
            return _served.TryGetValue(driveId, out ServedDrive? served) ? served.Snapshot : null;
        }
    }

    private async Task RescanAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<DriveSnapshot> drives;
        try
        {
            drives = await _engine.Drives.GetDrivesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (EngineException exception)
        {
            ShellLog.DriveScanFailed(_logger, exception);
            return;
        }

        var seen = new HashSet<Guid>();
        foreach (DriveSnapshot drive in drives)
        {
            seen.Add(drive.Definition.Id);
            await ReconcileAsync(drive.Definition.Id, drive, cancellationToken).ConfigureAwait(false);
        }

        foreach (Guid gone in _served.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            await ReconcileAsync(gone, null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Tells whether a drive's pipe should listen: mounted, and the integration on for the user and for the drive.</summary>
    /// <param name="drive">The drive; <see langword="null"/> for a drive that no longer exists.</param>
    /// <param name="settings">The application settings in force.</param>
    /// <returns>True when the drive is served.</returns>
    internal static bool ShouldServe(DriveSnapshot? drive, AppSettings settings) =>
        drive is { Status.Mount: not null }
        && settings.QuickOperations.Enabled
        && drive.Definition.Advanced.QuickOperations;

    private async Task ReconcileAsync(Guid driveId, DriveSnapshot? drive, CancellationToken cancellationToken)
    {
        bool serve = ShouldServe(drive, _engine.Settings.Current);
        _served.TryGetValue(driveId, out ServedDrive? served);
        if (!serve)
        {
            if (served is not null)
            {
                await StopAsync(served).ConfigureAwait(false);
            }

            return;
        }

        if (served is not null && !SameRoots(served.Snapshot, drive!))
        {
            // Mounted elsewhere (a reconnect that obtained another letter): start over with the new roots.
            await StopAsync(served).ConfigureAwait(false);
            served = null;
        }

        if (served is null)
        {
            served = TryStart(drive!);
            if (served is null)
            {
                return;
            }
        }

        served.Snapshot = drive!;
        await served.RefreshCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
    }

    private ServedDrive? TryStart(DriveSnapshot drive)
    {
        Guid driveId = drive.Definition.Id;
        string pipeName = _options.PipeNameOf?.Invoke(driveId) ?? IpcProtocol.GetShellPipeName(driveId);
        var served = new ServedDrive(this, drive, pipeName);
        try
        {
            served.Server = ShellPipeServer.Start(served, pipeName, _options, _logger);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShellLog.PipeStartFailed(_logger, driveId, exception);
            return null;
        }

        _served[driveId] = served;
        _pipeNames[driveId] = pipeName;
        ShellLog.PipeStarted(_logger, driveId, pipeName);
        return served;
    }

    private async Task StopAsync(ServedDrive served)
    {
        // The marker goes first, so that no new menu finds the pipe that is about to close.
        served.Withdraw();
        _served.Remove(served.DriveId);
        _pipeNames.TryRemove(served.DriveId, out _);
        if (served.Server is { } server)
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }

        ShellLog.PipeStopped(_logger, served.DriveId);
    }

    private static bool SameRoots(DriveSnapshot before, DriveSnapshot after) =>
        RootsOf(before).SequenceEqual(RootsOf(after), StringComparer.OrdinalIgnoreCase);

    /// <summary>The spellings of a mounted drive's root, each with a trailing backslash.</summary>
    /// <param name="drive">The drive.</param>
    /// <returns>The letter or folder root, the network name and the mount folder; empty when the drive is not mounted.</returns>
    internal static IReadOnlyList<string> RootsOf(DriveSnapshot drive)
    {
        if (drive.Status.Mount is not { } mount)
        {
            return [];
        }

        var roots = new List<string>();
        void Add(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            string withSlash = root.EndsWith('\\') ? root : root + "\\";
            if (!roots.Exists(existing => string.Equals(existing, withSlash, StringComparison.OrdinalIgnoreCase)))
            {
                roots.Add(withSlash);
            }
        }

        Add(mount.RootPath);
        Add(mount.UncPath);
        Add(mount.FolderPath);
        return roots;
    }

    /// <summary>What the host publishes for a drive the engine has not described (yet): built from its status alone.</summary>
    /// <param name="drive">The drive.</param>
    /// <param name="settings">The settings in force.</param>
    /// <returns>Capabilities without quick operations but with the drive commands.</returns>
    internal static DriveItemCapabilities Conservative(DriveSnapshot drive, AppSettings settings) => new()
    {
        DriveId = drive.Definition.Id,
        IsReadOnly = drive.Status.Access != DriveAccessMode.ReadWrite,
        HasCustomMenu = true,
        DefaultAction = settings.QuickOperations.DefaultAction,
        ConflictPolicy = drive.Definition.Advanced.QuickOperationConflict,
        Roots = RootsOf(drive),
    };

    /// <summary>
    /// The engine's answer as published: the roots of the mount added, the drive commands announced, and who
    /// handles a plain drop taken from the settings in force (the contract's source of that value), so that a
    /// change of the setting reaches the marker even before the engine is asked again.
    /// </summary>
    /// <param name="fromEngine">The engine's answer.</param>
    /// <param name="drive">The drive.</param>
    /// <param name="settings">The settings in force.</param>
    /// <returns>The record to publish.</returns>
    internal static DriveItemCapabilities Published(DriveItemCapabilities fromEngine, DriveSnapshot drive, AppSettings settings)
    {
        IReadOnlyList<string> roots = fromEngine.Roots.Count > 0 ? fromEngine.Roots : RootsOf(drive);
        return fromEngine with
        {
            HasCustomMenu = true, Roots = roots, DefaultAction = settings.QuickOperations.DefaultAction,
            ConflictPolicy = drive.Definition.Advanced.QuickOperationConflict,
        };
    }

    /// <summary>One work item of the loop: a drive, a full look at all drives, or a barrier.</summary>
    private sealed record WorkItem(Guid? DriveId, TaskCompletionSource? Barrier)
    {
        public static WorkItem Rescan { get; } = new(null, null);

        public static WorkItem ForDrive(Guid driveId) => new(driveId, null);

        public static WorkItem ForBarrier(TaskCompletionSource barrier) => new(null, barrier);
    }

    /// <summary>A drive whose pipe listens.</summary>
    private sealed class ServedDrive(ShellChannelHost host, DriveSnapshot snapshot, string pipeName) : IShellDrive
    {
        private readonly object _gate = new();
        private DriveItemCapabilities _capabilities = Conservative(snapshot, host._engine.Settings.Current);
        private DriveSnapshot _snapshot = snapshot;
        private bool _withdrawn;

        public Guid DriveId { get; } = snapshot.Definition.Id;

        public IDrivioEngine Engine => host._engine;

        public string PipeName { get; } = pipeName;

        public ShellPipeServer? Server { get; set; }

        public DriveSnapshot Snapshot
        {
            get
            {
                lock (_gate)
                {
                    return _snapshot;
                }
            }

            set
            {
                lock (_gate)
                {
                    _snapshot = value;
                }
            }
        }

        public DriveItemCapabilities Capabilities => Volatile.Read(ref _capabilities);

        public bool IsConnected => Snapshot.Status.State is DriveState.Connected or DriveState.SavingPendingUploads;

        public async ValueTask<DriveItemCapabilities> RefreshCapabilitiesAsync(CancellationToken cancellationToken)
        {
            DriveSnapshot drive = Snapshot;
            DriveItemCapabilities? fromEngine = null;
            string? reason = null;
            if (drive.Status.State is DriveState.Connected or DriveState.SavingPendingUploads && RootsOf(drive) is [var root, ..])
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(host._options.CapabilityTimeout);
                try
                {
                    // The marker's content does not depend on the application lock: the shell channel is not subject to it.
                    IDriveItemService items = (host._engine.Items as IShellChannelItems)?.ShellChannelView ?? host._engine.Items;
                    ItemStateResult state = await items.GetStateAsync(
                        new ItemStateRequest { Paths = [root], Parts = ItemStateParts.Basic }, limit.Token).ConfigureAwait(false);
                    fromEngine = state.Drive;
                    reason = state.Error?.Kind.ToString();
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    reason = "time-out";
                }
                catch (EngineException exception)
                {
                    reason = exception.Error.Kind.ToString();
                }
            }
            else
            {
                reason = drive.Status.State.ToString();
            }

            DriveItemCapabilities next;
            lock (_gate)
            {
                if (fromEngine is not null)
                {
                    _capabilities = Published(fromEngine, drive, host._engine.Settings.Current);
                }
                else
                {
                    ShellLog.CapabilitiesUnavailable(host._logger, DriveId, reason ?? "no answer");
                    _capabilities = _capabilities with
                    {
                        DefaultAction = host._engine.Settings.Current.QuickOperations.DefaultAction,
                        ConflictPolicy = drive.Definition.Advanced.QuickOperationConflict,
                        IsReadOnly = _capabilities.IsReadOnly || drive.Status.Access != DriveAccessMode.ReadWrite,
                        Roots = RootsOf(drive),
                    };
                }

                next = _capabilities;
                if (!_withdrawn)
                {
                    host.Markers.Publish(PipeName, next);
                }
            }

            return next;
        }

        public void Withdraw()
        {
            lock (_gate)
            {
                _withdrawn = true;
                host.Markers.Withdraw(DriveId);
            }
        }
    }
}
