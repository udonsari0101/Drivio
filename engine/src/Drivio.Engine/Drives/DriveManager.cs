using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Engine.ServiceBridge;

namespace Drivio.Engine.Runtime;

/// <summary>
/// The drive manager of the engine: the stored list, the runtime of every drive, the commands on them and
/// the questions of the add and edit form. Persists every change through the drive store before it answers;
/// is the only writer of drive secrets.
/// </summary>
internal sealed partial class DriveManager : IDriveManager, IActiveDriveSource, IVolumeConnectionListener, IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, DriveRuntime> _drives = new();
    private readonly ConcurrentDictionary<Guid, byte> _drafts = new();
    private readonly SemaphoreSlim _storeLock = new(1, 1);
    private readonly object _eventGate = new();
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly EngineContext _engine;
    private readonly ILogger _logger;
    private Func<EngineError?> _blockingProblem = static () => null;
    private int _stopping;
    private long _sequence;
    private int _disposed;

    public DriveManager(EngineContext engine)
    {
        _engine = engine;
        _logger = engine.LoggerFactory.CreateLogger<DriveManager>();
    }

    public event EventHandler<EngineEventArgs<DriveChange>>? DriveChanged;

    /// <summary>Raised after any change of a drive's state or of the list (for the engine status counters).</summary>
    public event EventHandler? DrivesChanged;

    /// <summary>The number of drives whose volume is mounted right now.</summary>
    public int ActiveConnectionCount => _drives.Values.Count(runtime => runtime.Connection is { IsLive: true });

    /// <summary>The runtimes in list order.</summary>
    public IReadOnlyList<DriveRuntime> GetOrderedRuntimes() =>
        [.. _drives.Values.OrderBy(runtime => runtime.Definition.Order).ThenBy(runtime => runtime.Definition.CreatedUtc).ThenBy(runtime => runtime.Id)];

    /// <summary>Finds a drive's runtime.</summary>
    public DriveRuntime? Find(Guid driveId) => _drives.TryGetValue(driveId, out DriveRuntime? runtime) ? runtime : null;

    /// <summary>Sets the function that tells whether something every mount depends on is missing.</summary>
    public void SetBlockingProblem(Func<EngineError?> problem) => _blockingProblem = problem;

    /// <summary>The problem that stands in the way of every connect, or <see langword="null"/>.</summary>
    public EngineError? GetBlockingProblem() => _blockingProblem();

    /// <summary>
    /// Marks the engine as stopping (true) or as running again after a shutdown was called off (false).
    /// While it stops, no new connect or sign-in starts.
    /// </summary>
    public void SetStopping(bool stopping) => Volatile.Write(ref _stopping, stopping ? 1 : 0);

    private DriveOperationResult? RefuseWhileStopping(Guid driveId) => Volatile.Read(ref _stopping) == 0
        ? null
        : new DriveOperationResult
        {
            DriveId = driveId,
            Drive = Find(driveId)?.Snapshot(),
            Error = EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine is stopping.", driveId),
        };

    // ------------------------------------------------------------------ IDriveManager: list

    public async ValueTask<IReadOnlyList<DriveSnapshot>> GetDrivesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        return [.. GetOrderedRuntimes().Select(runtime => runtime.Snapshot())];
    }

    public async ValueTask<DriveSnapshot?> GetDriveAsync(Guid driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        return Find(driveId)?.Snapshot();
    }

    public async ValueTask<DriveOperationResult> AddAsync(
        DriveDefinition definition, DriveSecrets? secrets, DriveAddOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.AddDrive, definition.Id) is { } refused)
        {
            return new DriveOperationResult { DriveId = definition.Id, Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        secrets ??= DriveSecrets.None;
        DriveDefinition userDefinition = DriveDefinitionNormalizer.Normalize(definition);
        DriveDefinition normalized = DriveDefinitionNormalizer.Normalize(userDefinition, machinePolicy: _engine.Facts.Policy);
        Guid id = normalized.Id;
        if (id != Guid.Empty && Find(id) is { } existing)
        {
            return new DriveOperationResult
            {
                DriveId = id,
                Drive = existing.Snapshot(),
                Error = EngineError.Create(EngineErrorKind.DriveAlreadyExists, "A drive with this id already exists.", id),
            };
        }

        DriveRuntime runtime;
        DriveValidationResult validation;
        await _storeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _engine.Time.GetUtcNow();
            int order = _drives.IsEmpty ? 0 : _drives.Values.Max(drive => drive.Definition.Order) + 1;
            normalized = normalized with
            {
                SchemaVersion = DriveSchema.CurrentVersion,
                Order = order,
                CreatedUtc = normalized.CreatedUtc == default ? now : normalized.CreatedUtc,
                ModifiedUtc = now,
            };
            userDefinition = userDefinition with
            {
                SchemaVersion = normalized.SchemaVersion,
                Order = normalized.Order,
                CreatedUtc = normalized.CreatedUtc,
                ModifiedUtc = normalized.ModifiedUtc,
            };

            validation = Validate(normalized, secrets);
            if (!validation.IsValid)
            {
                return InvalidDefinition(normalized, validation);
            }

            if (FindDescriptor(normalized.StorageKey) is null)
            {
                return new DriveOperationResult
                {
                    DriveId = id,
                    Validation = validation,
                    Error = EngineError.Create(EngineErrorKind.UnknownStorage, "The storage kind is not in this build's catalogue.", id),
                };
            }

            bool hadSecrets = GetSecretKeys(id).Count > 0;
            if (StoreSecrets(normalized, secrets) is { } secretError)
            {
                return new DriveOperationResult { DriveId = id, Validation = validation, Error = secretError };
            }

            runtime = new DriveRuntime(this, _engine, normalized, isNewerSchema: false);
            _drives[id] = runtime;
            _userDefinitions[id] = userDefinition;
            if (await SaveListAsync(cancellationToken).ConfigureAwait(false) is { } saveError)
            {
                _drives.TryRemove(id, out _);
                _userDefinitions.TryRemove(id, out _);
                if (!hadSecrets)
                {
                    TryDeleteSecrets(id);
                }

                return new DriveOperationResult { DriveId = id, Validation = validation, Error = saveError };
            }

            _drafts.TryRemove(id, out _);
            RaiseListChange(DriveChangeKind.Added, runtime, runtime.Snapshot(), null);
        }
        finally
        {
            _storeLock.Release();
        }

        _logger.LogInformation("Drive {DriveId} ({StorageKey}) was added.", id, normalized.StorageKey);
        await SyncPublicRegistrationAsync(normalized, userDefinition, secrets, wasPublic: false, cancellationToken).ConfigureAwait(false);
        if (options is { ConnectAfterAdd: true })
        {
            DriveOperationResult connected = await ConnectAsync(id, options.Connect, cancellationToken).ConfigureAwait(false);
            return connected with { Validation = validation };
        }

        return new DriveOperationResult { DriveId = id, Drive = runtime.Snapshot(), Validation = validation };
    }

    public async ValueTask<DriveOperationResult> UpdateAsync(
        DriveDefinition definition, DriveSecrets? secrets, DriveUpdateOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.EditDrive, definition.Id) is { } refused)
        {
            return new DriveOperationResult { DriveId = definition.Id, Drive = Find(definition.Id)?.Snapshot(), Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        secrets ??= DriveSecrets.None;
        if (Find(definition.Id) is not { } runtime)
        {
            return NotFound(definition.Id);
        }

        if (runtime.IsNewerSchema)
        {
            return new DriveOperationResult
            {
                DriveId = runtime.Id,
                Drive = runtime.Snapshot(),
                Error = EngineError.Create(EngineErrorKind.SchemaTooNew, "The drive was stored by a newer version and cannot be edited.", runtime.Id),
            };
        }

        DriveDefinition stored = runtime.Definition;
        DriveDefinition previousUserDefinition = UserDefinitionOf(runtime);
        bool wasPublic = ServiceRouting.IsHostedByService(stored);
        DriveDefinition userEdited = PreservePolicyLockedChoices(
            DriveDefinitionNormalizer.Normalize(definition), previousUserDefinition, _engine.Facts.Policy) with
        {
            SchemaVersion = DriveSchema.CurrentVersion,
            Order = stored.Order,
            CreatedUtc = stored.CreatedUtc,
            ModifiedUtc = stored.ModifiedUtc,
        };
        DriveDefinition merged = DriveDefinitionNormalizer.Normalize(userEdited, machinePolicy: _engine.Facts.Policy);

        if (!string.Equals(merged.StorageKey, stored.StorageKey, StringComparison.Ordinal))
        {
            return new DriveOperationResult
            {
                DriveId = runtime.Id,
                Drive = runtime.Snapshot(),
                Error = new EngineError
                {
                    Kind = EngineErrorKind.InvalidDriveDefinition,
                    Message = "The storage kind of a drive cannot change.",
                    DriveId = runtime.Id,
                    OptionKey = DriveOptionKeys.Storage,
                },
            };
        }

        DriveValidationResult validation = Validate(merged, secrets);
        if (!validation.IsValid)
        {
            return InvalidDefinition(merged, validation, runtime.Snapshot());
        }

        if (DriveDefinitionComparer.Instance.Equals(merged, stored)
            && DriveDefinitionComparer.Instance.Equals(userEdited, previousUserDefinition) && secrets.IsEmpty)
        {
            return new DriveOperationResult { DriveId = runtime.Id, Drive = runtime.Snapshot(), Validation = validation };
        }

        bool reconnect = false;
        DriveState state = runtime.Status.State;
        if (state is DriveState.Connected or DriveState.Reconnecting || runtime.Connection is not null)
        {
            if (options?.WhenConnected != ConnectedDriveUpdate.Reconnect)
            {
                return new DriveOperationResult
                {
                    DriveId = runtime.Id,
                    Drive = runtime.Snapshot(),
                    Validation = validation,
                    Error = EngineError.Create(EngineErrorKind.AlreadyConnected, "Disconnect the drive before changing it.", runtime.Id),
                };
            }

            DriveOperationResult disconnected = await runtime.DisconnectAsync(
                new DriveDisconnectOptions { Origin = DriveCommandOrigin.Automatic },
                SaveReason.Reconfiguration,
                DriveTrigger.DisconnectRequested,
                cancellationToken).ConfigureAwait(false);
            if (!disconnected.Succeeded)
            {
                return disconnected with { Validation = validation };
            }

            reconnect = true;
        }
        else if (runtime.IsBusy)
        {
            return Busy(runtime);
        }

        using var editCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!runtime.TryBeginActivity(DriveActivity.Editing, editCancellation))
        {
            return Busy(runtime);
        }

        DriveState previous = runtime.Status.State;
        try
        {
            await _storeLock.WaitAsync(editCancellation.Token).ConfigureAwait(false);
            try
            {
                if (options?.ExpectedModifiedUtc is { } expected && runtime.Definition.ModifiedUtc != expected)
                {
                    return new DriveOperationResult
                    {
                        DriveId = runtime.Id, Drive = runtime.Snapshot(),
                        Error = EngineError.Create(EngineErrorKind.DriveBusy, "The drive changed. Read it again before editing.", runtime.Id),
                    };
                }
                merged = merged with { ModifiedUtc = _engine.Time.GetUtcNow() };
                userEdited = userEdited with { ModifiedUtc = merged.ModifiedUtc };
                if (StoreSecrets(merged, secrets) is { } secretError)
                {
                    return new DriveOperationResult { DriveId = runtime.Id, Drive = runtime.Snapshot(), Validation = validation, Error = secretError };
                }

                if (!secrets.IsEmpty)
                {
                    DropMetadataSnapshot(merged);
                }

                if (await SaveListAsync(editCancellation.Token, (runtime.Id, userEdited)).ConfigureAwait(false) is { } saveError)
                {
                    return new DriveOperationResult { DriveId = runtime.Id, Drive = runtime.Snapshot(), Validation = validation, Error = saveError };
                }

                runtime.EndActivity(publish: false);
                _userDefinitions[runtime.Id] = userEdited;
                runtime.ReplaceDefinitionSilently(merged, resetFailure: true);
                RaiseListChange(DriveChangeKind.Updated, runtime, runtime.Snapshot(), previous);
            }
            finally
            {
                _storeLock.Release();
            }
        }
        catch (OperationCanceledException) when (runtime.ActivityTimedOut)
        {
            return new DriveOperationResult
            {
                DriveId = runtime.Id,
                Drive = runtime.Snapshot(),
                Validation = validation,
                Error = EngineError.Create(EngineErrorKind.Timeout, "The edit did not finish within 60 seconds; check the saved drive before retrying.", runtime.Id),
            };
        }
        finally
        {
            runtime.EndActivity();
        }

        _logger.LogInformation("Drive {DriveId} was changed.", runtime.Id);
        await SyncPublicRegistrationAsync(merged, userEdited, secrets, wasPublic, cancellationToken).ConfigureAwait(false);
        if (reconnect)
        {
            DriveOperationResult connected = await runtime.ConnectAsync(
                new DriveConnectOptions { Origin = DriveCommandOrigin.Automatic, OpenFileManager = false },
                forceSignIn: false,
                cancellationToken).ConfigureAwait(false);
            return connected with { Validation = validation };
        }

        return new DriveOperationResult { DriveId = runtime.Id, Drive = runtime.Snapshot(), Validation = validation };
    }

    public async ValueTask<DriveOperationResult> RemoveAsync(Guid driveId, DriveRemoveOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.RemoveDrive, driveId) is { } refused)
        {
            return new DriveOperationResult { DriveId = driveId, Drive = Find(driveId)?.Snapshot(), Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        options ??= new DriveRemoveOptions();
        if (Find(driveId) is not { } runtime)
        {
            return NotFound(driveId);
        }

        DriveState state = runtime.Status.State;
        if (state is DriveState.Connected or DriveState.Reconnecting || runtime.Connection is not null)
        {
            if (!options.DisconnectFirst)
            {
                return new DriveOperationResult
                {
                    DriveId = driveId,
                    Drive = runtime.Snapshot(),
                    Error = EngineError.Create(EngineErrorKind.AlreadyConnected, "Disconnect the drive before removing it.", driveId),
                };
            }

            if (!options.DiscardPendingUploads && runtime.BuildDisconnectCheck() is { PendingUploads: > 0 } pending)
            {
                return InUse(runtime, pending, "The drive has changes that were never uploaded.");
            }

            DriveOperationResult disconnected = await runtime.DisconnectAsync(
                new DriveDisconnectOptions
                {
                    Force = options.Force,
                    PendingUploads = PendingUploadHandling.LeaveForLater,
                    Origin = DriveCommandOrigin.Automatic,
                },
                SaveReason.Disconnect,
                DriveTrigger.DisconnectRequested,
                cancellationToken).ConfigureAwait(false);
            if (!disconnected.Succeeded)
            {
                return disconnected;
            }
        }
        else if (runtime.IsBusy)
        {
            return Busy(runtime);
        }

        if (!options.DiscardPendingUploads)
        {
            DriveCacheUsage? usage = await TryGetCacheUsageAsync(runtime.Definition, cancellationToken).ConfigureAwait(false);
            if (usage is { PendingFiles: > 0 })
            {
                return InUse(
                    runtime,
                    new DriveDisconnectCheck
                    {
                        DriveId = driveId,
                        Name = runtime.Definition.Name,
                        PendingUploads = usage.PendingFiles,
                        PendingUploadBytes = usage.PendingBytes,
                    },
                    "The drive's cache holds changes that were never uploaded.");
            }
        }

        using var deleteCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!runtime.TryBeginActivity(DriveActivity.Deleting, deleteCancellation))
        {
            return Busy(runtime);
        }

        DriveSnapshot last = runtime.Snapshot();
        try
        {
            await _storeLock.WaitAsync(deleteCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runtime.ActivityTimedOut)
        {
            runtime.EndActivity();
            return new DriveOperationResult
            {
                DriveId = driveId,
                Drive = runtime.Snapshot(),
                Error = EngineError.Create(EngineErrorKind.Timeout, "The delete did not start within 60 seconds.", driveId),
            };
        }
        catch (OperationCanceledException)
        {
            runtime.EndActivity();
            throw;
        }
        try
        {
            _drives.TryRemove(driveId, out _);
            if (await SaveListAsync(CancellationToken.None).ConfigureAwait(false) is { } saveError)
            {
                _drives[driveId] = runtime;
                runtime.EndActivity();
                return new DriveOperationResult { DriveId = driveId, Drive = runtime.Snapshot(), Error = saveError };
            }

            _userDefinitions.TryRemove(driveId, out _);

            RaiseListChange(DriveChangeKind.Removed, runtime, last with { Status = last.Status with { Activity = DriveActivity.Idle } }, last.Status.State);
        }
        finally
        {
            _storeLock.Release();
        }

        if (Volatile.Read(ref _publicHost) is { IsAvailable: true } host && ServiceRouting.IsHostedByService(runtime.Definition))
        {
            // The service keeps a public drive with its own secrets and cache; it removes them too.
            DriveOperationResult removed = await host.RemoveAsync(driveId, options.DiscardPendingUploads, CancellationToken.None).ConfigureAwait(false);
            if (removed.Error is { } removeError)
            {
                _logger.LogWarning("The background service did not remove drive {DriveId}: {Kind}.", driveId, removeError.Kind);
            }
        }

        TryDeleteSecrets(driveId);
        DeleteCacheFolder(runtime.Definition);
        _engine.Notices.ClearRepeatsForDrive(driveId);
        _logger.LogInformation("Drive {DriveId} was removed.", driveId);
        return new DriveOperationResult { DriveId = driveId };
    }

    public async ValueTask<DriveBatchResult> RemoveAllAsync(DriveRemoveOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.RemoveDrive) is { } refused)
        {
            return new DriveBatchResult { Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<DriveOperationResult>();
        foreach (DriveRuntime runtime in GetOrderedRuntimes())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            results.Add(await RemoveAsync(runtime.Id, options, CancellationToken.None).ConfigureAwait(false));
        }

        return new DriveBatchResult { Results = results };
    }

    public async ValueTask<EngineResult> ReorderAsync(IReadOnlyList<Guid> orderedDriveIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(orderedDriveIds);
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.EditDrive) is { } refused)
        {
            return EngineResult.Failure(refused);
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        await _storeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<DriveRuntime> current = GetOrderedRuntimes();
            var seen = new HashSet<Guid>();
            var order = new List<DriveRuntime>(current.Count);
            foreach (Guid id in orderedDriveIds)
            {
                if (seen.Add(id) && Find(id) is { } runtime)
                {
                    order.Add(runtime);
                }
            }

            order.AddRange(current.Where(runtime => !seen.Contains(runtime.Id)));
            var changes = new List<(Guid, DriveDefinition)>();
            var userChanges = new List<(Guid, DriveDefinition)>();
            for (int index = 0; index < order.Count; index++)
            {
                DriveDefinition definition = order[index].Definition;
                if (definition.Order != index)
                {
                    changes.Add((definition.Id, definition with { Order = index }));
                    userChanges.Add((definition.Id, UserDefinitionOf(order[index]) with { Order = index }));
                }
            }

            if (changes.Count == 0)
            {
                return EngineResult.Success;
            }

            if (await SaveListAsync(cancellationToken, [.. userChanges]).ConfigureAwait(false) is { } saveError)
            {
                return EngineResult.Failure(saveError);
            }

            foreach ((Guid id, DriveDefinition definition) in changes)
            {
                Find(id)?.ReplaceDefinitionSilently(definition, resetFailure: false);
            }

            foreach ((Guid id, DriveDefinition definition) in userChanges)
            {
                _userDefinitions[id] = definition;
            }

            lock (_eventGate)
            {
                Invoke(new DriveChange
                {
                    Kind = DriveChangeKind.Reordered,
                    Sequence = ++_sequence,
                    Order = [.. order.Select(runtime => runtime.Id)],
                });
            }

            return EngineResult.Success;
        }
        finally
        {
            _storeLock.Release();
        }
    }

    // ------------------------------------------------------------------ IDriveManager: connection

    public async ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DriveConnectOptions.Default;
        if (IsGuarded(options.Origin) && _engine.Lock.Check(GuardedOperation.ConnectDrive, driveId) is { } refused)
        {
            return new DriveOperationResult { DriveId = driveId, Drive = Find(driveId)?.Snapshot(), Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (Find(driveId) is not { } runtime)
        {
            return NotFound(driveId);
        }

        if (RefuseWhileStopping(driveId) is { } stopping)
        {
            return stopping;
        }

        runtime.SetWaitingForUnlock(false);
        if (HostOf(runtime) is { } host)
        {
            return await ConnectThroughServiceAsync(runtime, host, options, cancellationToken).ConfigureAwait(false);
        }

        return await runtime.ConnectAsync(options, forceSignIn: false, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DriveDisconnectOptions.Default;
        if (IsGuarded(options.Origin) && _engine.Lock.Check(GuardedOperation.DisconnectDrive, driveId) is { } refused)
        {
            return new DriveOperationResult { DriveId = driveId, Drive = Find(driveId)?.Snapshot(), Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (Find(driveId) is not { } runtime)
        {
            return NotFound(driveId);
        }

        if (HostOf(runtime) is { } host)
        {
            return await DisconnectThroughServiceAsync(runtime, host, options, cancellationToken).ConfigureAwait(false);
        }

        return await runtime.DisconnectAsync(options, SaveReason.Disconnect, DriveTrigger.DisconnectRequested, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a connect or disconnect of one drive asked from <paramref name="origin"/> is subject to the
    /// application lock: not for the engine itself, and not for the file-manager integration, whose channel is not
    /// subject to the lock (its "connect again" and "disconnect" act on a drive that is mounted for every program;
    /// CR-138, the rule of the shell channel contract).
    /// </summary>
    private static bool IsGuarded(DriveCommandOrigin origin) => origin is not (DriveCommandOrigin.Automatic or DriveCommandOrigin.Shell);

    public ValueTask<DriveBatchResult> DisconnectAllAsync(DriveDisconnectOptions? options, CancellationToken cancellationToken)
    {
        options ??= DriveDisconnectOptions.Default;
        return DisconnectAllAsync(options, options.Origin == DriveCommandOrigin.Automatic ? SaveReason.Lock : SaveReason.Disconnect, cancellationToken);
    }

    /// <summary>Disconnects every drive that is mounted or being reconnected, several at a time.</summary>
    public async ValueTask<DriveBatchResult> DisconnectAllAsync(DriveDisconnectOptions options, SaveReason reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Origin != DriveCommandOrigin.Automatic && _engine.Lock.Check(GuardedOperation.DisconnectDrive) is { } refused)
        {
            return new DriveBatchResult { Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        List<DriveRuntime> targets = [.. GetOrderedRuntimes().Where(runtime =>
            runtime.Status.State is DriveState.Connected or DriveState.Reconnecting || runtime.Connection is not null)];

        var results = new DriveOperationResult[targets.Count];
        using var limiter = new SemaphoreSlim(Math.Max(1, _engine.Tuning.DisconnectParallelism));
        var tasks = new List<Task>(targets.Count);
        for (int index = 0; index < targets.Count; index++)
        {
            int position = index;
            DriveRuntime runtime = targets[index];
            await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    results[position] = await runtime.DisconnectAsync(options, reason, DriveTrigger.DisconnectRequested, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    results[position] = new DriveOperationResult
                    {
                        DriveId = runtime.Id,
                        Drive = runtime.Snapshot(),
                        Error = EngineError.Create(EngineErrorKind.Cancelled, "Cancelled.", runtime.Id),
                    };
                }
                finally
                {
                    limiter.Release();
                }
            }, CancellationToken.None));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return new DriveBatchResult { Results = results };
    }

    public async ValueTask<DisconnectCheck> CanDisconnectAsync(IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        var checks = new List<DriveDisconnectCheck>();
        foreach (DriveRuntime runtime in GetOrderedRuntimes())
        {
            if (driveIds is not null && !driveIds.Contains(runtime.Id))
            {
                continue;
            }

            if (runtime.BuildDisconnectCheck() is { } check)
            {
                checks.Add(check);
            }
        }

        return new DisconnectCheck { Drives = checks };
    }

    public async ValueTask<EngineResult> CancelAsync(Guid driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.ConnectDrive, driveId) is { } refused)
        {
            return EngineResult.Failure(refused);
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (Find(driveId) is not { } runtime)
        {
            return EngineResult.Failure(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId);
        }

        await runtime.CancelAsync(cancellationToken).ConfigureAwait(false);
        return EngineResult.Success;
    }

    public async ValueTask<DriveOperationResult> SignInAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(GuardedOperation.ConnectDrive, driveId) is { } refused)
        {
            return new DriveOperationResult { DriveId = driveId, Drive = Find(driveId)?.Snapshot(), Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (Find(driveId) is not { } runtime)
        {
            return NotFound(driveId);
        }

        if (RefuseWhileStopping(driveId) is { } stopping)
        {
            return stopping;
        }

        DriveConnectOptions connect = (options ?? DriveConnectOptions.Default) with { Interactive = true };
        return await runtime.ConnectAsync(connect, forceSignIn: true, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<EngineResult<SpaceInfo>> RefreshSpaceAsync(Guid driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        return Find(driveId) is { } runtime
            ? await runtime.RefreshSpaceAsync(cancellationToken).ConfigureAwait(false)
            : EngineResult<SpaceInfo>.Failure(EngineError.Create(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
    }

    public async ValueTask<EngineResult> OpenInFileManagerAsync(Guid driveId, OpenInFileManagerRequest? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (Find(driveId) is not { } runtime)
        {
            return EngineResult.Failure(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId);
        }

        if (runtime.Status.Mount is not { } mount)
        {
            return EngineResult.Failure(EngineErrorKind.NotConnected, "The drive is not mounted.", driveId);
        }

        string path = mount.RootPath;
        if (request?.Path is { } inner && !VfsPath.IsRoot(inner))
        {
            path = mount.RootPath.TrimEnd('\\') + "\\" + inner.TrimStart('\\');
        }

        bool opened = await _engine.FileManager.OpenAsync(path, request?.Select ?? false, cancellationToken).ConfigureAwait(false);
        return opened
            ? EngineResult.Success
            : EngineResult.Failure(EngineErrorKind.NotSupported, "The file manager cannot be reached from the engine.", driveId);
    }

    public async ValueTask<IReadOnlyList<string>> GetStoredSecretKeysAsync(Guid driveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        return [.. GetSecretKeys(driveId).Order(StringComparer.Ordinal)];
    }

    // ------------------------------------------------------------------ maintained values

    /// <summary>A provider learned a non-secret fact: it is merged into the drive's settings and stored.</summary>
    public void ApplyLearnedSetting(Guid driveId, string key, string? value) =>
        UpdateMaintained(driveId, definition =>
            string.Equals(definition.GetSetting(key), string.IsNullOrWhiteSpace(value) ? null : value.Trim(), StringComparison.Ordinal)
                ? definition
                : definition.WithSettings([new KeyValuePair<string, string?>(key, value)]));

    /// <summary>The drive was renamed in the file manager: the label alias is stored.</summary>
    public void ApplyLabelAlias(Guid driveId, string label) =>
        UpdateMaintained(driveId, definition =>
        {
            string? alias = string.IsNullOrWhiteSpace(label) || string.Equals(label, definition.Name, StringComparison.Ordinal) ? null : label;
            return string.Equals(alias, definition.LabelAlias, StringComparison.Ordinal) ? definition : definition with { LabelAlias = alias };
        });

    /// <summary>The storage reported the signed-in account: the account text of the row is stored.</summary>
    public void ApplyAccountDisplay(Guid driveId, string display) =>
        UpdateMaintained(driveId, definition =>
            string.Equals(definition.AccountDisplay, display, StringComparison.Ordinal) ? definition : definition with { AccountDisplay = display });

    private void UpdateMaintained(Guid driveId, Func<DriveDefinition, DriveDefinition> change)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _storeLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (Find(driveId) is not { } runtime)
                    {
                        return;
                    }

                    DriveDefinition current = UserDefinitionOf(runtime);
                    DriveDefinition updated = change(current);
                    if (ReferenceEquals(updated, current) || DriveDefinitionComparer.Instance.Equals(updated, current))
                    {
                        return;
                    }

                    if (await SaveListAsync(CancellationToken.None, (driveId, updated)).ConfigureAwait(false) is { } error)
                    {
                        _logger.LogWarning("A value learned for drive {DriveId} could not be stored: {Kind}.", driveId, error.Kind);
                        return;
                    }

                    DriveState previous = runtime.Status.State;
                    _userDefinitions[driveId] = updated;
                    runtime.ReplaceDefinitionSilently(
                        DriveDefinitionNormalizer.Normalize(updated, machinePolicy: _engine.Facts.Policy), resetFailure: false);
                    RaiseListChange(DriveChangeKind.Updated, runtime, runtime.Snapshot(), previous);
                }
                finally
                {
                    _storeLock.Release();
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "Storing a value learned for drive {DriveId} failed.", driveId);
            }
        });
    }

    // ------------------------------------------------------------------ IActiveDriveSource

    public IReadOnlyList<ActiveDrive> GetActiveDrives(Guid? driveId)
    {
        var result = new List<ActiveDrive>();
        foreach (DriveRuntime runtime in GetOrderedRuntimes())
        {
            if ((driveId is null || runtime.Id == driveId) && runtime.Monitor is { } monitor)
            {
                result.Add(new ActiveDrive(runtime.Id, runtime.Definition.Name, monitor));
            }
        }

        return result;
    }

    public (IVolumeMonitor? Monitor, EngineError? Error) FindMonitor(Guid driveId)
    {
        if (Find(driveId) is not { } runtime)
        {
            return (null, EngineError.Create(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
        }

        return runtime.Monitor is { } monitor
            ? (monitor, null)
            : (null, EngineError.Create(EngineErrorKind.NotConnected, "The drive is not connected.", driveId));
    }

    // ------------------------------------------------------------------ IVolumeConnectionListener

    public void OnConnectionProblem(Guid driveId, VolumeConnectionProblem problem, VfsStatus status)
    {
        try
        {
            Find(driveId)?.OnConnectionProblem(problem, status);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A connection problem of drive {DriveId} could not be handled.", driveId);
        }
    }

    // ------------------------------------------------------------------ events

    /// <summary>Raises the change of a drive's live state with the drive as it is now.</summary>
    public void RaiseStatusChanged(DriveRuntime runtime, DriveState previous)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_drives.TryGetValue(runtime.Id, out DriveRuntime? current) || !ReferenceEquals(current, runtime))
        {
            return;
        }

        lock (_eventGate)
        {
            Invoke(new DriveChange
            {
                Kind = DriveChangeKind.StatusChanged,
                Sequence = ++_sequence,
                DriveId = runtime.Id,
                Drive = runtime.Snapshot(),
                PreviousState = previous,
            });
        }

        DrivesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raises that the whole list was replaced.</summary>
    public void RaiseReset()
    {
        lock (_eventGate)
        {
            Invoke(new DriveChange { Kind = DriveChangeKind.Reset, Sequence = ++_sequence });
        }

        DrivesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseListChange(DriveChangeKind kind, DriveRuntime runtime, DriveSnapshot snapshot, DriveState? previous)
    {
        lock (_eventGate)
        {
            Invoke(new DriveChange
            {
                Kind = kind,
                Sequence = ++_sequence,
                DriveId = runtime.Id,
                Drive = kind == DriveChangeKind.Removed ? snapshot : runtime.Snapshot(),
                PreviousState = kind == DriveChangeKind.Updated ? previous : null,
            });
        }

        DrivesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Invoke(DriveChange change)
    {
        EventHandler<EngineEventArgs<DriveChange>>? handler = DriveChanged;
        if (handler is null)
        {
            return;
        }

        var args = new EngineEventArgs<DriveChange>(change);
        foreach (EventHandler<EngineEventArgs<DriveChange>> single in handler.GetInvocationList().Cast<EventHandler<EngineEventArgs<DriveChange>>>())
        {
            try
            {
                single(this, args);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "A drive-change handler failed.");
            }
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task WaitLoadedAsync(CancellationToken cancellationToken)
    {
        if (!_loaded.Task.IsCompleted)
        {
            await _loaded.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private ProviderDescriptor? FindDescriptor(string storageKey) =>
        StorageCatalog.Find(storageKey) ?? _engine.Providers.FindDescriptor(storageKey);

    /// <summary>Validates a definition against the other drives, the stored and the typed secrets.</summary>
    public DriveValidationResult Validate(DriveDefinition definition, DriveSecrets? typed = null)
    {
        var newSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (typed is not null)
        {
            foreach (KeyValuePair<string, string?> pair in typed.Values)
            {
                if (!string.IsNullOrEmpty(pair.Value))
                {
                    newSecrets[pair.Key] = pair.Value;
                }
            }
        }

        var stored = new HashSet<string>(GetSecretKeys(definition.Id), StringComparer.Ordinal);
        if (typed is not null)
        {
            foreach (KeyValuePair<string, string?> pair in typed.Values.Where(pair => string.IsNullOrEmpty(pair.Value)))
            {
                stored.Remove(pair.Key);
            }
        }

        return DriveDefinitionValidator.Validate(definition, new DriveValidationContext
        {
            Drives = [.. _drives.Values.Select(runtime => runtime.Definition)],
            Descriptor = FindDescriptor(definition.StorageKey),
            StoredSecrets = stored,
            NewSecrets = newSecrets,
            Policy = _engine.Facts.Policy,
        });
    }

    /// <summary>Validates a stored definition before it is connected.</summary>
    public DriveValidationResult ValidateStored(DriveDefinition definition) => Validate(definition);

    private IReadOnlySet<string> GetSecretKeys(Guid driveId)
    {
        if (driveId == Guid.Empty)
        {
            return new HashSet<string>();
        }

        try
        {
            return _engine.Secrets.GetKeys(SecretScope.ForDrive(driveId));
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning(exception, "The stored secret keys of drive {DriveId} could not be read.", driveId);
            return new HashSet<string>();
        }
    }

    private EngineError? StoreSecrets(DriveDefinition definition, DriveSecrets secrets)
    {
        try
        {
            _engine.Secrets.ApplyDrivePersistence(definition.Id, definition.Behavior.SignInOnEachConnection);
            if (!secrets.IsEmpty)
            {
                _engine.Secrets.SetMany(SecretScope.ForDrive(definition.Id), secrets.Values);
            }

            return null;
        }
        catch (SecretStoreException exception)
        {
            _logger.LogError(exception, "The secrets of drive {DriveId} could not be stored.", definition.Id);
            return EngineError.Create(
                exception.Kind == SecretStoreErrorKind.ProtectionUnavailable ? EngineErrorKind.SecretStoreUnavailable : EngineErrorKind.SecretStoreFailed,
                exception.Message,
                definition.Id);
        }
    }

    private void TryDeleteSecrets(Guid driveId)
    {
        try
        {
            _engine.Secrets.DeleteScope(SecretScope.ForDrive(driveId));
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning(exception, "The secrets of drive {DriveId} could not be deleted.", driveId);
        }
    }

    private void DeleteCacheFolder(DriveDefinition definition)
    {
        string folder = _engine.GetCacheSettings().GetDriveDirectory(definition.Id);
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The cache folder of drive {DriveId} could not be deleted completely.", definition.Id);
        }
    }

    private void DropMetadataSnapshot(DriveDefinition definition)
    {
        string path = Path.Combine(
            VolumeCacheLocations.ForDriveDirectory(_engine.GetCacheSettings().GetDriveDirectory(definition.Id)).IndexDirectory,
            CacheLayout.MetadataSnapshotFileName);
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The metadata checkpoint of drive {DriveId} could not be invalidated.", definition.Id);
        }
    }

    private async Task<DriveCacheUsage?> TryGetCacheUsageAsync(DriveDefinition definition, CancellationToken cancellationToken)
    {
        try
        {
            VolumeCacheOptions options = _engine.GetCacheSettings().ForDrive(definition.Id);
            IDriveCacheView view = _engine.VolumeFactory.OpenCache(definition.Id, options);
            return await view.GetUsageAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The cache of drive {DriveId} could not be measured.", definition.Id);
            return null;
        }
    }

    /// <summary>Writes the list, with some definitions replaced, through the drive store.</summary>
    private async Task<EngineError?> SaveListAsync(CancellationToken cancellationToken, params (Guid Id, DriveDefinition Definition)[] replacements)
    {
        var definitions = new List<DriveDefinition>(_drives.Count);
        foreach (DriveRuntime runtime in _drives.Values)
        {
            DriveDefinition definition = UserDefinitionOf(runtime);
            foreach ((Guid id, DriveDefinition replacement) in replacements)
            {
                if (id == runtime.Id)
                {
                    definition = replacement;
                }
            }

            definitions.Add(definition);
        }

        StoreError? error = await _engine.DriveStore.SaveAsync(definitions, cancellationToken).ConfigureAwait(false);
        if (error is null)
        {
            return null;
        }

        _logger.LogError("The drive list could not be stored: {Kind}.", error.Kind);
        return EngineError.FromStore(error);
    }

    private static DriveOperationResult NotFound(Guid driveId) => new()
    {
        DriveId = driveId,
        Error = EngineError.Create(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId),
    };

    private static DriveOperationResult Busy(DriveRuntime runtime) => new()
    {
        DriveId = runtime.Id,
        Drive = runtime.Snapshot(),
        Error = EngineError.Create(EngineErrorKind.DriveBusy, "Another operation on the drive is running.", runtime.Id),
    };

    private static DriveOperationResult InUse(DriveRuntime runtime, DriveDisconnectCheck check, string message) => new()
    {
        DriveId = runtime.Id,
        Drive = runtime.Snapshot(),
        Error = EngineError.Create(EngineErrorKind.DriveInUse, message, runtime.Id),
        InUse = check,
    };

    private static DriveOperationResult InvalidDefinition(DriveDefinition definition, DriveValidationResult validation, DriveSnapshot? drive = null)
    {
        DriveValidationError? first = validation.Errors.FirstOrDefault();
        return new DriveOperationResult
        {
            DriveId = definition.Id,
            Drive = drive,
            Validation = validation,
            Error = new EngineError
            {
                Kind = first?.Code == DriveValidationCode.UnknownStorage ? EngineErrorKind.UnknownStorage : EngineErrorKind.InvalidDriveDefinition,
                Message = "The drive definition is not valid.",
                DriveId = definition.Id,
                OptionKey = first?.Key,
            },
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopAutomation();
        await Task.CompletedTask.ConfigureAwait(false);
        _storeLock.Dispose();
    }
}
