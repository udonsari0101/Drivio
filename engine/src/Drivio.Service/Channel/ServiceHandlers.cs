using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Service.Drives;
using Drivio.Service.Hosting;
using Drivio.Service.Security;

namespace Drivio.Service.Channel;

/// <summary>
/// The handlers of the service channel's own methods (<see cref="ServiceMethods.All"/> without the hello, which
/// the server answers): status, settings hand-over, the drive list and its changes, connect and disconnect on
/// behalf of the caller, letters in the caller's other logon session, network shares, interaction answers.
/// </summary>
/// <remarks>
/// Identity comes from the connection only (<see cref="ServiceRequestContext.Caller"/>). A drive of the list
/// may be changed, connected, disconnected, shared or removed by its owner and by administrators; everybody
/// else is answered <see cref="IpcErrorCode.AccessDenied"/>.
/// </remarks>
public static class ServiceHandlers
{
    /// <summary>Adds the handlers to a table.</summary>
    /// <param name="table">The table.</param>
    /// <param name="runtime">The service.</param>
    public static void Register(ServiceDispatchTable table, ServiceRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(runtime);

        table.Add(ServiceMethods.GetStatus, async (_, _, ct) => await runtime.GetStatusAsync(ct).ConfigureAwait(false));
        table.Add(ServiceMethods.PutSettings, (c, r, ct) => PutSettingsAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.GetDrives, (c, r, ct) => GetDrivesAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.PutDrive, (c, r, ct) => PutDriveAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.RemoveDrive, (c, r, ct) => RemoveDriveAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.ConnectDrive, (c, r, ct) => ConnectDriveAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.DisconnectDrive, (c, r, ct) => DisconnectDriveAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.CanDisconnect, (c, r, ct) => CanDisconnectAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.CancelDrive, async (c, r, ct) =>
        {
            HostedDrive drive = await RequireManagedDriveAsync(runtime, c, r.DriveId, ct).ConfigureAwait(false);
            return await drive.Workspace.Engine.Drives.CancelAsync(r.DriveId, ct).ConfigureAwait(false);
        });
        table.Add(ServiceMethods.MapSession, (c, r, _) => ValueTask.FromResult(runtime.Letters.Map(c.Caller, c.Connection.Id, r)));
        table.Add(ServiceMethods.UnmapSession, (c, r, _) => ValueTask.FromResult(runtime.Letters.Unmap(c.Caller, r.DriveId, r.Letter)));
        table.Add(ServiceMethods.CreateLanShare, (c, r, ct) => CreateLanShareAsync(runtime, c, r, ct));
        table.Add(ServiceMethods.RemoveLanShare, async (c, r, ct) =>
        {
            await RequireManagedDriveAsync(runtime, c, r.DriveId, ct).ConfigureAwait(false);
            return runtime.Shares.Remove(r.DriveId);
        });
        table.Add(ServiceMethods.RespondToInteraction, (c, r, _) =>
        {
            // An answer for an interaction that has ended, or that was not sent to this connection, is ignored.
            runtime.Relays.Get(c.Caller.UserSid).TryRespond(c.Connection, r);
            return ValueTask.FromResult(EngineResult.Success);
        });
    }

    /// <summary>Finds a drive of the list and checks that the caller may manage it.</summary>
    /// <param name="runtime">The service.</param>
    /// <param name="context">The request.</param>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>The drive.</returns>
    /// <exception cref="ServiceRequestException">The drive does not exist, or the caller may not manage it.</exception>
    public static async Task<HostedDrive> RequireManagedDriveAsync(ServiceRuntime runtime, ServiceRequestContext context, Guid driveId, CancellationToken cancellationToken)
    {
        HostedDrive drive = await runtime.Workspaces.FindDriveAsync(driveId, cancellationToken).ConfigureAwait(false)
            ?? throw ServiceRequestException.DriveNotFound(driveId);
        if (ServiceAuthorization.Decide(context.Caller, context.Method, drive.OwnerSid) != AuthorizationDecision.Allowed)
        {
            throw ServiceRequestException.AccessDenied();
        }

        return drive;
    }

    private static async ValueTask<EngineResult> PutSettingsAsync(
        ServiceRuntime runtime, ServiceRequestContext context, ServiceSettingsRequest request, CancellationToken cancellationToken)
    {
        if (request.Settings is null)
        {
            throw ServiceRequestException.Invalid("The settings are missing.");
        }

        if (request.Settings.Cache.Folder is { Length: > 0 } requestedCache
            && !runtime.CacheFolderGuard.IsTrusted(requestedCache))
        {
            return EngineResult.Failure(EngineErrorKind.CacheFailure,
                "The service cache folder must be an administrator-prepared, protected directory on a fixed NTFS disk.");
        }

        OwnerWorkspace workspace = await runtime.Workspaces.GetOrOpenAsync(context.Caller.UserSid, null, cancellationToken).ConfigureAwait(false);

        // A workspace opened for this hand-over is still reading its stored settings: an update before that read
        // would be replaced by the stored document, and the owner's settings would be lost until the next hand-over.
        await workspace.Engine.Lifetime.WaitUntilStartedAsync(runtime.Options.EngineStartTimeout, cancellationToken).ConfigureAwait(false);
        AppSettings current = workspace.Engine.Settings.Current;
        AppSettings wanted = ServiceDataLayout.SanitizeForService(request.Settings) with { Revision = current.Revision };
        SettingsUpdateResult result = await workspace.Engine.Settings.UpdateAsync(wanted, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            EngineErrorKind kind = result.Outcome switch
            {
                SettingsUpdateOutcome.StoreFailed => EngineErrorKind.StoreWriteFailed,
                SettingsUpdateOutcome.Locked => EngineErrorKind.AppLocked,
                _ => EngineErrorKind.Unknown,
            };
            return EngineResult.Failure(kind, "The settings were not accepted: " + result.Outcome + ".");
        }

        if (request.ApplicationSecrets is { IsEmpty: false } secrets)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach ((string key, string? value) in secrets.Values)
            {
                // The lock's entries belong to the owner's desktop and are never taken over.
                if (!string.IsNullOrEmpty(key) && !AppSecretKeys.IsLockKey(key))
                {
                    values[key] = value;
                }
            }

            try
            {
                workspace.Secrets.SetMany(SecretScope.Application, values);
            }
            catch (SecretStoreException exception)
            {
                return EngineResult.Failure(EngineErrorKind.SecretStoreFailed, exception.Message);
            }
        }

        return EngineResult.Success;
    }

    private static async ValueTask<ServiceDrivesResponse> GetDrivesAsync(
        ServiceRuntime runtime, ServiceRequestContext context, ServiceDrivesRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<HostedDrive> drives = await runtime.Workspaces.ListDrivesAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<ServiceDrive>(drives.Count);
        foreach (HostedDrive drive in drives.OrderBy(drive => drive.Snapshot.Definition.CreatedUtc).ThenBy(drive => drive.Snapshot.Definition.Order))
        {
            if (request.OwnOnly && !string.Equals(drive.OwnerSid, context.Caller.UserSid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add(ServiceDrivePresenter.ToServiceDrive(drive, context.Caller));
        }

        return new ServiceDrivesResponse(list);
    }

    private static async ValueTask<DriveOperationResult> PutDriveAsync(
        ServiceRuntime runtime, ServiceRequestContext context, PutServiceDriveRequest request, CancellationToken cancellationToken)
    {
        DriveDefinition? definition = request.Definition;
        if (definition is null || definition.Id == Guid.Empty)
        {
            throw ServiceRequestException.Invalid("The drive definition is missing or has no id.");
        }

        HostedDrive? existing = await runtime.Workspaces.FindDriveAsync(definition.Id, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (!ServiceAuthorization.MayManage(context.Caller, existing.OwnerSid))
            {
                throw ServiceRequestException.AccessDenied();
            }
        }

        OwnerWorkspace workspace = existing?.Workspace
            ?? await runtime.Workspaces.GetOrOpenAsync(context.Caller.UserSid, null, cancellationToken).ConfigureAwait(false);
        EngineStatus status = await workspace.Engine.Lifetime.WaitUntilStartedAsync(
            runtime.Options.EngineStartTimeout, cancellationToken).ConfigureAwait(false);
        if (DriveDefinitionNormalizer.Normalize(definition, machinePolicy: status.Facts.Policy).Mount.Scope != MountScope.Public)
        {
            throw ServiceRequestException.Invalid("Only public drives are kept by the service.");
        }

        if (existing is not null)
        {
            DriveDefinition presented = workspace.Drives.Present(definition with { OwnerSid = existing.OwnerSid });
            DriveOperationResult updated = await workspace.Engine.Drives.UpdateAsync(
                presented, request.Secrets, new DriveUpdateOptions { WhenConnected = ConnectedDriveUpdate.Reconnect }, cancellationToken).ConfigureAwait(false);
            return Stored(updated, workspace);
        }

        DriveDefinition added = workspace.Drives.Present(definition with { OwnerSid = workspace.OwnerSid });
        DriveOperationResult result = await workspace.Engine.Drives.AddAsync(added, request.Secrets, null, cancellationToken).ConfigureAwait(false);
        return Stored(result, workspace);
    }

    private static async ValueTask<DriveOperationResult> RemoveDriveAsync(
        ServiceRuntime runtime, ServiceRequestContext context, ServiceDriveRequest request, CancellationToken cancellationToken)
    {
        HostedDrive drive = await RequireManagedDriveAsync(runtime, context, request.DriveId, cancellationToken).ConfigureAwait(false);
        runtime.Shares.Remove(request.DriveId);
        DriveOperationResult result = await drive.Workspace.Engine.Drives.RemoveAsync(
            request.DriveId,
            new DriveRemoveOptions { DisconnectFirst = true, DiscardPendingUploads = request.DiscardPendingUploads },
            cancellationToken).ConfigureAwait(false);
        return Stored(result, drive.Workspace);
    }

    private static async ValueTask<DriveOperationResult> ConnectDriveAsync(
        ServiceRuntime runtime, ServiceRequestContext context, ServiceConnectRequest request, CancellationToken cancellationToken)
    {
        HostedDrive drive = await RequireManagedDriveAsync(runtime, context, request.DriveId, cancellationToken).ConfigureAwait(false);
        DriveConnectOptions options = (request.Options ?? DriveConnectOptions.Default) with
        {
            // The service has no desktop: the caller's engine opens a window itself when it wants one.
            OpenFileManager = false,
            Interactive = (request.Options?.Interactive ?? true) && context.Connection.HandlesInteractions,
        };

        await runtime.RefreshRelayAsync(drive.OwnerSid).ConfigureAwait(false);
        using (InteractionRelay.OnBehalfOf(context.Connection))
        {
            DriveOperationResult result = await drive.Workspace.Engine.Drives.ConnectAsync(request.DriveId, options, cancellationToken).ConfigureAwait(false);
            return Stored(result, drive.Workspace);
        }
    }

    private static async ValueTask<DriveOperationResult> DisconnectDriveAsync(
        ServiceRuntime runtime, ServiceRequestContext context, ServiceDisconnectRequest request, CancellationToken cancellationToken)
    {
        HostedDrive drive = await RequireManagedDriveAsync(runtime, context, request.DriveId, cancellationToken).ConfigureAwait(false);
        DriveOperationResult result = await drive.Workspace.Engine.Drives.DisconnectAsync(request.DriveId, request.Options, cancellationToken).ConfigureAwait(false);
        return Stored(result, drive.Workspace);
    }

    private static async ValueTask<DisconnectCheck> CanDisconnectAsync(
        ServiceRuntime runtime, ServiceRequestContext context, CanDisconnectRequest request, CancellationToken cancellationToken)
    {
        IEnumerable<HostedDrive> selected;
        if (request.DriveIds is { } ids)
        {
            var found = new List<HostedDrive>(ids.Count);
            foreach (Guid id in ids.Distinct())
            {
                found.Add(await RequireManagedDriveAsync(runtime, context, id, cancellationToken).ConfigureAwait(false));
            }

            selected = found;
        }
        else
        {
            selected = (await runtime.Workspaces.ListDrivesAsync(cancellationToken).ConfigureAwait(false))
                .Where(drive => ServiceAuthorization.MayManage(context.Caller, drive.OwnerSid));
        }

        var checks = new List<DriveDisconnectCheck>();
        foreach (IGrouping<OwnerWorkspace, HostedDrive> byWorkspace in selected.GroupBy(drive => drive.Workspace))
        {
            Guid[] driveIds = [.. byWorkspace.Select(drive => drive.Snapshot.Definition.Id)];
            DisconnectCheck check = await byWorkspace.Key.Engine.Drives.CanDisconnectAsync(driveIds, cancellationToken).ConfigureAwait(false);
            checks.AddRange(check.Drives);
        }

        return new DisconnectCheck { Drives = checks };
    }

    private static async ValueTask<LanShareResult> CreateLanShareAsync(
        ServiceRuntime runtime, ServiceRequestContext context, LanShareRequest request, CancellationToken cancellationToken)
    {
        if (request.Options is null || string.IsNullOrWhiteSpace(request.Options.ShareName))
        {
            throw ServiceRequestException.Invalid("The share needs a name.");
        }

        HostedDrive drive = await RequireManagedDriveAsync(runtime, context, request.DriveId, cancellationToken).ConfigureAwait(false);
        DriveStatus status = drive.Snapshot.Status;
        if (status.State != DriveState.Connected || status.Mount is not { } mount)
        {
            return new LanShareResult(new MountError { Kind = MountErrorKind.LanShareFailed, Message = "The drive is not connected." });
        }

        if (mount.Kind is not { Scope: MountScope.Public, Appearance: MountAppearance.LocalDisk })
        {
            return new LanShareResult(new MountError { Kind = MountErrorKind.NotSupported, Message = "Only a public local disk can be shared on the network." });
        }

        return runtime.Shares.Create(request.DriveId, mount.RootPath, request.Options);
    }

    private static DriveOperationResult Stored(DriveOperationResult result, OwnerWorkspace workspace) =>
        result.Drive is { } drive ? result with { Drive = ServiceDrivePresenter.ToStored(drive, workspace.Drives) } : result;
}
