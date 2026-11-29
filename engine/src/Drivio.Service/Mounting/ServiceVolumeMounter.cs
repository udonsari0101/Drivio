using Microsoft.Extensions.Logging;
using Drivio.Core.FileSystem;
using Drivio.Ipc.Messages;

namespace Drivio.Service.Mounting;

/// <summary>What the service adds to a mounter, and whether it runs as a real service.</summary>
public sealed record ServiceMounterOptions
{
    /// <summary>True when the process runs as a Windows service (session 0), so that mounts exist before anybody signs in.</summary>
    public bool RunsAsService { get; init; }

    /// <summary>True when network shares can be created (the service's rights allow it).</summary>
    public bool CanShare { get; init; } = true;
}

/// <summary>
/// The service's mounter: the driver adapter's mounter, with what the service adds around it - network shares
/// of public local disks (created after the mount, removed before the unmount) - and the capabilities of the
/// underlying mounter. In service mode that includes public network letters and public folder mounts; only
/// public local-disk letters can additionally be shared over LAN. Private linked-session letters are handled
/// by <see cref="Sessions.SessionLetterMapper"/>.
/// </summary>
public sealed class ServiceVolumeMounter : IVolumeMounter
{
    private readonly IVolumeMounter _inner;
    private readonly LanShareManager _shares;
    private readonly ServiceMounterOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the mounter.</summary>
    /// <param name="inner">The driver adapter's mounter; the service mounter owns it.</param>
    /// <param name="shares">The share manager.</param>
    /// <param name="options">The service's facts.</param>
    /// <param name="logger">The logger.</param>
    public ServiceVolumeMounter(IVolumeMounter inner, LanShareManager shares, ServiceMounterOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(shares);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _inner = inner;
        _shares = shares;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<IMountedVolume> MountedVolumes => _inner.MountedVolumes;

    /// <inheritdoc />
    public async ValueTask<MounterCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken)
    {
        MounterCapabilities inner = await _inner.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return Describe(inner, _options);
    }

    /// <summary>Turns the driver adapter's statement into the service's statement. Pure.</summary>
    /// <param name="inner">The adapter's statement.</param>
    /// <param name="options">The service's facts.</param>
    /// <returns>The service's statement.</returns>
    public static MounterCapabilities Describe(MounterCapabilities inner, ServiceMounterOptions options)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(options);
        var publicLocalLetter = new MountKind(MountTargetKind.DriveLetter, MountAppearance.LocalDisk, MountScope.Public);
        var kinds = new List<MountKindSupport>(MountKind.All.Count);
        foreach (MountKind kind in MountKind.All)
        {
            MountKindSupport own = inner.Kinds.FirstOrDefault(entry => entry.Kind == kind) ?? new MountKindSupport(kind, MountAvailability.Unsupported);
            if (kind.Scope == MountScope.Public && own.Availability == MountAvailability.RequiresService)
            {
                // A non-service adapter cannot gain global mount capability just by being wrapped here.
                // The real service-mode WinFsp adapter reports these kinds as Available itself.
                own = new MountKindSupport(kind, MountAvailability.NotImplemented,
                    "The underlying mounter is not running in machine service mode.");
            }

            kinds.Add(own);
        }

        bool publicLetters = inner.Supports(publicLocalLetter);
        return inner with
        {
            Kinds = kinds,
            CanMountBeforeSignIn = options.RunsAsService && publicLetters,
            CanShareOnLan = options.CanShare && publicLetters,
            CanMapLinkedLogonSession = options.RunsAsService,
            CanRegisterShellPresentation = inner.CanRegisterShellPresentation && !options.RunsAsService,
        };
    }

    /// <summary>
    /// Adapts a mount request to the service. Pure. A public local disk always accepts kernel-mode opens, so
    /// that it can be shared on the network later on request (<see cref="LanShareManager"/>) and not only at
    /// mount time. A service has no desktop and no user profile of its own: it registers no icon or label in
    /// its own account's settings, watches no label and closes no file-manager windows.
    /// </summary>
    /// <param name="request">The request as the engine made it.</param>
    /// <param name="options">The service's facts.</param>
    /// <returns>The request to hand to the driver's mounter.</returns>
    public static MountRequest Adapt(MountRequest request, ServiceMounterOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        MountOptions mount = request.Options;
        if (mount.Scope == MountScope.Public && mount.Appearance == MountAppearance.LocalDisk && !mount.Adapter.AllowKernelModeOpens)
        {
            mount = mount with { Adapter = mount.Adapter with { AllowKernelModeOpens = true } };
        }

        if (options.RunsAsService)
        {
            mount = mount with
            {
                Shell = mount.Shell with { Icon = null, RegisterLabel = false, WatchDisplayLabel = false, CloseExplorerWindowsOnUnmount = false },
            };
        }

        return ReferenceEquals(mount, request.Options) ? request : request with { Options = mount };
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DriveLetterInfo>> GetDriveLettersAsync(CancellationToken cancellationToken) =>
        _inner.GetDriveLettersAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<MountError?> PreflightAsync(MountRequest request, VolumeFacts? facts, CancellationToken cancellationToken) =>
        _inner.PreflightAsync(Adapt(request, _options), facts, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<MountResult> MountAsync(
        IVirtualVolume volume, MountRequest request, IProgress<MountProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(request);
        request = Adapt(request, _options);
        MountResult result = await _inner.MountAsync(volume, request, progress, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || request.Kind is not { Scope: MountScope.Public, Appearance: MountAppearance.LocalDisk })
        {
            return result;
        }

        // Every public local disk may be shared, at mount time or later on request: its share always goes before it.
        IMountedVolume mounted = result.Volume!;
        var wrapped = new SharedMountedVolume(mounted, _shares, _logger);
        if (request.Options.LanShare is not { } share)
        {
            return new MountResult { Volume = wrapped, Warnings = result.Warnings };
        }

        progress?.Report(new MountProgress(MountStage.RegisteringPresentation, "network share"));
        LanShareResult shared = _shares.Create(request.DriveId, mounted.MountPoint.RootPath, share);
        if (shared.Error is { } error)
        {
            return new MountResult { Volume = wrapped, Warnings = [.. result.Warnings, error] };
        }

        return new MountResult { Volume = wrapped, Warnings = result.Warnings };
    }

    /// <inheritdoc />
    public ValueTask<StaleMountCleanupResult> CleanupStaleMountsAsync(CancellationToken cancellationToken) =>
        _inner.CleanupStaleMountsAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _shares.RemoveAll();
        await _inner.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>A mount with a network share: the share is removed before the unmount.</summary>
    private sealed class SharedMountedVolume(IMountedVolume inner, LanShareManager shares, ILogger logger) : IMountedVolume
    {
        public Guid DriveId => inner.DriveId;

        public IVirtualVolume Volume => inner.Volume;

        public MountState State => inner.State;

        public MountPointInfo MountPoint => inner.MountPoint;

        public MountOptions Options => inner.Options;

        public DateTimeOffset MountedAt => inner.MountedAt;

        public event EventHandler<MountStateChangedEventArgs>? StateChanged
        {
            add => inner.StateChanged += value;
            remove => inner.StateChanged -= value;
        }

        public event EventHandler<DismountedEventArgs>? Dismounted
        {
            add => inner.Dismounted += value;
            remove => inner.Dismounted -= value;
        }

        public event EventHandler<DisplayLabelChangedEventArgs>? DisplayLabelChanged
        {
            add => inner.DisplayLabelChanged += value;
            remove => inner.DisplayLabelChanged -= value;
        }

        public MountStatistics GetStatistics() => inner.GetStatistics();

        public async ValueTask<UnmountResult> UnmountAsync(UnmountOptions? options, CancellationToken cancellationToken)
        {
            LanShareOptions? share = shares.GetOptions(DriveId);
            LanShareResult removed = shares.Remove(DriveId);
            UnmountResult result = await inner.UnmountAsync(options, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded && share is not null && removed.Error is null && inner.State == MountState.Mounted)
            {
                // The drive stays (in use, or the unmount failed): so does its share.
                shares.Create(DriveId, inner.MountPoint.RootPath, share);
                return result;
            }

            if (removed.Error is { } error)
            {
                logger.LogWarning("The network share of a public drive stayed after its unmount.");
                return result with { Warnings = [.. result.Warnings, error] };
            }

            return result;
        }

        public ValueTask<IReadOnlyList<SessionMapping>> RefreshSessionMappingsAsync(CancellationToken cancellationToken) =>
            inner.RefreshSessionMappingsAsync(cancellationToken);

        public ValueTask RefreshShellAsync(string? path, CancellationToken cancellationToken) => inner.RefreshShellAsync(path, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            shares.Remove(DriveId);
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
