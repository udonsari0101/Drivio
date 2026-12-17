using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

internal sealed partial class DriveRuntime
{
    /// <summary>Connects the drive (or, while it is reconnecting, starts the next attempt at once).</summary>
    public async ValueTask<DriveOperationResult> ConnectAsync(DriveConnectOptions options, bool forceSignIn, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The administrator policy's server-address allow-list is enforced here, not only when the drive is
        // added or imported: a stored or hand-edited definition pointing at a disallowed host is refused at
        // connect, so the restriction cannot be bypassed by editing the user-writable config file. (The forced
        // axes are re-coerced on load; an address cannot be coerced, so it is refused instead.)
        DriveDefinition definition = Definition;
        if (_engine.ServiceWorkspace && definition.Mount.Scope != MountScope.Public)
        {
            return Fail(EngineError.Create(EngineErrorKind.InvalidDriveDefinition,
                "Only public drives may connect inside the machine service.", Id));
        }

        if (_engine.Facts.Policy?.ForStorage(definition.StorageKey)?.Disabled == true)
        {
            return Fail(EngineError.Create(EngineErrorKind.InvalidDriveDefinition,
                "This storage kind is disabled by the administrator policy of this computer.", Id));
        }

        if (DriveDefinitionValidator.FindDisallowedAddress(definition, definition.FindDescriptor(), _engine.Facts.Policy) is { } disallowed)
        {
            _logger.LogWarning("Drive {DriveId} was not connected: its server address is not allowed by the administrator policy.", Id);
            return Fail(EngineError.Create(
                EngineErrorKind.InvalidDriveDefinition,
                "The server address is not allowed by the administrator policy of this computer.",
                Id) with { OptionKey = disallowed.OptionKey });
        }

        Task<DriveOperationResult> completion;
        ConnectAttempt? started = null;
        DriveState previous = DriveState.Disconnected;
        lock (_sync)
        {
            if (IsNewerSchema)
            {
                return Fail(EngineError.Create(EngineErrorKind.SchemaTooNew, "The drive was stored by a newer version.", Id));
            }

            if (_activityOverride is not null || _disconnecting)
            {
                return Fail(EngineErrorKind.DriveBusy, "Another operation on the drive is running.");
            }

            switch (_status.State)
            {
                case DriveState.Connected:
                case DriveState.SavingPendingUploads:
                    return Fail(EngineErrorKind.AlreadyConnected, "The drive is already connected.");

                case DriveState.Connecting:
                case DriveState.WaitingForSignIn:
                case DriveState.Disconnecting:
                    return Fail(EngineErrorKind.DriveBusy, "A connect or disconnect of the drive is running.");

                case DriveState.Reconnecting:
                    if (_reconnect is null || _attempt is not null)
                    {
                        return Fail(EngineErrorKind.DriveBusy, "A connect attempt of the drive is running.");
                    }

                    completion = _reconnect.RetryNow(options, forceSignIn);
                    break;

                default:
                    started = new ConnectAttempt(options, forceSignIn, fromReconnect: false);
                    _attempt = started;
                    _activeInteractions = 0;
                    TransitionLocked(DriveTrigger.ConnectRequested, s => s with { Error = null, Stage = DriveConnectStage.Preparing, RetryAttempt = 0 }, out previous);
                    completion = started.Completion.Task;
                    break;
            }
        }

        if (started is not null)
        {
            Publish(previous);
            _ = Task.Run(() => RunAttemptAsync(started));
        }

        if (!options.WaitForCompletion)
        {
            return Succeeded();
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(static state => ((DriveRuntime)state!).CancelRunningAttempt(), this);
        return await completion.ConfigureAwait(false);
    }

    /// <summary>Cancels a running connect or sign-in, or the wait for pending uploads; stops the retries of a reconnecting drive.</summary>
    public async ValueTask CancelAsync(CancellationToken cancellationToken)
    {
        Task? wait = null;
        bool stopReconnect = false;
        lock (_sync)
        {
            switch (_status.State)
            {
                case DriveState.Connecting:
                case DriveState.WaitingForSignIn:
                    if (_attempt is { } attempt)
                    {
                        attempt.UserCancelled = true;
                        wait = attempt.Completion.Task;
                    }

                    break;

                case DriveState.SavingPendingUploads:
                    _save?.Decision.TrySetResult(SaveDecision.Cancel);
                    break;

                case DriveState.Reconnecting:
                    stopReconnect = !_disconnecting;
                    break;
            }
        }

        if (wait is not null)
        {
            CancelRunningAttempt();
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (stopReconnect)
        {
            await DisconnectAsync(
                new DriveDisconnectOptions { Force = true, PendingUploads = PendingUploadHandling.LeaveForLater, Origin = DriveCommandOrigin.Window },
                SaveReason.Disconnect,
                DriveTrigger.CancelRequested,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The network or the machine came back: a waiting retry starts at once.</summary>
    public void WakeReconnect()
    {
        lock (_sync)
        {
            _reconnect?.Wake();
        }
    }

    private void CancelRunningAttempt()
    {
        ConnectAttempt? attempt;
        lock (_sync)
        {
            attempt = _attempt;
            if (attempt is null || attempt.Completion.Task.IsCompleted)
            {
                return;
            }

            if (!attempt.WatchdogFired)
            {
                attempt.UserCancelled = true;
            }
        }

        try
        {
            attempt.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _engine.Broker.WithdrawForDrive(Id);
    }

    private async Task RunAttemptAsync(ConnectAttempt attempt)
    {
        DriveOperationResult result;
        attempt.Watchdog = new ConnectWatchdog(_engine.Time, _engine.Tuning.ConnectWatchdog, () =>
        {
            attempt.WatchdogFired = true;
            try
            {
                attempt.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _engine.Broker.WithdrawForDrive(Id);
        });
        attempt.Watchdog.Start();

        try
        {
            await ConnectCoreAsync(attempt).ConfigureAwait(false);
            ReleaseAttempt(attempt);
            result = Succeeded();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EngineError error = Classify(exception, attempt);
            if (error.Kind is EngineErrorKind.Internal or EngineErrorKind.Unknown)
            {
                _logger.LogError(exception, "Connecting drive {DriveId} failed unexpectedly.", Id);
            }
            else
            {
                _logger.LogInformation("Connecting drive {DriveId} failed: {Kind} {StorageKind}.", Id, error.Kind, error.StorageKind);
            }

            // The attempt is over before the state moves on, so that what follows (the retries) can start at once.
            attempt.Watchdog.Dispose();
            ReleaseAttempt(attempt);
            result = await HandleFailureAsync(attempt, error).ConfigureAwait(false);
        }
        finally
        {
            ReleaseAttempt(attempt);
            attempt.Watchdog.Dispose();
        }

        attempt.Completion.TrySetResult(result);
        attempt.Dispose();
    }

    private void ReleaseAttempt(ConnectAttempt attempt)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_attempt, attempt))
            {
                _attempt = null;
                _activeInteractions = 0;
            }
        }
    }

    private EngineError Classify(Exception exception, ConnectAttempt attempt)
    {
        if (attempt.WatchdogFired && exception is OperationCanceledException or StorageException { Kind: StorageErrorKind.Timeout })
        {
            return EngineError.Create(EngineErrorKind.Timeout, "The connect did not complete within its time limit.", Id);
        }

        return exception switch
        {
            ConnectFailure failure => failure.Error with { DriveId = Id },
            InteractionTimeoutException => EngineError.Create(EngineErrorKind.PromptTimeout, exception.Message, Id),
            OperationCanceledException => EngineError.Create(EngineErrorKind.Cancelled, "The connect was cancelled.", Id),
            SecretStoreException secret => EngineError.Create(
                secret.Kind == SecretStoreErrorKind.ProtectionUnavailable ? EngineErrorKind.SecretStoreUnavailable : EngineErrorKind.SecretStoreFailed,
                secret.Message,
                Id),
            VfsException vfs => FromVolumeStatus(vfs.Status, vfs.Message),
            StorageException storage => EngineError.FromStorage(storage.ToError(), Id),
            _ => EngineError.FromException(exception, Id),
        };
    }

    private EngineError FromVolumeStatus(VfsStatus status, string message)
    {
        if (status.IsSignInRequired())
        {
            return EngineError.FromStorage(new StorageError { Kind = StorageErrorKind.AuthenticationRequired, Message = message }, Id);
        }

        if (status.IsConnectivityFailure() || status == VfsStatus.IoTimeout)
        {
            return EngineError.FromStorage(new StorageError { Kind = StorageErrorKind.Offline, Message = message, IsTransient = true }, Id);
        }

        return status switch
        {
            VfsStatus.DiskFull => EngineError.Create(EngineErrorKind.CacheDiskFull, message, Id),
            VfsStatus.AccessDenied or VfsStatus.IoDeviceError => EngineError.Create(EngineErrorKind.CacheFailure, message, Id),
            VfsStatus.Cancelled => EngineError.Create(EngineErrorKind.Cancelled, message, Id),
            _ => EngineError.FromStorage(new StorageError { Kind = StorageErrorKind.Unknown, Message = message }, Id),
        };
    }

    private async Task ConnectCoreAsync(ConnectAttempt attempt)
    {
        CancellationToken token = attempt.Cancellation.Token;
        DriveDefinition definition = Definition;
        SetStage(attempt, DriveConnectStage.Preparing);

        if (_manager.GetBlockingProblem() is { } blocked)
        {
            throw new ConnectFailure(blocked);
        }

        ProviderDescriptor descriptor = StorageCatalog.Find(definition.StorageKey)
            ?? _engine.Providers.FindDescriptor(definition.StorageKey)
            ?? throw new ConnectFailure(EngineError.Create(EngineErrorKind.UnknownStorage, "The storage kind is not in this build's catalogue.", Id));
        IProviderFactory factory = _engine.Providers.FindFactoryFor(definition.StorageKey)
            ?? throw new ConnectFailure(EngineError.Create(EngineErrorKind.StorageNotImplemented, "This build has no provider for the storage kind.", Id));

        AppSettings settings = _engine.CurrentSettings;
        EffectiveDriveOptions effective = DriveOptionResolver.Resolve(definition, _engine.Profile, settings);
        if (!effective.MountAnswer.IsAvailable)
        {
            throw new ConnectFailure(FromCapability(effective.MountAnswer, EngineErrorKind.MountNotPossible));
        }

        DriveValidationResult validation = _manager.ValidateStored(definition);
        if (!validation.IsValid)
        {
            DriveValidationError first = validation.Errors.First();
            throw new ConnectFailure(new EngineError
            {
                Kind = EngineErrorKind.InvalidDriveDefinition,
                Message = "The drive definition is not valid: " + first.Key + " " + first.Code + ".",
                DriveId = Id,
                OptionKey = first.Key,
            });
        }

        DriveConnection? existing = Connection;
        if (existing is { IsLive: false })
        {
            await TearDownAsync(existing, unmount: false, force: true, UnmountReason.Requested).ConfigureAwait(false);
            existing = null;
        }

        if (existing is null)
        {
            MountRequest preview = DriveRuntimeMapper.ToMountRequest(definition, _engine.CreateRuntimeContext(descriptor, null, effective, definition.Advanced.Icon));
            MountError? problem = await _engine.Mounter.PreflightAsync(preview, null, token).ConfigureAwait(false);
            if (problem is not null)
            {
                throw new ConnectFailure(EngineError.FromMount(problem, Id));
            }
        }

        ApplySessionSecrets(definition, attempt.Options.SessionSecrets);
        ISecretAccessor secrets = _engine.Secrets.GetDriveSecrets(Id);
        var subject = new InteractionSubject(Id, definition.Name, definition.StorageKey);

        SetStage(attempt, DriveConnectStage.Authenticating);
        ConnectWatchdog? cloudflareWatchdog = attempt.Interactive && effective.ProxyMode == DriveProxyMode.CloudflareAccess
            ? attempt.Watchdog : null;
        cloudflareWatchdog?.Pause();
        try
        {
            attempt.Tunnel = await _engine.AcquireDriveTunnelAsync(definition, descriptor, secrets, effective,
                subject, attempt.Interactive, token).ConfigureAwait(false);
        }
        finally
        {
            cloudflareWatchdog?.Resume();
        }
        if (attempt.ForceSignIn)
        {
            attempt.SignedIn = true;
            definition = await SignInInsideConnectAsync(factory, descriptor, subject, attempt, token).ConfigureAwait(false);
        }

        ProviderContext context = CreateConnectContext(definition, descriptor, secrets, effective, attempt, subject);
        IStorageProvider provider = factory.Create(context);
        attempt.Provider = provider;
        provider = await ConnectProviderAsync(provider, factory, descriptor, secrets, effective, subject, attempt, token).ConfigureAwait(false);

        definition = Definition;
        ProviderInfo info = provider.Info;
        effective = DriveOptionResolver.Resolve(definition, _engine.Profile, _engine.CurrentSettings, info);
        AccountInfo? account = existing is not null
            ? await ReadAccountAsync(provider, token).ConfigureAwait(false)
            : null;

        DriveConnection connection;
        if (existing is not null)
        {
            bool identityMayHaveChanged = definition.Behavior.SignInOnEachConnection
                || attempt.Options.SessionSecrets is { IsEmpty: false }
                || attempt.ForceSignIn
                || attempt.SignedIn;
            if (existing.MountedDefinition is not { } mountedDefinition
                || !SameStorageLocation(mountedDefinition, definition)
                || (identityMayHaveChanged && !SameAccount(existing.Account, account))
                || DifferentKnownAccount(existing.Account, account))
            {
                attempt.PreserveConnectionOnFailure = true;
                throw new ConnectFailure(EngineError.Create(EngineErrorKind.DriveInUse,
                    "The mounted drive may belong to another account. Disconnect it before connecting with new credentials.", Id));
            }

            VfsResult resumed = await existing.Session.ResumeAsync(provider, token).ConfigureAwait(false);
            if (resumed.Status == VfsStatus.Cancelled)
                throw new OperationCanceledException(token);

            if (resumed.Status == VfsStatus.VolumeDismounted)
            {
                throw new ConnectFailure(EngineError.Create(EngineErrorKind.ConnectionClosed, "The drive's volume is gone.", Id));
            }

            IStorageProvider old = existing.Provider;
            IDriveTunnelLease? oldTunnel = existing.Tunnel;
            existing.Provider = provider;
            existing.Tunnel = attempt.Tunnel;
            existing.Effective = effective;
            attempt.Provider = null;
            attempt.Tunnel = null;
            await DisposeQuietlyAsync(old, _logger, "previous provider").ConfigureAwait(false);
            await DisposeQuietlyAsync(oldTunnel, _logger, "previous drive tunnel").ConfigureAwait(false);
            connection = existing;
            await ReadInitialSpaceAsync(connection.Session.Volume, attempt, token).ConfigureAwait(false);
        }
        else
        {
            connection = await CreateAndMountAsync(definition, descriptor, provider, info, effective, subject, attempt, token).ConfigureAwait(false);
        }

        account ??= await ReadAccountAsync(provider, token).ConfigureAwait(false);

        Complete(attempt, connection, existing is null, definition, info, effective, account);
    }

    private ProviderContext CreateConnectContext(
        DriveDefinition definition, ProviderDescriptor descriptor, ISecretAccessor secrets, EffectiveDriveOptions effective,
        ConnectAttempt attempt, InteractionSubject subject)
    {
        IUserPrompt? prompt = attempt.Interactive ? new BrokerUserPrompt(_engine.Broker, subject) : null;
        return ProviderContexts.Create(_engine, definition, descriptor, secrets, effective, prompt, new LearnedSettingsSink(this),
            tunnel: attempt.Tunnel);
    }

    private async Task<IStorageProvider> ConnectProviderAsync(
        IStorageProvider provider, IProviderFactory factory, ProviderDescriptor descriptor, ISecretAccessor secrets,
        EffectiveDriveOptions effective, InteractionSubject subject, ConnectAttempt attempt, CancellationToken token)
    {
        for (int round = 1; ; round++)
        {
            try
            {
                await provider.ConnectAsync(token).ConfigureAwait(false);
                return provider;
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired
                && attempt.Interactive && !attempt.SignedIn && descriptor.UsesBrowserSignIn)
            {
                // Missing or revoked tokens: the user signs in, then the same connect is tried again.
                attempt.SignedIn = true;
                DriveDefinition definition = await SignInInsideConnectAsync(factory, descriptor, subject, attempt, token).ConfigureAwait(false);
                await DisposeQuietlyAsync(provider, _logger, "provider").ConfigureAwait(false);
                provider = factory.Create(CreateConnectContext(definition, descriptor, secrets, effective, attempt, subject));
                attempt.Provider = provider;
                round = 0;
            }
            catch (StorageException exception) when (exception is not InteractionTimeoutException && exception.IsTransient
                && round < _engine.Tuning.AuthenticationAttempts && !token.IsCancellationRequested)
            {
                _logger.LogDebug("Drive {DriveId}: authentication attempt {Round} failed ({Kind}); trying again.", Id, round, exception.Kind);
                await Task.Delay(_engine.Tuning.AuthenticationRetryDelay, _engine.Time, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Runs the interactive sign-in of the drive's storage kind inside a connect; returns the definition afterwards.</summary>
    private async Task<DriveDefinition> SignInInsideConnectAsync(
        IProviderFactory factory, ProviderDescriptor descriptor, InteractionSubject subject, ConnectAttempt attempt, CancellationToken token)
    {
        if (!attempt.Interactive)
        {
            throw StorageException.InteractionRequired("A sign-in");
        }

        ISecretAccessor secrets = _engine.Secrets.GetDriveSecrets(Id);
        if (!descriptor.UsesBrowserSignIn)
        {
            await PromptCredentialsAsync(descriptor, subject, secrets, token).ConfigureAwait(false);
        }
        else if (attempt.ForceSignIn)
        {
            OAuthToken.Clear(secrets);
        }

        DriveDefinition definition = Definition;
        var authorizer = new BrokerAuthorizer(_engine.Broker, subject, () => _engine.CurrentSettings, _logger, _engine.Texts.Find);
        ProviderContext context = ProviderContexts.Create(_engine, definition, descriptor, secrets, null, authorizer.Prompt,
            new LearnedSettingsSink(this), tunnel: attempt.Tunnel);
        AuthorizationResult result = await factory.AuthorizeAsync(context, authorizer, token).ConfigureAwait(false);
        foreach (KeyValuePair<string, string> setting in result.Settings)
        {
            Learn(setting.Key, setting.Value);
        }

        if (result.Account is { } account && !string.IsNullOrWhiteSpace(account.DisplayName))
        {
            _manager.ApplyAccountDisplay(Id, account.Email ?? account.DisplayName);
        }

        return Definition;
    }

    /// <summary>Asks for the typed credentials of the drive's sign-in fields and keeps the answers.</summary>
    private async Task PromptCredentialsAsync(ProviderDescriptor descriptor, InteractionSubject subject, ISecretAccessor secrets, CancellationToken token)
    {
        DriveDefinition definition = Definition;
        List<ProviderField> fields = [.. descriptor.Fields.Where(field => field.Group == ProviderFieldGroup.SignIn)];
        if (fields.Count == 0)
        {
            return;
        }

        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.Credentials,
            Subject = definition.GetAccountIdentity(),
            AllowRemember = !definition.Behavior.SignInOnEachConnection,
            Fields = [.. fields.Select(field => new UserPromptField
            {
                Key = field.Key,
                LabelKey = field.LabelKey,
                Kind = field.IsSecret ? ProviderFieldKind.Password : ProviderFieldKind.Text,
                IsSecret = field.IsSecret,
                InitialValue = field.IsSecret ? null : definition.GetSetting(field.Key),
                Required = field.Required,
            })],
        };

        UserPromptResponse? answer = await new BrokerUserPrompt(_engine.Broker, subject).PromptAsync(request, token).ConfigureAwait(false)
            ?? throw StorageException.AuthenticationCanceled();

        foreach (ProviderField field in fields)
        {
            string? value = answer.Get(field.Key);
            if (field.IsSecret)
            {
                secrets.Set(field.Key, value);
            }
            else if (value is not null && !string.Equals(value, definition.GetSetting(field.Key), StringComparison.Ordinal))
            {
                Learn(field.Key, value);
            }
        }
    }

    private async Task<DriveConnection> CreateAndMountAsync(
        DriveDefinition definition, ProviderDescriptor descriptor, IStorageProvider provider, ProviderInfo info,
        EffectiveDriveOptions effective, InteractionSubject subject, ConnectAttempt attempt, CancellationToken token)
    {
        SetStage(attempt, DriveConnectStage.StartingFileSystem);
        DriveRuntimeContext runtimeContext = _engine.CreateRuntimeContext(descriptor, info, effective, definition.Advanced.Icon);
        VolumeOptions volumeOptions = DriveRuntimeMapper.ToVolumeOptions(definition, runtimeContext);
        volumeOptions = volumeOptions with
        {
            Metadata = volumeOptions.Metadata with
            {
                MaxCachedItems = DriveRuntimeMapper.GetCachedItemsShare(_manager.ActiveConnectionCount + 1),
            },
        };

        var observer = new DriveVolumeObserver(this, _engine);
        bool persistMetadata = volumeOptions.Metadata.Persist
            && !definition.Behavior.SignInOnEachConnection
            && attempt.Options.SessionSecrets is not { IsEmpty: false }
            && !attempt.ForceSignIn
            && !attempt.SignedIn;
        IVirtualVolumeSession session = await _engine.VolumeFactory.CreateAsync(
            new VirtualVolumeRequest
            {
                DriveId = Id,
                Provider = provider,
                Options = volumeOptions,
                MetadataDefinitionFingerprint = persistMetadata ? DriveMetadataIdentity.Fingerprint(definition) : null,
                Label = definition.DisplayLabel,
                CreationTime = definition.CreatedUtc,
                Observer = observer,
                ConnectionListener = _manager,
                ProcessResolver = _engine.Processes,
                AccessPrompt = new BrokerProcessAccessPrompt(_engine.Broker, subject, _logger),
                LockStore = new SecretHeldLockStore(_engine.Secrets, Id, _logger),
                LoggerFactory = _engine.LoggerFactory,
                TimeProvider = _engine.Time,
            },
            token).ConfigureAwait(false);
        attempt.Session = session;

        JournalReplayResult replay = await session.ReplayJournalAsync(token).ConfigureAwait(false);
        if (replay.RecoveredUploads > 0 || replay.DamagedRecords > 0)
        {
            _logger.LogInformation(
                "Drive {DriveId}: {Recovered} pending uploads ({Bytes} bytes) recovered from the journal, {Damaged} damaged records dropped.",
                Id, replay.RecoveredUploads, replay.RecoveredBytes, replay.DamagedRecords);
        }

        await ReadInitialSpaceAsync(session.Volume, attempt, token).ConfigureAwait(false);
        SetStage(attempt, DriveConnectStage.Mounting);
        attempt.CapacityPendingAtMount = session.Volume.GetSpace().State == CapacityState.Pending;
        MountRequest mountRequest = DriveRuntimeMapper.ToMountRequest(definition, runtimeContext);
        MountResult mount = await _engine.Mounter.MountAsync(
            session.Volume,
            mountRequest,
            new InlineProgress<MountProgress>(progress => OnMountProgress(attempt, progress)),
            token).ConfigureAwait(false);
        if (!mount.Succeeded || mount.Volume is null)
        {
            throw new ConnectFailure(EngineError.FromMount(mount.Error ?? new MountError { Kind = MountErrorKind.Unknown }, Id));
        }

        attempt.Mounted = mount.Volume;
        foreach (MountError warning in mount.Warnings)
        {
            _logger.LogWarning("Drive {DriveId} was mounted with a warning: {Kind}.", Id, warning.Kind);
        }

        return new DriveConnection(provider, session, mount.Volume, descriptor, effective);
    }

    private void OnMountProgress(ConnectAttempt attempt, MountProgress progress)
    {
        if (progress.Stage is MountStage.MappingSessions or MountStage.RegisteringPresentation
            or MountStage.WaitingForVolume or MountStage.AnnouncingToShell)
        {
            try
            {
                SetStage(attempt, DriveConnectStage.AnnouncingDrive);
            }
            catch (OperationCanceledException)
            {
                // The mount itself observes the cancellation.
            }
        }
    }

    private async Task ReadInitialSpaceAsync(IVirtualVolume volume, ConnectAttempt attempt, CancellationToken token)
    {
        SetStage(attempt, DriveConnectStage.ReadingSpace);
        Task read = ReadVolumeSpaceAsync(volume, token);
        try
        {
            await read.WaitAsync(_engine.Tuning.SpaceInitialWait, _engine.Time, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The volume publishes the result as soon as the provider answers.
        }
    }

    private async Task ReadVolumeSpaceAsync(IVirtualVolume volume, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(_engine.Tuning.SpaceReadTimeout, _engine.Time);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            await volume.RefreshSpaceAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The initial capacity read of drive {DriveId} failed.", Id);
        }
    }

    private async Task<AccountInfo?> ReadAccountAsync(IStorageProvider provider, CancellationToken token)
    {
        try
        {
            return await provider.GetAccountAsync(token).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            _logger.LogDebug("Drive {DriveId}: the account could not be read ({Kind}).", Id, exception.Kind);
            return null;
        }
    }

    private static bool SameAccount(AccountInfo? previous, AccountInfo? current)
    {
        if (previous is null || current is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(previous.Id) && !string.IsNullOrWhiteSpace(current.Id))
        {
            return string.Equals(previous.Id, current.Id, StringComparison.Ordinal);
        }

        return !string.IsNullOrWhiteSpace(previous.Email)
            && !string.IsNullOrWhiteSpace(current.Email)
            && string.Equals(previous.Email, current.Email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(previous.Organization, current.Organization, StringComparison.OrdinalIgnoreCase);
    }

    private static bool DifferentKnownAccount(AccountInfo? previous, AccountInfo? current) =>
        previous is not null && current is not null
        && ((!string.IsNullOrWhiteSpace(previous.Id) && !string.IsNullOrWhiteSpace(current.Id))
            || (!string.IsNullOrWhiteSpace(previous.Email) && !string.IsNullOrWhiteSpace(current.Email)))
        && !SameAccount(previous, current);

    private static readonly HashSet<string> NonLocationLearnedSettings =
    [
        FieldKeys.LastAddressIndex, FieldKeys.ServerPlatform, FieldKeys.ServerSupportsLocks,
        FieldKeys.ServerQuirks, FieldKeys.AccountName,
    ];

    private static readonly HashSet<string> FirstConnectionLearnedSettings =
    [
        FieldKeys.CertificateThumbprint, FieldKeys.HostKey, FieldKeys.HomePath,
        FieldKeys.ServerEncoding, FieldKeys.ServerTlsMode, FieldKeys.Region, FieldKeys.ApiHost,
    ];

    private static bool SameStorageLocation(DriveDefinition previous, DriveDefinition current)
    {
        if (!string.Equals(previous.StorageKey, current.StorageKey, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string key in previous.Settings.Keys.Concat(current.Settings.Keys).Distinct(StringComparer.Ordinal))
        {
            if (NonLocationLearnedSettings.Contains(key)
                || FirstConnectionLearnedSettings.Contains(key) && !previous.Settings.ContainsKey(key))
            {
                continue;
            }

            if (!string.Equals(previous.GetSetting(key), current.GetSetting(key), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static SpaceInfo? ToSpaceInfo(VolumeSpace space) =>
        space.State == CapacityState.Pending
            ? null
            : new SpaceInfo(space.TotalBytes, space.UsedBytes, space.FreeBytes);

    private void Complete(
        ConnectAttempt attempt, DriveConnection connection, bool mountedNow, DriveDefinition definition, ProviderInfo info,
        EffectiveDriveOptions effective, AccountInfo? account)
    {
        DriveState previous;
        ReconnectLoop? finishedLoop;
        DateTimeOffset now = _engine.Time.GetUtcNow();
        lock (_sync)
        {
            if (attempt.Superseded || attempt.Cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException("The connect was cancelled at its end.");
            }

            _connection = connection;
            connection.Account = account;
            connection.MountedDefinition = definition;
            if (mountedNow)
            {
                connection.Tunnel = attempt.Tunnel;
                attempt.Tunnel = null;
            }
            attempt.Provider = null;
            attempt.Session = null;
            attempt.Mounted = null;
            if (attempt.FromReconnect)
            {
                _reconnectCount++;
            }

            DriveAccessMode access = effective.IsReadOnly
                ? effective.Access
                : info.IsReadOnly ? DriveAccessMode.ReadOnlyByStorage : DriveAccessMode.ReadWrite;
            if (_status.State == DriveState.WaitingForSignIn)
            {
                TransitionLocked(DriveTrigger.SignInCompleted, null, out _);
            }

            VolumeSpace space = connection.Session.Volume.GetSpace();
            TransitionLocked(DriveTrigger.ConnectSucceeded, status => status with
            {
                Mount = DriveMountInfo.From(connection.Mounted.MountPoint, connection.Mounted.MountedAt),
                Space = ToSpaceInfo(space),
                SpaceAsOfUtc = space.AsOf,
                Account = account,
                AddressIndex = info.AddressIndex,
                Address = info.Address,
                ConnectedSinceUtc = mountedNow ? now : status.ConnectedSinceUtc ?? now,
                Capabilities = info.Capabilities,
                ServerDescription = info.ServerDescription,
                Access = access,
                UnhonouredOptions = effective.Unhonoured,
                Error = null,
            }, out previous);

            finishedLoop = _reconnect;
            _reconnect = null;
        }

        // Outside the lock: stopping the loop runs its continuations, which take the lock themselves.
        finishedLoop?.Stop(new DriveOperationResult { DriveId = Id });

        if (mountedNow)
        {
            connection.Subscriptions.Add(new EventSubscription(
                () => connection.Mounted.Dismounted += OnDismounted,
                () => connection.Mounted.Dismounted -= OnDismounted));
            connection.Subscriptions.Add(new EventSubscription(
                () => connection.Mounted.DisplayLabelChanged += OnDisplayLabelChanged,
                () => connection.Mounted.DisplayLabelChanged -= OnDisplayLabelChanged));
            if (attempt.CapacityPendingAtMount && connection.Session.Volume.GetSpace().State != CapacityState.Pending)
                connection.Mounted.NotifyCapacityChanged();
        }

        StartHealthCheck(connection);
        MarkCountersDirty();
        Publish(previous);

        if (info.AddressIndex is { } index)
        {
            Learn(FieldKeys.LastAddressIndex, index.ToString(CultureInfo.InvariantCulture));
        }

        if (account is not null && !string.IsNullOrWhiteSpace(account.DisplayName))
        {
            _manager.ApplyAccountDisplay(Id, account.Email ?? account.DisplayName);
        }

        _engine.Notices.ClearRepeatsForDrive(Id);
        _engine.Notices.Raise(
            EngineNoticeKind.DriveConnected,
            Id,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["drive.name"] = definition.Name,
                ["mount.point"] = DriveMountInfo.From(connection.Mounted.MountPoint, connection.Mounted.MountedAt).DisplayText,
            });

        if (effective.Unhonoured.Count > 0)
        {
            _engine.Notices.Raise(
                EngineNoticeKind.DriveOptionsNotHonoured,
                Id,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["drive.name"] = definition.Name,
                    ["option.count"] = effective.Unhonoured.Count.ToString(CultureInfo.InvariantCulture),
                },
                repeatKey: NotificationCenter.DriveRepeatKey(EngineNoticeKind.DriveOptionsNotHonoured, Id));
        }

        if (UsesLegacySharedListing(definition))
        {
            _engine.Notices.Raise(
                EngineNoticeKind.SharedItemsMayBeIncomplete,
                Id,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["drive.name"] = definition.Name },
                repeatKey: NotificationCenter.DriveRepeatKey(EngineNoticeKind.SharedItemsMayBeIncomplete, Id));
        }

        if (mountedNow && ShouldOpenFileManager(attempt))
        {
            string root = connection.Mounted.MountPoint.RootPath;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _engine.FileManager.OpenAsync(root, select: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.LogWarning(exception, "The file manager could not be opened for drive {DriveId}.", Id);
                }
            });
        }

        _manager.OnConnectionCountChanged();
    }

    private bool ShouldOpenFileManager(ConnectAttempt attempt)
    {
        if (attempt.Options.OpenFileManager is { } explicitChoice)
        {
            return explicitChoice;
        }

        GeneralSettings general = _engine.CurrentSettings.General;
        return attempt.Options.Origin == DriveCommandOrigin.Automatic || attempt.FromReconnect
            ? general.OpenFileManagerOnConnect && general.OpenFileManagerOnAutomaticConnect && !attempt.FromReconnect
            : general.OpenFileManagerOnConnect;
    }

    /// <summary>Graph's legacy shared-with-me listing can be incomplete; there is no complete replacement API yet.</summary>
    internal static bool UsesLegacySharedListing(DriveDefinition definition) =>
        string.Equals(definition.FindDescriptor()?.Family, ProviderFamilies.MicrosoftGraph, StringComparison.Ordinal)
        && string.Equals(definition.ResolveSubKind(), SubKindKeys.Shared, StringComparison.Ordinal);

    private void ApplySessionSecrets(DriveDefinition definition, DriveSecrets? sessionSecrets)
    {
        _engine.Secrets.ApplyDrivePersistence(Id, definition.Behavior.SignInOnEachConnection);
        if (sessionSecrets is { IsEmpty: false })
        {
            _engine.Secrets.SetMany(SecretScope.ForDrive(Id), sessionSecrets.Values);
        }
    }

    private async Task<DriveOperationResult> HandleFailureAsync(ConnectAttempt attempt, EngineError error)
    {
        await CleanupAttemptAsync(attempt).ConfigureAwait(false);
        if (attempt.Superseded)
        {
            return Fail(error);
        }

        bool silent = attempt.UserCancelled || error.IsSilent;
        // A slow sign-in, network adapter or file-system driver can outlast the first background attempt.
        // Keep the regular reconnect backoff for these timeouts. Interactive prompts must still end.
        bool backgroundTimeout = attempt.WatchdogFired && error.Kind == EngineErrorKind.Timeout
            && !attempt.Interactive && (attempt.FromReconnect || attempt.Options.Origin == DriveCommandOrigin.Automatic);
        DriveTrigger trigger = silent
            ? DriveTrigger.CancelRequested
            : attempt.PreserveConnectionOnFailure
                ? DriveTrigger.SignInRejected
            : (attempt.WatchdogFired && !backgroundTimeout) || error.Kind == EngineErrorKind.PromptTimeout
                ? DriveTrigger.ConnectFailed
                : error.StorageKind == StorageErrorKind.InteractionRequired
                    // Nobody can be asked: the drive waits for a sign-in instead of failing (interactions contract).
                    ? DriveTrigger.SignInRejected
                    : DriveStateMachine.GetFailureTrigger(error, attempt.Interactive);
        EngineError? shown = silent ? null : error;

        var transitions = new List<DriveState>(2);
        DriveConnection? tearDown = null;
        bool startLoop = false;
        bool pauseForSignIn = false;
        DriveState next;
        lock (_sync)
        {
            if (_status.State == DriveState.WaitingForSignIn && trigger != DriveTrigger.ConnectFailed && trigger != DriveTrigger.CancelRequested)
            {
                if (TransitionLocked(DriveTrigger.SignInCompleted, null, out DriveState before))
                {
                    transitions.Add(before);
                }
            }

            if (TransitionLocked(trigger, status => status with { Error = shown, Stage = null }, out DriveState previous))
            {
                transitions.Add(previous);
            }

            next = _status.State;
            if (shown is not null)
            {
                _lastError = shown with { OccurredUtc = _engine.Time.GetUtcNow() };
            }

            switch (next)
            {
                case DriveState.Reconnecting:
                    startLoop = true;
                    break;
                case DriveState.SignInRequired:
                    pauseForSignIn = _connection is { IsLive: true };
                    break;
                case DriveState.Error:
                case DriveState.Disconnected:
                case DriveState.Disconnecting:
                    tearDown = _connection;
                    break;
            }
        }

        foreach (DriveState previous in transitions)
        {
            Publish(previous);
        }

        if (pauseForSignIn && Connection is { } paused)
        {
            paused.Session.Pause(VolumePauseReason.SignInRequired);
        }

        if (tearDown is not null)
        {
            await TearDownAsync(tearDown, unmount: true, force: true, UnmountReason.Requested).ConfigureAwait(false);
        }

        if (next == DriveState.Disconnecting)
        {
            DriveState previous;
            bool done;
            lock (_sync)
            {
                done = TransitionLocked(DriveTrigger.DisconnectCompleted, null, out previous);
            }

            if (done)
            {
                Publish(previous);
            }
        }

        if (startLoop)
        {
            EnsureReconnectLoop(error.Storage?.RetryAfter);
        }

        RaiseFailureNotices(trigger, error, attempt, transitions.Count > 0 ? transitions[^1] : next);
        return new DriveOperationResult { DriveId = Id, Drive = Snapshot(), Error = error };
    }

    private void RaiseFailureNotices(DriveTrigger trigger, EngineError error, ConnectAttempt attempt, DriveState previous)
    {
        string name = Definition.Name;
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["drive.name"] = name };
        switch (trigger)
        {
            case DriveTrigger.ConnectFailed when !attempt.Interactive || attempt.FromReconnect:
                _engine.Notices.Raise(EngineNoticeKind.DriveConnectFailed, Id, arguments, error);
                break;
            case DriveTrigger.SignInRejected:
                _engine.Notices.Raise(EngineNoticeKind.DriveSignInRequired, Id, arguments, error,
                    NotificationCenter.DriveRepeatKey(EngineNoticeKind.DriveSignInRequired, Id));
                break;
            case DriveTrigger.ConnectFailedTransient when previous != DriveState.Reconnecting || !attempt.FromReconnect:
                _engine.Notices.Raise(EngineNoticeKind.DriveReconnecting, Id, arguments, error,
                    NotificationCenter.DriveRepeatKey(EngineNoticeKind.DriveReconnecting, Id));
                break;
        }
    }

    private async Task CleanupAttemptAsync(ConnectAttempt attempt)
    {
        if (attempt.Mounted is { } mounted)
        {
            try
            {
                await mounted.UnmountAsync(new UnmountOptions { Force = true, Reason = UnmountReason.Requested }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The mount of an abandoned connect of drive {DriveId} could not be removed cleanly.", Id);
            }

            await DisposeQuietlyAsync(mounted, _logger, "mount").ConfigureAwait(false);
            attempt.Mounted = null;
        }

        await DisposeQuietlyAsync(attempt.Session, _logger, "volume").ConfigureAwait(false);
        attempt.Session = null;
        await DisposeQuietlyAsync(attempt.Provider, _logger, "provider").ConfigureAwait(false);
        attempt.Provider = null;
        await DisposeQuietlyAsync(attempt.Tunnel, _logger, "drive tunnel").ConfigureAwait(false);
        attempt.Tunnel = null;
    }

    private EngineError FromCapability(CapabilityAnswer answer, EngineErrorKind fallback)
    {
        EngineErrorKind kind = answer.Reason switch
        {
            CapabilityReason.DriverNotInstalled => EngineErrorKind.DriverNotInstalled,
            CapabilityReason.DriverVersionUnsupported => EngineErrorKind.DriverVersionUnsupported,
            CapabilityReason.DriverRebootRequired => EngineErrorKind.DriverRebootRequired,
            CapabilityReason.DriverUnusable => EngineErrorKind.DriverFailure,
            CapabilityReason.StorageUnknown => EngineErrorKind.UnknownStorage,
            CapabilityReason.StorageNotImplemented or CapabilityReason.StorageRetired => EngineErrorKind.StorageNotImplemented,
            _ => fallback,
        };
        return EngineError.Create(kind, "Not possible on this machine: " + answer.Reason + ".", Id);
    }

    /// <summary>Subscribes on creation, unsubscribes on disposal.</summary>
    private sealed class EventSubscription : IDisposable
    {
        private Action? _unsubscribe;

        public EventSubscription(Action subscribe, Action unsubscribe)
        {
            subscribe();
            _unsubscribe = unsubscribe;
        }

        public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
    }
}
