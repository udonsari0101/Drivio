using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Engine.ServiceBridge;

namespace Drivio.Engine.Runtime;

internal sealed partial class DriveManager
{
    // Runtime definitions include forced administrator values. These canonical user choices are the ones
    // persisted, so removing a policy can restore them without restarting or editing every drive.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DriveDefinition> _userDefinitions = new();

    private DriveDefinition UserDefinitionOf(DriveRuntime runtime) =>
        _userDefinitions.TryGetValue(runtime.Id, out DriveDefinition? definition) ? definition : runtime.Definition;

    private static DriveDefinition PreservePolicyLockedChoices(
        DriveDefinition candidate, DriveDefinition previous, MachinePolicy? policy)
    {
        StorageKindPolicy? kind = policy?.ForStorage(candidate.StorageKey);
        if (kind is null)
        {
            return candidate;
        }

        return candidate with
        {
            Mount = candidate.Mount with
            {
                Appearance = kind.ForceAppearance is null ? candidate.Mount.Appearance : previous.Mount.Appearance,
                Scope = kind.ForceScope is null ? candidate.Mount.Scope : previous.Mount.Scope,
            },
            Behavior = candidate.Behavior with
            {
                ReadOnly = kind.ForceReadOnly is null ? candidate.Behavior.ReadOnly : previous.Behavior.ReadOnly,
                FileLock = kind.ForceFileLock is null ? candidate.Behavior.FileLock : previous.Behavior.FileLock,
            },
            Advanced = candidate.Advanced with
            {
                AllowPreviews = kind.ForceAllowPreviews is null ? candidate.Advanced.AllowPreviews : previous.Advanced.AllowPreviews,
                InstantFileProperties = kind.ForceInstantFileProperties is null ? candidate.Advanced.InstantFileProperties : previous.Advanced.InstantFileProperties,
                AsynchronousRefresh = kind.ForceAsynchronousRefresh is null ? candidate.Advanced.AsynchronousRefresh : previous.Advanced.AsynchronousRefresh,
                KeepModifiedTime = kind.ForceKeepModifiedTime is null ? candidate.Advanced.KeepModifiedTime : previous.Advanced.KeepModifiedTime,
                MonitorProcessAccess = kind.ForceMonitorProcessAccess is null ? candidate.Advanced.MonitorProcessAccess : previous.Advanced.MonitorProcessAccess,
                QuickOperations = kind.ForceQuickOperations is null ? candidate.Advanced.QuickOperations : previous.Advanced.QuickOperations,
            },
        };
    }

    private ITimer? _counterTimer;
    private int _lastConnectionCount = -1;

    /// <summary>Reads the stored drives and creates their runtimes; called once at start.</summary>
    /// <returns>The store's answer.</returns>
    public async Task<DriveStoreLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        DriveStoreLoadResult result;
        try
        {
            result = await _engine.DriveStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Requests that waited for the list are served even when loading failed (with an empty list).
        }

        var newer = new HashSet<Guid>(result.NewerSchemaIds);
        foreach (DriveDefinition stored in result.Drives)
        {
            if (stored.Id == Guid.Empty || _drives.ContainsKey(stored.Id))
            {
                _logger.LogWarning("A stored drive without a usable id was skipped.");
                continue;
            }

            DriveDefinition userDefinition = newer.Contains(stored.Id)
                ? stored
                : DriveDefinitionNormalizer.Normalize(stored);
            DriveDefinition definition = newer.Contains(stored.Id)
                ? stored
                : DriveDefinitionNormalizer.Normalize(userDefinition, machinePolicy: _engine.Facts.Policy);
            _userDefinitions[definition.Id] = userDefinition;
            _drives[definition.Id] = new DriveRuntime(this, _engine, definition, newer.Contains(definition.Id));
        }

        if (result.MigratedIds.Count > 0)
        {
            await _storeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await SaveListAsync(cancellationToken).ConfigureAwait(false) is { } error)
                {
                    _logger.LogWarning("The migrated drive list could not be written back: {Kind}.", error.Kind);
                }
            }
            finally
            {
                _storeLock.Release();
            }
        }

        _logger.LogInformation("{Count} drives were loaded ({Migrated} migrated, {Newer} of a newer version).", _drives.Count, result.MigratedIds.Count, newer.Count);
        return result;
    }

    /// <summary>Lets the requests that wait for the drive list go on.</summary>
    public void MarkLoaded() => _loaded.TrySetResult();

    /// <summary>
    /// Applies the secret persistence of every drive ("sign in on each connection") and removes the secrets
    /// of drafts that were never added.
    /// </summary>
    public void PrepareSecrets()
    {
        foreach (DriveRuntime runtime in _drives.Values)
        {
            try
            {
                _engine.Secrets.ApplyDrivePersistence(runtime.Id, runtime.Definition.Behavior.SignInOnEachConnection);
            }
            catch (SecretStoreException exception)
            {
                _logger.LogWarning(exception, "The secret mode of drive {DriveId} could not be applied.", runtime.Id);
            }
        }

        string directory = _engine.Paths.SecretsDirectory;
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(directory, "*.bin"))
            {
                if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out Guid id) && id != Guid.Empty && !_drives.ContainsKey(id))
                {
                    _logger.LogInformation("Secrets of an abandoned draft are removed.");
                    TryDeleteSecrets(id);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The secret folder could not be scanned for leftovers.");
        }
    }

    /// <summary>Connects the drives marked "connect at program start", in list order, several at a time.</summary>
    public async Task ConnectAtStartAsync(CancellationToken cancellationToken)
    {
        List<DriveRuntime> candidates = [.. GetOrderedRuntimes().Where(runtime =>
            !runtime.IsNewerSchema && runtime.Definition.Behavior.ConnectAtStart && runtime.Status.State == DriveState.Disconnected)];
        if (candidates.Count == 0)
        {
            return;
        }

        bool deferred = _deferConnections is { } defer
            ? await defer([.. candidates.Select(runtime => runtime.Id)], cancellationToken).ConfigureAwait(false)
            : _engine.Lock.IsLocked && _engine.CurrentSettings.Lock.ConnectAfterUnlock;
        if (deferred)
        {
            foreach (DriveRuntime runtime in candidates)
            {
                runtime.SetWaitingForUnlock(true);
            }

            _logger.LogInformation("{Count} drives wait for the application to be unlocked.", candidates.Count);
            return;
        }

        await ConnectAutomaticallyAsync(candidates, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Connects drives without a user, in the given order, several at a time.</summary>
    public async Task ConnectAutomaticallyAsync(IReadOnlyList<DriveRuntime> drives, CancellationToken cancellationToken)
    {
        var options = new DriveConnectOptions { Interactive = false, Origin = DriveCommandOrigin.Automatic };
        using var limiter = new SemaphoreSlim(Math.Max(1, _engine.Tuning.StartupConnectParallelism));
        var tasks = new List<Task>(drives.Count);
        foreach (DriveRuntime runtime in drives)
        {
            tasks.Add(ConnectOneAsync(runtime));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task ConnectOneAsync(DriveRuntime runtime)
        {
            try
            {
                if (ServiceRouting.IsHostedByService(runtime.Definition))
                {
                    // A public drive waits for the first service probe without taking a slot from a private drive.
                    await Volatile.Read(ref _publicHostInitialProbe).WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _stopping) != 0)
                    {
                        return;
                    }

                    DriveOperationResult result = await Task.Run(
                        () => ConnectAsync(runtime.Id, options, cancellationToken).AsTask(), cancellationToken).ConfigureAwait(false);
                    if (!result.Succeeded && result.Error?.IsSilent != true)
                    {
                        _logger.LogInformation("Drive {DriveId} did not connect at start: {Kind}.", runtime.Id, result.Error?.Kind);
                    }
                }
                finally
                {
                    limiter.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "Connecting drive {DriveId} at start failed unexpectedly.", runtime.Id);
            }
        }
    }

    /// <summary>Starts the periodic refresh of the counters of the drive rows.</summary>
    public void StartAutomation()
    {
        TimeSpan interval = _engine.Tuning.CounterInterval;
        _counterTimer = _engine.Time.CreateTimer(_ => OnCounterTick(), null, interval, interval);
    }

    /// <summary>Stops the periodic work.</summary>
    public void StopAutomation()
    {
        _counterTimer?.Dispose();
        _counterTimer = null;
    }

    /// <summary>The application was unlocked or locked.</summary>
    public void OnLockChanged(AppLockStatus previous, AppLockStatus current)
    {
        // With a lock that remembers the held-back drives itself, it connects them after the unlock.
        if (_deferConnections is null && previous.IsLocked && !current.IsLocked)
        {
            List<DriveRuntime> waiting = [.. GetOrderedRuntimes().Where(runtime => runtime.WaitsForUnlock)];
            if (waiting.Count > 0)
            {
                _ = ConnectAutomaticallyAsync(waiting, CancellationToken.None);
            }
        }
    }

    /// <summary>The network may have come back: waiting retries and live session checks start at once.</summary>
    public void OnNetworkChanged(bool available)
    {
        if (!available)
        {
            return;
        }

        foreach (DriveRuntime runtime in _drives.Values)
        {
            runtime.WakeReconnect();
            if (runtime.Connection is { IsLive: true } connection && runtime.Status.State == DriveState.Connected)
            {
                _ = runtime.RunHealthCheckAsync(connection, forceRefresh: true);
            }
        }
    }

    /// <summary>The machine resumed from sleep: sessions are refreshed and retries start at once.</summary>
    public Task OnResumedAsync() =>
        Task.WhenAll(_drives.Values.Select(runtime => runtime.OnResumedAsync()));

    /// <summary>The machine facts changed: the options that cannot be honoured are recomputed.</summary>
    public void OnFactsChanged()
    {
        foreach (DriveRuntime runtime in _drives.Values)
        {
            if (runtime.RefreshIdleUnhonoured())
            {
                RaiseStatusChanged(runtime, runtime.Status.State);
            }
        }
    }

    /// <summary>Applies a changed administrator policy to loaded drives and reconnects affected live volumes.</summary>
    public async Task ApplyMachinePolicyAsync(MachinePolicy? policy, CancellationToken cancellationToken)
    {
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        foreach (DriveRuntime runtime in GetOrderedRuntimes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (runtime.IsNewerSchema)
            {
                continue;
            }

            DriveDefinition before = runtime.Definition;
            DriveDefinition original = UserDefinitionOf(runtime);
            DriveDefinition effective = DriveDefinitionNormalizer.Normalize(original, machinePolicy: policy);
            bool changed = !DriveDefinitionComparer.Instance.Equals(before, effective);
            bool blocked = policy?.ForStorage(original.StorageKey)?.Disabled == true
                || DriveDefinitionValidator.FindDisallowedAddress(original, original.FindDescriptor(), policy) is not null
                || _engine.ServiceWorkspace && effective.Mount.Scope != MountScope.Public;
            if (!changed && !blocked)
            {
                continue;
            }

            bool wasConnected = runtime.Status.State is DriveState.Connected or DriveState.Reconnecting
                || runtime.Connection is not null;
            if (wasConnected)
            {
                // A newly restricted mount must stop using its old options. Unsent content remains in the
                // journal, while open handles are invalidated as the administrator policy takes effect.
                DriveOperationResult disconnected = await DisconnectAsync(runtime.Id, new DriveDisconnectOptions
                {
                    Origin = DriveCommandOrigin.Automatic,
                    Force = true,
                    PendingUploads = PendingUploadHandling.LeaveForLater,
                }, cancellationToken).ConfigureAwait(false);
                if (!disconnected.Succeeded)
                {
                    _logger.LogWarning("Drive {DriveId} could not disconnect for the changed administrator policy ({Kind}).",
                        runtime.Id, disconnected.Error?.Kind);
                    continue;
                }
            }

            if (changed)
            {
                await _storeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Keep the stored user choice intact: the policy is re-applied from the source at each
                    // start, and changing policy must not silently rewrite the user's configuration file.
                    DriveDefinition latest = runtime.Definition;
                    effective = DriveDefinitionNormalizer.Normalize(UserDefinitionOf(runtime), machinePolicy: policy);
                    if (!DriveDefinitionComparer.Instance.Equals(latest, effective))
                    {
                        runtime.ReplaceDefinitionSilently(effective, resetFailure: false);
                        RaiseListChange(DriveChangeKind.Updated, runtime, runtime.Snapshot(), runtime.Status.State);
                    }
                }
                finally
                {
                    _storeLock.Release();
                }

                await SyncPublicRegistrationAsync(runtime.Definition, UserDefinitionOf(runtime), null,
                    wasPublic: ServiceRouting.IsHostedByService(before), cancellationToken).ConfigureAwait(false);
            }

            if (wasConnected && !blocked)
            {
                DriveOperationResult reconnected = await ConnectAsync(runtime.Id,
                    new DriveConnectOptions { Origin = DriveCommandOrigin.Automatic, OpenFileManager = false },
                    cancellationToken).ConfigureAwait(false);
                if (!reconnected.Succeeded)
                {
                    _logger.LogWarning("Drive {DriveId} could not reconnect with the changed administrator policy ({Kind}).",
                        runtime.Id, reconnected.Error?.Kind);
                }
            }
        }
    }

    /// <summary>The settings changed: cache values are passed to running drives, and drives are reconnected when the cache folder moved.</summary>
    public void OnSettingsChanged(AppSettingsChangedEventArgs e)
    {
        OnFactsChanged();
        if ((e.ChangedSections & SettingsSections.Cache) != 0)
        {
            int share = DriveRuntimeMapper.GetCachedItemsShare(ActiveConnectionCount);
            foreach (DriveRuntime runtime in _drives.Values.Where(runtime => runtime.Connection is { IsLive: true }))
            {
                DriveDefinition definition = runtime.Definition;
                VolumeCacheOptions cache = DriveRuntimeMapper.ToVolumeOptions(
                    definition, _engine.CreateRuntimeContext(definition.FindDescriptor(), null, null)).Cache;
                if (!runtime.TryUpdateVolumeOptions(new VolumeOptionsUpdate { Cache = cache, MaxCachedItems = share }))
                {
                    _logger.LogDebug("Drive {DriveId} keeps its cache values until it reconnects.", runtime.Id);
                }
            }
        }

        if (e.Current.RequiresDriveReconnect(e.Previous))
        {
            List<DriveRuntime> connected = [.. GetOrderedRuntimes().Where(runtime => runtime.Status.State == DriveState.Connected)];
            if (connected.Count > 0)
            {
                _ = ReconnectForSettingsAsync(connected);
            }
        }
    }

    /// <summary>The number of mounted drives changed: every running volume gets its new share of the metadata budget.</summary>
    public void OnConnectionCountChanged()
    {
        int count = ActiveConnectionCount;
        if (Interlocked.Exchange(ref _lastConnectionCount, count) == count)
        {
            return;
        }

        int share = DriveRuntimeMapper.GetCachedItemsShare(count);
        foreach (DriveRuntime runtime in _drives.Values)
        {
            runtime.TryUpdateVolumeOptions(new VolumeOptionsUpdate { MaxCachedItems = share });
        }

        DrivesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>True when a mounted drive has changes that are not uploaded yet.</summary>
    public bool HasPendingUploads() =>
        _drives.Values.Any(runtime => runtime.Connection is { IsLive: true } connection && connection.Session.Volume.GetUsage().PendingUploads > 0);

    private async Task ReconnectForSettingsAsync(IReadOnlyList<DriveRuntime> drives)
    {
        _logger.LogInformation("The cache folder changed; {Count} drives are reconnected.", drives.Count);
        foreach (DriveRuntime runtime in drives)
        {
            try
            {
                DriveOperationResult disconnected = await runtime.DisconnectAsync(
                    new DriveDisconnectOptions { Force = true, Origin = DriveCommandOrigin.Automatic },
                    SaveReason.Reconfiguration,
                    DriveTrigger.DisconnectRequested,
                    CancellationToken.None).ConfigureAwait(false);
                if (disconnected.Succeeded)
                {
                    await runtime.ConnectAsync(
                        new DriveConnectOptions { Interactive = false, Origin = DriveCommandOrigin.Automatic, OpenFileManager = false },
                        forceSignIn: false,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "Drive {DriveId} could not be reconnected after the cache folder changed.", runtime.Id);
            }
        }
    }

    private void OnCounterTick()
    {
        try
        {
            foreach (DriveRuntime runtime in _drives.Values)
            {
                if (runtime.RefreshCounters())
                {
                    RaiseStatusChanged(runtime, runtime.Status.State);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "Refreshing the drive counters failed.");
        }
    }
}
