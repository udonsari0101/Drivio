using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc;

/// <summary>
/// The method table of the service channel: what a per-user engine can ask the optional machine-wide
/// service for. A later addition; the table is fixed here so that it only has to be implemented.
/// </summary>
/// <remarks>
/// <para><b>Why a service.</b> Some things a per-user process cannot do: keep a drive mounted while nobody
/// is signed in, connect drives when Windows starts, make a drive visible to every Windows account, share it
/// on the network, define a drive letter for the elevated programs of the same user. The service does
/// exactly these and nothing else. The user interface never talks to it: the per-user engine does, behind
/// the same engine surface, so that a public drive looks like any other drive to the user interface.</para>
/// <para><b>Channel.</b> One pipe, <see cref="IpcProtocol.GetServicePipeName"/>, with the frame and envelope
/// of the control channel. The pipe admits the interactive users of the machine. The service takes the
/// caller's identity - Windows user and session - from the connection itself; a request never states on
/// whose behalf it is made. Every drive in the service's list has an owner; only the owner and
/// administrators may change, connect, disconnect or remove it, other callers are answered
/// <see cref="IpcErrorCode.AccessDenied"/>.</para>
/// <para><b>Two jobs.</b> (1) <i>Hosting public drives</i>: the service keeps its own list of public drives
/// (the drives to connect at boot are those of the list so marked), with their secrets in a machine-wide
/// protected store, and runs their file systems itself. A per-user engine registers a public drive with
/// <see cref="PutDrive"/> and asks for its mount and unmount on behalf of its session with
/// <see cref="ConnectDrive"/> and <see cref="DisconnectDrive"/>. (2) <i>Helping private drives</i>: for a
/// drive whose file system runs in the per-user engine, the service defines the drive letter in the logon
/// sessions that engine cannot reach (<see cref="MapSession"/>).</para>
/// <para><b>Forwarded methods.</b> For the drives it hosts, the service also answers the methods of the
/// control channel listed in <see cref="Forwarded"/> - unchanged in name, request and response - so that the
/// per-user engine can pass activity, cache and item requests for a public drive straight through. A
/// forwarded request that names a local file or folder outside the hosted drives (the source of an upload,
/// the target of a download) is refused with <see cref="IpcErrorCode.AccessDenied"/> unless the caller is an
/// administrator or the local system account: the service must not read or write the files of one user on
/// behalf of another.</para>
/// <para><b>What a caller sees.</b> A caller that may not manage a drive (not its owner, not an
/// administrator) gets its snapshot without the drive's provider settings, account, address and server
/// description; it sees that the drive exists, its letter and its state.</para>
/// <para><b>Events.</b> See <see cref="ServiceEvents"/>: drive changes, notices, activity and interaction
/// requests of the hosted drives reach the per-user engines of the sessions concerned, which merge them into
/// their own event streams. Drive-change and notice events carry a sequence number that counts per
/// connection (<see cref="DriveChange.Sequence"/>, <see cref="EngineNotice.Sequence"/>), so that a receiver
/// can tell a lost event from a late one and ask for the drive list again. Interactions of a boot-time connect, when nobody is attached, are not raised:
/// the drive goes to "sign-in required" and waits for its owner.</para>
/// </remarks>
public static class ServiceMethods
{
    private const IpcMethodTraits Read = IpcMethodTraits.ReadOnly;
    private const IpcMethodTraits Long = IpcMethodTraits.LongRunning;
    private const IpcMethodTraits Secret = IpcMethodTraits.CarriesSecrets;

    private static readonly List<IpcMethod> Registry = [];

    /// <summary><c>service.hello</c>: the handshake. The first message of every connection.</summary>
    public static IpcMethod<ServiceHelloRequest, ServiceHandshake> Hello { get; } = Define<ServiceHelloRequest, ServiceHandshake>(
        "service.hello", IpcMethodTraits.Handshake | IpcMethodTraits.AllowedWhileShuttingDown);

    /// <summary><c>service.status</c>: the service's status, including what it can mount.</summary>
    public static IpcMethod<EmptyRequest, ServiceStatus> GetStatus { get; } = Define<EmptyRequest, ServiceStatus>(
        "service.status", Read | IpcMethodTraits.AllowedWhileShuttingDown);

    /// <summary><c>service.settings.put</c>: hands the caller's application settings (and the secrets they refer to) to the service for the drives the caller owns.</summary>
    public static IpcMethod<ServiceSettingsRequest, EngineResult> PutSettings { get; } = Define<ServiceSettingsRequest, EngineResult>(
        "service.settings.put", Secret);

    /// <summary><c>service.drives.list</c>: the service's drive list - the public drives, of which those marked so are connected at boot.</summary>
    public static IpcMethod<ServiceDrivesRequest, ServiceDrivesResponse> GetDrives { get; } = Define<ServiceDrivesRequest, ServiceDrivesResponse>(
        "service.drives.list", Read);

    /// <summary><c>service.drives.put</c>: registers a public drive with the service, or replaces its registration. The caller becomes the owner of a new drive.</summary>
    public static IpcMethod<PutServiceDriveRequest, DriveOperationResult> PutDrive { get; } = Define<PutServiceDriveRequest, DriveOperationResult>(
        "service.drives.put", Secret | Long);

    /// <summary><c>service.drives.remove</c>: removes a drive from the service's list, with its secrets and its cache.</summary>
    public static IpcMethod<ServiceDriveRequest, DriveOperationResult> RemoveDrive { get; } = Define<ServiceDriveRequest, DriveOperationResult>(
        "service.drives.remove", Long);

    /// <summary><c>service.drives.connect</c>: mounts a drive of the list on behalf of the caller's session.</summary>
    public static IpcMethod<ServiceConnectRequest, DriveOperationResult> ConnectDrive { get; } = Define<ServiceConnectRequest, DriveOperationResult>(
        "service.drives.connect", Secret | Long);

    /// <summary><c>service.drives.disconnect</c>: unmounts a drive of the list on behalf of the caller's session.</summary>
    public static IpcMethod<ServiceDisconnectRequest, DriveOperationResult> DisconnectDrive { get; } = Define<ServiceDisconnectRequest, DriveOperationResult>(
        "service.drives.disconnect", Long);

    /// <summary><c>service.drives.can.disconnect</c>: which programs have files open on drives of the list, and what is not uploaded yet.</summary>
    public static IpcMethod<CanDisconnectRequest, DisconnectCheck> CanDisconnect { get; } = Define<CanDisconnectRequest, DisconnectCheck>(
        "service.drives.can.disconnect", Read);

    /// <summary><c>service.drives.cancel</c>: cancels what is running on a drive of the list.</summary>
    public static IpcMethod<DriveRequest, EngineResult> CancelDrive { get; } = Define<DriveRequest, EngineResult>(
        "service.drives.cancel", IpcMethodTraits.None);

    /// <summary><c>service.session.map</c>: defines the drive letter of a private drive in the logon sessions the caller cannot reach.</summary>
    public static IpcMethod<SessionMapRequest, SessionMapResult> MapSession { get; } = Define<SessionMapRequest, SessionMapResult>(
        "service.session.map", IpcMethodTraits.None);

    /// <summary><c>service.session.unmap</c>: removes those definitions. The service also removes them when the caller's connection ends.</summary>
    public static IpcMethod<SessionUnmapRequest, SessionMapResult> UnmapSession { get; } = Define<SessionUnmapRequest, SessionMapResult>(
        "service.session.unmap", IpcMethodTraits.None);

    /// <summary><c>service.share.create</c>: shares a public local-disk drive of the list on the local network.</summary>
    public static IpcMethod<LanShareRequest, LanShareResult> CreateLanShare { get; } = Define<LanShareRequest, LanShareResult>(
        "service.share.create", IpcMethodTraits.None);

    /// <summary><c>service.share.remove</c>: removes that share.</summary>
    public static IpcMethod<ServiceDriveRequest, LanShareResult> RemoveLanShare { get; } = Define<ServiceDriveRequest, LanShareResult>(
        "service.share.remove", IpcMethodTraits.None);

    /// <summary><c>service.interactions.respond</c>: the answer to a <see cref="ServiceEvents.InteractionRequested"/> event, obtained by the per-user engine from its own interaction broker.</summary>
    public static IpcMethod<InteractionResponse, EngineResult> RespondToInteraction { get; } = Define<InteractionResponse, EngineResult>(
        "service.interactions.respond", Secret);

    /// <summary>Every method that exists only on the service channel, in table order. The list is immutable.</summary>
    public static IReadOnlyList<IpcMethod> All { get; } = Registry.ToArray().AsReadOnly();

    /// <summary>
    /// The methods of the control channel the service answers unchanged for the drives it hosts: space
    /// refresh, the activity queries and actions (subscriptions included), the cache methods, and every item
    /// method. Their names, request and response types are those of <see cref="ControlMethods"/>; their
    /// progress events and the activity batches travel under their control-channel names as well.
    /// </summary>
    public static IReadOnlyList<IpcMethod> Forwarded { get; } = Array.AsReadOnly(new IpcMethod[]
    {
        ControlMethods.RefreshSpace,
        ControlMethods.SubscribeActivity, ControlMethods.UnsubscribeActivity, ControlMethods.GetActivitySnapshots,
        ControlMethods.GetTransfers, ControlMethods.GetPendingUploads, ControlMethods.CancelTransfer,
        ControlMethods.RetryUpload, ControlMethods.RetryAllUploads, ControlMethods.DiscardUpload,
        ControlMethods.SaveUploadCopy, ControlMethods.GetSaveStatus, ControlMethods.ResolveSaving,
        ControlMethods.GetCacheStatistics, ControlMethods.ListCachedFiles, ControlMethods.DeleteCache,
        ControlMethods.GetItemState, ControlMethods.GetItemMenu, ControlMethods.RunItemOperation,
        ControlMethods.RunDriveSpeedTest, ControlMethods.RunDriveFolderSpeedTest, ControlMethods.CancelDriveSpeedTest, ControlMethods.RetryDriveSpeedTestCleanup,
        ControlMethods.RefreshFolder, ControlMethods.ListTrash, ControlMethods.RunTrashAction,
        ControlMethods.ListRevisions, ControlMethods.GetObjectRetention, ControlMethods.RunRevisionAction, ControlMethods.GetItemLinks,
        ControlMethods.CreateShareLink, ControlMethods.RevokeShareLink, ControlMethods.LockItem,
        ControlMethods.UnlockItem, ControlMethods.RunCheckOutAction, ControlMethods.InvokeItemCommand,
    });

    /// <summary>Finds a method the service answers by its name on the wire: one of its own, or a forwarded one.</summary>
    /// <param name="name">The name; compared ordinally.</param>
    /// <returns>The method, or <see langword="null"/> when the service has none with that name.</returns>
    public static IpcMethod? Find(string? name)
    {
        foreach (IpcMethod candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        foreach (IpcMethod candidate in Forwarded)
        {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IpcMethod<TRequest, TResponse> Define<TRequest, TResponse>(string name, IpcMethodTraits traits)
    {
        var definition = new IpcMethod<TRequest, TResponse>(IpcChannel.Service, name) { Traits = traits };
        Registry.Add(definition);
        return definition;
    }
}

/// <summary>
/// The event table of the service channel. An event about a drive goes to the per-user engines of the
/// drive's owner and - for state changes of a public drive, which every account sees - to every attached
/// engine.
/// </summary>
public static class ServiceEvents
{
    /// <summary><c>service.status.changed</c>: the service's status changed.</summary>
    public static IpcEvent<ServiceStatus> StatusChanged { get; } = new(IpcChannel.Service, "service.status.changed");

    /// <summary><c>service.drives.changed</c>: a drive of the service's list was added, changed, removed, or changed its live state.</summary>
    public static IpcEvent<DriveChange> DriveChanged { get; } = new(IpcChannel.Service, "service.drives.changed");

    /// <summary><c>service.notices.raised</c>: a notice about a hosted drive, to be merged into the receiving engine's own notices (which gives it its sequence number there).</summary>
    public static IpcEvent<EngineNotice> NoticeRaised { get; } = new(IpcChannel.Service, "service.notices.raised");

    /// <summary><c>service.interactions.requested</c>: a hosted drive needs something done in front of the user; the receiving engine passes it to its interaction broker and answers with <see cref="ServiceMethods.RespondToInteraction"/>.</summary>
    public static IpcEvent<InteractionRequest> InteractionRequested { get; } = new(IpcChannel.Service, "service.interactions.requested");

    /// <summary><c>service.interactions.changed</c>: the state of such an interaction changed (answered elsewhere, timed out, withdrawn).</summary>
    public static IpcEvent<InteractionStatus> InteractionChanged { get; } = new(IpcChannel.Service, "service.interactions.changed");

    /// <summary><c>service.closing</c>: the last event before the service closes a connection on its own initiative.</summary>
    public static IpcEvent<ChannelClosing> Closing { get; } = new(IpcChannel.Service, "service.closing");

    /// <summary>Every event that exists only on the service channel. The forwarded methods add <see cref="ControlEvents.ActivityBatch"/>, <see cref="ControlEvents.SaveStatusChanged"/> and <see cref="ControlEvents.ItemProgress"/> under their own names. The list is immutable.</summary>
    public static IReadOnlyList<IpcEvent> All { get; } = Array.AsReadOnly(new IpcEvent[]
    {
        StatusChanged, DriveChanged, NoticeRaised, InteractionRequested, InteractionChanged, Closing,
    });
}
