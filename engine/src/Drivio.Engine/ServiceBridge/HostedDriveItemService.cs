using System.Text.Json;
using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Engine.Runtime;
using Drivio.Ipc;
using Drivio.Ipc.Messages;

namespace Drivio.Engine.ServiceBridge;

/// <summary>Routes item requests for service-hosted public drives to their owning engine.</summary>
internal sealed class HostedDriveItemService(IDriveItemService local, DriveManager drives, IForwardedService service) : IDriveItemService
{
    private bool Hosted(string? path) => drives.ServiceHostedIdForPath(path) is not null;

    private static Action<JsonElement>? Progress(IProgress<ItemOperationProgress>? sink) => sink is null
        ? null
        : payload => sink.Report(IpcSerializer.FromPayload<ItemOperationProgress>(IpcChannel.Control, payload));

    private ValueTask<TResponse> Forward<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method, TRequest request, CancellationToken cancellationToken) =>
        service.ForwardAsync(method, request, null, cancellationToken);

    private ValueTask<TResponse> Forward<TRequest, TResponse>(
        IpcMethod<TRequest, TResponse> method, TRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken) =>
        service.ForwardAsync(method, request, Progress(progress), cancellationToken);

    public ValueTask<ItemStateResult> GetStateAsync(ItemStateRequest request, CancellationToken cancellationToken) =>
        request.Paths.Any(Hosted)
            ? Forward(ControlMethods.GetItemState, request, cancellationToken)
            : local.GetStateAsync(request, cancellationToken);

    public ValueTask<ItemMenuResult> GetMenuAsync(ItemMenuRequest request, CancellationToken cancellationToken)
    {
        return Hosted(request.TargetFolder) || request.Paths.Any(Hosted)
            ? Forward(ControlMethods.GetItemMenu, request, cancellationToken)
            : local.GetMenuAsync(request, cancellationToken);
    }

    public ValueTask<ItemOperationResult> RunOperationAsync(ItemOperationRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
    {
        bool hosted = request.Kind == ItemOperationKind.Upload
            ? Hosted(request.Destination)
            : request.Sources.Any(Hosted) || (request.Kind != ItemOperationKind.Download && Hosted(request.Destination));
        return hosted
            ? Forward(ControlMethods.RunItemOperation, request, progress, cancellationToken)
            : local.RunOperationAsync(request, progress, cancellationToken);
    }

    public ValueTask<DriveSpeedTestResult> RunSpeedTestAsync(DriveSpeedTestRequest request,
        IProgress<DriveSpeedTestProgress>? progress, CancellationToken cancellationToken) =>
        drives.IsServiceHosted(request.DriveId)
            ? service.ForwardAsync(ControlMethods.SpeedTestMethod(request), request, progress is null ? null
                : payload => progress.Report(IpcSerializer.FromPayload<DriveSpeedTestProgress>(IpcChannel.Control, payload)), cancellationToken)
            : local.RunSpeedTestAsync(request, progress, cancellationToken);

    public ValueTask<EngineResult> CancelSpeedTestAsync(DriveSpeedTestControlRequest request, CancellationToken cancellationToken) =>
        drives.IsServiceHosted(request.DriveId)
            ? Forward(ControlMethods.CancelDriveSpeedTest, request, cancellationToken)
            : local.CancelSpeedTestAsync(request, cancellationToken);

    public ValueTask<DriveSpeedTestResult> RetrySpeedTestCleanupAsync(DriveSpeedTestControlRequest request,
        CancellationToken cancellationToken) =>
        drives.IsServiceHosted(request.DriveId)
            ? Forward(ControlMethods.RetryDriveSpeedTestCleanup, request, cancellationToken)
            : local.RetrySpeedTestCleanupAsync(request, cancellationToken);

    public ValueTask<EngineResult> RefreshFolderAsync(string folderPath, CancellationToken cancellationToken) =>
        Hosted(folderPath)
            ? Forward(ControlMethods.RefreshFolder, new PathRequest(folderPath), cancellationToken)
            : local.RefreshFolderAsync(folderPath, cancellationToken);

    public ValueTask<EngineResult<TrashListing>> ListTrashAsync(TrashListRequest request, CancellationToken cancellationToken) =>
        Hosted(request.Path)
            ? Forward(ControlMethods.ListTrash, request, cancellationToken)
            : local.ListTrashAsync(request, cancellationToken);

    public ValueTask<ItemOperationResult> RunTrashActionAsync(TrashActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken) =>
        Hosted(request.Path)
            ? Forward(ControlMethods.RunTrashAction, request, progress, cancellationToken)
            : local.RunTrashActionAsync(request, progress, cancellationToken);

    public ValueTask<EngineResult<RevisionListing>> ListRevisionsAsync(string path, string? continuationToken, CancellationToken cancellationToken) =>
        Hosted(path)
            ? Forward(ControlMethods.ListRevisions, new ListRevisionsRequest(path, continuationToken), cancellationToken)
            : local.ListRevisionsAsync(path, continuationToken, cancellationToken);

    public ValueTask<EngineResult<ObjectRetentionInfo>> GetObjectRetentionAsync(string path, string? versionId, CancellationToken cancellationToken) =>
        Hosted(path)
            ? Forward(ControlMethods.GetObjectRetention, new ObjectRetentionRequest(path, versionId), cancellationToken)
            : local.GetObjectRetentionAsync(path, versionId, cancellationToken);

    public ValueTask<ItemOperationResult> RunRevisionActionAsync(RevisionActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken) =>
        Hosted(request.Path)
            ? Forward(ControlMethods.RunRevisionAction, request, progress, cancellationToken)
            : local.RunRevisionActionAsync(request, progress, cancellationToken);

    public ValueTask<EngineResult<ItemLinks>> GetLinksAsync(string path, CancellationToken cancellationToken) =>
        Hosted(path)
            ? Forward(ControlMethods.GetItemLinks, new PathRequest(path), cancellationToken)
            : local.GetLinksAsync(path, cancellationToken);

    public ValueTask<EngineResult<ShareLink>> CreateShareLinkAsync(string path, ShareLinkRequest? request, CancellationToken cancellationToken) =>
        Hosted(path)
            ? Forward(ControlMethods.CreateShareLink, new CreateShareLinkRequest(path, request), cancellationToken)
            : local.CreateShareLinkAsync(path, request, cancellationToken);

    public ValueTask<EngineResult> RevokeShareLinkAsync(string path, string? linkId, CancellationToken cancellationToken, string? revocationMarker = null) =>
        Hosted(path)
            ? Forward(ControlMethods.RevokeShareLink, new RevokeShareLinkRequest(path, linkId, revocationMarker), cancellationToken)
            : local.RevokeShareLinkAsync(path, linkId, cancellationToken, revocationMarker);

    public ValueTask<EngineResult<ItemLockInfo>> LockAsync(string path, LockRequest? request, CancellationToken cancellationToken) =>
        Hosted(path)
            ? Forward(ControlMethods.LockItem, new LockItemRequest(path, request), cancellationToken)
            : local.LockAsync(path, request, cancellationToken);

    public ValueTask<EngineResult<ItemLockInfo>> UnlockAsync(string path, bool breakForeignLock, CancellationToken cancellationToken) =>
        Hosted(path)
            ? Forward(ControlMethods.UnlockItem, new UnlockItemRequest(path, breakForeignLock), cancellationToken)
            : local.UnlockAsync(path, breakForeignLock, cancellationToken);

    public ValueTask<EngineResult<CheckOutState>> RunCheckOutActionAsync(CheckOutActionRequest request, CancellationToken cancellationToken) =>
        Hosted(request.Path)
            ? Forward(ControlMethods.RunCheckOutAction, request, cancellationToken)
            : local.RunCheckOutActionAsync(request, cancellationToken);

    public ValueTask<ItemCommandResult> InvokeCommandAsync(ItemCommandRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken) =>
        request.Paths.Any(Hosted) || Hosted(request.DestinationPath)
            ? Forward(ControlMethods.InvokeItemCommand, request, progress, cancellationToken)
            : local.InvokeCommandAsync(request, progress, cancellationToken);
}
