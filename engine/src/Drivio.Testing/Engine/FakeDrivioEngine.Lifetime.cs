using System.Diagnostics;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>Handshake, ready state, machine facts, shutdown and diagnostics.</summary>
    internal sealed class LifetimeService(FakeDrivioEngine engine) : IEngineLifetime, IEngineClientTracking
    {
        private static readonly TimeSpan CountsInterval = TimeSpan.FromSeconds(1);
        private readonly Dictionary<Guid, EngineClientDescription> _clients = [];
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private EngineStatus _status = EngineStatus.Stopped;
        private EngineInfo? _info;
        private DateTimeOffset _lastCountsRaise;
        private ITimer? _countsTimer;
        private Task<ShutdownResult>? _shutdown;

        public event EventHandler<EngineEventArgs<EngineStatus>>? StatusChanged;

        public EngineInfo? Info => Volatile.Read(ref _info);

        public EngineStatus Status => Volatile.Read(ref _status);

        /// <summary>The problem that keeps drives from connecting: an unfinished start or a blocked engine.</summary>
        internal EngineError? BlockingProblem => Status.State switch
        {
            EngineReadyState.Starting => EngineError.Create(EngineErrorKind.DriveBusy, "The engine is still starting."),
            EngineReadyState.Blocked => Status.Problems.Count > 0 ? Status.Problems[0] : EngineError.Create(EngineErrorKind.DriverFailure, "The engine is blocked."),
            EngineReadyState.ShuttingDown or EngineReadyState.Stopped => EngineError.Create(EngineErrorKind.EngineUnavailable, "The engine is stopping."),
            _ => null,
        };

        internal void Initialize()
        {
            DateTimeOffset now = engine.Now;
            _info = new EngineInfo
            {
                InstanceId = Guid.NewGuid(),
                ProductVersion = ProductVersion,
                HostingMode = EngineHostingMode.InProcess,
                ProcessId = Environment.ProcessId,
                UserName = "user",
                StartedUtc = now,
                MaxClients = engine.Options.MaxClients,
            };
            MachineFacts facts = engine.Options.Facts with { GatheredUtc = now };
            IReadOnlyList<EngineError> problems = ProblemsOf(facts);
            _status = new EngineStatus
            {
                State = !engine.Options.StartReady ? EngineReadyState.Starting : problems.Count > 0 ? EngineReadyState.Blocked : EngineReadyState.Ready,
                Stage = engine.Options.StartReady ? EngineStartStage.Completed : EngineStartStage.CheckingDriver,
                Problems = problems,
                Facts = facts,
                Connectivity = ConnectivityState.Online,
                ConnectivityChangedUtc = now,
                LockState = engine.LockImpl.CurrentState,
                DriveCount = engine.DriveEntries.Count,
                AsOfUtc = now,
            };
            if (engine.Options.StartReady)
            {
                _started.TrySetResult();
            }
        }

        public ValueTask<EngineHandshake> AttachAsync(EngineClientInfo client, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(client);
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                EngineInfo info = Info!;
                if (!EngineContract.IsCompatible(client.ProtocolVersion))
                {
                    return ValueTask.FromResult(new EngineHandshake
                    {
                        Engine = info,
                        Error = EngineError.Create(EngineErrorKind.ProtocolVersionMismatch, "The protocol versions do not match.") with
                        {
                            Arguments =
                            [
                                client.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                EngineContract.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                EngineContract.OldestCompatibleProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ],
                        },
                    });
                }

                // The same client: the same instance id when the client sends one, otherwise the same kind,
                // process and name (EngineClientInfo.ClientInstanceId).
                Guid? existing = _clients.Values
                    .Where(other => client.ClientInstanceId is { } instance
                        ? other.Info.ClientInstanceId == instance
                        : other.Info.ClientInstanceId is null && other.Info.Kind == client.Kind && other.Info.ProcessId == client.ProcessId && other.Info.Name == client.Name)
                    .Select(other => (Guid?)other.ClientId)
                    .FirstOrDefault();
                if (existing is null && _clients.Count >= info.MaxClients)
                {
                    return ValueTask.FromResult(new EngineHandshake
                    {
                        Engine = info,
                        Error = EngineError.Create(EngineErrorKind.TooManyClients, "The engine serves its limit of clients.") with
                        {
                            Arguments = [info.MaxClients.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                        },
                    });
                }

                Guid clientId = existing ?? Guid.NewGuid();
                _clients[clientId] = new EngineClientDescription
                {
                    ClientId = clientId,
                    Info = client,
                    AttachedUtc = existing is { } known ? _clients[known].AttachedUtc : engine.Now,
                    HasInteractionHandler = engine.InteractionsImpl.HasHandler,
                };
                if (client.DisplayLanguage is { } language)
                {
                    engine.SettingsImpl.SetWindowsLanguage(language);
                }

                Update(status => status with { ConnectedClients = _clients.Count });
                return ValueTask.FromResult(new EngineHandshake { Engine = info, Status = Status, ClientId = clientId });
            }
        }

        /// <inheritdoc />
        public ValueTask DetachAsync(Guid clientId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (_clients.Remove(clientId))
                {
                    Update(status => status with { ConnectedClients = _clients.Count });
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<EngineStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Status);
        }

        public async ValueTask<EngineStatus> WaitUntilStartedAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_started.Task.IsCompleted)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task delay = timeout == Timeout.InfiniteTimeSpan ? Task.Delay(Timeout.Infinite, stop.Token) : Task.Delay(timeout, engine.Clock, stop.Token);
                await Task.WhenAny(_started.Task, delay).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await stop.CancelAsync().ConfigureAwait(false);
            }

            return Status;
        }

        public ValueTask<MachineFacts> RefreshMachineFactsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SetFacts(Status.Facts with { GatheredUtc = engine.Now });
            return ValueTask.FromResult(Status.Facts);
        }

        public async ValueTask<ShutdownResult> ShutdownAsync(ShutdownRequest? request, IProgress<ShutdownProgress>? progress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<ShutdownResult>? running;
            Task<ShutdownResult>? mine = null;
            lock (engine.Gate)
            {
                running = _shutdown;
                if (running is null)
                {
                    request ??= new ShutdownRequest();
                    List<Guid> inUse = [.. engine.OrderedEntries()
                        .Where(entry => entry.Status.Mount is not null && entry.OpenFiles.Count > 0)
                        .Select(entry => entry.Definition.Id)];
                    if (!request.Force && inUse.Count > 0)
                    {
                        return new ShutdownResult { Outcome = ShutdownOutcome.Refused, DrivesInUse = inUse };
                    }

                    mine = RunShutdownAsync(request, progress, cancellationToken);
                    _shutdown = mine;
                }
            }

            if (mine is not null)
            {
                return await mine.ConfigureAwait(false);
            }

            ShutdownResult earlier = await running!.ConfigureAwait(false);
            return earlier.HasStopped ? earlier with { Outcome = ShutdownOutcome.AlreadyShuttingDown } : earlier;
        }

        public ValueTask<EngineDiagnostics> GetDiagnosticsAsync(DiagnosticsRequest? request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request ??= DiagnosticsRequest.Full;
            lock (engine.Gate)
            {
                using Process process = Process.GetCurrentProcess();
                DateTimeOffset now = engine.Now;
                return ValueTask.FromResult(new EngineDiagnostics
                {
                    Engine = Info!,
                    Status = Status,
                    CapturedUtc = now,
                    Uptime = now - Info!.StartedUtc,
                    WorkingSetBytes = process.WorkingSet64,
                    ManagedMemoryBytes = GC.GetTotalMemory(forceFullCollection: false),
                    ThreadCount = process.Threads.Count,
                    HandleCount = process.HandleCount,
                    PendingInteractions = engine.InteractionsImpl.PendingCount,
                    Drives = request.IncludeDrives
                        ? [.. engine.OrderedEntries().Select(entry => new DriveDiagnostics
                        {
                            DriveId = entry.Definition.Id,
                            Name = entry.Definition.Name,
                            StorageKey = entry.Definition.StorageKey,
                            State = entry.Status.State,
                            ConnectedSinceUtc = entry.Status.ConnectedSinceUtc,
                            ReconnectCount = entry.ReconnectCount,
                            Transfers = entry.Status.Transfers,
                            LastError = entry.LastError,
                        })]
                        : [],
                    Clients = request.IncludeClients ? [.. _clients.Values] : [],
                    RecentErrors = request.MaxRecentErrors > 0
                        ? [.. engine.NotificationsImpl.RecentErrors(request.MaxRecentErrors)]
                        : [],
                });
            }
        }

        public ValueTask<EnginePing> PingAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new EnginePing(engine.Now, Info!.InstanceId, Status.State));
        }

        // ------------------------------------------------------------------ internal

        internal void SetFacts(MachineFacts facts)
        {
            lock (engine.Gate)
            {
                IReadOnlyList<EngineError> problems = ProblemsOf(facts);
                Update(status => status with
                {
                    Facts = facts,
                    Problems = problems,
                    State = status.State is EngineReadyState.Ready or EngineReadyState.Blocked
                        ? problems.Count > 0 ? EngineReadyState.Blocked : EngineReadyState.Ready
                        : status.State,
                });
            }
        }

        internal void SetConnectivity(ConnectivityState state)
        {
            lock (engine.Gate)
            {
                if (Status.Connectivity == state)
                {
                    return;
                }

                Update(status => status with { Connectivity = state, ConnectivityChangedUtc = engine.Now });
                if (state == ConnectivityState.Offline)
                {
                    engine.NotificationsImpl.Raise(EngineNoticeKind.ConnectivityLost, null);
                }
                else if (state == ConnectivityState.Online)
                {
                    engine.NotificationsImpl.Raise(EngineNoticeKind.ConnectivityRestored, null);
                    engine.DriveManagerImpl.NetworkReturned();
                }
            }
        }

        internal void LockStateChanged()
        {
            lock (engine.Gate)
            {
                if (Status.LockState != engine.LockImpl.CurrentState)
                {
                    Update(status => status with { LockState = engine.LockImpl.CurrentState });
                }
            }
        }

        internal void HandlersChanged()
        {
            lock (engine.Gate)
            {
                bool has = engine.InteractionsImpl.HasHandler;
                foreach (Guid id in _clients.Keys.ToArray())
                {
                    _clients[id] = _clients[id] with { HasInteractionHandler = has };
                }

                if (Status.HasInteractionHandler != has)
                {
                    Update(status => status with { HasInteractionHandler = has });
                }
            }
        }

        internal void SavingChanged(bool saving)
        {
            lock (engine.Gate)
            {
                if (Status.IsSaving != saving)
                {
                    Update(status => status with { IsSaving = saving });
                }
            }
        }

        /// <summary>The drive counts changed: announced at most once per second.</summary>
        internal void DriveCountsChanged()
        {
            lock (engine.Gate)
            {
                int count = engine.DriveEntries.Count;
                int connected = engine.DriveEntries.Values.Count(entry => entry.Status.State == DriveState.Connected);
                if (Status.DriveCount == count && Status.ConnectedDriveCount == connected)
                {
                    return;
                }

                DateTimeOffset now = engine.Now;
                if (now - _lastCountsRaise >= CountsInterval)
                {
                    _lastCountsRaise = now;
                    Update(status => status with { DriveCount = count, ConnectedDriveCount = connected });
                    return;
                }

                _countsTimer ??= engine.Clock.CreateTimer(
                    _ =>
                    {
                        lock (engine.Gate)
                        {
                            _countsTimer?.Dispose();
                            _countsTimer = null;
                            _lastCountsRaise = DateTimeOffset.MinValue;
                            DriveCountsChanged();
                        }
                    },
                    null,
                    CountsInterval - (now - _lastCountsRaise),
                    Timeout.InfiniteTimeSpan);
            }
        }

        internal async Task CompleteStartAsync(CancellationToken cancellationToken)
        {
            foreach (EngineStartStage stage in Enum.GetValues<EngineStartStage>())
            {
                lock (engine.Gate)
                {
                    if (Status.State != EngineReadyState.Starting)
                    {
                        return;
                    }

                    Update(status => status with { Stage = stage });
                }

                await engine.StepDelayAsync(cancellationToken).ConfigureAwait(false);
            }

            lock (engine.Gate)
            {
                Update(status => status with { State = status.Problems.Count > 0 ? EngineReadyState.Blocked : EngineReadyState.Ready });
            }

            _started.TrySetResult();
        }

        private async Task<ShutdownResult> RunShutdownAsync(ShutdownRequest request, IProgress<ShutdownProgress>? progress, CancellationToken cancellationToken)
        {
            EngineReadyState before;
            lock (engine.Gate)
            {
                before = Status.State;
                Update(status => status with { State = EngineReadyState.ShuttingDown });
            }

            List<DriveEntry> saving = [];
            lock (engine.Gate)
            {
                progress?.Report(new ShutdownProgress(
                    ShutdownStage.SavingPendingUploads,
                    engine.DriveEntries.Values.Count(entry => entry.Status.Mount is not null),
                    engine.DriveEntries.Values.Sum(entry => entry.ActivePendingUploads),
                    engine.DriveEntries.Values.Sum(entry => entry.Status.Transfers.PendingUploadBytes)));
                if (request.PendingUploads == PendingUploadHandling.Wait)
                {
                    foreach (DriveEntry entry in engine.OrderedEntries().Where(entry => entry.Status.State == DriveState.Connected && entry.ActivePendingUploads > 0))
                    {
                        entry.SaveDecision = new TaskCompletionSource<SaveDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                        engine.DriveManagerImpl.Transition(entry, DriveTrigger.SaveStarted, status => status with { WaitReason = DriveWaitReason.PendingUploads });
                        saving.Add(entry);
                    }

                    if (saving.Count > 0)
                    {
                        engine.ActivityImpl.PublishSaving(request.Reason is ShutdownReason.SessionEnding or ShutdownReason.SystemShutdown ? SaveReason.SessionEnding : SaveReason.Exit);
                    }
                }
            }

            if (saving.Count > 0)
            {
                using var flush = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                TimeSpan allowance = request.FlushTimeout ?? TimeSpan.FromMilliseconds(EngineLimits.ShutdownFlushAllowanceMilliseconds);
                using ITimer limit = engine.Clock.CreateTimer(
                    _ =>
                    {
                        foreach (DriveEntry entry in saving)
                        {
                            entry.SaveDecision?.TrySetResult(SaveDecision.LeaveForLater);
                        }
                    },
                    null,
                    allowance,
                    Timeout.InfiniteTimeSpan);
                SaveDecision[] decisions = await Task.WhenAll(saving.Select(entry => WaitAsync(entry, cancellationToken))).ConfigureAwait(false);
                lock (engine.Gate)
                {
                    bool cancelled = decisions.Contains(SaveDecision.Cancel);
                    foreach (DriveEntry entry in saving)
                    {
                        entry.SaveDecision = null;
                        engine.DriveManagerImpl.Transition(
                            entry,
                            cancelled ? DriveTrigger.CancelRequested : DriveTrigger.SaveCompleted,
                            status => status with { WaitReason = DriveWaitReason.None });
                        if (!cancelled)
                        {
                            // Saved or left for later: the drive is unmounted now.
                            engine.DriveManagerImpl.FinishDisconnect(entry);
                            engine.NotificationsImpl.Raise(EngineNoticeKind.DriveDisconnected, entry.Definition.Id, ("name", entry.Definition.Name));
                        }
                    }

                    engine.ActivityImpl.PublishSaving(null);
                    if (cancelled)
                    {
                        Update(status => status with { State = before });
                        _shutdown = null;
                        return new ShutdownResult { Outcome = ShutdownOutcome.Cancelled };
                    }
                }
            }

            Guid[] mounted;
            lock (engine.Gate)
            {
                mounted = [.. engine.OrderedEntries()
                    .Where(entry => entry.Status.Mount is not null || DriveStateMachine.IsBusy(entry.Status.State))
                    .Select(entry => entry.Definition.Id)];
                progress?.Report(new ShutdownProgress(ShutdownStage.DisconnectingDrives, mounted.Length));
            }

            EngineError? firstError = null;
            foreach (Guid id in mounted)
            {
                lock (engine.Gate)
                {
                    if (engine.DriveEntries.TryGetValue(id, out DriveEntry? entry) && entry.Operation is { } operation)
                    {
                        operation.Cancel();
                    }
                }

                DriveOperationResult result = await engine.DriveManagerImpl.DisconnectCoreAsync(
                    id,
                    new DriveDisconnectOptions { Force = true, PendingUploads = PendingUploadHandling.LeaveForLater, Origin = DriveCommandOrigin.Automatic },
                    CancellationToken.None,
                    guard: false).ConfigureAwait(false);
                if (!result.Succeeded && result.Error!.Kind is not (EngineErrorKind.NotConnected or EngineErrorKind.DriveBusy or EngineErrorKind.Cancelled))
                {
                    firstError ??= result.Error;
                }
            }

            progress?.Report(new ShutdownProgress(ShutdownStage.FlushingStores));
            await engine.StepDelayAsync(CancellationToken.None).ConfigureAwait(false);
            progress?.Report(new ShutdownProgress(ShutdownStage.Stopping));
            engine.InteractionsImpl.WithdrawAll();
            int left;
            long leftBytes;
            lock (engine.Gate)
            {
                left = engine.DriveEntries.Values.Sum(entry => entry.ActivePendingUploads);
                leftBytes = engine.DriveEntries.Values.Sum(entry => entry.Uploads.Where(upload => !upload.IsFinished).Sum(upload => upload.LocalSize - upload.UploadedBytes));
                Update(status => status with { State = EngineReadyState.Stopped });
            }

            progress?.Report(new ShutdownProgress(ShutdownStage.Completed));
            return new ShutdownResult
            {
                Outcome = firstError is not null ? ShutdownOutcome.CompletedWithErrors
                    : left > 0 ? ShutdownOutcome.CompletedWithPendingUploads
                    : ShutdownOutcome.Completed,
                PendingUploadsLeft = left,
                PendingUploadBytesLeft = leftBytes,
                Error = firstError,
            };

            async Task<SaveDecision> WaitAsync(DriveEntry entry, CancellationToken token)
            {
                TimeSpan duration = engine.Options.SaveDuration;
                Task saved = duration == Timeout.InfiniteTimeSpan
                    ? Task.Delay(Timeout.Infinite, CancellationToken.None)
                    : duration <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(duration, engine.Clock, CancellationToken.None);
                Task canceled = Task.Delay(Timeout.Infinite, token);
                Task first = await Task.WhenAny(saved, entry.SaveDecision!.Task, canceled).ConfigureAwait(false);
                if (first == canceled)
                {
                    return SaveDecision.Cancel;
                }

                if (first == saved && !entry.SaveDecision.Task.IsCompleted)
                {
                    engine.ActivityImpl.CompleteUploads(entry.Definition.Id);
                    return SaveDecision.LeaveForLater;
                }

                return await entry.SaveDecision.Task.ConfigureAwait(false);
            }
        }

        private void Update(Func<EngineStatus, EngineStatus> change)
        {
            lock (engine.Gate)
            {
                EngineStatus next = change(Status) with { AsOfUtc = engine.Now };
                Volatile.Write(ref _status, next);
                engine.Raise(StatusChanged, engine, next);
            }
        }

        private static IReadOnlyList<EngineError> ProblemsOf(MachineFacts facts) => facts.Driver switch
        {
            DriverState.Ready => [],
            DriverState.NotInstalled => [EngineError.Create(EngineErrorKind.DriverNotInstalled, "The file-system driver is not installed.")],
            DriverState.VersionUnsupported => [EngineError.Create(EngineErrorKind.DriverVersionUnsupported, "The driver version is not supported.")],
            DriverState.RebootRequired => [EngineError.Create(EngineErrorKind.DriverRebootRequired, "The driver needs a restart of Windows.")],
            _ => [EngineError.Create(EngineErrorKind.DriverFailure, "The driver cannot be used.")],
        };
    }
}
