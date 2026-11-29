using Drivio.Core.FileSystem;
using Drivio.Engine.Runtime;
using Drivio.Ipc;
using Drivio.Ipc.Messages;

namespace Drivio.Engine.ServiceBridge;

/// <summary>Combines the per-user cache with the machine service's cache of public drives.</summary>
internal sealed class HostedCacheMaintenance(ICacheMaintenance local, DriveManager drives, IForwardedService service) : ICacheMaintenance
{
    public CacheSettings Settings => local.Settings;

    public async ValueTask<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        CacheStatistics own = await local.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<Guid> hosted = drives.ServiceHostedIds();
        if (hosted.Count == 0)
        {
            return own;
        }

        CacheStatistics remote = await service.ForwardAsync(ControlMethods.GetCacheStatistics, EmptyRequest.Instance, null, cancellationToken).ConfigureAwait(false);
        HashSet<Guid> hostedIds = [.. hosted];
        return own with
        {
            Drives = [.. own.Drives.Where(drive => !hostedIds.Contains(drive.DriveId)),
                .. remote.Drives.Where(drive => hostedIds.Contains(drive.DriveId))],
        };
    }

    public async ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(Guid driveId, CancellationToken cancellationToken) =>
        drives.IsServiceHosted(driveId)
            ? (await service.ForwardAsync(ControlMethods.ListCachedFiles, new DriveRequest(driveId), null, cancellationToken).ConfigureAwait(false)).Files
            : await local.ListFilesAsync(driveId, cancellationToken).ConfigureAwait(false);

    public async ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.DriveId is { } id)
        {
            return drives.IsServiceHosted(id)
                ? await service.ForwardAsync(ControlMethods.DeleteCache, request, null, cancellationToken).ConfigureAwait(false)
                : await local.DeleteAsync(request, cancellationToken).ConfigureAwait(false);
        }

        CacheDeleteResult own = await local.DeleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (drives.ServiceHostedIds().Count == 0)
        {
            return own;
        }

        CacheDeleteResult remote = await service.ForwardAsync(ControlMethods.DeleteCache, request, null, cancellationToken).ConfigureAwait(false);
        return new CacheDeleteResult
        {
            DeletedFiles = own.DeletedFiles + remote.DeletedFiles,
            FreedBytes = own.FreedBytes + remote.FreedBytes,
            SkippedFiles = own.SkippedFiles + remote.SkippedFiles,
            FailedFiles = own.FailedFiles + remote.FailedFiles,
        };
    }
}
