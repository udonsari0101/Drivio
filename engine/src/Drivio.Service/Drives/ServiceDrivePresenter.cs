using System.Collections.ObjectModel;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Ipc.Messages;
using Drivio.Service.Security;

namespace Drivio.Service.Drives;

/// <summary>
/// Turns what an owner's engine reports about its drives into what a caller of the service may see: the
/// definitions as stored (with the owner's own "connect at program start"), and - for callers who may not
/// manage a drive - without its connection settings and account details, which belong to the owner.
/// </summary>
/// <remarks>
/// A public drive is visible to every account of the machine (its letter, label and state); who it signs in as,
/// at which address, is the owner's business. Pure apart from reading the workspace's store view.
/// </remarks>
public static class ServiceDrivePresenter
{
    /// <summary>The entry of the service's drive list a caller receives.</summary>
    /// <param name="drive">The drive with its workspace.</param>
    /// <param name="caller">The caller.</param>
    /// <returns>The entry.</returns>
    public static ServiceDrive ToServiceDrive(HostedDrive drive, ServiceCaller caller)
    {
        ArgumentNullException.ThrowIfNull(drive);
        ArgumentNullException.ThrowIfNull(caller);
        bool manage = ServiceAuthorization.MayManage(caller, drive.OwnerSid);
        DriveDefinition stored = drive.StoredDefinition;
        DriveSnapshot visible = ForCaller(new DriveSnapshot(stored, drive.Snapshot.Status), manage);
        return new ServiceDrive
        {
            Definition = visible.Definition,
            Status = visible.Status,
            OwnerSid = drive.OwnerSid,
            CanManage = manage,
            ConnectAtBoot = BootConnector.IsBootCandidate(stored, drive.Workspace.Settings.Service.ConnectPublicDrivesAtBoot),
        };
    }

    /// <summary>A drive as the engine reports it, turned into the stored form.</summary>
    /// <param name="snapshot">The engine's snapshot.</param>
    /// <param name="store">The workspace's store view.</param>
    /// <returns>The snapshot with the stored definition.</returns>
    public static DriveSnapshot ToStored(DriveSnapshot snapshot, WorkspaceDriveStore store)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(store);
        return snapshot with { Definition = store.ToStored(snapshot.Definition) };
    }

    /// <summary>A drive change of an engine, turned into the stored form.</summary>
    /// <param name="change">The change.</param>
    /// <param name="store">The workspace's store view.</param>
    /// <returns>The change with the stored definition.</returns>
    public static DriveChange ToStored(DriveChange change, WorkspaceDriveStore store)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(store);
        return change.Drive is { } drive ? change with { Drive = ToStored(drive, store) } : change;
    }

    /// <summary>What a caller may see of a drive.</summary>
    /// <param name="snapshot">The drive in the stored form.</param>
    /// <param name="mayManage">Whether the caller may manage the drive.</param>
    /// <returns>The snapshot itself for a manager; otherwise without connection settings and account details.</returns>
    public static DriveSnapshot ForCaller(DriveSnapshot snapshot, bool mayManage)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (mayManage)
        {
            return snapshot;
        }

        return new DriveSnapshot(
            snapshot.Definition with { Settings = ReadOnlyDictionary<string, string>.Empty },
            snapshot.Status with { Account = null, Address = null, AddressIndex = null, ServerDescription = null });
    }

    /// <summary>What a caller may see of a drive change.</summary>
    /// <param name="change">The change in the stored form.</param>
    /// <param name="mayManage">Whether the caller may manage the drive.</param>
    /// <returns>The change, reduced for a caller who may not manage the drive.</returns>
    public static DriveChange ForCaller(DriveChange change, bool mayManage)
    {
        ArgumentNullException.ThrowIfNull(change);
        return mayManage || change.Drive is null ? change : change with { Drive = ForCaller(change.Drive, mayManage: false) };
    }

    /// <summary>Tells whether every attached engine receives a change, or only the engines of callers who may manage the drive.</summary>
    /// <param name="change">The change.</param>
    /// <returns>True for changes of the live state, which every account sees.</returns>
    public static bool IsForEveryone(DriveChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return change.Kind == DriveChangeKind.StatusChanged;
    }
}
