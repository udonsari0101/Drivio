using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Policy;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The engine's time limits and degrees of parallelism. Defaults are the documented values of the
/// contracts and of the constants table; tests shorten them.
/// </summary>
internal sealed record EngineTuning
{
    /// <summary>The defaults.</summary>
    public static EngineTuning Default { get; } = new();

    /// <summary>Drives connected at the same time at program start.</summary>
    public int StartupConnectParallelism { get; init; } = 4;

    /// <summary>Drives disconnected at the same time by "disconnect all" and at shutdown.</summary>
    public int DisconnectParallelism { get; init; } = 4;

    /// <summary>The period of the remote health check of a connected drive.</summary>
    public TimeSpan HealthCheckInterval { get; init; } = TimeSpan.FromSeconds(EngineLimits.DefaultHealthCheckIntervalSeconds);

    /// <summary>The longest a connect may take, not counting time spent waiting for the user.</summary>
    public TimeSpan ConnectWatchdog { get; init; } = DriveStateMachine.ConnectWatchdog;

    /// <summary>The longest any other row activity may take.</summary>
    public TimeSpan ActivityWatchdog { get; init; } = DriveStateMachine.ActivityWatchdog;

    /// <summary>The pause before an automatic connect attempt; the argument is the attempt number from 1.</summary>
    public Func<int, TimeSpan> RetryDelay { get; init; } = DriveStateMachine.GetRetryDelay;

    /// <summary>Authentication attempts inside one connect.</summary>
    public int AuthenticationAttempts { get; init; } = EngineLimits.AuthenticationAttemptsPerConnect;

    /// <summary>The pause between two authentication attempts.</summary>
    public TimeSpan AuthenticationRetryDelay { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.AuthenticationRetryDelayMilliseconds);

    /// <summary>The pauses before the second and third attempt of a failed session refresh.</summary>
    public IReadOnlyList<TimeSpan> SessionRefreshRetryDelays { get; init; } =
    [
        TimeSpan.FromSeconds(EngineLimits.TokenRefreshFirstRetryDelaySeconds),
        TimeSpan.FromSeconds(EngineLimits.TokenRefreshSecondRetryDelaySeconds),
    ];

    /// <summary>How often counters and speeds of a drive row are published at most.</summary>
    public TimeSpan CounterInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How often the engine status is published at most for counter changes.</summary>
    public TimeSpan StatusCounterInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The re-probe interval of the network while it is unavailable.</summary>
    public TimeSpan ConnectivityReprobeInterval { get; init; } = TimeSpan.FromSeconds(EngineLimits.ConnectivityReprobeIntervalSeconds);

    /// <summary>The deadline of an initial capacity query.</summary>
    public TimeSpan SpaceReadTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long mounting waits for that query before proceeding while it finishes in the background.</summary>
    public TimeSpan SpaceInitialWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long after a finished upload the capacity figures are read again (CR-126): uploads in a row share
    /// one read, and the storage has had a moment to count the new content.
    /// </summary>
    public TimeSpan SpaceRefreshAfterUpload { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest wait for pending uploads at shutdown.</summary>
    public TimeSpan ShutdownFlushAllowance { get; init; } = TimeSpan.FromMilliseconds(EngineLimits.ShutdownFlushAllowanceMilliseconds);
}

/// <summary>The parts every service of the engine works with.</summary>
internal sealed class EngineContext
{
    private MachineFacts _facts = MachineFacts.Unknown;
    private CapabilityProfile _profile = new(MachineFacts.Unknown);
    private ISettingsService? _settings;

    public required ILoggerFactory LoggerFactory { get; init; }

    public required TimeProvider Time { get; init; }

    public required IAppPaths Paths { get; init; }

    public required IProviderRegistry Providers { get; init; }

    public WireGuardRoutes WireGuard { get; } = new();
    private AuthenticatedDriveRoutes AuthenticatedRoutes { get; } = new();

    public async Task<IDriveTunnelLease?> AcquireDriveTunnelAsync(
        DriveDefinition definition, ProviderDescriptor descriptor, ISecretAccessor secrets, EffectiveDriveOptions? effective,
        InteractionSubject subject, bool interactive, CancellationToken cancellationToken)
    {
        if (WireGuardRoutes.Required(definition, effective))
        {
            return await WireGuard.AcquireAsync(definition, descriptor, secrets, effective, cancellationToken).ConfigureAwait(false);
        }

        DriveProxyMode mode = DriveNetworkRoutes.IsAuthenticatedTunnel(definition.Network.ProxyMode)
            ? definition.Network.ProxyMode : effective?.ProxyMode ?? DriveProxyMode.None;
        return DriveNetworkRoutes.IsAuthenticatedTunnel(mode)
            ? await AuthenticatedRoutes.AcquireAsync(this, mode, definition, descriptor, secrets, effective, subject, interactive, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>The source of the administrator machine policy; a null-returning source (permissive) by default.</summary>
    public IMachinePolicySource PolicySource { get; init; } = NullMachinePolicySource.Instance;

    public required IVolumeMounter Mounter { get; init; }

    public required IVirtualVolumeFactory VolumeFactory { get; init; }

    public required IDriveStore DriveStore { get; init; }

    public required ISecretStore Secrets { get; init; }

    /// <summary>The settings service; attached after the services that need the drive manager were built.</summary>
    public ISettingsService? Settings
    {
        get => Volatile.Read(ref _settings);
        set => Volatile.Write(ref _settings, value);
    }

    public required LockGate Lock { get; init; }

    public required NotificationCenter Notices { get; init; }

    public required InteractionBroker Broker { get; init; }

    public required ActivityService Activity { get; init; }

    public required SaveCoordinator Saves { get; init; }

    public required INetworkMonitor Network { get; init; }

    public required IFileManagerLauncher FileManager { get; init; }

    public required IProcessResolver Processes { get; init; }

    public required IProcessEnvironment Environment { get; init; }

    public required EngineTuning Tuning { get; init; }

    public required string ProductVersion { get; init; }

    public required bool InProcess { get; init; }

    /// <summary>Only public-scope drives may run in a machine-service workspace.</summary>
    public bool ServiceWorkspace { get; init; }

    /// <summary>True to skip the connects at program start (<c>--no-autoconnect</c>).</summary>
    public bool NoAutoConnect { get; init; }

    /// <summary>
    /// Tells whether the Explorer extension is registered for the current user (CR-135); <see langword="null"/>
    /// when the engine is not told (the facts then say it is not).
    /// </summary>
    public Func<bool>? ShellExtensionRegistered { get; init; }

    /// <summary>
    /// Adds what the optional machine-wide service contributes to the machine facts (CR-131): its presence and
    /// the mount kinds it makes possible; <see langword="null"/> while the engine is not attached to a service.
    /// </summary>
    public Func<MachineFacts, MachineFacts>? ServiceFacts { get; set; }

    /// <summary>
    /// The machine-wide service's host of the user's public drives (CR-131); <see langword="null"/> while the
    /// engine is not attached to a service (an engine in the user interface's process, tests).
    /// </summary>
    public Drivio.Engine.ServiceBridge.IPublicDriveHost? PublicDrives { get; set; }

    /// <summary>The texts the engine shows itself (sign-in landing page, session-end reason); English until the settings are attached.</summary>
    public Drivio.Engine.Settings.EngineTexts Texts { get; set; } = Drivio.Engine.Settings.EngineTexts.English;

    /// <summary>The settings in force; the defaults until the settings service is attached.</summary>
    public AppSettings CurrentSettings => Settings?.Current ?? AppSettings.Default;

    /// <summary>The machine facts in force.</summary>
    public MachineFacts Facts => Volatile.Read(ref _facts);

    /// <summary>The capability profile of <see cref="Facts"/>.</summary>
    public CapabilityProfile Profile => Volatile.Read(ref _profile);

    /// <summary>Replaces the machine facts.</summary>
    public void SetFacts(MachineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        Volatile.Write(ref _profile, new CapabilityProfile(facts));
        Volatile.Write(ref _facts, facts);
    }

    /// <summary>The cache settings in force, with the default root filled in.</summary>
    public CacheSettings GetCacheSettings() => CurrentSettings.Cache.ToCacheSettings(Paths.DefaultCacheRoot);

    /// <summary>The context of the runtime mapper for one drive.</summary>
    public DriveRuntimeContext CreateRuntimeContext(ProviderDescriptor? descriptor, Drivio.Core.Storage.ProviderInfo? provider, EffectiveDriveOptions? effective,
        DriveIconOptions? icon = null)
    {
        AppSettings settings = CurrentSettings;
        bool darkIcon = UseDarkIconVariant(settings.Appearance.Theme);
        return new DriveRuntimeContext
        {
            Settings = settings,
            CacheRootDirectory = Paths.GetCacheRoot(settings.Cache.Folder),
            WindowsUserName = Environment.UserName,
            Descriptor = descriptor,
            Provider = provider,
            Effective = effective,
            StorageIcon = ResolveMountedIcon(descriptor, darkIcon, icon),
            UseDarkIconVariant = darkIcon,
        };
    }

    internal static bool UseDarkIconVariant(AppTheme theme)
    {
        if (theme != AppTheme.System)
        {
            return theme == AppTheme.Dark;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int value || value == 0;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    internal static DriveIcon? ResolveMountedIcon(ProviderDescriptor? descriptor, bool useDarkTheme, DriveIconOptions? icon)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        (string key, bool dark) = StorageIconCatalog.ResolveSelection(descriptor, icon, useDarkTheme);
        var version = typeof(EngineContext).Assembly.GetName().Version!.ToString(3);
        string iconRoot = Path.Combine(AppContext.BaseDirectory, "storage-icons");
        if (key != StorageIconCatalog.DrivioDriveKey)
        {
            string theme = dark ? "dark" : "light";
            string storagePath = Path.Combine(iconRoot, theme, $"{key}.{version}.ico");
            if (File.Exists(storagePath))
            {
                return new DriveIcon(storagePath);
            }
        }

        string path = Path.Combine(iconRoot, $"drivio-drive.{version}.ico");
        if (File.Exists(path))
        {
            return new DriveIcon(path);
        }

        path = Path.Combine(AppContext.BaseDirectory, "drivio-drive.ico");
        return File.Exists(path) ? new DriveIcon(path) : null;
    }

    /// <summary>The application's secrets.</summary>
    public ISecretAccessor ApplicationSecrets => Secrets.GetApplicationSecrets();
}
