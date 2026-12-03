using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Ipc;
using Drivio.Ipc.Messages;
using Drivio.Service.Drives;
using Drivio.Service.Hosting;
using Drivio.Service.Security;

namespace Drivio.Service.Channel;

/// <summary>
/// The handlers of the control-channel methods the service answers for the drives it hosts
/// (<see cref="ServiceMethods.Forwarded"/>): each request is routed to the engine of the drive's owner - by
/// the drive id it names, or by the Windows paths of its items - after the caller's right to the drive was
/// checked, and answered unchanged.
/// </summary>
/// <remarks>
/// <para><b>Routing.</b> A request that names a drive goes to that drive's engine. A request that names
/// items does so by their full Windows paths; the drive is the hosted drive whose root (letter, network name
/// or folder) the paths lie under, and all of them must lie on one drive. A request that names neither (the
/// cache figures, the saving state, an activity query for every drive) concerns the caller's own public
/// drives.</para>
/// <para><b>Rights.</b> Every forwarded request about a drive is allowed to the drive's owner and to
/// administrators (<see cref="ServiceAuthorization"/>). The service runs as the operating system: a request
/// that would make it read or write a local file outside the drives (download to, upload from, save a copy
/// to, a version or a command's file to) is carried out for administrators only; other callers are answered
/// <see cref="IpcErrorCode.AccessDenied"/> and copy through the drive's letter themselves.</para>
/// </remarks>
public static class ForwardedHandlers
{
    /// <summary>Adds the handlers to a table.</summary>
    /// <param name="table">The table.</param>
    /// <param name="runtime">The service.</param>
    public static void Register(ServiceDispatchTable table, ServiceRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(runtime);

        // ---- drives
        table.Add(ControlMethods.RefreshSpace, async (c, r, ct) =>
            await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Drives.RefreshSpaceAsync(r.DriveId, ct).ConfigureAwait(false));

        // ---- activity
        table.Add(ControlMethods.SubscribeActivity, (c, r, ct) => SubscribeActivityAsync(runtime, c, r, ct));
        table.Add(ControlMethods.UnsubscribeActivity, async (c, r, _) =>
        {
            await c.Connection.RemoveActivityAsync(r.SubscriptionId).ConfigureAwait(false);
            return EngineResult.Success;
        });
        table.Add(ControlMethods.GetActivitySnapshots, async (c, r, ct) =>
            await Scope(runtime, c, r.DriveId, ct).ConfigureAwait(false) is { } engine
                ? new ActivitySnapshotsResponse(await engine.Activity.GetSnapshotsAsync(r.DriveId, ct).ConfigureAwait(false))
                : new ActivitySnapshotsResponse([]));
        table.Add(ControlMethods.GetTransfers, async (c, r, ct) =>
            await Scope(runtime, c, r.DriveId, ct).ConfigureAwait(false) is { } engine
                ? new TransfersResponse(await engine.Activity.GetTransfersAsync(r.DriveId, ct).ConfigureAwait(false))
                : new TransfersResponse([]));
        table.Add(ControlMethods.GetPendingUploads, async (c, r, ct) =>
            await Scope(runtime, c, r.DriveId, ct).ConfigureAwait(false) is { } engine
                ? new PendingUploadsResponse(await engine.Activity.GetPendingUploadsAsync(r.DriveId, ct).ConfigureAwait(false))
                : new PendingUploadsResponse([]));
        table.Add(ControlMethods.CancelTransfer, async (c, r, ct) =>
            await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Activity.CancelTransferAsync(r.DriveId, r.TransferId, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RetryUpload, async (c, r, ct) =>
            await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Activity.RetryUploadAsync(r.DriveId, r.UploadId, r.ConflictPolicy, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RetryAllUploads, async (c, r, ct) =>
            await Scope(runtime, c, r.DriveId, ct).ConfigureAwait(false) is { } engine
                ? await engine.Activity.RetryAllUploadsAsync(r.DriveId, ct).ConfigureAwait(false)
                : new ActivityBatchResult(0, 0));
        table.Add(ControlMethods.DiscardUpload, async (c, r, ct) =>
            await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Activity.DiscardUploadAsync(r.DriveId, r.UploadId, ct).ConfigureAwait(false));
        table.Add(ControlMethods.SaveUploadCopy, async (c, r, ct) =>
        {
            HostedDrive drive = await Drive(runtime, c, r.DriveId, ct);
            RequireLocalAccess(c, [r.DestinationPath]);
            return await drive.Workspace.Engine.Activity.SaveUploadCopyAsync(r.DriveId, r.UploadId, r.DestinationPath, ct).ConfigureAwait(false);
        });
        table.Add(ControlMethods.GetSaveStatus, async (c, _, ct) =>
            OwnWorkspace(runtime, c) is { } workspace ? await workspace.Engine.Activity.GetSaveStatusAsync(ct).ConfigureAwait(false) : SaveStatus.Idle);
        table.Add(ControlMethods.ResolveSaving, async (c, r, ct) =>
        {
            if (r.DriveIds is not { } ids)
            {
                return OwnWorkspace(runtime, c) is { } workspace
                    ? await workspace.Engine.Activity.ResolveSavingAsync(r.Decision, null, ct).ConfigureAwait(false)
                    : EngineResult.Success;
            }

            var byWorkspace = new Dictionary<OwnerWorkspace, List<Guid>>();
            foreach (Guid id in ids)
            {
                HostedDrive drive = await Drive(runtime, c, id, ct).ConfigureAwait(false);
                if (!byWorkspace.TryGetValue(drive.Workspace, out List<Guid>? selected))
                {
                    selected = [];
                    byWorkspace.Add(drive.Workspace, selected);
                }

                selected.Add(id);
            }

            foreach ((OwnerWorkspace workspace, List<Guid> selected) in byWorkspace)
            {
                EngineResult result = await workspace.Engine.Activity.ResolveSavingAsync(r.Decision, selected, ct).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    return result;
                }
            }

            return EngineResult.Success;
        });

        // ---- cache
        table.Add(ControlMethods.GetCacheStatistics, async (c, _, ct) =>
            OwnWorkspace(runtime, c) is { } workspace
                ? await workspace.Engine.Cache.GetStatisticsAsync(ct).ConfigureAwait(false)
                : new CacheStatistics { RootDirectory = string.Empty, Timestamp = runtime.Time.GetUtcNow() });
        table.Add(ControlMethods.ListCachedFiles, async (c, r, ct) =>
            new CachedFilesResponse(await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Cache.ListFilesAsync(r.DriveId, ct).ConfigureAwait(false)));
        table.Add(ControlMethods.DeleteCache, async (c, r, ct) =>
            await Scope(runtime, c, r.DriveId, ct).ConfigureAwait(false) is { } engine
                ? await engine.Cache.DeleteAsync(r, ct).ConfigureAwait(false)
                : new CacheDeleteResult());

        // ---- items
        table.Add(ControlMethods.GetItemState, async (c, r, ct) =>
            await (await Items(runtime, c, r.Paths, [], ct)).Items.GetStateAsync(r, ct).ConfigureAwait(false));
        table.Add(ControlMethods.GetItemMenu, async (c, r, ct) =>
            await (await Menu(runtime, c, r, ct)).Items.GetMenuAsync(r, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RunItemOperation, async (c, r, ct) =>
        {
            (IReadOnlyList<string> onDrive, IReadOnlyList<string> local) = Classify(r);
            IDrivioEngine engine = await Items(runtime, c, onDrive, local, ct);
            return await engine.Items.RunOperationAsync(r, c.Progress(ControlEvents.ItemProgress), ct).ConfigureAwait(false);
        });
        foreach (var method in new[] { ControlMethods.RunDriveSpeedTest, ControlMethods.RunDriveFolderSpeedTest })
            table.Add(method, async (c, r, ct) =>
                await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Items
                    .RunSpeedTestAsync(r, c.Progress(ControlEvents.DriveSpeedTestProgress), ct).ConfigureAwait(false));
        table.Add(ControlMethods.CancelDriveSpeedTest, async (c, r, ct) =>
            await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Items
                .CancelSpeedTestAsync(r, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RetryDriveSpeedTestCleanup, async (c, r, ct) =>
            await (await Drive(runtime, c, r.DriveId, ct)).Workspace.Engine.Items
                .RetrySpeedTestCleanupAsync(r, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RefreshFolder, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.RefreshFolderAsync(r.Path, ct).ConfigureAwait(false));
        table.Add(ControlMethods.ListTrash, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.ListTrashAsync(r, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RunTrashAction, async (c, r, ct) =>
            await (await Items(runtime, c, r.RestoreTo is { } target ? [r.Path, target] : [r.Path], [], ct))
                .Items.RunTrashActionAsync(r, c.Progress(ControlEvents.ItemProgress), ct).ConfigureAwait(false));
        table.Add(ControlMethods.ListRevisions, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.ListRevisionsAsync(r.Path, r.ContinuationToken, ct).ConfigureAwait(false));
        table.Add(ControlMethods.GetObjectRetention, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.GetObjectRetentionAsync(r.Path, r.VersionId, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RunRevisionAction, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], r.DestinationPath is { } destination ? [destination] : [], ct))
                .Items.RunRevisionActionAsync(r, c.Progress(ControlEvents.ItemProgress), ct).ConfigureAwait(false));
        table.Add(ControlMethods.GetItemLinks, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.GetLinksAsync(r.Path, ct).ConfigureAwait(false));
        table.Add(ControlMethods.CreateShareLink, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.CreateShareLinkAsync(r.Path, r.Request, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RevokeShareLink, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.RevokeShareLinkAsync(r.Path, r.LinkId, ct, r.RevocationMarker).ConfigureAwait(false));
        table.Add(ControlMethods.LockItem, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.LockAsync(r.Path, r.Request, ct).ConfigureAwait(false));
        table.Add(ControlMethods.UnlockItem, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.UnlockAsync(r.Path, r.BreakForeignLock, ct).ConfigureAwait(false));
        table.Add(ControlMethods.RunCheckOutAction, async (c, r, ct) =>
            await (await Items(runtime, c, [r.Path], [], ct)).Items.RunCheckOutActionAsync(r, ct).ConfigureAwait(false));
        table.Add(ControlMethods.InvokeItemCommand, async (c, r, ct) =>
            await (await Items(runtime, c, r.Paths, r.DestinationPath is { } destination ? [destination] : [], ct))
                .Items.InvokeCommandAsync(r, c.Progress(ControlEvents.ItemProgress), ct).ConfigureAwait(false));
    }

    /// <summary>The spellings of a mounted drive's root, each with a trailing backslash.</summary>
    /// <param name="mount">The drive's mount.</param>
    /// <returns>The letter or folder root, and the network name of a network drive.</returns>
    public static IReadOnlyList<string> RootsOf(DriveMountInfo mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        var roots = new List<string>(2);
        if (!string.IsNullOrEmpty(mount.RootPath))
        {
            roots.Add(WithSeparator(mount.RootPath));
        }

        if (!string.IsNullOrEmpty(mount.UncPath))
        {
            roots.Add(WithSeparator(mount.UncPath));
        }

        return roots;
    }

    /// <summary>Finds the hosted drive a full Windows path lies on.</summary>
    /// <param name="drives">The hosted drives.</param>
    /// <param name="path">The path.</param>
    /// <returns>The drive, or <see langword="null"/> when the path lies on none of them.</returns>
    public static HostedDrive? FindByPath(IEnumerable<HostedDrive> drives, string? path)
    {
        ArgumentNullException.ThrowIfNull(drives);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!WindowsMountPath.TryCanonical(path, out string candidate))
        {
            return null;
        }

        HostedDrive? best = null;
        int bestLength = 0;
        foreach (HostedDrive drive in drives)
        {
            if (drive.Snapshot.Status.Mount is not { } mount)
            {
                continue;
            }

            foreach (string root in RootsOf(mount))
            {
                if (root.Length > bestLength && WindowsMountPath.IsAtOrBelow(candidate, root))
                {
                    best = drive;
                    bestLength = root.Length;
                }
            }
        }

        return best;
    }

    /// <summary>Splits the paths of a quick operation into the paths that must lie on the drive and the local ones.</summary>
    /// <param name="request">The operation.</param>
    /// <returns>The drive paths and the local paths.</returns>
    public static (IReadOnlyList<string> OnDrive, IReadOnlyList<string> Local) Classify(ItemOperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<string> sources = request.Sources ?? [];
        string[] destination = request.Destination is { } target ? [target] : [];
        return request.Kind switch
        {
            ItemOperationKind.Download => (sources, destination),
            ItemOperationKind.Upload => (destination, sources),
            _ => ([.. sources, .. destination], []),
        };
    }

    private static string WithSeparator(string path) => path.EndsWith('\\') ? path : path + "\\";

    private static async ValueTask<HostedDrive> Drive(ServiceRuntime runtime, ServiceRequestContext context, Guid driveId, CancellationToken cancellationToken) =>
        await ServiceHandlers.RequireManagedDriveAsync(runtime, context, driveId, cancellationToken).ConfigureAwait(false);

    private static OwnerWorkspace? OwnWorkspace(ServiceRuntime runtime, ServiceRequestContext context) =>
        runtime.Workspaces.Find(context.Caller.UserSid);

    /// <summary>The engine a request about one drive, or about "every drive" of the caller, goes to.</summary>
    private static async ValueTask<IDrivioEngine?> Scope(ServiceRuntime runtime, ServiceRequestContext context, Guid? driveId, CancellationToken cancellationToken) =>
        driveId is { } id
            ? (await Drive(runtime, context, id, cancellationToken)).Workspace.Engine
            : OwnWorkspace(runtime, context)?.Engine;

    private static async ValueTask<IDrivioEngine> Items(
        ServiceRuntime runtime, ServiceRequestContext context, IEnumerable<string> onDrive, IEnumerable<string> local, CancellationToken cancellationToken)
    {
        IReadOnlyList<HostedDrive> drives = await runtime.Workspaces.ListDrivesAsync(cancellationToken).ConfigureAwait(false);
        HostedDrive? target = null;
        foreach (string path in onDrive)
        {
            HostedDrive drive = FindByPath(drives, path) ?? throw ServiceRequestException.DriveNotFound(null);
            if (target is not null && target.Snapshot.Definition.Id != drive.Snapshot.Definition.Id)
            {
                throw ServiceRequestException.Invalid("All items of one request must lie on one drive.");
            }

            target = drive;
        }

        if (target is null)
        {
            throw ServiceRequestException.DriveNotFound(null);
        }

        if (ServiceAuthorization.Decide(context.Caller, context.Method, target.OwnerSid) != AuthorizationDecision.Allowed)
        {
            throw ServiceRequestException.AccessDenied();
        }

        RequireLocalAccess(context, local);
        return target.Workspace.Engine;
    }

    private static async ValueTask<IDrivioEngine> Menu(ServiceRuntime runtime, ServiceRequestContext context, ItemMenuRequest request, CancellationToken cancellationToken)
    {
        // A drag-and-drop menu may name local items dropped onto the drive: composing a menu reads nothing of them.
        IReadOnlyList<HostedDrive> drives = await runtime.Workspaces.ListDrivesAsync(cancellationToken).ConfigureAwait(false);
        if (request.IsDragDrop && request.TargetFolder is { } dropTarget && FindByPath(drives, dropTarget) is null)
        {
            throw ServiceRequestException.DriveNotFound(null);
        }

        IEnumerable<string> all = request.TargetFolder is { } folder ? [.. request.Paths, folder] : request.Paths;
        string[] onDrive = request.IsDragDrop
            ? [.. all.Where(path => FindByPath(drives, path) is not null)]
            : [.. all];
        return await Items(runtime, context, onDrive, [], cancellationToken).ConfigureAwait(false);
    }

    private static void RequireLocalAccess(ServiceRequestContext context, IEnumerable<string> local)
    {
        if (context.Caller.MayManageAnyDrive || !local.Any())
        {
            return;
        }

        throw new ServiceRequestException(IpcError.Create(
            IpcErrorCode.AccessDenied,
            "The service reads and writes local files only for administrators; copy through the drive's letter instead."));
    }

    private static async ValueTask<SubscribeActivityResponse> SubscribeActivityAsync(
        ServiceRuntime runtime, ServiceRequestContext context, SubscribeActivityRequest request, CancellationToken cancellationToken)
    {
        IDrivioEngine? engine = await Scope(runtime, context, request.Subscription?.DriveId, cancellationToken).ConfigureAwait(false);
        long id = context.Connection.ReserveActivityId();
        if (engine is null)
        {
            // The caller has no public drive: the stream exists and stays silent.
            return new SubscribeActivityResponse(id);
        }

        var observer = new ConnectionActivityObserver(context.Connection, id);
        IAsyncDisposable subscription = await engine.Activity.SubscribeAsync(request.Subscription, observer, cancellationToken).ConfigureAwait(false);
        if (!await context.Connection.AddActivityAsync(id, subscription).ConfigureAwait(false))
        {
            throw new OperationCanceledException("The connection is closing.");
        }

        context.AfterResponse(observer.Open);
        return new SubscribeActivityResponse(id);
    }

    /// <summary>Sends an engine's activity batches to one connection, holding them until the subscription's id was answered.</summary>
    private sealed class ConnectionActivityObserver(ServiceConnection connection, long subscriptionId) : IActivityObserver
    {
        private const int MaxHeldBatches = 64;
        private readonly object _gate = new();
        private readonly Queue<ActivityBatch> _held = new();
        private bool _open;

        public void OnActivity(ActivityBatch batch)
        {
            if (batch is null)
            {
                return;
            }

            // Send under the gate so a live batch cannot overtake the held batches Open() drains; the
            // subscriber requires sequence order.
            lock (_gate)
            {
                if (!_open)
                {
                    if (_held.Count >= MaxHeldBatches)
                    {
                        _held.Dequeue();
                    }

                    _held.Enqueue(batch);
                    return;
                }

                Send(batch);
            }
        }

        public void Open()
        {
            lock (_gate)
            {
                // Drain before marking open, all under the gate, so held (earlier) batches reach the
                // connection before any live batch that OnActivity delivers once _open is set.
                while (_held.TryDequeue(out ActivityBatch? batch))
                {
                    Send(batch);
                }

                _open = true;
            }
        }

        private void Send(ActivityBatch batch) =>
            connection.SendEvent(ControlEvents.ActivityBatch, batch with { SubscriptionId = subscriptionId });
    }
}
