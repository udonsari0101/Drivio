using Drivio.Core.FileSystem;

namespace Drivio.Engine;

/// <summary>
/// Hands the marker source of the file-manager integration (<see cref="EngineCompositionOptions.ShellMarkerSource"/>)
/// to every volume another factory creates and turns the volume's own switch of the integration on, so that
/// whether a folder shows the marker is decided by the source at every open. A request that already carries a
/// source keeps it.
/// </summary>
internal sealed class MarkerVolumeFactory : IVirtualVolumeFactory
{
    private readonly IVirtualVolumeFactory _inner;
    private readonly IShellMarkerSource _markers;

    /// <summary>Creates the factory.</summary>
    /// <param name="inner">The factory that creates the volumes.</param>
    /// <param name="markers">The marker source.</param>
    public MarkerVolumeFactory(IVirtualVolumeFactory inner, IShellMarkerSource markers)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(markers);
        _inner = inner;
        _markers = markers;
    }

    /// <inheritdoc />
    public ValueTask<IVirtualVolumeSession> CreateAsync(VirtualVolumeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _inner.CreateAsync(
            request with
            {
                ShellMarkerSource = request.ShellMarkerSource ?? _markers,
                Options = request.Options with { ShellIntegration = request.Options.ShellIntegration with { Enabled = true } },
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public IDriveCacheView OpenCache(Guid driveId, VolumeCacheOptions cache) => _inner.OpenCache(driveId, cache);
}
