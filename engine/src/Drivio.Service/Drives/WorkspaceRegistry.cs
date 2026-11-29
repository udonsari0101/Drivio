using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Service.Storage;

namespace Drivio.Service.Drives;

/// <summary>A drive of the service's list together with the workspace that holds it.</summary>
/// <param name="Workspace">The owner's workspace.</param>
/// <param name="Snapshot">The drive as the owner's engine knows it (definition as presented to the engine).</param>
public sealed record HostedDrive(OwnerWorkspace Workspace, DriveSnapshot Snapshot)
{
    /// <summary>The drive's owner.</summary>
    public string OwnerSid => Workspace.OwnerSid;

    /// <summary>The drive's definition as stored, with the owner's own options.</summary>
    public DriveDefinition StoredDefinition => Workspace.Drives.ToStored(Snapshot.Definition);
}

/// <summary>Data of the registry's events: the workspace and what it raised.</summary>
/// <typeparam name="T">The payload.</typeparam>
/// <param name="Workspace">The workspace whose engine raised it.</param>
/// <param name="Value">The payload.</param>
public sealed record WorkspaceEvent<T>(OwnerWorkspace Workspace, T Value);

/// <summary>
/// Every owner's workspace of the service: loads them at start, creates one when a new owner appears,
/// finds the workspace of a drive, and passes the engines' events on with the workspace they came from.
/// </summary>
/// <remarks>Thread-safe. Events are raised on the engines' threads.</remarks>
public sealed class WorkspaceRegistry : IAsyncDisposable
{
    private readonly ServiceDataLayout _layout;
    private readonly ISecretProtector _protector;
    private readonly IWorkspaceEngineFactory _factory;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Lazy<Task<OwnerWorkspace>>> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, OwnerWorkspace> _driveIndex = new();
    private int _disposed;

    /// <summary>Creates the registry.</summary>
    /// <param name="layout">The service's data layout.</param>
    /// <param name="protector">The protection of secret files.</param>
    /// <param name="factory">The engine factory.</param>
    /// <param name="loggers">The logger factory.</param>
    /// <param name="time">The clock.</param>
    public WorkspaceRegistry(ServiceDataLayout layout, ISecretProtector protector, IWorkspaceEngineFactory factory, ILoggerFactory loggers, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(loggers);
        ArgumentNullException.ThrowIfNull(time);
        _layout = layout;
        _protector = protector;
        _factory = factory;
        _loggers = loggers;
        _logger = loggers.CreateLogger<WorkspaceRegistry>();
        _time = time;
    }

    /// <summary>Raised for every change of a hosted drive.</summary>
    public event EventHandler<WorkspaceEvent<DriveChange>>? DriveChanged;

    /// <summary>Raised for every notice of a workspace's engine.</summary>
    public event EventHandler<WorkspaceEvent<EngineNotice>>? NoticeRaised;

    /// <summary>Raised for every change of an interaction of a workspace's engine.</summary>
    public event EventHandler<WorkspaceEvent<InteractionStatus>>? InteractionChanged;

    /// <summary>Raised when the saving state of a workspace's engine changed.</summary>
    public event EventHandler<WorkspaceEvent<SaveStatus>>? SaveStatusChanged;

    /// <summary>Raised when a workspace was opened (at start or for a new owner).</summary>
    public event EventHandler<OwnerWorkspace>? WorkspaceOpened;

    /// <summary>The workspaces that are open.</summary>
    public IReadOnlyList<OwnerWorkspace> Workspaces =>
        [.. _workspaces.Values.Where(entry => entry.IsValueCreated && entry.Value.IsCompletedSuccessfully).Select(entry => entry.Value.Result)];

    /// <summary>Opens the workspace of every owner that has one and waits until their engines have started.</summary>
    /// <param name="startTimeout">The longest wait for one engine's start checks.</param>
    /// <param name="cancellationToken">Cancels the loading.</param>
    /// <returns>A task that completes when every workspace was opened or failed (failures are logged).</returns>
    public async Task LoadAsync(TimeSpan startTimeout, CancellationToken cancellationToken)
    {
        foreach (string owner in _layout.ListOwners())
        {
            try
            {
                OwnerWorkspace workspace = await GetOrOpenAsync(owner, null, cancellationToken).ConfigureAwait(false);
                await workspace.Engine.Lifetime.WaitUntilStartedAsync(startTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                _logger.LogError(exception, "The public drives of one owner could not be loaded.");
            }
        }
    }

    /// <summary>Returns the workspace of an owner, opening it when needed.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <param name="accountName">The owner's account name, when known.</param>
    /// <param name="cancellationToken">Cancels the opening.</param>
    /// <returns>The workspace.</returns>
    public async Task<OwnerWorkspace> GetOrOpenAsync(string ownerSid, string? accountName, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!ServiceDataLayout.TryNormalizeSid(ownerSid, out string? sid))
        {
            throw new ArgumentException("Not a security identifier.", nameof(ownerSid));
        }

        Lazy<Task<OwnerWorkspace>> entry = _workspaces.GetOrAdd(sid, key => new Lazy<Task<OwnerWorkspace>>(() => OpenAsync(key, accountName)));
        try
        {
            return await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && entry.Value.IsFaulted)
        {
            // A failed opening is not remembered: the next request tries again.
            _workspaces.TryRemove(new KeyValuePair<string, Lazy<Task<OwnerWorkspace>>>(sid, entry));
            throw;
        }
    }

    /// <summary>Returns the workspace of an owner when it is open.</summary>
    /// <param name="ownerSid">The owner.</param>
    /// <returns>The workspace, or <see langword="null"/>.</returns>
    public OwnerWorkspace? Find(string ownerSid) =>
        _workspaces.TryGetValue(ownerSid, out Lazy<Task<OwnerWorkspace>>? entry) && entry.IsValueCreated && entry.Value.IsCompletedSuccessfully
            ? entry.Value.Result
            : null;

    /// <summary>Finds a drive of the service's list.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>The drive with its workspace, or <see langword="null"/> when no owner has it.</returns>
    public async Task<HostedDrive?> FindDriveAsync(Guid driveId, CancellationToken cancellationToken)
    {
        if (_driveIndex.TryGetValue(driveId, out OwnerWorkspace? indexed)
            && await indexed.Engine.Drives.GetDriveAsync(driveId, cancellationToken).ConfigureAwait(false) is { } found)
        {
            return new HostedDrive(indexed, found);
        }

        foreach (OwnerWorkspace workspace in Workspaces)
        {
            if (await workspace.Engine.Drives.GetDriveAsync(driveId, cancellationToken).ConfigureAwait(false) is { } snapshot)
            {
                _driveIndex[driveId] = workspace;
                return new HostedDrive(workspace, snapshot);
            }
        }

        _driveIndex.TryRemove(driveId, out _);
        return null;
    }

    /// <summary>Lists every drive of the service's list, by owner.</summary>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The drives.</returns>
    public async Task<IReadOnlyList<HostedDrive>> ListDrivesAsync(CancellationToken cancellationToken)
    {
        var drives = new List<HostedDrive>();
        foreach (OwnerWorkspace workspace in Workspaces.OrderBy(workspace => workspace.OwnerSid, StringComparer.Ordinal))
        {
            foreach (DriveSnapshot snapshot in await workspace.Engine.Drives.GetDrivesAsync(cancellationToken).ConfigureAwait(false))
            {
                _driveIndex[snapshot.Definition.Id] = workspace;
                drives.Add(new HostedDrive(workspace, snapshot));
            }
        }

        return drives;
    }

    /// <summary>
    /// Stops every engine: pending uploads are saved within the allowance (several owners at once), drives
    /// are unmounted.
    /// </summary>
    /// <param name="reason">Why the service stops.</param>
    /// <param name="flushAllowance">The longest wait for pending uploads.</param>
    /// <param name="cancellationToken">Cancels the waits for uploads.</param>
    /// <returns>A task that completes when every engine has stopped.</returns>
    public async Task StopAllAsync(ShutdownReason reason, TimeSpan flushAllowance, CancellationToken cancellationToken)
    {
        IEnumerable<Task> stops = Workspaces.Select(async workspace =>
        {
            try
            {
                ShutdownResult result = await workspace.StopAsync(reason, flushAllowance, cancellationToken).ConfigureAwait(false);
                if (result.PendingUploadsLeft > 0)
                {
                    _logger.LogWarning("{Count} changes of one owner's public drives stay in the upload journal for the next connection.", result.PendingUploadsLeft);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The public drives of one owner did not stop cleanly.");
            }
        });
        await Task.WhenAll(stops).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (OwnerWorkspace workspace in Workspaces)
        {
            try
            {
                await workspace.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "A workspace could not be released cleanly.");
            }
        }

        _workspaces.Clear();
        _driveIndex.Clear();
    }

    private async Task<OwnerWorkspace> OpenAsync(string ownerSid, string? accountName)
    {
        OwnerWorkspace workspace = await OwnerWorkspace.OpenAsync(
            _layout, ownerSid, accountName, _protector, _factory, _loggers, _time, CancellationToken.None).ConfigureAwait(false);
        workspace.Engine.Drives.DriveChanged += (_, args) => OnDriveChanged(workspace, args.Data);
        workspace.Engine.Notifications.NoticeRaised += (_, args) => NoticeRaised?.Invoke(this, new WorkspaceEvent<EngineNotice>(workspace, args.Data));
        workspace.Engine.Interactions.InteractionChanged += (_, args) => InteractionChanged?.Invoke(this, new WorkspaceEvent<InteractionStatus>(workspace, args.Data));
        workspace.Engine.Activity.SaveStatusChanged += (_, args) => SaveStatusChanged?.Invoke(this, new WorkspaceEvent<SaveStatus>(workspace, args.Data));
        _logger.LogInformation("The public drives of one owner were opened.");
        WorkspaceOpened?.Invoke(this, workspace);
        return workspace;
    }

    private void OnDriveChanged(OwnerWorkspace workspace, DriveChange change)
    {
        if (change.Kind == DriveChangeKind.Removed)
        {
            _driveIndex.TryRemove(change.DriveId, out _);
        }
        else if (change.DriveId != Guid.Empty)
        {
            _driveIndex[change.DriveId] = workspace;
        }

        DriveChanged?.Invoke(this, new WorkspaceEvent<DriveChange>(workspace, change));
    }
}
