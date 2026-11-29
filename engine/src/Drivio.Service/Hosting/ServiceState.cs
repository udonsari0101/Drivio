using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Ipc.Messages;
using Drivio.Service.Drives;

namespace Drivio.Service.Hosting;

/// <summary>
/// How far the service is, what stands in its way, what it can mount, and whether the connections at boot
/// have finished; turned into <see cref="ServiceStatus"/> snapshots on request. Thread-safe.
/// </summary>
public sealed class ServiceState
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly List<EngineError> _problems = [];
    private EngineReadyState _state = EngineReadyState.Starting;
    private MounterCapabilities? _capabilities;
    private bool _bootConnectCompleted;

    /// <summary>Creates the state of a service that is starting.</summary>
    /// <param name="info">What stays the same for this run.</param>
    /// <param name="time">The clock.</param>
    public ServiceState(ServiceInfo info, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(time);
        Info = info;
        _time = time;
    }

    /// <summary>Raised after every change; on the thread that made it.</summary>
    public event EventHandler? Changed;

    /// <summary>What stays the same for this run.</summary>
    public ServiceInfo Info { get; }

    /// <summary>How far the service is.</summary>
    public EngineReadyState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>True once the service stops: only status requests and the hello are served.</summary>
    public bool IsShuttingDown => State is EngineReadyState.ShuttingDown or EngineReadyState.Stopped;

    /// <summary>Sets the state.</summary>
    /// <param name="state">The new state.</param>
    public void SetState(EngineReadyState state) => Update(() => _state = state);

    /// <summary>Records what the service can mount.</summary>
    /// <param name="capabilities">The mounter's statement.</param>
    public void SetCapabilities(MounterCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        Update(() => _capabilities = capabilities);
    }

    /// <summary>Records a problem that stands in the way of mounting.</summary>
    /// <param name="problem">The problem.</param>
    public void AddProblem(EngineError problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        Update(() => _problems.Add(problem));
    }

    /// <summary>Records that the connections at boot have finished.</summary>
    public void MarkBootConnectCompleted() => Update(() => _bootConnectCompleted = true);

    /// <summary>Takes a snapshot, with the drive counts of the workspaces.</summary>
    /// <param name="registry">The workspaces; <see langword="null"/> before they exist.</param>
    /// <param name="cancellationToken">Cancels the count.</param>
    /// <returns>The status.</returns>
    public async Task<ServiceStatus> SnapshotAsync(WorkspaceRegistry? registry, CancellationToken cancellationToken)
    {
        int drives = 0;
        int connected = 0;
        if (registry is not null)
        {
            foreach (HostedDrive drive in await registry.ListDrivesAsync(cancellationToken).ConfigureAwait(false))
            {
                drives++;
                if (drive.Snapshot.Status.State == DriveState.Connected)
                {
                    connected++;
                }
            }
        }

        lock (_gate)
        {
            return new ServiceStatus
            {
                State = _state,
                Capabilities = _capabilities,
                Problems = [.. _problems],
                DriveCount = drives,
                ConnectedDriveCount = connected,
                BootConnectCompleted = _bootConnectCompleted,
                AsOfUtc = _time.GetUtcNow(),
            };
        }
    }

    private void Update(Action change)
    {
        lock (_gate)
        {
            change();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
