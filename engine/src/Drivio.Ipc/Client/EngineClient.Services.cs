using System.Text.Json;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Hosting;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc.Client;

/// <content>The services of the engine surface, each forwarding its members through the method table.</content>
public sealed partial class EngineClient
{
    private void OnEngineStatus(EngineStatus status)
    {
        _status = status;
        _lifetime.RaiseStatusChanged(status);
    }

    private void OnDriveChanged(DriveChange change)
    {
        RaiseDriveSequence(change.Sequence);
        _drives.RaiseDriveChanged(change);
    }

    private void RaiseDriveSequence(long sequence)
    {
        long current = Interlocked.Read(ref _driveSequence);
        while (sequence > current)
        {
            long seen = Interlocked.CompareExchange(ref _driveSequence, sequence, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    private void OnSettingsChanged(SettingsChanged change)
    {
        _currentSettings = change.Current;
        _settings.RaiseChanged(new AppSettingsChangedEventArgs(change.Previous, change.Current, change.ChangedSections));
    }

    private void OnPresentationChanged(PresentationSettings presentation)
    {
        _presentation = presentation;
        _settings.RaisePresentationChanged(presentation);
    }

    private void OnLockChanged(LockChanged change)
    {
        _lockStatus = change.Current;
        _lock.RaiseChanged(new AppLockChangedEventArgs(change.Previous, change.Current));
    }

    private void OnActivityBatch(ActivityBatch batch)
    {
        if (_activityByWireId.TryGetValue(batch.SubscriptionId, out LocalActivitySubscription? subscription))
        {
            subscription.Deliver(batch);
        }
    }

    private void OnSaveStatus(SaveStatus status)
    {
        _saveStatus = status;
        _activity.RaiseSaveStatusChanged(status);
    }

    private void OnNotice(EngineNotice notice) => _notifications.RaiseNoticeRaised(notice);

    private void OnInteractionChanged(InteractionStatus status)
    {
        if (status.IsFinished && _activeInteractions.TryRemove(status.Request.Id, out CancellationTokenSource? running))
        {
            CancelQuietly(running);
        }

        _interactions.RaiseInteractionChanged(status);
    }

    private void OnInteractionRequested(InteractionRequest request)
    {
        LocalHandlerRegistration? registration;
        lock (_gate)
        {
            registration = _handler;
        }

        if (registration is null)
        {
            _ = AnswerInteractionAsync(InteractionResponse.Unavailable(request.Id, EngineStringKeys.Interactions.Unsupported), null);
            return;
        }

        var cancellation = new CancellationTokenSource();
        if (_activeInteractions.TryRemove(request.Id, out CancellationTokenSource? previous))
        {
            CancelQuietly(previous);
        }

        _activeInteractions[request.Id] = cancellation;
        _ = Task.Run(async () =>
        {
            InteractionResponse response = await InteractionDispatcher.DispatchAsync(registration.Handler, request, cancellation.Token)
                .ConfigureAwait(false);
            _activeInteractions.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(request.Id, cancellation));
            await AnswerInteractionAsync(response, cancellation).ConfigureAwait(false);
        });
    }

    private async Task AnswerInteractionAsync(InteractionResponse response, CancellationTokenSource? cancellation)
    {
        try
        {
            if (cancellation is { IsCancellationRequested: true })
            {
                // The interaction ended elsewhere (answered, timed out, withdrawn): nothing to send.
                return;
            }

            ClientLog.InteractionAnswered(_logger, response.Id, response.Outcome.ToString());
            await InvokeAsync(ControlMethods.RespondToInteraction, response, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is EngineException or ArgumentException or OperationCanceledException or ObjectDisposedException)
        {
            ClientLog.InteractionAnswerFailed(_logger, response.Id, exception);
        }
        finally
        {
            cancellation?.Dispose();
        }
    }

    private sealed class LifetimeService(EngineClient client) : IEngineLifetime
    {
        public event EventHandler<EngineEventArgs<EngineStatus>>? StatusChanged;

        public EngineInfo? Info => client._info;

        public EngineStatus Status => client._status;

        public void RaiseStatusChanged(EngineStatus status) =>
            client.Raise(nameof(StatusChanged), () => StatusChanged?.Invoke(client, new EngineEventArgs<EngineStatus>(status)));

        public async ValueTask<EngineHandshake> AttachAsync(EngineClientInfo clientInfo, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(clientInfo);
            EngineClientInfo announced;
            lock (client._gate)
            {
                // The client object keeps its identity unless the caller names another one.
                announced = clientInfo with
                {
                    ProtocolVersion = client._options.ProtocolVersion,
                    ClientInstanceId = clientInfo.ClientInstanceId ?? client._clientInfo.ClientInstanceId,
                };
            }

            EngineHandshake handshake = await client.InvokeAsync(
                ControlMethods.Hello,
                new HelloRequest(IpcProtocol.ControlProtocol, client._options.ProtocolVersion, announced),
                cancellationToken,
                onResponse: OnResponse<EngineHandshake>(answer =>
                {
                    if (!answer.Accepted)
                    {
                        return;
                    }

                    client._info = answer.Engine;
                    if (answer.Status is { } status)
                    {
                        client._status = status;
                    }
                }),
                timeout: client._options.HandshakeTimeout).ConfigureAwait(false);
            if (handshake.Accepted)
            {
                lock (client._gate)
                {
                    client._clientInfo = announced;
                }
            }

            return handshake;
        }

        public ValueTask<EngineStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(
                ControlMethods.GetStatus, EmptyRequest.Instance, cancellationToken,
                onResponse: OnResponse<EngineStatus>(status => client._status = status));

        public ValueTask<EngineStatus> WaitUntilStartedAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            int milliseconds = timeout == Timeout.InfiniteTimeSpan || timeout < TimeSpan.Zero
                ? -1
                : (int)Math.Min(int.MaxValue, Math.Ceiling(timeout.TotalMilliseconds));
            return client.InvokeAsync(
                ControlMethods.WaitUntilStarted, new WaitStartedRequest(milliseconds), cancellationToken,
                onResponse: OnResponse<EngineStatus>(status => client._status = status));
        }

        public ValueTask<MachineFacts> RefreshMachineFactsAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RefreshMachineFacts, EmptyRequest.Instance, cancellationToken);

        public ValueTask<ShutdownResult> ShutdownAsync(ShutdownRequest? request, IProgress<ShutdownProgress>? progress, CancellationToken cancellationToken) =>
            client.InvokeAsync(
                ControlMethods.Shutdown,
                new ShutdownEngineRequest(request),
                cancellationToken,
                progress: ProgressOf(ControlEvents.ShutdownProgress, progress),
                onResponse: OnResponse<ShutdownResult>(result =>
                {
                    if (result.HasStopped)
                    {
                        lock (client._gate)
                        {
                            client._engineStopped = true;
                        }
                    }
                }));

        public ValueTask<EngineDiagnostics> GetDiagnosticsAsync(DiagnosticsRequest? request, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.GetDiagnostics, request ?? DiagnosticsRequest.Full, cancellationToken);

        public ValueTask<EnginePing> PingAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.Ping, EmptyRequest.Instance, cancellationToken);
    }

    private sealed class DriveService(EngineClient client) : IDriveManager
    {
        public event EventHandler<EngineEventArgs<DriveChange>>? DriveChanged;

        public void RaiseDriveChanged(DriveChange change) =>
            client.Raise(nameof(DriveChanged), () => DriveChanged?.Invoke(client, new EngineEventArgs<DriveChange>(change)));

        public async ValueTask<IReadOnlyList<DriveSnapshot>> GetDrivesAsync(CancellationToken cancellationToken)
        {
            DriveListResponse response = await client.InvokeAsync(
                ControlMethods.GetDrives, EmptyRequest.Instance, cancellationToken,
                onResponse: OnResponse<DriveListResponse>(list => client.RaiseDriveSequence(list.Sequence))).ConfigureAwait(false);
            return response.Drives ?? [];
        }

        public async ValueTask<DriveSnapshot?> GetDriveAsync(Guid driveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetDrive, new DriveRequest(driveId), cancellationToken).ConfigureAwait(false)).Drive;

        public ValueTask<DriveOperationResult> AddAsync(
            DriveDefinition definition, DriveSecrets? secrets, DriveAddOptions? options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(definition);
            return client.InvokeAsync(ControlMethods.AddDrive, new AddDriveRequest(definition, secrets, options), cancellationToken);
        }

        public ValueTask<DriveOperationResult> UpdateAsync(
            DriveDefinition definition, DriveSecrets? secrets, DriveUpdateOptions? options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(definition);
            return client.InvokeAsync(ControlMethods.UpdateDrive, new UpdateDriveRequest(definition, secrets, options), cancellationToken);
        }

        public ValueTask<DriveOperationResult> RemoveAsync(Guid driveId, DriveRemoveOptions? options, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RemoveDrive, new RemoveDriveRequest(driveId, options), cancellationToken);

        public ValueTask<DriveBatchResult> RemoveAllAsync(DriveRemoveOptions? options, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RemoveAllDrives, new RemoveAllDrivesRequest(options), cancellationToken);

        public ValueTask<EngineResult> ReorderAsync(IReadOnlyList<Guid> orderedDriveIds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(orderedDriveIds);
            return client.InvokeAsync(ControlMethods.ReorderDrives, new ReorderDrivesRequest(orderedDriveIds), cancellationToken);
        }

        public ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ConnectDrive, new ConnectDriveRequest(driveId, options), cancellationToken);

        public ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.DisconnectDrive, new DisconnectDriveRequest(driveId, options), cancellationToken);

        public ValueTask<DriveBatchResult> DisconnectAllAsync(DriveDisconnectOptions? options, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.DisconnectAllDrives, new DisconnectAllDrivesRequest(options), cancellationToken);

        public ValueTask<DisconnectCheck> CanDisconnectAsync(IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.CanDisconnect, new CanDisconnectRequest(driveIds), cancellationToken);

        public ValueTask<EngineResult> CancelAsync(Guid driveId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.CancelDrive, new DriveRequest(driveId), cancellationToken);

        public ValueTask<DriveOperationResult> SignInAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.SignInDrive, new ConnectDriveRequest(driveId, options), cancellationToken);

        public ValueTask<DriveValidationReport> ValidateAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            return client.InvokeAsync(ControlMethods.ValidateDraft, draft, cancellationToken);
        }

        public ValueTask<DriveTestResult> TestAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            return client.InvokeAsync(ControlMethods.TestDraft, draft, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<DriveLetterDescription>> GetDriveLettersAsync(Guid? forDriveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetDriveLetters, new DriveLettersRequest(forDriveId), cancellationToken).ConfigureAwait(false)).Letters ?? [];

        public ValueTask<EngineResult> OpenInFileManagerAsync(Guid driveId, OpenInFileManagerRequest? request, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.OpenDrive, new OpenDriveRequest(driveId, request), cancellationToken);

        public ValueTask<DriveAuthorizationResult> AuthorizeAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            return client.InvokeAsync(ControlMethods.AuthorizeDraft, draft, cancellationToken);
        }

        public ValueTask<DriveAuthorizationInfo> GetAuthorizationStateAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            return client.InvokeAsync(ControlMethods.GetAuthorizationState, draft, cancellationToken);
        }

        public ValueTask<EngineResult> DiscardDraftAsync(Guid draftDriveId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.DiscardDraft, new DriveRequest(draftDriveId), cancellationToken);

        public async ValueTask<EngineResult<RemoteChoiceList>> ListChoicesAsync(
            DriveDraft draft, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(fieldKey);
            IProgress<int>? progress = request?.Progress;
            try
            {
                return await client.InvokeAsync(
                    ControlMethods.ListChoices,
                    new ListChoicesRequest(draft, fieldKey, request?.ContinuationToken, request?.SearchText),
                    cancellationToken,
                    progress: progress is null ? null : payload => progress.Report(Read<CountProgress>(payload).Count)).ConfigureAwait(false);
            }
            catch (EngineException exception) when (exception.Kind == EngineErrorKind.EngineUnavailable && client._options.OfflineDraftQueries is { } offline)
            {
                return await offline.ListChoicesAsync(draft, fieldKey, request, cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask<EngineResult<RemoteFolderPage>> BrowseFoldersAsync(DriveDraft draft, RemoteFolderRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(request);
            try
            {
                return await client.InvokeAsync(ControlMethods.BrowseFolders, new BrowseFoldersRequest(draft, request), cancellationToken).ConfigureAwait(false);
            }
            catch (EngineException exception) when (exception.Kind == EngineErrorKind.EngineUnavailable && client._options.OfflineDraftQueries is { } offline)
            {
                return await offline.BrowseFoldersAsync(draft, request, cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask<EngineResult<RemoteFolderLink>> ResolveFolderLinkAsync(
            DriveDraft draft, string fieldKey, string link, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(fieldKey);
            ArgumentNullException.ThrowIfNull(link);
            try
            {
                return await client.InvokeAsync(ControlMethods.ResolveFolderLink, new ResolveFolderLinkRequest(draft, fieldKey, link), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (EngineException exception) when (exception.Kind == EngineErrorKind.EngineUnavailable && client._options.OfflineDraftQueries is { } offline)
            {
                return await offline.ResolveFolderLinkAsync(draft, fieldKey, link, cancellationToken).ConfigureAwait(false);
            }
        }

        public ValueTask<EngineResult<SpaceInfo>> RefreshSpaceAsync(Guid driveId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RefreshSpace, new DriveRequest(driveId), cancellationToken);

        public async ValueTask<IReadOnlyList<string>> GetStoredSecretKeysAsync(Guid driveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetDriveSecretKeys, new DriveRequest(driveId), cancellationToken).ConfigureAwait(false)).Keys ?? [];
    }

    private sealed class SettingsService(EngineClient client) : IEngineSettingsService
    {
        public event EventHandler<AppSettingsChangedEventArgs>? Changed;

        public event EventHandler<EngineEventArgs<PresentationSettings>>? PresentationChanged;

        public AppSettings Current => client._currentSettings;

        public PresentationSettings Presentation => client._presentation;

        public void RaiseChanged(AppSettingsChangedEventArgs args) =>
            client.Raise(nameof(Changed), () => Changed?.Invoke(client, args));

        public void RaisePresentationChanged(PresentationSettings presentation) =>
            client.Raise(nameof(PresentationChanged), () => PresentationChanged?.Invoke(client, new EngineEventArgs<PresentationSettings>(presentation)));

        public ValueTask<SettingsUpdateResult> UpdateAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            return client.InvokeAsync(ControlMethods.UpdateSettings, settings, cancellationToken, onResponse: TrackUpdate());
        }

        public async ValueTask<SettingsUpdateOutcome> SetSecretAsync(string secretKey, string? value, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(secretKey);
            return (await client.InvokeAsync(
                ControlMethods.SetApplicationSecret, new SetApplicationSecretRequest(secretKey, value), cancellationToken).ConfigureAwait(false)).Outcome;
        }

        public async ValueTask<IReadOnlySet<string>> GetStoredSecretKeysAsync(CancellationToken cancellationToken)
        {
            SecretKeysResponse response = await client.InvokeAsync(ControlMethods.GetApplicationSecretKeys, EmptyRequest.Instance, cancellationToken)
                .ConfigureAwait(false);
            return new HashSet<string>(response.Keys ?? [], StringComparer.Ordinal);
        }

        public async ValueTask<ProxyEndpoint?> ReadSystemProxyAsync(CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.ReadSystemProxy, EmptyRequest.Instance, cancellationToken).ConfigureAwait(false)).Endpoint;

        public ValueTask<ProxyCheckResult> CheckProxyAsync(ProxyEndpoint endpoint, string? password, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            return client.InvokeAsync(ControlMethods.CheckProxy, new CheckProxyRequest(endpoint, password), cancellationToken);
        }

        public async ValueTask<IReadOnlyList<InstalledBrowser>> GetInstalledBrowsersAsync(CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetInstalledBrowsers, EmptyRequest.Instance, cancellationToken).ConfigureAwait(false)).Browsers ?? [];

        public async ValueTask<AutostartState> GetAutostartStateAsync(CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetAutostartState, EmptyRequest.Instance, cancellationToken).ConfigureAwait(false)).State;

        public ValueTask<AppSettings> GetAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(
                ControlMethods.GetSettings, EmptyRequest.Instance, cancellationToken,
                onResponse: OnResponse<AppSettings>(settings => client._currentSettings = settings));

        public ValueTask<SettingsUpdateResult> UpdateSectionsAsync(AppSettings settings, SettingsSections sections, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            return client.InvokeAsync(
                ControlMethods.UpdateSettingsSections, new UpdateSettingsSectionsRequest(settings, sections), cancellationToken, onResponse: TrackUpdate());
        }

        public ValueTask<SettingsUpdateResult> ResetSectionsAsync(SettingsSections sections, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ResetSettingsSections, new ResetSettingsSectionsRequest(sections), cancellationToken, onResponse: TrackUpdate());

        public async ValueTask<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetLanguages, EmptyRequest.Instance, cancellationToken).ConfigureAwait(false)).Languages ?? [];

        public ValueTask<SettingsUpdateResult> ApplyLanguageAsync(string? language, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ApplyLanguage, new ApplyLanguageRequest(language), cancellationToken, onResponse: TrackUpdate());

        public ValueTask<LanguageFileResult> ApplyLanguageFileAsync(string? filePath, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ApplyLanguageFile, new ApplyLanguageFileRequest(filePath), cancellationToken);

        public ValueTask<LanguageFileResult> ReloadLanguageFileAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ReloadLanguageFile, EmptyRequest.Instance, cancellationToken);

        public ValueTask<SettingsUpdateResult> ApplyFontAsync(string? fontFamily, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ApplyFont, new ApplyFontRequest(fontFamily), cancellationToken, onResponse: TrackUpdate());

        public ValueTask<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.CheckForUpdate, EmptyRequest.Instance, cancellationToken);

        private Action<IpcEnvelope> TrackUpdate() => OnResponse<SettingsUpdateResult>(result =>
        {
            if (result.Succeeded && result.Settings is not null)
            {
                client._currentSettings = result.Settings;
            }
        });
    }

    private sealed class LockService(EngineClient client) : IAppLockService
    {
        public event EventHandler<AppLockChangedEventArgs>? Changed;

        public AppLockStatus Status => client._lockStatus;

        public void RaiseChanged(AppLockChangedEventArgs args) => client.Raise(nameof(Changed), () => Changed?.Invoke(client, args));

        public ValueTask<AppLockStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(
                ControlMethods.GetLockStatus, EmptyRequest.Instance, cancellationToken,
                onResponse: OnResponse<AppLockStatus>(status => client._lockStatus = status));

        public ValueTask<PinChangeResult> SetPinAsync(string newPin, bool lockNow, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(newPin);
            return client.InvokeAsync(ControlMethods.SetPin, new SetPinRequest(newPin, lockNow), cancellationToken);
        }

        public ValueTask<PinChangeResult> ChangePinAsync(string currentPin, string newPin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(currentPin);
            ArgumentNullException.ThrowIfNull(newPin);
            return client.InvokeAsync(ControlMethods.ChangePin, new ChangePinRequest(currentPin, newPin), cancellationToken);
        }

        public ValueTask<PinChangeResult> RemovePinAsync(string currentPin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(currentPin);
            return client.InvokeAsync(ControlMethods.RemovePin, new RemovePinRequest(currentPin), cancellationToken);
        }

        public ValueTask<PinVerificationResult> VerifyPinAsync(string pin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(pin);
            return client.InvokeAsync(ControlMethods.VerifyPin, new VerifyPinRequest(pin), cancellationToken);
        }

        public ValueTask<AppLockResult> LockAsync(AppLockRequest? request, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.LockApplication, new LockApplicationRequest(request), cancellationToken);

        public ValueTask<UnlockResult> UnlockAsync(string pin, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(pin);
            return client.InvokeAsync(ControlMethods.UnlockApplication, new UnlockApplicationRequest(pin), cancellationToken);
        }
    }

    private sealed class TransferService(EngineClient client) : IConfigTransferService
    {
        public ValueTask<ExportFileResult> ExportToFileAsync(string filePath, ExportOptions options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(options);
            return client.InvokeAsync(ControlMethods.ExportConfiguration, new ExportConfigurationRequest(filePath, options), cancellationToken);
        }

        public ValueTask<BundleInspection> InspectFileAsync(string filePath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            return client.InvokeAsync(ControlMethods.InspectConfiguration, new InspectConfigurationRequest(filePath), cancellationToken);
        }

        public ValueTask<ImportReport> PreviewImportAsync(string filePath, ImportOptions options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(options);
            return client.InvokeAsync(ControlMethods.PreviewImport, new ImportConfigurationRequest(filePath, options), cancellationToken);
        }

        public ValueTask<ImportReport> ImportFromFileAsync(
            string filePath, ImportOptions options, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(options);
            return client.InvokeAsync(
                ControlMethods.ImportConfiguration, new ImportConfigurationRequest(filePath, options), cancellationToken,
                progress: ProgressOf(ControlEvents.ImportProgress, progress));
        }
    }

    private sealed class ActivityService(EngineClient client) : IActivityService
    {
        public event EventHandler<EngineEventArgs<SaveStatus>>? SaveStatusChanged;

        public SaveStatus SaveStatus => client._saveStatus;

        public void RaiseSaveStatusChanged(SaveStatus status) =>
            client.Raise(nameof(SaveStatusChanged), () => SaveStatusChanged?.Invoke(client, new EngineEventArgs<SaveStatus>(status)));

        public async ValueTask<IAsyncDisposable> SubscribeAsync(
            ActivitySubscription? subscription, IActivityObserver observer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(observer);
            var local = new LocalActivitySubscription(client, subscription, observer);
            await local.SubscribeOnAsync(null, cancellationToken).ConfigureAwait(false);
            lock (client._gate)
            {
                client._activitySubscriptions.Add(local);
            }

            return local;
        }

        public async ValueTask<IReadOnlyList<DriveActivitySnapshot>> GetSnapshotsAsync(Guid? driveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetActivitySnapshots, new ActivityQuery(driveId), cancellationToken).ConfigureAwait(false)).Snapshots ?? [];

        public async ValueTask<IReadOnlyList<TransferInfo>> GetTransfersAsync(Guid? driveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetTransfers, new ActivityQuery(driveId), cancellationToken).ConfigureAwait(false)).Transfers ?? [];

        public async ValueTask<IReadOnlyList<PendingUpload>> GetPendingUploadsAsync(Guid? driveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetPendingUploads, new ActivityQuery(driveId), cancellationToken).ConfigureAwait(false)).Uploads ?? [];

        public ValueTask<ActivityActionResult> CancelTransferAsync(Guid driveId, long transferId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.CancelTransfer, new CancelTransferRequest(driveId, transferId), cancellationToken);

        public ValueTask<ActivityActionResult> RetryUploadAsync(
            Guid driveId, long uploadId, UploadConflictPolicy? conflictPolicy, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RetryUpload, new RetryUploadRequest(driveId, uploadId, conflictPolicy), cancellationToken);

        public ValueTask<ActivityBatchResult> RetryAllUploadsAsync(Guid? driveId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RetryAllUploads, new ActivityQuery(driveId), cancellationToken);

        public ValueTask<ActivityActionResult> DiscardUploadAsync(Guid driveId, long uploadId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.DiscardUpload, new UploadRequest(driveId, uploadId), cancellationToken);

        public ValueTask<ActivityActionResult> SaveUploadCopyAsync(Guid driveId, long uploadId, string destinationPath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(destinationPath);
            return client.InvokeAsync(ControlMethods.SaveUploadCopy, new SaveUploadCopyRequest(driveId, uploadId, destinationPath), cancellationToken);
        }

        public ValueTask<SaveStatus> GetSaveStatusAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(
                ControlMethods.GetSaveStatus, EmptyRequest.Instance, cancellationToken,
                onResponse: OnResponse<SaveStatus>(status => client._saveStatus = status));

        public ValueTask<EngineResult> ResolveSavingAsync(SaveDecision decision, IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.ResolveSaving, new ResolveSavingRequest(decision, driveIds), cancellationToken);
    }

    private sealed class NotificationService(EngineClient client) : INotificationSource
    {
        public event EventHandler<EngineEventArgs<EngineNotice>>? NoticeRaised;

        public void RaiseNoticeRaised(EngineNotice notice) =>
            client.Raise(nameof(NoticeRaised), () => NoticeRaised?.Invoke(client, new EngineEventArgs<EngineNotice>(notice)));

        public async ValueTask<IReadOnlyList<EngineNotice>> GetRecentAsync(long afterSequence, int maxCount, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetRecentNotices, new RecentNoticesRequest(afterSequence, maxCount), cancellationToken).ConfigureAwait(false)).Notices ?? [];

        public ValueTask<EngineResult> AcknowledgeAsync(string repeatKey, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(repeatKey);
            return client.InvokeAsync(ControlMethods.AcknowledgeNotice, new AcknowledgeNoticeRequest(repeatKey), cancellationToken);
        }
    }

    private sealed class InteractionService(EngineClient client) : IInteractionBroker
    {
        public event EventHandler<EngineEventArgs<InteractionStatus>>? InteractionChanged;

        public void RaiseInteractionChanged(InteractionStatus status) =>
            client.Raise(nameof(InteractionChanged), () => InteractionChanged?.Invoke(client, new EngineEventArgs<InteractionStatus>(status)));

        public async ValueTask<IAsyncDisposable> RegisterHandlerAsync(IInteractionHandler handler, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var registration = new LocalHandlerRegistration(client, handler);
            await registration.RegisterOnAsync(null, cancellationToken).ConfigureAwait(false);
            LocalHandlerRegistration? previous;
            lock (client._gate)
            {
                previous = client._handler;
                client._handler = registration;
            }

            previous?.MarkReplaced();
            return registration;
        }

        public async ValueTask<IReadOnlyList<InteractionStatus>> GetPendingAsync(CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.GetPendingInteractions, EmptyRequest.Instance, cancellationToken).ConfigureAwait(false)).Interactions ?? [];

        public ValueTask<EngineResult> CancelAsync(Guid interactionId, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.CancelInteraction, new InteractionIdRequest(interactionId), cancellationToken);

        public ValueTask<EngineResult<InteractionStatus>> ExtendAsync(Guid interactionId, TimeSpan extension, CancellationToken cancellationToken)
        {
            int seconds = extension <= TimeSpan.Zero ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(extension.TotalSeconds));
            return client.InvokeAsync(ControlMethods.ExtendInteraction, new ExtendInteractionRequest(interactionId, seconds), cancellationToken);
        }
    }

    private sealed class CacheService(EngineClient client) : ICacheMaintenance
    {
        private string? _fallbackRoot;

        public CacheSettings Settings =>
            client._currentSettings.Cache.ToCacheSettings(client._info?.Paths?.DefaultCacheRoot ?? FallbackRoot());

        public ValueTask<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.GetCacheStatistics, EmptyRequest.Instance, cancellationToken);

        public async ValueTask<IReadOnlyList<CachedFileInfo>> ListFilesAsync(Guid driveId, CancellationToken cancellationToken) =>
            (await client.InvokeAsync(ControlMethods.ListCachedFiles, new DriveRequest(driveId), cancellationToken).ConfigureAwait(false)).Files ?? [];

        public ValueTask<CacheDeleteResult> DeleteAsync(CacheDeleteRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.DeleteCache, request, cancellationToken);
        }

        private string FallbackRoot()
        {
            if (_fallbackRoot is { } root)
            {
                return root;
            }

            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            root = Path.IsPathFullyQualified(localData) && Path.IsPathFullyQualified(documents)
                ? AppPaths.ForUser(localData, documents).DefaultCacheRoot
                : Path.Combine(Path.GetTempPath(), AppPathLayout.ProductFolderName, AppPathLayout.CacheFolderName);
            _fallbackRoot = root;
            return root;
        }
    }

    private sealed class ItemService(EngineClient client) : IDriveItemService
    {
        public ValueTask<ItemStateResult> GetStateAsync(ItemStateRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.GetItemState, request, cancellationToken);
        }

        public ValueTask<ItemMenuResult> GetMenuAsync(ItemMenuRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.GetItemMenu, request, cancellationToken);
        }

        public ValueTask<ItemOperationResult> RunOperationAsync(
            ItemOperationRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.RunItemOperation, request, cancellationToken, progress: ProgressOf(ControlEvents.ItemProgress, progress));
        }

        public ValueTask<DriveSpeedTestResult> RunSpeedTestAsync(DriveSpeedTestRequest request,
            IProgress<DriveSpeedTestProgress>? progress, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.SpeedTestMethod(request), request, cancellationToken,
                progress: ProgressOf(ControlEvents.DriveSpeedTestProgress, progress));

        public ValueTask<EngineResult> CancelSpeedTestAsync(DriveSpeedTestControlRequest request, CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.CancelDriveSpeedTest, request, cancellationToken);

        public ValueTask<DriveSpeedTestResult> RetrySpeedTestCleanupAsync(DriveSpeedTestControlRequest request,
            CancellationToken cancellationToken) =>
            client.InvokeAsync(ControlMethods.RetryDriveSpeedTestCleanup, request, cancellationToken);

        public ValueTask<EngineResult> RefreshFolderAsync(string folderPath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(folderPath);
            return client.InvokeAsync(ControlMethods.RefreshFolder, new PathRequest(folderPath), cancellationToken);
        }

        public ValueTask<EngineResult<TrashListing>> ListTrashAsync(TrashListRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.ListTrash, request, cancellationToken);
        }

        public ValueTask<ItemOperationResult> RunTrashActionAsync(
            TrashActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.RunTrashAction, request, cancellationToken, progress: ProgressOf(ControlEvents.ItemProgress, progress));
        }

        public ValueTask<EngineResult<RevisionListing>> ListRevisionsAsync(string path, string? continuationToken, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.ListRevisions, new ListRevisionsRequest(path, continuationToken), cancellationToken);
        }

        public ValueTask<EngineResult<ObjectRetentionInfo>> GetObjectRetentionAsync(string path, string? versionId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.GetObjectRetention, new ObjectRetentionRequest(path, versionId), cancellationToken);
        }

        public ValueTask<ItemOperationResult> RunRevisionActionAsync(
            RevisionActionRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.RunRevisionAction, request, cancellationToken, progress: ProgressOf(ControlEvents.ItemProgress, progress));
        }

        public ValueTask<EngineResult<ItemLinks>> GetLinksAsync(string path, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.GetItemLinks, new PathRequest(path), cancellationToken);
        }

        public ValueTask<EngineResult<ShareLink>> CreateShareLinkAsync(string path, ShareLinkRequest? request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.CreateShareLink, new CreateShareLinkRequest(path, request), cancellationToken);
        }

        public ValueTask<EngineResult> RevokeShareLinkAsync(string path, string? linkId, CancellationToken cancellationToken, string? revocationMarker = null)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.RevokeShareLink, new RevokeShareLinkRequest(path, linkId, revocationMarker), cancellationToken);
        }

        public ValueTask<EngineResult<ItemLockInfo>> LockAsync(string path, LockRequest? request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.LockItem, new LockItemRequest(path, request), cancellationToken);
        }

        public ValueTask<EngineResult<ItemLockInfo>> UnlockAsync(string path, bool breakForeignLock, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(path);
            return client.InvokeAsync(ControlMethods.UnlockItem, new UnlockItemRequest(path, breakForeignLock), cancellationToken);
        }

        public ValueTask<EngineResult<CheckOutState>> RunCheckOutActionAsync(CheckOutActionRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.RunCheckOutAction, request, cancellationToken);
        }

        public ValueTask<ItemCommandResult> InvokeCommandAsync(
            ItemCommandRequest request, IProgress<ItemOperationProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return client.InvokeAsync(ControlMethods.InvokeItemCommand, request, cancellationToken, progress: ProgressOf(ControlEvents.ItemProgress, progress));
        }
    }

    /// <summary>An activity subscription of the user interface; survives reconnects by subscribing again.</summary>
    private sealed class LocalActivitySubscription(EngineClient client, ActivitySubscription? subscription, IActivityObserver observer)
        : IAsyncDisposable
    {
        private readonly object _gate = new();
        private bool _disposed;
        private long _wireId;

        public async ValueTask SubscribeOnAsync(ClientChannel? channel, CancellationToken cancellationToken)
        {
            await client.InvokeAsync(
                ControlMethods.SubscribeActivity,
                new SubscribeActivityRequest(subscription),
                cancellationToken,
                onResponse: OnResponse<SubscribeActivityResponse>(response =>
                {
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        _wireId = response.SubscriptionId;
                    }

                    client._activityByWireId[response.SubscriptionId] = this;
                }),
                onChannel: channel).ConfigureAwait(false);
        }

        public void Deliver(ActivityBatch batch)
        {
            client.Raise(nameof(IActivityObserver.OnActivity), () =>
            {
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        observer.OnActivity(batch);
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            long wireId;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                wireId = _wireId;
            }

            lock (client._gate)
            {
                client._activitySubscriptions.Remove(this);
            }

            client._activityByWireId.TryRemove(new KeyValuePair<long, LocalActivitySubscription>(wireId, this));
            if (wireId == 0 || client.ConnectionState != EngineConnectionState.Connected)
            {
                return;
            }

            try
            {
                await client.InvokeAsync(ControlMethods.UnsubscribeActivity, new UnsubscribeActivityRequest(wireId), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EngineException or ObjectDisposedException)
            {
                // The connection is gone; the engine ended the stream with it.
            }
        }
    }

    /// <summary>The interaction handler of the user interface; registered again after a reconnect.</summary>
    private sealed class LocalHandlerRegistration(EngineClient client, IInteractionHandler handler) : IAsyncDisposable
    {
        private long _wireId;
        private int _ended;

        public IInteractionHandler Handler => handler;

        public async ValueTask RegisterOnAsync(ClientChannel? channel, CancellationToken cancellationToken)
        {
            RegisterInteractionHandlerResponse response = await client.InvokeAsync(
                ControlMethods.RegisterInteractionHandler, EmptyRequest.Instance, cancellationToken, onChannel: channel).ConfigureAwait(false);
            Interlocked.Exchange(ref _wireId, response.RegistrationId);
        }

        public void MarkReplaced() => Interlocked.Exchange(ref _ended, 1);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }

            lock (client._gate)
            {
                if (ReferenceEquals(client._handler, this))
                {
                    client._handler = null;
                }
            }

            foreach (CancellationTokenSource interaction in client._activeInteractions.Values)
            {
                CancelQuietly(interaction);
            }

            if (client.ConnectionState != EngineConnectionState.Connected)
            {
                return;
            }

            try
            {
                await client.InvokeAsync(
                    ControlMethods.UnregisterInteractionHandler,
                    new UnregisterInteractionHandlerRequest(Interlocked.Read(ref _wireId)),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EngineException or ObjectDisposedException)
            {
                // The connection is gone; the engine ended the registration with it.
            }
        }
    }
}
