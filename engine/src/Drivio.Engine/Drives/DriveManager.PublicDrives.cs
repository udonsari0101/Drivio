using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Engine.ServiceBridge;

namespace Drivio.Engine.Runtime;

/// <summary>
/// Public drives and the machine-wide service (CR-131, DRV-015, DRV-020): while a service answers, the engine
/// registers every public drive with it, lets it connect, disconnect and remove them, and mirrors the
/// service's state of each such drive into the drive's row. While no service answers, public drives are
/// handled by the engine itself, which reports honestly what its own mounter can do.
/// </summary>
internal sealed partial class DriveManager
{
    private IPublicDriveHost? _publicHost;
    private Task _publicHostInitialProbe = Task.CompletedTask;

    /// <summary>Joins the machine-wide service's host of public drives; called once by the composition.</summary>
    /// <param name="host">The host.</param>
    /// <param name="startProbe">Starts the host and returns its bounded first availability check, when needed.</param>
    public void AttachPublicDriveHost(IPublicDriveHost host, Func<Task>? startProbe = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (Interlocked.CompareExchange(ref _publicHost, host, null) is not null)
        {
            throw new InvalidOperationException("A host of public drives is attached already.");
        }

        _engine.PublicDrives = host;
        host.DriveChanged += OnPublicDriveChanged;
        Volatile.Write(ref _publicHostInitialProbe, startProbe?.Invoke() ?? Task.CompletedTask);
    }

    /// <summary>Leaves the host of public drives (the engine is being disposed).</summary>
    public void DetachPublicDriveHost()
    {
        if (Interlocked.Exchange(ref _publicHost, null) is { } host)
        {
            host.DriveChanged -= OnPublicDriveChanged;
            _engine.PublicDrives = null;
            Volatile.Write(ref _publicHostInitialProbe, Task.CompletedTask);
        }
    }

    /// <summary>The host that runs a drive right now: the service for a public drive while it answers and the engine does not hold the drive itself; otherwise <see langword="null"/>.</summary>
    private IPublicDriveHost? HostOf(DriveRuntime runtime)
    {
        IPublicDriveHost? host = Volatile.Read(ref _publicHost);
        return host is { IsAvailable: true } && ServiceRouting.IsHostedByService(runtime.Definition) && runtime.Connection is null
            ? host
            : null;
    }

    /// <summary>Whether the machine service, rather than this engine, owns the live volume of a drive.</summary>
    internal bool IsServiceHosted(Guid driveId) => Find(driveId) is { } runtime && HostOf(runtime) is not null;

    /// <summary>The ids of this user's drives currently run by the machine service.</summary>
    internal IReadOnlyList<Guid> ServiceHostedIds() =>
        [.. GetOrderedRuntimes().Where(runtime => HostOf(runtime) is not null).Select(runtime => runtime.Id)];

    /// <summary>Finds a service-hosted drive by a Windows path, using the longest mounted root.</summary>
    internal Guid? ServiceHostedIdForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!WindowsMountPath.TryCanonical(path, out string candidate))
        {
            return null;
        }

        Guid? best = null;
        int bestLength = 0;
        foreach (DriveRuntime runtime in GetOrderedRuntimes())
        {
            if (HostOf(runtime) is null || runtime.Status.Mount is not { } mount)
            {
                continue;
            }

            foreach (string? root in new[] { mount.RootPath, mount.UncPath, mount.FolderPath })
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                if (root.Length > bestLength && WindowsMountPath.IsAtOrBelow(candidate, root))
                {
                    best = runtime.Id;
                    bestLength = root.Length;
                }
            }
        }

        return best;
    }

    /// <summary>Registers a stored public drive with the service, or removes the registration of a drive that is no longer public.</summary>
    /// <param name="definition">The effective definition used to choose the service route.</param>
    /// <param name="userDefinition">The owner's unforced choices, stored by the service for later policy removal.</param>
    /// <param name="secrets">The secrets that came with the change; the stored ones are sent when none came.</param>
    /// <param name="wasPublic">True when the drive was public before the change.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private async Task SyncPublicRegistrationAsync(DriveDefinition definition, DriveDefinition userDefinition,
        DriveSecrets? secrets, bool wasPublic, CancellationToken cancellationToken)
    {
        IPublicDriveHost? host = Volatile.Read(ref _publicHost);
        if (host is not { IsAvailable: true })
        {
            return;
        }

        try
        {
            DriveOperationResult answer;
            if (ServiceRouting.IsHostedByService(definition))
            {
                answer = await host.PutAsync(userDefinition, StoredSecretsOf(definition.Id, secrets), cancellationToken).ConfigureAwait(false);
            }
            else if (wasPublic)
            {
                answer = await host.RemoveAsync(definition.Id, discardPendingUploads: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                return;
            }

            if (answer.Error is { } error)
            {
                _logger.LogWarning("The background service did not take the registration of drive {DriveId}: {Kind}.", definition.Id, error.Kind);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Drive {DriveId} could not be registered with the background service.", definition.Id);
        }
    }

    /// <summary>The secrets to hand to the service with a registration: the given ones, or the stored ones.</summary>
    private DriveSecrets? StoredSecretsOf(Guid driveId, DriveSecrets? given)
    {
        if (given is { IsEmpty: false })
        {
            return given;
        }

        try
        {
            IReadOnlyDictionary<string, string> stored = _engine.Secrets.GetAll(SecretScope.ForDrive(driveId));
            Dictionary<string, string?> values = stored
                .Where(entry => !SecretHeldLockStore.IsEngineKey(entry.Key))
                .ToDictionary(entry => entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal);
            return values.Count == 0 ? null : new DriveSecrets { Values = values };
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning("The secrets of drive {DriveId} could not be read for the background service ({Kind}).", driveId, exception.Kind);
            return null;
        }
    }

    /// <summary>Connects a public drive through the service and mirrors its answer into the row.</summary>
    private async Task<DriveOperationResult> ConnectThroughServiceAsync(DriveRuntime runtime, IPublicDriveHost host, DriveConnectOptions options, CancellationToken cancellationToken)
    {
        if (runtime.IsBusy)
        {
            return Busy(runtime);
        }

        _logger.LogInformation("Drive {DriveId} is public; the background service connects it.", runtime.Id);
        DriveOperationResult answer = await host.ConnectAsync(runtime.Id, options, cancellationToken).ConfigureAwait(false);
        if (options.Origin == DriveCommandOrigin.Automatic && answer.Error?.Kind == EngineErrorKind.DriveNotFound)
        {
            // A drive saved while the service was unavailable may not have a service registration yet.
            DriveOperationResult registration = await host.PutAsync(
                UserDefinitionOf(runtime), StoredSecretsOf(runtime.Id, null), cancellationToken).ConfigureAwait(false);
            answer = registration.Succeeded
                ? await host.ConnectAsync(runtime.Id, options, cancellationToken).ConfigureAwait(false)
                : registration;
        }

        DriveOperationResult mirrored = Mirror(runtime, answer);
        if (mirrored.Succeeded && mirrored.Drive?.Status is { State: DriveState.Connected, Mount: { } mount }
            && ShouldOpenHostedFileManager(options))
        {
            // The service cannot open a window on the owner's interactive desktop. Open it from this user engine.
            _ = Task.Run(async () =>
            {
                try
                {
                    await _engine.FileManager.OpenAsync(mount.RootPath, select: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogWarning(exception, "The file manager could not be opened for service drive {DriveId}.", runtime.Id);
                }
            });
        }

        return mirrored;
    }

    private bool ShouldOpenHostedFileManager(DriveConnectOptions options)
    {
        if (options.OpenFileManager is { } explicitChoice)
        {
            return explicitChoice;
        }

        var general = _engine.CurrentSettings.General;
        return options.Origin == DriveCommandOrigin.Automatic
            ? general.OpenFileManagerOnConnect && general.OpenFileManagerOnAutomaticConnect
            : general.OpenFileManagerOnConnect;
    }

    /// <summary>Disconnects a public drive through the service and mirrors its answer into the row.</summary>
    private async Task<DriveOperationResult> DisconnectThroughServiceAsync(DriveRuntime runtime, IPublicDriveHost host, DriveDisconnectOptions options, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Drive {DriveId} is public; the background service disconnects it.", runtime.Id);
        DriveOperationResult answer = await host.DisconnectAsync(runtime.Id, options, cancellationToken).ConfigureAwait(false);
        return Mirror(runtime, answer);
    }

    private DriveOperationResult Mirror(DriveRuntime runtime, DriveOperationResult answer)
    {
        if (answer.Drive is { } drive && drive.Definition.Id == runtime.Id)
        {
            runtime.ApplyHostedStatus(drive.Status);
        }

        return answer with { DriveId = runtime.Id, Drive = runtime.Snapshot() };
    }

    private void OnPublicDriveChanged(object? sender, DriveChange change)
    {
        if (change.Drive is not { } drive || Find(drive.Definition.Id) is not { } runtime
            || !ServiceRouting.IsHostedByService(runtime.Definition) || runtime.Connection is not null)
        {
            return;
        }

        if (change.Kind == DriveChangeKind.Removed)
        {
            runtime.ApplyHostedStatus(DriveStatus.Disconnected(runtime.Id, _engine.Time.GetUtcNow()));
            return;
        }

        runtime.ApplyHostedStatus(drive.Status);
    }
}
