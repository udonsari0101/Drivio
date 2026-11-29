using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Core.Policy;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;

namespace Drivio.Engine.Settings;

/// <summary>
/// The application settings of the engine: holds the document in force, validates and stores every change
/// through the settings store, applies the side effects, announces the change, and serves language, font,
/// proxy, browser, start-up and update questions to every client (<see cref="IEngineSettingsService"/>).
/// </summary>
/// <remarks>
/// <para><b>Start.</b> <see cref="InitializeAsync"/> reads the stored document once (migrating and
/// repairing it), reconciles the current user's start-up entry, reads the configured language file, and
/// starts the automatic update check when the user asked for one. Until then the defaults are in force.</para>
/// <para><b>Lock.</b> The application lock attaches itself (<see cref="AttachLock"/>). While it is engaged,
/// every change answers <see cref="SettingsUpdateOutcome.Locked"/>, reads yield the document the clients
/// last obtained while the application was open (or the defaults), the members whose result cannot express
/// a refusal throw <see cref="EngineException"/> of kind <see cref="EngineErrorKind.AppLocked"/>, and no
/// change event is delivered; when it opens, one <see cref="ISettingsService.Changed"/> event tells the
/// document in force. The engine itself reads the real document through <see cref="EffectiveSettings"/>.</para>
/// <para><b>Side effects</b> of an applied change, in this order: the start-up entry (only when
/// <see cref="GeneralSettings.StartWithWindows"/> changed), the file encryption of the cache root (when it
/// was switched on), the schedule of the automatic update check, and the engine's own effects
/// (<see cref="ISettingsSideEffects"/>). A failure is logged and raised as an
/// <see cref="EngineNoticeKind.SettingsSideEffectFailed"/> notice; it does not undo the change.</para>
/// <para><b>Threading.</b> Thread-safe. Changes are serialised; events are raised in the order of the
/// changes, on the thread that made the change. Handler exceptions are logged and do not disturb the
/// service.</para>
/// </remarks>
public sealed partial class SettingsService : IEngineSettingsService, IAsyncDisposable
{
    private readonly ISettingsStore _store;
    private readonly ISecretStore _secrets;
    private readonly IAppPaths _paths;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly IAutostartRegistration _autostart;
    private readonly IUpdateChecker _updateChecker;
    private readonly ISystemProxyReader _systemProxy;
    private readonly IInstalledBrowserSource _browsers;
    private readonly IProxyProbe _proxyProbe;
    private readonly ILanguageFileLoader _languageFiles;
    private readonly ISettingsSideEffects? _sideEffects;
    private readonly IEngineNoticeSink _notices;
    private readonly IMachinePolicySource _policySource;
    private readonly TimeSpan _firstUpdateCheckDelay;
    private readonly IDisposable? _ownedUpdateChecker;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _viewSync = new();

    private volatile AppSettings _current = AppSettings.Default;
    private AppSettings _unrestricted = AppSettings.Default;
    private MachinePolicy? _appliedPolicy;
    private AppSettings? _lockedView;
    private bool _servedWhileOpen;
    private IAppLock? _lock;
    private bool _disposed;
    private int _disposedFlag;
    private Task _automaticCheck = Task.CompletedTask;

    /// <summary>Creates the service. The defaults are in force until <see cref="InitializeAsync"/> has run.</summary>
    /// <param name="store">The settings store; must not be <see langword="null"/>.</param>
    /// <param name="secrets">The secret store, for the application's secrets; must not be <see langword="null"/>.</param>
    /// <param name="paths">The path layout, for the default cache root; must not be <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory; must not be <see langword="null"/>.</param>
    /// <param name="options">The collaborators; <see langword="null"/> for the implementations of this build.</param>
    public SettingsService(
        ISettingsStore store, ISecretStore secrets, IAppPaths paths, ILoggerFactory loggerFactory, SettingsServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        options ??= new SettingsServiceOptions();

        _store = store;
        _secrets = secrets;
        _paths = paths;
        _logger = loggerFactory.CreateLogger<SettingsService>();
        _time = options.TimeProvider ?? TimeProvider.System;
#if WINDOWS
        _autostart = options.Autostart ?? (AppPathLayout.IsPortableMode(
                Environment.GetEnvironmentVariable(AppPathLayout.PortableModeEnvironmentVariable))
            ? new AutostartUnavailable()
            : RegistryAutostartRegistration.ForCurrentInstallation());
#else
        var desktop = new PosixDesktopSettings();
        _autostart = options.Autostart ?? desktop;
#endif
        if (options.UpdateChecker is { } checker)
        {
            _updateChecker = checker;
        }
        else
        {
            var owned = new ReleaseFeedUpdateChecker(
                new ReleaseFeedOptions
                {
                    FeedAddress = () => ReleaseFeedOptions.Resolve(_current.Update.FeedAddress),
                    IncludePrereleases = () => _current.Update.IncludePrereleases,
                },
                logger: loggerFactory.CreateLogger<ReleaseFeedUpdateChecker>());
            _updateChecker = owned;
            _ownedUpdateChecker = owned;
        }

#if WINDOWS
        _systemProxy = options.SystemProxy ?? new RegistrySystemProxyReader();
        _browsers = options.Browsers ?? new RegistryBrowserSource(loggerFactory.CreateLogger<RegistryBrowserSource>());
#else
        _systemProxy = options.SystemProxy ?? desktop;
        _browsers = options.Browsers ?? desktop;
#endif
        _proxyProbe = options.ProxyProbe ?? new ProxyProbe(logger: loggerFactory.CreateLogger<ProxyProbe>());
        _languageFiles = options.LanguageFiles ?? new JsonLanguageFileLoader();
        _sideEffects = options.SideEffects;
        _notices = options.Notices ?? NullEngineNoticeSink.Instance;
        _policySource = options.MachinePolicySource ?? NullMachinePolicySource.Instance;
        _firstUpdateCheckDelay = options.FirstAutomaticUpdateCheckDelay < TimeSpan.Zero ? TimeSpan.Zero : options.FirstAutomaticUpdateCheckDelay;
    }

    /// <inheritdoc />
    public event EventHandler<AppSettingsChangedEventArgs>? Changed;

    /// <inheritdoc />
    public event EventHandler<EngineEventArgs<PresentationSettings>>? PresentationChanged;

    /// <inheritdoc />
    /// <remarks>While the application is locked: the document the clients last obtained while it was open, or the defaults.</remarks>
    public AppSettings Current
    {
        get
        {
            lock (_viewSync)
            {
                if (IsLocked)
                {
                    return _lockedView ?? AppSettings.Default;
                }

                _servedWhileOpen = true;
                return _current;
            }
        }
    }

    /// <summary>
    /// The settings in force, also while the application is locked. For the engine's own decisions (cache
    /// values of a connecting drive, proxy, lock options); never handed to a client while locked.
    /// </summary>
    public AppSettings EffectiveSettings => _current;

    /// <summary>Applies a changed machine policy without rewriting the user's stored cache preferences.</summary>
    internal async ValueTask ApplyMachinePolicyAsync(MachinePolicy? policy, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings previous = _current;
            _appliedPolicy = policy;
            AppSettings next = ApplyCachePolicy(_unrestricted, policy);
            SettingsSections changed = next.GetChangedSections(previous);
            if (changed == SettingsSections.None)
            {
                return;
            }

            _current = next;
            await RunSideEffectsAsync(previous, next, changed).ConfigureAwait(false);
            RaiseChanged(new AppSettingsChangedEventArgs(previous, next, changed));
        }
        finally
        {
            _gate.Release();
        }
    }

    private static AppSettings ApplyCachePolicy(AppSettings settings, MachinePolicy? policy) => settings with
    {
        Cache = settings.Cache with
        {
            ReadLifetimeSeconds = policy?.ForceReadCacheLifetimeSeconds ?? settings.Cache.ReadLifetimeSeconds,
            WriteLifetimeSeconds = policy?.ForceWriteCacheLifetimeSeconds ?? settings.Cache.WriteLifetimeSeconds,
        },
    };

    private static AppSettings RestoreLockedCacheChoices(AppSettings candidate, AppSettings stored, MachinePolicy? policy) => candidate with
    {
        Cache = candidate.Cache with
        {
            ReadLifetimeSeconds = policy?.ForceReadCacheLifetimeSeconds is not null
                ? stored.Cache.ReadLifetimeSeconds : candidate.Cache.ReadLifetimeSeconds,
            WriteLifetimeSeconds = policy?.ForceWriteCacheLifetimeSeconds is not null
                ? stored.Cache.WriteLifetimeSeconds : candidate.Cache.WriteLifetimeSeconds,
        },
    };

    /// <summary>
    /// Reads the stored settings and puts them in force: migrates an older document (and stores it once in
    /// the current schema), repairs invalid values, creates the cache root for the current user when it is
    /// missing, reconciles the start-up entry, reads the configured language file, and schedules the automatic
    /// update check.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// What the store found. The engine raises <see cref="EngineNoticeKind.ConfigurationRecovered"/> from it
    /// when the document could not be used (<see cref="SettingsStoreLoadResult.Error"/> with a source other
    /// than the document).
    /// </returns>
    public async ValueTask<SettingsStoreLoadResult> InitializeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SettingsStoreLoadResult loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        AppSettings settings = SettingsRepair.RevertInvalid(loaded.Settings, AppSettings.Default, out IReadOnlyList<string> reverted)
            with { SchemaVersion = SettingsSchema.CurrentVersion };
        if (reverted.Count > 0)
        {
            _logger.LogWarning("Settings with invalid values were reset to their defaults: {Keys}.", string.Join(", ", reverted));
        }

        if (loaded.MigratedFromVersion is { } from)
        {
            StoreError? error = await _store.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
            if (error is null)
            {
                _logger.LogInformation("The settings were migrated from schema version {From} and stored once.", from);
            }
            else
            {
                _logger.LogWarning("The migrated settings could not be stored ({Kind}); they are migrated again at the next start.", error.Kind);
            }
        }

        if (loaded.Source != StoreLoadSource.File && loaded.Error is not null)
        {
            _logger.LogWarning("The settings document could not be used ({Kind}); the settings came from {Source}.", loaded.Error.Kind, loaded.Source);
        }

        PrepareCacheRoot(settings.Cache);

        try
        {
            AutostartState state = _autostart.GetState();
            if (loaded.Source == StoreLoadSource.Empty && _autostart.InstalledDefault is { } installedDefault)
            {
                // Use the installer's choice only for new profiles. Keep the existing entry when a saved document could not be read.
                settings = settings with
                {
                    General = settings.General with { StartWithWindows = state != AutostartState.NotRegistered || (loaded.Error is null && installedDefault) },
                };
            }

            if (_autostart.IsSupported && settings.General.StartWithWindows
                && (state == AutostartState.NotRegistered
                    || (state == AutostartState.Enabled && _autostart.NeedsRepair)))
            {
                _autostart.SetEnabled(true);
            }
            else if (_autostart.IsSupported && !settings.General.StartWithWindows && state != AutostartState.NotRegistered)
            {
                _autostart.SetEnabled(false);
            }
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
        {
            _logger.LogError(exception, "The start-up entry could not be reconciled.");
            RaiseSideEffectFailed(SettingKeys.StartWithWindows);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _unrestricted = settings;
            _appliedPolicy = _policySource.Load();
            _current = ApplyCachePolicy(settings, _appliedPolicy);
            await LoadConfiguredLanguageFileAsync(settings, cancellationToken).ConfigureAwait(false);
            UpdatePresentation();
            ScheduleAutomaticUpdateCheck();
        }
        finally
        {
            _gate.Release();
        }

        return loaded;
    }

    /// <summary>
    /// Connects the application lock: from now on its state decides what is refused, and its transitions
    /// freeze and release the clients' view of the settings. Called once by the lock itself.
    /// </summary>
    /// <param name="appLock">The lock; must not be <see langword="null"/>.</param>
    /// <exception cref="InvalidOperationException">A lock is attached already.</exception>
    public void AttachLock(IAppLock appLock)
    {
        ArgumentNullException.ThrowIfNull(appLock);
        lock (_viewSync)
        {
            if (_lock is not null)
            {
                throw new InvalidOperationException("An application lock is attached already.");
            }

            _lock = appLock;
            if (appLock.Status.IsLocked)
            {
                _lockedView = _servedWhileOpen ? _current : AppSettings.Default;
            }
        }

        appLock.Changed += OnLockChanged;
    }

    /// <inheritdoc />
    public ValueTask<AppSettings> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Current);
    }

    /// <inheritdoc />
    public async ValueTask<SettingsUpdateResult> UpdateAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return Outcome(SettingsUpdateOutcome.Locked);
            }

            if (settings.Revision != _current.Revision)
            {
                return Outcome(SettingsUpdateOutcome.RevisionConflict);
            }

            return await ApplyCoreAsync(settings, allowLockChange: false, onApplied: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<SettingsUpdateResult> UpdateSectionsAsync(AppSettings settings, SettingsSections sections, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return Outcome(SettingsUpdateOutcome.Locked);
            }

            AppSettings merged = MergeSections(_current, SettingsRepair.Normalize(settings), sections);
            return await ApplyCoreAsync(merged, allowLockChange: false, onApplied: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<SettingsUpdateResult> ResetSectionsAsync(SettingsSections sections, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return Outcome(SettingsUpdateOutcome.Locked);
            }

            // The lock section returns to its defaults except for whether a PIN is set.
            AppSettings defaults = AppSettings.Default with { Lock = new LockSettings { Enabled = _current.Lock.Enabled } };
            AppSettings merged = MergeSections(_current, defaults, sections);
            return await ApplyCoreAsync(merged, allowLockChange: false, onApplied: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<SettingsUpdateOutcome> SetSecretAsync(string secretKey, string? value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secretKey);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLocked)
            {
                return SettingsUpdateOutcome.Locked;
            }

            if (!IsManagedSecretKey(secretKey))
            {
                _logger.LogWarning("Refused to store the application secret {Key}: not a key this service manages.", secretKey);
                return SettingsUpdateOutcome.NotAllowed;
            }

            try
            {
                _secrets.Set(SecretScope.Application, secretKey, value);
            }
            catch (SecretStoreException exception)
            {
                _logger.LogError("The application secret {Key} could not be stored ({Kind}).", secretKey, exception.Kind);
                return SettingsUpdateOutcome.StoreFailed;
            }

            if (string.IsNullOrEmpty(value))
            {
                _logger.LogInformation("Removed the application secret {Key}.", secretKey);
            }
            else
            {
                _logger.LogInformation("Stored the application secret {Key}.", secretKey);
            }

            return SettingsUpdateOutcome.Applied;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlySet<string>> GetStoredSecretKeysAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfLocked();
        IReadOnlySet<string> keys;
        try
        {
            keys = _secrets.GetKeys(SecretScope.Application);
        }
        catch (SecretStoreException exception)
        {
            throw new EngineException(EngineError.Create(EngineErrorKind.SecretStoreFailed, "The application's secrets could not be read."), exception);
        }

        return ValueTask.FromResult<IReadOnlySet<string>>(keys.Where(key => !AppSecretKeys.IsLockKey(key)).ToHashSet(StringComparer.Ordinal));
    }

    /// <inheritdoc />
    public async ValueTask<ProxyEndpoint?> ReadSystemProxyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfLocked();
        return await Task.Run(_systemProxy.ReadSystemProxy, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProxyCheckResult> CheckProxyAsync(ProxyEndpoint endpoint, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfLocked();

        IReadOnlyList<SettingValidationError> problems = AppSettingsValidator.ValidateEndpoint(
            endpoint, SettingKeys.ProxyHost, SettingKeys.ProxyPort, SettingKeys.ProxyUser, SettingKeys.ProxyKeyFile);
        if (endpoint.Kind == ProxyKind.None || problems.Count > 0 || !endpoint.IsConfigured)
        {
            return new ProxyCheckResult
            {
                Reachable = false,
                FailureKey = SettingsStringKeys.Proxy.ErrorUnreachable,
                Detail = "The proxy settings are incomplete.",
            };
        }

        IReadOnlyDictionary<string, string> stored = ReadApplicationSecrets();
        ProviderProxy proxy = endpoint.ToProviderProxy(
            password ?? stored.GetValueOrDefault(AppSecretKeys.ProxyPassword),
            stored.GetValueOrDefault(AppSecretKeys.ProxyPrivateKey),
            stored.GetValueOrDefault(AppSecretKeys.ProxyKeyPassphrase))!;
        ProxyCheckResult result = await _proxyProbe.ProbeAsync(proxy, cancellationToken).ConfigureAwait(false);
        if (endpoint.Kind == ProxyKind.SshTunnel && result.Reachable)
        {
            // The check reads the SSH server's greeting only; it does not sign in, so the credentials are unproven.
            result = result with { CredentialsVerified = false, NoteKey = SettingsStringKeys.Proxy.CredentialsNotChecked };
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<InstalledBrowser>> GetInstalledBrowsersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfLocked();
        IReadOnlyList<InstalledBrowser> browsers = await Task.Run(_browsers.GetBrowsers, cancellationToken).ConfigureAwait(false);
        return
        [
            .. browsers
                .Where(browser => browser is not null)
                .OrderByDescending(browser => browser.IsSystemDefault)
                .ThenBy(browser => browser.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(browser => browser.Id, StringComparer.Ordinal),
        ];
    }

    /// <inheritdoc />
    public ValueTask<AutostartState> GetAutostartStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfLocked();
        return ValueTask.FromResult(_autostart.GetState());
    }

    /// <summary>
    /// The application's proxy as providers receive it, with its credentials from the secret store.
    /// </summary>
    /// <param name="targetHost">The host a connection goes to, for the bypass rules; <see langword="null"/> skips them.</param>
    /// <returns><see langword="null"/> (direct connection) when no proxy is configured or the host is exempt; otherwise the proxy.</returns>
    public ProviderProxy? GetApplicationProxy(string? targetHost = null)
    {
        AppSettings settings = _current;
        if (!settings.Proxy.IsConfigured || (targetHost is not null && settings.Proxy.ShouldBypass(targetHost)))
        {
            return null;
        }

        IReadOnlyDictionary<string, string> stored = ReadApplicationSecrets();
        return settings.Proxy.Server.ToProviderProxy(
            stored.GetValueOrDefault(AppSecretKeys.ProxyPassword),
            stored.GetValueOrDefault(AppSecretKeys.ProxyPrivateKey),
            stored.GetValueOrDefault(AppSecretKeys.ProxyKeyPassphrase));
    }

    /// <summary>
    /// The proxy a drive's provider connects through: the drive's own proxy, the application's proxy (with
    /// its bypass rules), or none, with the credentials of the owning scope (<see cref="DriveRuntimeMapper.ResolveProxy"/>).
    /// </summary>
    /// <param name="definition">The drive; must not be <see langword="null"/>.</param>
    /// <param name="effective">The effective options of the connection; <see langword="null"/> uses the stored proxy mode.</param>
    /// <param name="targetHost">The host the drive connects to; <see langword="null"/> skips the bypass rules.</param>
    /// <returns>The proxy, or <see langword="null"/> for a direct connection.</returns>
    public ProviderProxy? ResolveDriveProxy(DriveDefinition definition, EffectiveDriveOptions? effective = null, string? targetHost = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return DriveRuntimeMapper.ResolveProxy(
            definition,
            _current,
            _secrets.GetApplicationSecrets(),
            _secrets.GetDriveSecrets(definition.Id),
            effective,
            targetHost);
    }

    /// <summary>
    /// Stops the automatic update check, waits for a check that is running and for a change that is being
    /// stored, and detaches from the lock. Nothing is written after it returned.
    /// </summary>
    /// <returns>A task that completes when the service has stopped writing.</returns>
    public async ValueTask DisposeAsync()
    {
        Task running;
        lock (_viewSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Volatile.Write(ref _disposedFlag, 1);
            _updateTimer?.Dispose();
            _updateTimer = null;
            running = _automaticCheck;
        }

        if (_lock is { } appLock)
        {
            appLock.Changed -= OnLockChanged;
        }

        // The automatic check catches its own failures; a change in progress finishes its write before the gate opens.
        await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Release();
        _ownedUpdateChecker?.Dispose();
    }

    /// <summary>Sets <see cref="LockSettings.Enabled"/>: the one change only the application lock may make, also while locked.</summary>
    internal async ValueTask<SettingsUpdateResult> SetLockEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings candidate = _current with { Lock = _current.Lock with { Enabled = enabled } };
            return await ApplyCoreAsync(candidate, allowLockChange: true, onApplied: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsLocked => _lock?.Status.IsLocked == true;

    /// <summary>Validates, stores and announces a candidate document. The gate is held by the caller.</summary>
    private async ValueTask<SettingsUpdateResult> ApplyCoreAsync(
        AppSettings candidate, bool allowLockChange, Action? onApplied, CancellationToken cancellationToken)
    {
        AppSettings current = _current;
        candidate = SettingsRepair.Normalize(candidate);
        candidate = RestoreLockedCacheChoices(candidate, _unrestricted, _appliedPolicy);
        AppSettings effectiveCandidate = ApplyCachePolicy(candidate, _appliedPolicy);

        SettingsValidationResult validation = AppSettingsValidator.Validate(effectiveCandidate);
        if (!validation.IsValid)
        {
            return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Invalid, Settings = current, Validation = validation };
        }

        if (!allowLockChange && candidate.Lock.Enabled != current.Lock.Enabled)
        {
            return Outcome(SettingsUpdateOutcome.NotAllowed);
        }

        SettingsSections changed = effectiveCandidate.GetChangedSections(current);
        SettingsSections storedChanged = candidate.GetChangedSections(_unrestricted);
        if (changed == SettingsSections.None && storedChanged == SettingsSections.None)
        {
            onApplied?.Invoke();
            return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Unchanged, Settings = current };
        }

        if ((changed & SettingsSections.Cache) != 0
            && effectiveCandidate.RequiresDriveReconnect(current)
            && CheckCacheFolder(effectiveCandidate.Cache.Folder) is { } folderProblem)
        {
            return new SettingsUpdateResult
            {
                Outcome = SettingsUpdateOutcome.Invalid,
                Settings = current,
                Validation = new SettingsValidationResult([folderProblem]),
            };
        }

        AppSettings stored = candidate with { Revision = current.Revision + 1, SchemaVersion = SettingsSchema.CurrentVersion };
        AppSettings next = ApplyCachePolicy(stored, _appliedPolicy);
        cancellationToken.ThrowIfCancellationRequested();
        StoreError? error = await _store.SaveAsync(stored, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            _logger.LogError("The settings could not be stored ({Kind}: {Message}); the previous settings stay in force.", error.Kind, error.Message);
            return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.StoreFailed, Settings = current };
        }

        _unrestricted = stored;
        _current = next;
        _logger.LogInformation("Settings changed: {Sections} (revision {Revision}).", changed, next.Revision);
        onApplied?.Invoke();
        await RunSideEffectsAsync(current, next, changed).ConfigureAwait(false);
        RaiseChanged(new AppSettingsChangedEventArgs(current, next, changed));
        UpdatePresentation();
        return new SettingsUpdateResult { Outcome = SettingsUpdateOutcome.Applied, Settings = next, ChangedSections = changed };
    }

    private async ValueTask RunSideEffectsAsync(AppSettings previous, AppSettings next, SettingsSections changed)
    {
        if (_autostart.IsSupported && previous.General.StartWithWindows != next.General.StartWithWindows)
        {
            try
            {
                _autostart.SetEnabled(next.General.StartWithWindows);
                _logger.LogInformation("The start-up entry was {Action}.", next.General.StartWithWindows ? "written" : "removed");
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogError(exception, "The start-up entry could not be changed.");
                RaiseSideEffectFailed(SettingKeys.StartWithWindows);
            }
        }

        if (next.Cache.EncryptContent && !previous.Cache.EncryptContent)
        {
            string root = _paths.GetCacheRoot(next.Cache.Folder);
            bool encrypted;
            try
            {
                PrivateDirectory.EnsureExists(root);
                encrypted = PrivateDirectory.TryEnableEncryption(root, _logger);
            }
            catch (Exception exception) when (FileErrors.IsFileSystemException(exception))
            {
                _logger.LogError(exception, "The cache folder could not be prepared for encryption.");
                encrypted = false;
            }

            if (!encrypted)
            {
                RaiseSideEffectFailed(SettingKeys.CacheEncrypt);
            }
        }

        if ((changed & SettingsSections.Update) != 0)
        {
            ScheduleAutomaticUpdateCheck();
        }

        if (_sideEffects is not null)
        {
            try
            {
                await _sideEffects.ApplyAsync(previous, next, changed, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "A side effect of the settings change ({Sections}) failed; the change stays stored.", changed);
                RaiseSideEffectFailed(changed.ToString());
            }
        }
    }

    private void RaiseSideEffectFailed(string setting) =>
        _notices.Raise(EngineNoticeRequest.Create(EngineNoticeKind.SettingsSideEffectFailed, ("setting", setting)));

    private void RaiseChanged(AppSettingsChangedEventArgs args)
    {
        EventHandler<AppSettingsChangedEventArgs>? handler;
        lock (_viewSync)
        {
            if (IsLocked)
            {
                return;
            }

            _servedWhileOpen = true;
            handler = Changed;
        }

        Invoke(handler, args);
    }

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e)
    {
        if (!e.Previous.IsLocked && e.Current.IsLocked)
        {
            lock (_viewSync)
            {
                _lockedView = _servedWhileOpen ? _current : AppSettings.Default;
            }

            return;
        }

        if (e.Previous.IsLocked && !e.Current.IsLocked)
        {
            AppSettings view;
            AppSettings current;
            EventHandler<AppSettingsChangedEventArgs>? handler;
            lock (_viewSync)
            {
                view = _lockedView ?? AppSettings.Default;
                _lockedView = null;
                current = _current;
                _servedWhileOpen = true;
                handler = Changed;
            }

            // One event tells every client the document in force.
            Invoke(handler, new AppSettingsChangedEventArgs(view, current, current.GetChangedSections(view)));
        }
    }

    private void Invoke<TArgs>(EventHandler<TArgs>? handler, TArgs args)
    {
        if (handler is null)
        {
            return;
        }

        foreach (Delegate single in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<TArgs>)single)(this, args);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "A handler of a settings event failed.");
            }
        }
    }

    private void ThrowIfLocked()
    {
        if (IsLocked)
        {
            throw new EngineException(EngineError.Create(EngineErrorKind.AppLocked, "The application is locked."));
        }
    }

    private SettingsUpdateResult Outcome(SettingsUpdateOutcome outcome) => new() { Outcome = outcome, Settings = Current };

    private IReadOnlyDictionary<string, string> ReadApplicationSecrets()
    {
        try
        {
            return _secrets.GetAll(SecretScope.Application);
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning("The application's secrets could not be read ({Kind}); the proxy is used without credentials.", exception.Kind);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static bool IsManagedSecretKey(string key)
    {
        if (key is AppSecretKeys.ProxyPassword or AppSecretKeys.ProxyPrivateKey or AppSecretKeys.ProxyKeyPassphrase)
        {
            return true;
        }

        if (!AppSecretKeys.TryParseApplication(key, out string? applicationKey, out string? fieldKey))
        {
            return false;
        }

        ProviderApplicationDescriptor? descriptor = StorageCatalog.FindApplication(applicationKey);
        return descriptor is not null
            && descriptor.Fields.Any(field => field.IsSecret && string.Equals(field.Key, fieldKey, StringComparison.Ordinal));
    }

    /// <summary>
    /// Creates the cache root in force for the current user only when it is missing, and marks it for file
    /// encryption when the setting asks for it. Problems are logged: the drives report them when they use
    /// the cache.
    /// </summary>
    private void PrepareCacheRoot(AppCacheSettings cache)
    {
        string root = _paths.GetCacheRoot(cache.Folder);
        try
        {
            bool existed = Directory.Exists(root);
            PrivateDirectory.EnsureExists(root);
            if (cache.EncryptContent && !existed && !PrivateDirectory.TryEnableEncryption(root, _logger))
            {
                _logger.LogWarning("The cache folder could not be encrypted; its content stays unencrypted.");
            }
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception) || exception is ArgumentException or NotSupportedException)
        {
            _logger.LogWarning("The cache folder could not be prepared: {Message}", exception.Message);
        }
    }

    /// <summary>Checks that a new cache folder lies on a local disk and can be created.</summary>
    private SettingValidationError? CheckCacheFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        string path = folder.Trim();
        try
        {
            string? root = Path.GetPathRoot(path);
            var drive = new DriveInfo(root ?? path);
            if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            {
                return FolderError();
            }

            PrivateDirectory.EnsureExists(path);
            return null;
        }
        catch (Exception exception) when (FileErrors.IsFileSystemException(exception) || exception is ArgumentException)
        {
            _logger.LogWarning("The new cache folder cannot be used: {Message}", exception.Message);
            return FolderError();
        }

        static SettingValidationError FolderError() => new()
        {
            Key = SettingKeys.CacheFolder,
            Code = SettingValidationCode.InvalidPath,
            MessageKey = SettingsStringKeys.Validation.InvalidPath,
        };
    }

    private static AppSettings MergeSections(AppSettings current, AppSettings source, SettingsSections sections)
    {
        AppSettings result = current;
        if ((sections & SettingsSections.General) != 0) result = result with { General = source.General };
        if ((sections & SettingsSections.Browser) != 0) result = result with { Browser = source.Browser };
        if ((sections & SettingsSections.Language) != 0) result = result with { Language = source.Language };
        if ((sections & SettingsSections.Appearance) != 0) result = result with { Appearance = source.Appearance };
        if ((sections & SettingsSections.Cache) != 0) result = result with { Cache = source.Cache };
        if ((sections & SettingsSections.Update) != 0) result = result with { Update = source.Update };
        if ((sections & SettingsSections.Proxy) != 0) result = result with { Proxy = source.Proxy };
        if ((sections & SettingsSections.Lock) != 0) result = result with { Lock = source.Lock };
        if ((sections & SettingsSections.QuickOperations) != 0) result = result with { QuickOperations = source.QuickOperations };
        if ((sections & SettingsSections.DriveList) != 0) result = result with { DriveList = source.DriveList };
        if ((sections & SettingsSections.Service) != 0) result = result with { Service = source.Service };
        if ((sections & SettingsSections.Upload) != 0) result = result with { Upload = source.Upload };
        if ((sections & SettingsSections.Logging) != 0) result = result with { Logging = source.Logging };
        if ((sections & SettingsSections.Applications) != 0) result = result with { Applications = source.Applications };
        return result;
    }
}
