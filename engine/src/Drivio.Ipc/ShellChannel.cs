using Drivio.Core.Engine;
using Drivio.Core.Storage;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc;

/// <summary>
/// The method table of the shell channel: what the file-manager integration can ask the engine about the
/// items of one connected drive. A later addition; the table is fixed here so that it only has to be
/// implemented.
/// </summary>
/// <remarks>
/// <para><b>Channel.</b> One pipe per mounted drive with shell integration on, named by
/// <see cref="IpcProtocol.GetShellPipeName"/> and announced in the drive's marker file
/// (<see cref="ShellMarker"/>). The pipe lives as long as the drive is mounted - also while the drive is
/// reconnecting or waits for a sign-in - and goes away with the mount. Current user only. The same frame
/// and envelope as the control channel, with the frame limit <see cref="IpcProtocol.MaxShellFrameBytes"/>,
/// which is large enough for every request the item service accepts
/// (<see cref="IDriveItemService.MaxPathListLength"/>). No hello: every request carries a
/// <see cref="ShellCaller"/>. The integration connects with a time limit of
/// <see cref="IpcProtocol.ShellConnectTimeoutMilliseconds"/> and treats a missing or silent pipe as "not a
/// drive of the product".</para>
/// <para><b>Two ways of use.</b> One-shot: connect, one request, one response, close - for
/// <see cref="GetMenu"/>, <see cref="GetState"/> and <see cref="GetCapabilities"/>, whose responses stay
/// below <see cref="IpcProtocol.MaxShellOneShotReplyBytes"/>. Long-lived: a connection that carries one
/// operation with its <see cref="ShellEvents.Progress"/> events until the response; the client cancels with
/// a <c>cancel</c> message or by closing the pipe, which the engine treats the same. There is no polling
/// for "should I stop": the cancel message takes the place of a stop flag that a client would otherwise
/// have to look at ten times a second.</para>
/// <para><b>Bodies.</b> Every body is the record the engine's item service takes for the same operation
/// (<see cref="IDriveItemService"/>), so both channels share one definition of every verb, its
/// preconditions and its errors. Paths are full Windows paths as the file manager has them. All paths of a
/// request must lie on the pipe's drive (or be local, where the operation allows local paths); otherwise the
/// request is answered <see cref="IpcErrorCode.AccessDenied"/>.</para>
/// <para><b>Menus.</b> The engine decides the menu; the integration draws it. Built-in entries (quick copy,
/// move, delete, download) need no round trip: the marker's flags are enough. For everything else the
/// integration sends the selection with <see cref="GetMenu"/> and gets entries with the verb, the selection
/// types they apply to, an optional question to ask first, and - for clients without the product's resources
/// - the caption as text in the caller's language.</para>
/// <para><b>Lock.</b> The shell channel is not subject to the application lock: its verbs are file
/// operations on a mounted drive.</para>
/// </remarks>
public static class ShellMethods
{
    private const IpcMethodTraits Read = IpcMethodTraits.ReadOnly;
    private const IpcMethodTraits Long = IpcMethodTraits.LongRunning;

    private static readonly List<IpcMethod> Registry = [];

    /// <summary><c>shell.capabilities</c>: what the drive offers right now - the live form of the marker's content.</summary>
    public static IpcMethod<ShellRequest<EmptyRequest>, DriveItemCapabilities> GetCapabilities { get; } =
        Define<ShellRequest<EmptyRequest>, DriveItemCapabilities>("shell.capabilities", "IDriveItemService.GetStateAsync", Read);

    /// <summary><c>shell.state</c>: the state of items (existence, kind, pending upload, lock, check-out, available verbs).</summary>
    public static IpcMethod<ShellRequest<ItemStateRequest>, ItemStateResult> GetState { get; } =
        Define<ShellRequest<ItemStateRequest>, ItemStateResult>("shell.state", "IDriveItemService.GetStateAsync", Read);

    /// <summary><c>shell.menu</c>: the menu entries for a selection, a folder background or a drag-and-drop.</summary>
    public static IpcMethod<ShellRequest<ItemMenuRequest>, ItemMenuResult> GetMenu { get; } =
        Define<ShellRequest<ItemMenuRequest>, ItemMenuResult>("shell.menu", "IDriveItemService.GetMenuAsync", Read);

    /// <summary><c>shell.operation</c>: quick copy, move, delete, download or upload. Progress: <see cref="ShellEvents.Progress"/>.</summary>
    public static IpcMethod<ShellRequest<ItemOperationRequest>, ItemOperationResult> RunOperation { get; } =
        Define<ShellRequest<ItemOperationRequest>, ItemOperationResult>(
            "shell.operation", "IDriveItemService.RunOperationAsync", Long, ShellEvents.Progress);

    /// <summary><c>shell.refresh</c>: reads a folder's listing from the storage again.</summary>
    public static IpcMethod<ShellRequest<PathRequest>, EngineResult> RefreshFolder { get; } =
        Define<ShellRequest<PathRequest>, EngineResult>("shell.refresh", "IDriveItemService.RefreshFolderAsync", Long);

    /// <summary><c>shell.trash.list</c>: one page of the drive's trash.</summary>
    public static IpcMethod<ShellRequest<TrashListRequest>, EngineResult<TrashListing>> ListTrash { get; } =
        Define<ShellRequest<TrashListRequest>, EngineResult<TrashListing>>("shell.trash.list", "IDriveItemService.ListTrashAsync", Read | Long);

    /// <summary><c>shell.trash.action</c>: restore or delete trashed items, or empty the trash. Progress: <see cref="ShellEvents.Progress"/>.</summary>
    public static IpcMethod<ShellRequest<TrashActionRequest>, ItemOperationResult> RunTrashAction { get; } =
        Define<ShellRequest<TrashActionRequest>, ItemOperationResult>(
            "shell.trash.action", "IDriveItemService.RunTrashActionAsync", Long, ShellEvents.Progress);

    /// <summary><c>shell.revisions.list</c>: one page of the versions of a file, with what the storage's version history supports.</summary>
    public static IpcMethod<ShellRequest<ListRevisionsRequest>, EngineResult<RevisionListing>> ListRevisions { get; } =
        Define<ShellRequest<ListRevisionsRequest>, EngineResult<RevisionListing>>(
            "shell.revisions.list", "IDriveItemService.ListRevisionsAsync", Read | Long);

    /// <summary><c>shell.revisions.action</c>: restore, delete or download a version, or run an additional action on it. Progress: <see cref="ShellEvents.Progress"/>.</summary>
    public static IpcMethod<ShellRequest<RevisionActionRequest>, ItemOperationResult> RunRevisionAction { get; } =
        Define<ShellRequest<RevisionActionRequest>, ItemOperationResult>(
            "shell.revisions.action", "IDriveItemService.RunRevisionActionAsync", Long, ShellEvents.Progress);

    /// <summary><c>shell.links.get</c>: the web address and the share links of an item - for "copy link" and "open in browser" when the menu entry did not already carry the link.</summary>
    public static IpcMethod<ShellRequest<PathRequest>, EngineResult<ItemLinks>> GetLinks { get; } =
        Define<ShellRequest<PathRequest>, EngineResult<ItemLinks>>("shell.links.get", "IDriveItemService.GetLinksAsync", Read | Long);

    /// <summary><c>shell.links.create</c>: creates a share link.</summary>
    public static IpcMethod<ShellRequest<CreateShareLinkRequest>, EngineResult<ShareLink>> CreateShareLink { get; } =
        Define<ShellRequest<CreateShareLinkRequest>, EngineResult<ShareLink>>(
            "shell.links.create", "IDriveItemService.CreateShareLinkAsync", Long | IpcMethodTraits.CarriesSecrets);

    /// <summary><c>shell.links.revoke</c>: revokes a share link.</summary>
    public static IpcMethod<ShellRequest<RevokeShareLinkRequest>, EngineResult> RevokeShareLink { get; } =
        Define<ShellRequest<RevokeShareLinkRequest>, EngineResult>("shell.links.revoke", "IDriveItemService.RevokeShareLinkAsync", Long | IpcMethodTraits.CarriesSecrets);

    /// <summary><c>shell.lock</c>: locks an item in the storage.</summary>
    public static IpcMethod<ShellRequest<LockItemRequest>, EngineResult<ItemLockInfo>> Lock { get; } =
        Define<ShellRequest<LockItemRequest>, EngineResult<ItemLockInfo>>("shell.lock", "IDriveItemService.LockAsync", Long);

    /// <summary><c>shell.unlock</c>: releases a lock on an item.</summary>
    public static IpcMethod<ShellRequest<UnlockItemRequest>, EngineResult<ItemLockInfo>> Unlock { get; } =
        Define<ShellRequest<UnlockItemRequest>, EngineResult<ItemLockInfo>>("shell.unlock", "IDriveItemService.UnlockAsync", Long);

    /// <summary><c>shell.checkout</c>: checks an item out or in, or undoes its check-out.</summary>
    public static IpcMethod<ShellRequest<CheckOutActionRequest>, EngineResult<CheckOutState>> RunCheckOutAction { get; } =
        Define<ShellRequest<CheckOutActionRequest>, EngineResult<CheckOutState>>(
            "shell.checkout", "IDriveItemService.RunCheckOutActionAsync", Long);

    /// <summary><c>shell.command</c>: runs a command of the storage service, with the user's answer to its question and - for commands that produce a file - the path chosen in the save dialog. Progress: <see cref="ShellEvents.Progress"/>.</summary>
    public static IpcMethod<ShellRequest<ItemCommandRequest>, ItemCommandResult> InvokeCommand { get; } =
        Define<ShellRequest<ItemCommandRequest>, ItemCommandResult>(
            "shell.command", "IDriveItemService.InvokeCommandAsync", Long, ShellEvents.Progress);

    /// <summary><c>shell.drive.disconnect</c>: disconnects the drive the pipe belongs to, as the application's own "disconnect" does.</summary>
    public static IpcMethod<ShellRequest<ShellDisconnectRequest>, EngineResult> DisconnectDrive { get; } =
        Define<ShellRequest<ShellDisconnectRequest>, EngineResult>("shell.drive.disconnect", "IDriveManager.DisconnectAsync", Long);

    /// <summary>
    /// <c>shell.drive.connect</c>: connects the drive the pipe belongs to again now, as the application's own
    /// "connect" (or "retry now") does. Meaningful while the drive is mounted without a working connection;
    /// for a drive that is connected it succeeds and changes nothing. A sign-in the storage asks for is
    /// shown by the application, not by the file manager.
    /// </summary>
    public static IpcMethod<ShellRequest<ShellConnectRequest>, EngineResult> ConnectDrive { get; } =
        Define<ShellRequest<ShellConnectRequest>, EngineResult>("shell.drive.connect", "IDriveManager.ConnectAsync", Long);

    /// <summary>Every method of the shell channel, in table order. The list is immutable.</summary>
    public static IReadOnlyList<IpcMethod> All { get; } = Registry.ToArray().AsReadOnly();

    /// <summary>Finds a method by its name on the wire.</summary>
    /// <param name="name">The name; compared ordinally.</param>
    /// <returns>The method, or <see langword="null"/> when the table has none with that name.</returns>
    public static IpcMethod? Find(string? name)
    {
        foreach (IpcMethod candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IpcMethod<TRequest, TResponse> Define<TRequest, TResponse>(
        string name, string member, IpcMethodTraits traits, IpcEvent? progress = null)
    {
        var definition = new IpcMethod<TRequest, TResponse>(IpcChannel.Shell, name)
        {
            Member = member, Traits = traits, Progress = progress,
        };
        Registry.Add(definition);
        return definition;
    }
}

/// <summary>The event table of the shell channel.</summary>
public static class ShellEvents
{
    /// <summary>
    /// <c>shell.progress</c>: progress of the running operation of this connection; the envelope carries the
    /// request's id. State changes are sent at once, running figures at most every
    /// <see cref="IpcProtocol.ShellProgressMinIntervalMilliseconds"/> milliseconds. A failed item is
    /// reported in <see cref="ItemOperationProgress.Failure"/> without ending the operation.
    /// </summary>
    public static IpcEvent<ItemOperationProgress> Progress { get; } =
        new(IpcChannel.Shell, "shell.progress") { IsProgress = true };

    /// <summary>Every event of the shell channel. The list is immutable.</summary>
    public static IReadOnlyList<IpcEvent> All { get; } = Array.AsReadOnly(new IpcEvent[] { Progress });
}
