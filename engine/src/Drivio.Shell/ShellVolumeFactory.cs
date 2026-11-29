using Drivio.Core.FileSystem;

namespace Drivio.Shell;

/// <summary>
/// A volume factory that hands the marker source of the file-manager integration to every volume another
/// factory creates, so that the drives' folders can carry the marker file (<see cref="EngineLimits.ShellMarkerFileName"/>).
/// </summary>
/// <remarks>
/// <para>The marker of a drive is then present exactly while the marker source publishes the drive - that is,
/// while the drive's shell pipe listens (<see cref="ShellChannelHost"/>). The volume's own switch
/// (<see cref="ShellIntegrationOptions.Enabled"/>) is therefore turned on for every volume: whether a folder
/// shows a marker is decided at every open by the source, so that switching the integration on or off in the
/// settings takes effect on connected drives at once, without a reconnect.</para>
/// <para>A request that already carries a marker source keeps it. Everything else of the request is passed on
/// unchanged.</para>
/// </remarks>
public sealed class ShellVolumeFactory : IVirtualVolumeFactory
{
    private readonly IVirtualVolumeFactory _inner;
    private readonly IShellMarkerSource _markers;

    /// <summary>Creates the factory.</summary>
    /// <param name="inner">The factory that creates the volumes; must not be <see langword="null"/>.</param>
    /// <param name="markers">The marker source to hand to the volumes; must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public ShellVolumeFactory(IVirtualVolumeFactory inner, IShellMarkerSource markers)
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
        VirtualVolumeRequest decorated = request with
        {
            ShellMarkerSource = request.ShellMarkerSource ?? _markers,
            Options = request.Options with
            {
                ShellIntegration = request.Options.ShellIntegration with { Enabled = true },
            },
        };

        return _inner.CreateAsync(decorated, cancellationToken);
    }

    /// <inheritdoc />
    public IDriveCacheView OpenCache(Guid driveId, VolumeCacheOptions cache) => _inner.OpenCache(driveId, cache);
}
