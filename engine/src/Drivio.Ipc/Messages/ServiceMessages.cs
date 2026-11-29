using System.Text.Json.Serialization;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;

namespace Drivio.Ipc.Messages;

/// <summary>The hello of the service channel.</summary>
/// <param name="Protocol">The protocol name; <see cref="IpcProtocol.ServiceProtocol"/>.</param>
/// <param name="ProtocolVersion">The protocol version the client speaks.</param>
/// <param name="Client">The description of the calling per-user engine: its product version, process and session. The service does not trust it for identity; it reads the caller's Windows user and session from the connection.</param>
/// <param name="EngineInstanceId">The instance id of the calling engine.</param>
public sealed record ServiceHelloRequest(string Protocol, int ProtocolVersion, EngineClientInfo Client, Guid EngineInstanceId);

/// <summary>What stays the same for the lifetime of one run of the service.</summary>
public sealed record ServiceInfo
{
    /// <summary>Identifies this start of the service.</summary>
    public required Guid InstanceId { get; init; }

    /// <summary>The service's product version.</summary>
    public required string ProductVersion { get; init; }

    /// <summary>The protocol version the service speaks.</summary>
    public int ProtocolVersion { get; init; } = IpcProtocol.Version;

    /// <summary>When the service started (UTC).</summary>
    public DateTimeOffset StartedUtc { get; init; }
}

/// <summary>A snapshot of the service.</summary>
public sealed record ServiceStatus
{
    /// <summary>How far the service is.</summary>
    public EngineReadyState State { get; init; }

    /// <summary>What the service can mount: the public mount kinds, mounts before sign-in, network shares, letters in other logon sessions.</summary>
    public MounterCapabilities? Capabilities { get; init; }

    /// <summary>What stands in the way of mounting anything. Never <see langword="null"/>.</summary>
    public IReadOnlyList<EngineError> Problems { get; init; } = [];

    /// <summary>The number of drives in the service's list.</summary>
    public int DriveCount { get; init; }

    /// <summary>The number of those that are connected.</summary>
    public int ConnectedDriveCount { get; init; }

    /// <summary>True when the service has finished connecting the drives marked "connect at boot" after its start.</summary>
    public bool BootConnectCompleted { get; init; }

    /// <summary>When the snapshot was taken (UTC).</summary>
    public DateTimeOffset AsOfUtc { get; init; }
}

/// <summary>The answer to the hello of the service channel.</summary>
public sealed record ServiceHandshake
{
    /// <summary>Why the caller is not served; <see langword="null"/> when it is.</summary>
    public IpcError? Error { get; init; }

    /// <summary>The service's description.</summary>
    public required ServiceInfo Service { get; init; }

    /// <summary>The service's status; <see langword="null"/> when the caller is refused.</summary>
    public ServiceStatus? Status { get; init; }

    /// <summary>The Windows user the service identified the caller as (security identifier in text form), taken from the connection, never from the request.</summary>
    public string? CallerSid { get; init; }

    /// <summary>The Windows session the service identified the caller in.</summary>
    public int CallerSessionId { get; init; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    [JsonIgnore]
    public bool Accepted => Error is null;
}

/// <summary>One drive of the service's list: a public drive the service hosts, and - when so marked - connects when Windows starts.</summary>
public sealed record ServiceDrive
{
    /// <summary>The drive's definition (public scope).</summary>
    public required DriveDefinition Definition { get; init; }

    /// <summary>Its live state.</summary>
    public required DriveStatus Status { get; init; }

    /// <summary>The Windows user who registered the drive (security identifier in text form). Only that user and administrators may change or remove it.</summary>
    public required string OwnerSid { get; init; }

    /// <summary>True when the caller may change, connect, disconnect and remove the drive.</summary>
    public bool CanManage { get; init; }

    /// <summary>True when the service connects the drive at its own start, before anybody signs in.</summary>
    public bool ConnectAtBoot { get; init; }
}

/// <summary>A request for the service's drive list.</summary>
/// <param name="OwnOnly">Only the drives the caller registered.</param>
public sealed record ServiceDrivesRequest(bool OwnOnly = false);

/// <summary>The service's drive list.</summary>
/// <param name="Drives">The drives, in the order they were registered.</param>
public sealed record ServiceDrivesResponse(IReadOnlyList<ServiceDrive> Drives);

/// <summary>
/// The settings a per-user engine hands to the service so that the service can run that user's public
/// drives the way the user configured the application: proxy, cache behaviour, application registrations,
/// upload behaviour, logging, and the master switch for boot-time connections. Confidential: it carries the
/// application-level secrets those settings refer to.
/// </summary>
/// <param name="Settings">The user's settings document.</param>
/// <param name="ApplicationSecrets">The application-level secrets the settings refer to (proxy password, secrets of application registrations); never the lock's entries. <see langword="null"/> leaves the service's copies as they are.</param>
public sealed record ServiceSettingsRequest(AppSettings Settings, DriveSecrets? ApplicationSecrets = null);

/// <summary>A request to register a public drive with the service, or to replace its registration. Confidential.</summary>
/// <param name="Definition">The drive; its scope must be public.</param>
/// <param name="Secrets">The drive's secrets, by the rules of <see cref="DriveSecrets"/>; the service keeps them in a machine-wide protected store of its own.</param>
public sealed record PutServiceDriveRequest(DriveDefinition Definition, DriveSecrets? Secrets = null);

/// <summary>A request to connect a drive of the service's list on behalf of the caller's session.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Options">How; <see langword="null"/> for the defaults. Interactions the connect needs are raised to the calling engine.</param>
public sealed record ServiceConnectRequest(Guid DriveId, DriveConnectOptions? Options = null);

/// <summary>A request to disconnect a drive of the service's list.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Options">How; <see langword="null"/> for the defaults.</param>
public sealed record ServiceDisconnectRequest(Guid DriveId, DriveDisconnectOptions? Options = null);

/// <summary>
/// A request to make the drive letter of a private drive - whose file system runs in the caller's engine -
/// visible in logon sessions the caller cannot reach itself: the same user's other logon session (elevated
/// programs), as the caller's own mount options ask for.
/// </summary>
public sealed record SessionMapRequest
{
    /// <summary>The drive.</summary>
    public required Guid DriveId { get; init; }

    /// <summary>The drive letter, upper case.</summary>
    public required char Letter { get; init; }

    /// <summary>The Windows device path the letter must lead to, as the caller's mounter reported it (<see cref="MountPointInfo.DevicePath"/>). The service defines the letter only when the path names a volume of the product's driver that the caller's process serves.</summary>
    public required string DevicePath { get; init; }

    /// <summary>Which sessions, and whether an existing definition that already points at the volume is accepted.</summary>
    public SessionMappingOptions Options { get; init; } = new();
}

/// <summary>A request to remove the definitions a <see cref="SessionMapRequest"/> created.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Letter">The drive letter, upper case.</param>
public sealed record SessionUnmapRequest(Guid DriveId, char Letter);

/// <summary>The answer to a session mapping request.</summary>
public sealed record SessionMapResult
{
    /// <summary>Why nothing was done; <see langword="null"/> when the request was carried out (single sessions may still have failed, see <see cref="Mappings"/>).</summary>
    public MountError? Error { get; init; }

    /// <summary>One entry per logon session the letter was defined in, removed from, or attempted for. Never <see langword="null"/>.</summary>
    public IReadOnlyList<SessionMapping> Mappings { get; init; } = [];
}

/// <summary>A request to share a public local-disk drive of the service's list on the local network.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="Options">The share's name, description and connection limit.</param>
public sealed record LanShareRequest(Guid DriveId, LanShareOptions Options);

/// <summary>The answer to creating or removing a network share.</summary>
/// <param name="Error">Why it failed; <see langword="null"/> on success.</param>
/// <param name="SharePath">The network name of the share (<c>\\computer\share</c>) after it was created; <see langword="null"/> otherwise.</param>
public sealed record LanShareResult(MountError? Error = null, string? SharePath = null);

/// <summary>A request about one drive of the service's list.</summary>
/// <param name="DriveId">The drive.</param>
/// <param name="DiscardPendingUploads">For a removal: remove the drive even when its cache holds changes that were never uploaded.</param>
public sealed record ServiceDriveRequest(Guid DriveId, bool DiscardPendingUploads = false);
