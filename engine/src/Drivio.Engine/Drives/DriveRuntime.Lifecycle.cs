using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>What became of a wait for pending uploads.</summary>
internal enum SaveOutcome
{
    /// <summary>Nothing was pending, or everything was uploaded.</summary>
    Completed = 0,

    /// <summary>The rest stays in the upload journal for the next connection.</summary>
    LeftForLater = 1,

    /// <summary>The user called the disconnect or exit off.</summary>
    Cancelled = 2,
}

internal sealed partial class DriveRuntime
{
    /// <summary>Disconnects the drive, or clears its error, or stops its retries.</summary>
    /// <param name="options">How.</param>
    /// <param name="saveReason">Why pending uploads would be saved.</param>
    /// <param name="stopTrigger">The trigger that ends the retries of a reconnecting drive: disconnect or cancel.</param>
    /// <param name="cancellationToken">Cancels the wait for pending uploads.</param>
    public async ValueTask<DriveOperationResult> DisconnectAsync(
        DriveDisconnectOptions options, SaveReason saveReason, DriveTrigger stopTrigger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DriveState state;
        DriveConnection? connection;
        ReconnectLoop? loop = null;
        ConnectAttempt? superseded = null;
        lock (_sync)
        {
            state = _status.State;
            if (_disconnecting || _activityOverride is not null)
            {
                return Fail(EngineErrorKind.DriveBusy, "Another operation on the drive is running.");
            }

            switch (state)
            {
                case DriveState.Disconnected:
                    return Fail(EngineErrorKind.NotConnected, "The drive is not connected.");
                case DriveState.Connecting:
                case DriveState.WaitingForSignIn:
                case DriveState.SavingPendingUploads:
                case DriveState.Disconnecting:
                    return Fail(EngineErrorKind.DriveBusy, "A connect or disconnect of the drive is running.");
            }

            _disconnecting = true;
            connection = _connection;
            if (state == DriveState.Reconnecting)
            {
                loop = _reconnect;
                _reconnect = null;
                superseded = _attempt;
                if (superseded is not null)
                {
                    superseded.Superseded = true;
                }
            }
        }

        Task<DriveOperationResult> work = DisconnectCoreAsync(state, connection, loop, superseded, options, saveReason, stopTrigger, cancellationToken);
        if (!options.WaitForCompletion)
        {
            _ = work.ContinueWith(
                task => _logger.LogError(task.Exception, "Disconnecting drive {DriveId} failed.", Id),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return Succeeded();
        }

        return await work.ConfigureAwait(false);
    }

    /// <summary>Tells which programs have which files open and what is not uploaded yet.</summary>
    public DriveDisconnectCheck? BuildDisconnectCheck()
    {
        DriveConnection? connection = Connection;
        return connection is { IsLive: true } ? BuildDisconnectCheck(connection) : null;
    }

    /// <summary>Saves the pending uploads before the engine stops (the first step of a shutdown).</summary>
    public async Task<SaveOutcome> SaveForShutdownAsync(SaveReason reason, DateTimeOffset? deadline, bool canCancel, CancellationToken cancellationToken)
    {
        DriveConnection? connection;
        lock (_sync)
        {
            connection = _status.State == DriveState.Connected && !_disconnecting ? _connection : null;
        }

        if (connection is not { IsLive: true } || connection.Session.Volume.GetUsage().PendingUploads == 0)
        {
            return SaveOutcome.Completed;
        }

        lock (_sync)
        {
            if (_disconnecting)
            {
                return SaveOutcome.Completed;
            }

            _disconnecting = true;
        }

        try
        {
            return await SaveBeforeDisconnectAsync(connection, reason, deadline, canCancel, cancellationToken, keepSavingState: true).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _disconnecting = false;
            }
        }
    }

    /// <summary>Takes the drive away for a shutdown: stops attempts and retries and unmounts whatever is mounted.</summary>
    public async Task<DriveOperationResult> ShutdownAsync(bool sessionEnding)
    {
        ConnectAttempt? attempt;
        ReconnectLoop? loop;
        lock (_sync)
        {
            attempt = _attempt;
            loop = _reconnect;
            _reconnect = null;
            if (attempt is not null)
            {
                attempt.Superseded = true;
            }
        }

        loop?.Stop(Fail(EngineErrorKind.Cancelled, "The engine is stopping."));
        if (attempt is not null)
        {
            try
            {
                attempt.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            await attempt.Completion.Task.ConfigureAwait(false);
        }

        DriveConnection? connection;
        DriveState previous = DriveState.Disconnected;
        bool moved = false;
        lock (_sync)
        {
            connection = _connection;
            _disconnecting = true;
            DriveTrigger? trigger = _status.State switch
            {
                DriveState.Connected or DriveState.Reconnecting => DriveTrigger.DisconnectRequested,
                DriveState.SavingPendingUploads => DriveTrigger.SaveCompleted,
                DriveState.Connecting => DriveTrigger.CancelRequested,
                DriveState.WaitingForSignIn => DriveTrigger.CancelRequested,
                DriveState.Error or DriveState.SignInRequired => DriveTrigger.Reset,
                _ => null,
            };
            if (trigger is { } value)
            {
                moved = TransitionLocked(value, null, out previous);
            }
        }

        try
        {
            if (moved)
            {
                Publish(previous);
            }

            if (connection is not null)
            {
                await TearDownAsync(connection, unmount: true, force: true, sessionEnding ? UnmountReason.SessionEnding : UnmountReason.Requested).ConfigureAwait(false);
            }

            bool completed;
            lock (_sync)
            {
                completed = _status.State == DriveState.Disconnecting && TransitionLocked(DriveTrigger.DisconnectCompleted, null, out previous);
            }

            if (completed)
            {
                Publish(previous);
            }

            ClearSessionSecrets();
            return Succeeded();
        }
        finally
        {
            lock (_sync)
            {
                _disconnecting = false;
            }
        }
    }

    /// <summary>
    /// Reads the capacity figures again a moment from now (<see cref="EngineTuning.SpaceRefreshAfterUpload"/>),
    /// after an upload changed the used space; several calls in that moment share one read. Never blocks.
    /// </summary>
    public void ScheduleSpaceRefresh()
    {
        lock (_sync)
        {
            if (_spaceRefresh is not null || _connection is not { IsLive: true })
            {
                return;
            }

            _spaceRefresh = _engine.Time.CreateTimer(
                static state => _ = ((DriveRuntime)state!).RunScheduledSpaceRefreshAsync(),
                this,
                _engine.Tuning.SpaceRefreshAfterUpload,
                Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RunScheduledSpaceRefreshAsync()
    {
        lock (_sync)
        {
            _spaceRefresh?.Dispose();
            _spaceRefresh = null;
        }

        try
        {
            using var limit = new CancellationTokenSource(_engine.Tuning.SpaceReadTimeout, _engine.Time);
            EngineResult<SpaceInfo> result = await RefreshSpaceAsync(limit.Token).ConfigureAwait(false);
            if (result.Error is { } error && error.Kind != EngineErrorKind.NotConnected)
            {
                _logger.LogDebug("The capacity of drive {DriveId} could not be read after an upload: {Kind}.", Id, error.Kind);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The capacity of drive {DriveId} could not be read after an upload.", Id);
        }
    }

    /// <summary>Reads the capacity figures now and publishes them.</summary>
    public async ValueTask<EngineResult<SpaceInfo>> RefreshSpaceAsync(CancellationToken cancellationToken)
    {
        DriveConnection? connection = Connection;
        if (connection is not { IsLive: true })
        {
            return EngineResult<SpaceInfo>.Failure(EngineError.Create(EngineErrorKind.NotConnected, "The drive is not connected.", Id));
        }

        VfsResult<VolumeSpace> result = await connection.Session.Volume.RefreshSpaceAsync(cancellationToken).ConfigureAwait(false);
        SpaceInfo space;
        if (result.IsSuccess)
        {
            space = ToSpaceInfo(result.Value) ?? SpaceInfo.Unknown;
        }
        else if (result.Status == VfsStatus.NotSupported)
        {
            space = SpaceInfo.Unknown;
        }
        else if (result.Status == VfsStatus.Cancelled && cancellationToken.IsCancellationRequested)
        {
            return EngineResult<SpaceInfo>.Failure(EngineError.Create(EngineErrorKind.Cancelled, "Cancelled.", Id));
        }
        else
        {
            return EngineResult<SpaceInfo>.Failure(FromVolumeStatus(result.Status, "The capacity could not be read: " + result.Status + "."));
        }

        UpdateSpaceFromVolume(connection);
        return EngineResult<SpaceInfo>.Success(space);
    }

    /// <summary>Re-checks the drive after the machine resumed: refreshes the session, re-defines letters, retries at once.</summary>
    public async Task OnResumedAsync()
    {
        WakeReconnect();
        DriveConnection? connection = Connection;
        if (connection is not { IsLive: true })
        {
            return;
        }

        try
        {
            await connection.Mounted.RefreshSessionMappingsAsync(connection.Lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The letter of drive {DriveId} could not be re-checked after resume.", Id);
        }

        await RunHealthCheckAsync(connection, forceRefresh: true).ConfigureAwait(false);
    }

    /// <summary>The volume detected a connectivity problem.</summary>
    public void OnConnectionProblem(VolumeConnectionProblem problem, VfsStatus status)
    {
        DriveConnection? connection = Connection;
        if (connection is null)
        {
            return;
        }

        IStorageProvider provider = connection.Provider;
        var cause = new StorageError
        {
            Kind = problem == VolumeConnectionProblem.SignInRequired ? StorageErrorKind.AuthenticationRequired : StorageErrorKind.Offline,
            Message = "The volume reported " + status + ".",
            IsTransient = problem == VolumeConnectionProblem.ConnectionLost,
        };

        _ = Task.Run(() =>
        {
            if (problem == VolumeConnectionProblem.SignInRequired)
            {
                OnSignInRequired(connection, provider, cause);
            }
            else
            {
                OnConnectionLost(connection, provider, cause);
            }
        });
    }

    /// <summary>Passes new cache values to the running volume.</summary>
    public bool TryUpdateVolumeOptions(VolumeOptionsUpdate update)
    {
        DriveConnection? connection = Connection;
        if (connection is not { IsLive: true })
        {
            return false;
        }

        try
        {
            return connection.Session.Monitor.TryUpdateOptions(update);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The options of drive {DriveId} could not be updated while it runs.", Id);
            return false;
        }
    }

    private async Task<DriveOperationResult> DisconnectCoreAsync(
        DriveState state, DriveConnection? connection, ReconnectLoop? loop, ConnectAttempt? superseded,
        DriveDisconnectOptions options, SaveReason saveReason, DriveTrigger stopTrigger, CancellationToken cancellationToken)
    {
        try
        {
            return state switch
            {
                DriveState.Error or DriveState.SignInRequired => await ResetAsync(connection).ConfigureAwait(false),
                DriveState.Reconnecting => await StopReconnectingAsync(connection, loop, superseded, stopTrigger).ConfigureAwait(false),
                _ => await DisconnectConnectedAsync(connection!, options, saveReason, cancellationToken).ConfigureAwait(false),
            };
        }
        finally
        {
            lock (_sync)
            {
                _disconnecting = false;
            }
        }
    }

    private async Task<DriveOperationResult> ResetAsync(DriveConnection? connection)
    {
        if (connection is not null)
        {
            await TearDownAsync(connection, unmount: true, force: true, UnmountReason.Requested).ConfigureAwait(false);
        }

        DriveState previous;
        bool moved;
        lock (_sync)
        {
            moved = TransitionLocked(DriveTrigger.Reset, null, out previous);
        }

        if (moved)
        {
            Publish(previous);
        }

        _engine.Notices.ClearRepeatsForDrive(Id);
        return Succeeded();
    }

    private async Task<DriveOperationResult> StopReconnectingAsync(DriveConnection? connection, ReconnectLoop? loop, ConnectAttempt? superseded, DriveTrigger stopTrigger)
    {
        loop?.Stop(Fail(EngineErrorKind.Cancelled, "The retries were stopped."));
        if (superseded is not null)
        {
            try
            {
                superseded.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _engine.Broker.WithdrawForDrive(Id);
            await superseded.Completion.Task.ConfigureAwait(false);
        }

        DriveState previous;
        bool moved;
        lock (_sync)
        {
            // A superseded attempt that went to sign-in may have left the drive waiting; it is called off as well.
            if (_status.State is DriveState.WaitingForSignIn or DriveState.Connecting)
            {
                moved = TransitionLocked(DriveTrigger.CancelRequested, null, out previous);
            }
            else
            {
                moved = TransitionLocked(stopTrigger, null, out previous);
            }
        }

        if (moved)
        {
            Publish(previous);
        }

        connection ??= Connection;
        if (connection is not null)
        {
            await TearDownAsync(connection, unmount: true, force: true, UnmountReason.Requested).ConfigureAwait(false);
        }

        bool completed;
        lock (_sync)
        {
            completed = _status.State == DriveState.Disconnecting && TransitionLocked(DriveTrigger.DisconnectCompleted, null, out previous);
        }

        if (completed)
        {
            Publish(previous);
        }

        RaiseDisconnected();
        return Succeeded();
    }

    private async Task<DriveOperationResult> DisconnectConnectedAsync(
        DriveConnection connection, DriveDisconnectOptions options, SaveReason saveReason, CancellationToken cancellationToken)
    {
        if (!options.Force)
        {
            DriveDisconnectCheck check = BuildDisconnectCheck(connection);
            if (!check.HasNoOpenFiles)
            {
                if (options.Origin != DriveCommandOrigin.Window)
                {
                    _engine.Notices.RaiseVolume(EngineNotification.Create(EngineNotificationKind.DriveInUseOnDisconnect, Id, _engine.Time) with
                    {
                        Arguments = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["open.files"] = check.Processes.Sum(process => process.Files.Count).ToString(CultureInfo.InvariantCulture),
                            ["pending.uploads"] = check.PendingUploads.ToString(CultureInfo.InvariantCulture),
                        },
                    });
                }

                return new DriveOperationResult
                {
                    DriveId = Id,
                    Drive = Snapshot(),
                    Error = EngineError.Create(EngineErrorKind.DriveInUse, "Programs have files open on the drive.", Id),
                    InUse = check,
                };
            }
        }

        bool leavePending = false;
        if (connection.Session.Volume.GetUsage().PendingUploads > 0)
        {
            if (options.PendingUploads == PendingUploadHandling.Wait)
            {
                SaveOutcome outcome = await SaveBeforeDisconnectAsync(connection, saveReason, null, canCancel: true, cancellationToken, keepSavingState: false).ConfigureAwait(false);
                if (outcome == SaveOutcome.Cancelled)
                {
                    return new DriveOperationResult
                    {
                        DriveId = Id,
                        Drive = Snapshot(),
                        Error = EngineError.Create(EngineErrorKind.Cancelled, "The disconnect was called off.", Id),
                    };
                }

                leavePending = outcome == SaveOutcome.LeftForLater;
            }
            else
            {
                leavePending = true;
            }
        }

        DriveState previous;
        bool moved;
        ReconnectLoop? loop = null;
        lock (_sync)
        {
            switch (_status.State)
            {
                case DriveState.SavingPendingUploads:
                    moved = TransitionLocked(DriveTrigger.SaveCompleted, null, out previous);
                    break;
                case DriveState.Reconnecting:
                    // The connection was lost while saving; the disconnect goes on and leaves the rest for later.
                    loop = _reconnect;
                    _reconnect = null;
                    leavePending = true;
                    moved = TransitionLocked(DriveTrigger.DisconnectRequested, null, out previous);
                    break;
                default:
                    moved = TransitionLocked(DriveTrigger.DisconnectRequested, null, out previous);
                    break;
            }
        }

        loop?.Stop(Fail(EngineErrorKind.Cancelled, "The drive is being disconnected."));
        if (moved)
        {
            Publish(previous);
        }

        connection.Unmounting = true;
        connection.StopWork();
        UnmountResult unmount = await connection.Mounted.UnmountAsync(
            new UnmountOptions
            {
                Force = options.Force || leavePending || connection.Session.Volume.GetUsage().PendingUploads > 0,
                Reason = UnmountReason.Requested,
            },
            CancellationToken.None).ConfigureAwait(false);

        if (!unmount.Succeeded)
        {
            connection.Unmounting = false;
            lock (_sync)
            {
                moved = TransitionLocked(DriveTrigger.DisconnectFailed, null, out previous);
            }

            connection.RestartWork();
            StartHealthCheck(connection);
            if (moved)
            {
                Publish(previous);
            }

            if (unmount.Outcome == UnmountOutcome.RefusedInUse)
            {
                return new DriveOperationResult
                {
                    DriveId = Id,
                    Drive = Snapshot(),
                    Error = EngineError.Create(EngineErrorKind.DriveInUse, "The drive is in use.", Id),
                    InUse = BuildDisconnectCheck(connection),
                };
            }

            EngineError error = unmount.Error is { } mountError
                ? EngineError.FromMount(mountError, Id) with { Kind = EngineErrorKind.UnmountFailed }
                : EngineError.Create(EngineErrorKind.UnmountFailed, "The drive could not be unmounted.", Id);
            return Fail(error);
        }

        await TearDownAsync(connection, unmount: false, force: true, UnmountReason.Requested).ConfigureAwait(false);
        lock (_sync)
        {
            moved = TransitionLocked(DriveTrigger.DisconnectCompleted, null, out previous);
        }

        if (moved)
        {
            Publish(previous);
        }

        RaiseDisconnected();
        return Succeeded();
    }

    private async Task<SaveOutcome> SaveBeforeDisconnectAsync(
        DriveConnection connection, SaveReason reason, DateTimeOffset? deadline, bool canCancel, CancellationToken cancellationToken, bool keepSavingState)
    {
        DriveState previous;
        bool moved;
        lock (_sync)
        {
            moved = TransitionLocked(DriveTrigger.SaveStarted, status => status with { WaitReason = DriveWaitReason.PendingUploads }, out previous);
        }

        if (!moved)
        {
            return SaveOutcome.LeftForLater;
        }

        Publish(previous);

        VolumeUsage usage = connection.Session.Volume.GetUsage();
        SaveCoordinator.SaveEntry entry = _engine.Saves.Begin(
            Id, Definition.Name, reason, deadline, canCancel,
            new VolumeFlushProgress { PendingUploads = usage.PendingUploads, PendingBytes = usage.PendingUploadBytes });
        lock (_sync)
        {
            _save = entry;
        }

        using var flushCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Lifetime.Token);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);
        using var deadlineCancellation = new CancellationTokenSource();
        Task deadlineTask = deadline is { } until
            ? Task.Delay(Max(until - _engine.Time.GetUtcNow(), TimeSpan.Zero), _engine.Time, deadlineCancellation.Token)
            : Task.Delay(Timeout.InfiniteTimeSpan, deadlineCancellation.Token);

        Task<VfsResult> flush = connection.Session.FlushAsync(entry, flushCancellation.Token).AsTask();
        Task winner = await Task.WhenAny(flush, entry.Decision.Task, cancelled.Task, deadlineTask).ConfigureAwait(false);
        await deadlineCancellation.CancelAsync().ConfigureAwait(false);

        SaveOutcome outcome;
        if (winner == cancelled.Task || (winner == entry.Decision.Task && entry.Decision.Task.Result == SaveDecision.Cancel))
        {
            outcome = SaveOutcome.Cancelled;
        }
        else if (winner == flush && flush.Result.IsSuccess)
        {
            outcome = SaveOutcome.Completed;
        }
        else
        {
            outcome = SaveOutcome.LeftForLater;
        }

        await flushCancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await flush.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The flush of drive {DriveId} ended with a failure.", Id);
        }

        entry.End();
        lock (_sync)
        {
            if (ReferenceEquals(_save, entry))
            {
                _save = null;
            }
        }

        _logger.LogInformation("Saving drive {DriveId} before it is taken away ended: {Outcome}.", Id, outcome);
        if (outcome == SaveOutcome.Cancelled || !keepSavingState)
        {
            lock (_sync)
            {
                moved = outcome == SaveOutcome.Cancelled
                    && _status.State == DriveState.SavingPendingUploads
                    && TransitionLocked(DriveTrigger.CancelRequested, null, out previous);
            }

            if (moved)
            {
                Publish(previous);
            }
        }

        return outcome;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private void RaiseDisconnected()
    {
        _engine.Notices.ClearRepeatsForDrive(Id);
        _engine.Notices.Raise(
            EngineNoticeKind.DriveDisconnected,
            Id,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["drive.name"] = Definition.Name });
    }

    private void EnsureReconnectLoop(TimeSpan? demandedDelay)
    {
        ReconnectLoop loop;
        lock (_sync)
        {
            if (_status.State != DriveState.Reconnecting || _disconnecting)
            {
                return;
            }

            if (_reconnect is not null)
            {
                if (demandedDelay is not null)
                {
                    _reconnect.DemandedDelay = demandedDelay;
                }

                return;
            }

            loop = new ReconnectLoop { DemandedDelay = demandedDelay };
            _reconnect = loop;
        }

        loop.Task = Task.Run(() => RunReconnectLoopAsync(loop));
    }

    private async Task RunReconnectLoopAsync(ReconnectLoop loop)
    {
        CancellationToken token = loop.Cancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await WaitForNextAttemptAsync(loop).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                RetryRequest? request = loop.TakeRequest();
                var attempt = new ConnectAttempt(
                    request?.Options ?? new DriveConnectOptions { Interactive = false, Origin = DriveCommandOrigin.Automatic, OpenFileManager = false },
                    request?.ForceSignIn ?? false,
                    fromReconnect: true);

                DriveState previous;
                lock (_sync)
                {
                    if (!ReferenceEquals(_reconnect, loop) || _status.State != DriveState.Reconnecting || _attempt is not null || _disconnecting)
                    {
                        request?.Completion.TrySetResult(Fail(EngineErrorKind.DriveBusy, "The retries of the drive were stopped."));
                        attempt.Dispose();
                        return;
                    }

                    loop.Attempt++;
                    _attempt = attempt;
                    _activeInteractions = 0;
                    TransitionLocked(DriveTrigger.ConnectRequested, status => status with
                    {
                        Stage = DriveConnectStage.Preparing,
                        RetryAttempt = loop.Attempt,
                    }, out previous);
                }

                Publish(previous);
                await RunAttemptAsync(attempt).ConfigureAwait(false);
                request?.Completion.TrySetResult(await attempt.Completion.Task.ConfigureAwait(false));

                lock (_sync)
                {
                    if (_status.State != DriveState.Reconnecting || !ReferenceEquals(_reconnect, loop))
                    {
                        if (ReferenceEquals(_reconnect, loop))
                        {
                            _reconnect = null;
                        }

                        return;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The automatic reconnect of drive {DriveId} stopped unexpectedly.", Id);
        }
        finally
        {
            loop.TakeRequest()?.Completion.TrySetResult(Fail(EngineErrorKind.Cancelled, "The retries of the drive ended."));
        }
    }

    private async Task WaitForNextAttemptAsync(ReconnectLoop loop)
    {
        CancellationToken token = loop.Cancellation.Token;
        while (!token.IsCancellationRequested)
        {
            if (!_engine.Network.IsNetworkAvailable())
            {
                SetWait(loop, DriveWaitReason.Network, null);
                await loop.WaitAsync(_engine.Tuning.ConnectivityReprobeInterval, _engine.Time).ConfigureAwait(false);
                if (_engine.Network.IsNetworkAvailable())
                {
                    // Connectivity came back: try at once.
                    return;
                }

                continue;
            }

            TimeSpan delay = loop.DemandedDelay ?? _engine.Tuning.RetryDelay(loop.Attempt + 1);
            bool demanded = loop.DemandedDelay is not null;
            loop.DemandedDelay = null;
            SetWait(loop, demanded ? DriveWaitReason.StorageBackoff : DriveWaitReason.RetryDelay, _engine.Time.GetUtcNow() + delay);
            await loop.WaitAsync(delay, _engine.Time).ConfigureAwait(false);
            return;
        }
    }

    private void SetWait(ReconnectLoop loop, DriveWaitReason reason, DateTimeOffset? nextRetry)
    {
        DriveState previous;
        lock (_sync)
        {
            if (!ReferenceEquals(_reconnect, loop) || _status.State != DriveState.Reconnecting || _attempt is not null)
            {
                return;
            }

            previous = _status.State;
            _status = _status with
            {
                WaitReason = reason,
                NextRetryAtUtc = nextRetry,
                RetryAttempt = loop.Attempt,
                Stage = null,
            };
        }

        Publish(previous);
    }

    private void StartHealthCheck(DriveConnection connection)
    {
        TimeSpan interval = _engine.Tuning.HealthCheckInterval;
        if (interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        connection.HealthTimer?.Dispose();
        connection.HealthTimer = _engine.Time.CreateTimer(
            _ => _ = RunHealthCheckAsync(connection, forceRefresh: false),
            null,
            interval,
            interval);
    }

    /// <summary>Checks that the storage still answers; a lost connection or a refused session changes the drive's state.</summary>
    public async Task RunHealthCheckAsync(DriveConnection connection, bool forceRefresh)
    {
        IStorageProvider provider;
        IDriveTunnelLease? tunnel;
        CancellationToken lifetime;
        lock (_sync)
        {
            if (!ReferenceEquals(_connection, connection) || _status.State != DriveState.Connected)
                return;

            provider = connection.Provider;
            if (ReferenceEquals(connection.HealthProvider, provider))
            {
                // A wake or network change during a periodic check still needs a fresh session.
                connection.ForceHealthPending |= forceRefresh;
                return;
            }
            connection.HealthProvider = provider;
            connection.ForceHealthPending = false;
            tunnel = connection.Tunnel;
            lifetime = connection.Lifetime.Token;
        }

        while (true)
        {
            await ProbeSessionAsync(connection, provider, tunnel, forceRefresh, lifetime).ConfigureAwait(false);
            lock (_sync)
            {
                if (!ReferenceEquals(connection.HealthProvider, provider))
                    return;
                if (!connection.ForceHealthPending || !ReferenceEquals(_connection, connection)
                    || !ReferenceEquals(connection.Provider, provider) || _status.State != DriveState.Connected
                    || lifetime.IsCancellationRequested)
                {
                    connection.HealthProvider = null;
                    connection.ForceHealthPending = false;
                    return;
                }
                connection.ForceHealthPending = false;
                forceRefresh = true;
            }
        }
    }

    private async Task ProbeSessionAsync(DriveConnection connection, IStorageProvider provider,
        IDriveTunnelLease? tunnel, bool forceRefresh, CancellationToken lifetime)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            limit.CancelAfter(connection.Session.Monitor.Options.RemoteRequestTimeout);
            try
            {
                if (tunnel is { IsRunning: false })
                {
                    if (tunnel is CloudflareWebAccessSession)
                        throw StorageException.InteractionRequired("Cloudflare Access sign-in for the published WebDAV application");
                    throw StorageException.Offline("The drive's tunnel has stopped.");
                }
                await RefreshSessionWithRetriesAsync(provider, forceRefresh, limit.Token).ConfigureAwait(false);
                StorageItem root = await provider.GetRootAsync(limit.Token).ConfigureAwait(false);
                _ = await provider.TryGetItemAsync(root.Id, limit.Token).ConfigureAwait(false);
                UpdateSpaceFromVolume(connection);
            }
            catch (StorageException exception) when (!lifetime.IsCancellationRequested)
            {
                if (exception.Kind is StorageErrorKind.AuthenticationRequired or StorageErrorKind.InteractionRequired)
                {
                    OnSignInRequired(connection, provider, exception.ToError());
                }
                else if (exception.Kind is StorageErrorKind.Offline or StorageErrorKind.Timeout or StorageErrorKind.Transient)
                {
                    OnConnectionLost(connection, provider, exception.ToError());
                }
                else
                {
                    _logger.LogWarning("The health check of drive {DriveId} failed: {Kind}.", Id, exception.Kind);
                }
            }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
            {
                OnConnectionLost(connection, provider, new StorageError { Kind = StorageErrorKind.Timeout, Message = "The storage did not answer the health check in time.", IsTransient = true });
            }
            catch (OperationCanceledException)
            {
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The health check of drive {DriveId} failed unexpectedly.", Id);
        }
    }

    private async Task RefreshSessionWithRetriesAsync(IStorageProvider provider, bool force, CancellationToken cancellationToken)
    {
        IReadOnlyList<TimeSpan> delays = _engine.Tuning.SessionRefreshRetryDelays;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await provider.RefreshSessionAsync(force, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (StorageException exception) when (exception.IsTransient && attempt < delays.Count && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Refreshing the session of drive {DriveId} failed ({Kind}); trying again.", Id, exception.Kind);
                await Task.Delay(delays[attempt], _engine.Time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal void ApplyCapacitySnapshot()
    {
        if (Connection is { IsLive: true } connection)
            UpdateSpaceFromVolume(connection);
    }

    private void UpdateSpaceFromVolume(DriveConnection connection)
    {
        bool changed;
        DriveState previous;
        lock (_sync)
        {
            if (!ReferenceEquals(_connection, connection))
                return;

            VolumeSpace space = connection.Session.Volume.GetSpace();
            if (space.AsOf is null)
                return;
            SpaceInfo? info = ToSpaceInfo(space);
            previous = _status.State;
            changed = info != _status.Space;
            if (changed || space.AsOf != _status.SpaceAsOfUtc)
            {
                _status = _status with { Space = info, SpaceAsOfUtc = space.AsOf };
            }
        }

        if (changed)
        {
            connection.Mounted.NotifyCapacityChanged();
            Publish(previous);
        }
    }

    private void OnConnectionLost(DriveConnection connection, IStorageProvider provider, StorageError? cause)
    {
        DriveState previous;
        bool moved;
        lock (_sync)
        {
            if (!ReferenceEquals(_connection, connection) || !ReferenceEquals(connection.Provider, provider)
                || _status.State is not (DriveState.Connected or DriveState.SavingPendingUploads))
            {
                return;
            }

            EngineError error = new()
            {
                Kind = EngineErrorKind.ConnectionClosed,
                Message = cause?.Message ?? "The connection to the storage was lost.",
                DriveId = Id,
                Storage = cause,
                OccurredUtc = _engine.Time.GetUtcNow(),
            };
            moved = TransitionLocked(DriveTrigger.ConnectionLost, status => status with { Error = error }, out previous);
            if (moved)
            {
                _lastError = error;
                _save?.Decision.TrySetResult(SaveDecision.LeaveForLater);
            }
        }

        if (!moved)
        {
            return;
        }

        connection.Session.Pause(VolumePauseReason.ConnectionLost);
        Publish(previous);
        _engine.Notices.Raise(
            EngineNoticeKind.DriveReconnecting,
            Id,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["drive.name"] = Definition.Name },
            repeatKey: NotificationCenter.DriveRepeatKey(EngineNoticeKind.DriveReconnecting, Id));
        EnsureReconnectLoop(cause?.RetryAfter);
    }

    private void OnSignInRequired(DriveConnection connection, IStorageProvider provider, StorageError cause)
    {
        DriveState previous;
        bool moved;
        EngineError error = EngineError.FromStorage(cause, Id);
        lock (_sync)
        {
            if (!ReferenceEquals(_connection, connection) || !ReferenceEquals(connection.Provider, provider)
                || _status.State != DriveState.Connected)
            {
                return;
            }

            moved = TransitionLocked(DriveTrigger.SignInRejected, status => status with { Error = error }, out previous);
            if (moved)
            {
                _lastError = error;
            }
        }

        if (!moved)
        {
            return;
        }

        connection.Session.Pause(VolumePauseReason.SignInRequired);
        Publish(previous);
        _engine.Notices.Raise(
            EngineNoticeKind.DriveSignInRequired,
            Id,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["drive.name"] = Definition.Name },
            error,
            NotificationCenter.DriveRepeatKey(EngineNoticeKind.DriveSignInRequired, Id));
    }

    private void OnDismounted(object? sender, DismountedEventArgs e)
    {
        DriveConnection? connection;
        lock (_sync)
        {
            connection = _connection;
            if (connection is null || !ReferenceEquals(connection.Mounted, sender) || connection.Unmounting || connection.Dismounted)
            {
                return;
            }

            connection.Dismounted = true;
        }

        _logger.LogWarning("Drive {DriveId} was dismounted unexpectedly ({Reason}).", Id, e.Reason);
        _ = Task.Run(async () =>
        {
            try
            {
                _engine.Notices.RaiseVolume(EngineNotification.Create(EngineNotificationKind.UnexpectedDismount, Id, _engine.Time));
                await TearDownAsync(connection, unmount: false, force: true, e.Reason).ConfigureAwait(false);

                DriveState previous = DriveState.Disconnected;
                bool lost = false;
                bool changed = false;
                lock (_sync)
                {
                    if (_status.State is DriveState.Connected or DriveState.SavingPendingUploads)
                    {
                        EngineError error = EngineError.Create(EngineErrorKind.ConnectionClosed, "The drive's volume was dismounted.", Id);
                        lost = TransitionLocked(DriveTrigger.ConnectionLost, status => status with { Mount = null, Error = error }, out previous);
                        _save?.Decision.TrySetResult(SaveDecision.LeaveForLater);
                    }
                    else if (_status.Mount is not null)
                    {
                        previous = _status.State;
                        _status = _status with { Mount = null };
                        changed = true;
                    }
                }

                if (lost || changed)
                {
                    Publish(previous);
                }

                if (lost)
                {
                    EnsureReconnectLoop(null);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "Handling the dismount of drive {DriveId} failed.", Id);
            }
        });
    }

    private void OnDisplayLabelChanged(object? sender, DisplayLabelChangedEventArgs e) => OnLabelChanged(e.Label);

    private async Task TearDownAsync(DriveConnection connection, bool unmount, bool force, UnmountReason reason)
    {
        connection.Unmounting = true;
        connection.StopWork();
        connection.ReleaseSubscriptions();
        if (unmount && !connection.Dismounted && connection.Mounted.State is MountState.Mounted or MountState.Mounting)
        {
            connection.Unmounting = true;
            try
            {
                UnmountResult result = await connection.Mounted.UnmountAsync(new UnmountOptions { Force = force, Reason = reason }, CancellationToken.None).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    _logger.LogWarning("Drive {DriveId} could not be unmounted cleanly: {Outcome}.", Id, result.Outcome);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "Unmounting drive {DriveId} failed.", Id);
            }
        }

        await DisposeQuietlyAsync(connection.Mounted, _logger, "mount").ConfigureAwait(false);
        await DisposeQuietlyAsync(connection.Session, _logger, "volume").ConfigureAwait(false);
        await DisposeQuietlyAsync(connection.Provider, _logger, "provider").ConfigureAwait(false);
        await DisposeQuietlyAsync(connection.Tunnel, _logger, "drive tunnel").ConfigureAwait(false);
        connection.Tunnel = null;
        connection.Lifetime.Dispose();

        lock (_sync)
        {
            if (ReferenceEquals(_connection, connection))
            {
                _connection = null;
            }
        }

        ClearSessionSecrets();
        _manager.OnConnectionCountChanged();
    }

    private DriveDisconnectCheck BuildDisconnectCheck(DriveConnection connection)
    {
        IVolumeMonitor monitor = connection.Session.Monitor;
        string root = connection.Mounted.MountPoint.RootPath;
        var processes = new Dictionary<int, (string? Name, List<OpenFileUse> Files)>();
        foreach (OpenFileActivity file in monitor.GetOpenFiles())
        {
            string windowsPath = root.TrimEnd('\\') + "\\" + file.Path.TrimStart('\\');
            foreach (FileProcessUse use in file.Processes)
            {
                if (!processes.TryGetValue(use.ProcessId, out var entry))
                {
                    entry = (use.ProcessName, []);
                    processes[use.ProcessId] = entry;
                }

                entry.Files.Add(new OpenFileUse(file.Path, windowsPath, IsFolder: false, use.IsWriting));
            }
        }

        // The list carries the details; the volume's own figures are the authority on how much is left.
        IReadOnlyList<PendingUpload> pending = monitor.GetPendingUploads();
        VolumeUsage usage = connection.Session.Volume.GetUsage();
        return new DriveDisconnectCheck
        {
            DriveId = Id,
            Name = Definition.Name,
            MountPoint = DriveMountInfo.From(connection.Mounted.MountPoint, connection.Mounted.MountedAt).DisplayText,
            Processes = [.. processes
                .Select(pair => new ProcessOpenFiles
                {
                    ProcessId = pair.Key,
                    ProcessName = pair.Value.Name ?? _engine.Processes.Resolve(pair.Key)?.ImageName,
                    ImagePath = _engine.Processes.Resolve(pair.Key)?.ImagePath,
                    Files = pair.Value.Files,
                })
                .OrderByDescending(process => process.Files.Count)],
            PendingUploads = Math.Max(pending.Count, usage.PendingUploads),
            PendingUploadBytes = Math.Max(pending.Sum(upload => Math.Max(0, upload.LocalSize - upload.UploadedBytes)), usage.PendingUploadBytes),
            FailedUploads = pending.Count(upload => upload.NeedsAttention),
            ActiveTransfers = monitor.GetTransfers().Count,
        };
    }
}
