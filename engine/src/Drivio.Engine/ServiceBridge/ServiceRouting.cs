using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;

namespace Drivio.Engine.ServiceBridge;

/// <summary>
/// The decisions a per-user engine takes about the machine-wide service, as pure functions: which drives the
/// service hosts, what the machine can mount once the service's abilities are added to the engine's own, and
/// when a private drive's letter needs the service's help in another logon session.
/// </summary>
public static class ServiceRouting
{
    /// <summary>The detail of the mount kinds the service makes possible, for diagnostics.</summary>
    public const string HostedByServiceDetail = "Mounted by the background service.";

    /// <summary>Tells whether a drive belongs in the service: every public drive does, whatever its appearance.</summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for a public drive.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public static bool IsHostedByService(DriveDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Mount.Scope == MountScope.Public;
    }

    /// <summary>
    /// Combines what the engine's own mounter can do with what the service reports it can do: a public kind
    /// the engine's mounter cannot make itself but the service can is available (the service mounts it); every
    /// other kind keeps the engine's own answer. The service adds mounts before sign-in, network shares and
    /// letters in the linked logon session.
    /// </summary>
    /// <param name="local">The engine's own mounter's statement; must not be <see langword="null"/>.</param>
    /// <param name="service">The service's statement; <see langword="null"/> when no service answers.</param>
    /// <returns>The combined statement; <paramref name="local"/> itself when <paramref name="service"/> is <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="local"/> is <see langword="null"/>.</exception>
    public static MounterCapabilities Merge(MounterCapabilities local, MounterCapabilities? service)
    {
        ArgumentNullException.ThrowIfNull(local);
        if (service is null)
        {
            return local;
        }

        var kinds = new List<MountKindSupport>(MountKind.All.Count);
        foreach (MountKind kind in MountKind.All)
        {
            MountAvailability own = local.GetAvailability(kind);
            MountKindSupport? ownEntry = local.Kinds.FirstOrDefault(entry => entry.Kind == kind);
            if (kind.Scope == MountScope.Public && own != MountAvailability.Available && service.Supports(kind))
            {
                kinds.Add(new MountKindSupport(kind, MountAvailability.Available, HostedByServiceDetail));
            }
            else
            {
                kinds.Add(ownEntry ?? new MountKindSupport(kind, own));
            }
        }

        return local with
        {
            Kinds = kinds,
            CanMountBeforeSignIn = local.CanMountBeforeSignIn || service.CanMountBeforeSignIn,
            CanShareOnLan = local.CanShareOnLan || service.CanShareOnLan,
            CanMapLinkedLogonSession = local.CanMapLinkedLogonSession || service.CanMapLinkedLogonSession,
            LocalDiskVariants = local.LocalDiskVariants.Union(service.LocalDiskVariants).ToArray(),
        };
    }

    /// <summary>
    /// The machine facts with the service's presence stated honestly: <see cref="MachineFacts.ServiceAvailable"/>
    /// is true only while a service answered the handshake and is not stopping, and the mounter statement is
    /// <see cref="Merge"/>d with the service's.
    /// </summary>
    /// <param name="facts">The engine's own facts; must not be <see langword="null"/>.</param>
    /// <param name="serviceAvailable">Whether the service answers and serves this user.</param>
    /// <param name="service">The service's mounter statement, when it sent one.</param>
    /// <returns>The facts to publish.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> is <see langword="null"/>.</exception>
    public static MachineFacts Apply(MachineFacts facts, bool serviceAvailable, MounterCapabilities? service)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!serviceAvailable)
        {
            return facts with { ServiceAvailable = false };
        }

        MachineFacts updated = facts with { ServiceAvailable = true };
        return facts.Mounter is { } local ? updated with { Mounter = Merge(local, service) } : updated;
    }

    /// <summary>
    /// Tells whether a private letter mount should ask the service to define its letter in the owner's linked
    /// logon session (so that elevated programs see the drive): the mount options ask for it, the engine's own
    /// mounter could not do it, and the letter is not yet defined there.
    /// </summary>
    /// <param name="mountPoint">Where the drive was mounted; must not be <see langword="null"/>.</param>
    /// <param name="options">The mount options of the drive; must not be <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the service should be asked.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static bool NeedsLinkedSessionMapping(MountPointInfo mountPoint, MountOptions options)
    {
        ArgumentNullException.ThrowIfNull(mountPoint);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Scope != MountScope.Private || !options.Sessions.IncludeLinkedLogonSession
            || mountPoint.Letter is null || string.IsNullOrEmpty(mountPoint.DevicePath))
        {
            return false;
        }

        return !mountPoint.Sessions.Any(session => session.Kind == LogonSessionKind.Linked && session.Succeeded);
    }

    /// <summary>The error a public-drive operation reports while no service answers.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>A "mount not possible" error that names the service as the missing piece.</returns>
    public static EngineError ServiceUnavailable(Guid driveId) => new()
    {
        Kind = EngineErrorKind.MountNotPossible,
        Message = "The background service, which hosts public drives, is not installed or not running.",
        DriveId = driveId,
        Mount = new MountError
        {
            Kind = MountErrorKind.NotSupported,
            Message = "The background service is not available.",
            RequiresElevation = true,
        },
    };
}
