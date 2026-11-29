using Drivio.Core.FileSystem;

namespace Drivio.Service.Security;

/// <summary>
/// Checks a service cache path every time a volume is created or a disconnected cache is opened. A folder
/// that was safe at settings hand-over may have been replaced before the next service start or connection.
/// </summary>
internal sealed class GuardedServiceVolumeFactory(IVirtualVolumeFactory inner, IServiceCacheFolderGuard guard) : IVirtualVolumeFactory
{
    public ValueTask<IVirtualVolumeSession> CreateAsync(VirtualVolumeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireTrustedRoot(request.Options.Cache.Directory);
        return inner.CreateAsync(request, cancellationToken);
    }

    public IDriveCacheView OpenCache(Guid driveId, VolumeCacheOptions cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        RequireTrustedRoot(cache.Directory);
        return inner.OpenCache(driveId, cache);
    }

    private void RequireTrustedRoot(string driveDirectory)
    {
        string? root = Path.GetDirectoryName(Path.GetFullPath(driveDirectory));
        if (root is null || !guard.IsTrusted(root)
            || Directory.Exists(driveDirectory) && !guard.IsTrusted(driveDirectory))
        {
            throw new VfsException(VfsStatus.AccessDenied,
                "The service cache folder is no longer an administrator-protected NTFS directory.");
        }
    }
}
