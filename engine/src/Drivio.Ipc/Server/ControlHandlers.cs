using System.Runtime.Versioning;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Core.Transfer;
using Drivio.Ipc.Messages;

namespace Drivio.Ipc.Server;

/// <summary>
/// Fills the dispatch table: one entry per method of <see cref="ControlMethods"/>, each handing its typed
/// request to the engine member named by <see cref="IpcMethod.Member"/> and returning the member's result as
/// the typed response. Guarded methods name their answer for the locked state where the contract gives one
/// (a typed "locked" outcome or a neutral answer); the others are refused with <see cref="IpcErrorCode.AppLocked"/>.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ControlHandlers
{
    public static ControlDispatchTable Build()
    {
        var table = new ControlDispatchTable();
        AddLifetime(table);
        AddDrives(table);
        AddSettings(table);
        AddLock(table);
        AddTransfer(table);
        AddActivity(table);
        AddNotices(table);
        AddInteractions(table);
        AddCache(table);
        AddItems(table);
        return table;
    }

    private static void AddLifetime(ControlDispatchTable table)
    {
        table.Add(ControlMethods.Hello, (c, r, ct) => c.Connection.AttachAsync(r, ct));
        table.Add(ControlMethods.GetStatus, (c, _, ct) => c.Engine.Lifetime.GetStatusAsync(ct));
        table.Add(ControlMethods.WaitUntilStarted, (c, r, ct) => c.Engine.Lifetime.WaitUntilStartedAsync(
            r.TimeoutMilliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(r.TimeoutMilliseconds), ct));
        table.Add(ControlMethods.RefreshMachineFacts, (c, _, ct) => c.Engine.Lifetime.RefreshMachineFactsAsync(ct));
        table.Add(ControlMethods.Shutdown, (c, r, ct) => c.Server.ShutdownEngineAsync(c, r.Request, ct));
        table.Add(ControlMethods.GetDiagnostics, (c, r, ct) => c.Engine.Lifetime.GetDiagnosticsAsync(r, ct));
        table.Add(ControlMethods.Ping, (c, _, ct) => c.Engine.Lifetime.PingAsync(ct));
        table.Add(ControlMethods.SubscribeEvents, (c, r, _) =>
            ValueTask.FromResult(new SubscribeEventsResponse(c.Connection.SetTopics(r.Topics))));
    }

    private static void AddDrives(ControlDispatchTable table)
    {
        table.Add(ControlMethods.GetDrives, async (c, _, ct) =>
        {
            long sequence = c.Server.LastDriveSequence;
            IReadOnlyList<DriveSnapshot> drives = await c.Engine.Drives.GetDrivesAsync(ct).ConfigureAwait(false);
            return new DriveListResponse(drives, sequence);
        });
        table.Add(ControlMethods.GetDrive, async (c, r, ct) =>
            new DriveResponse(await c.Engine.Drives.GetDriveAsync(r.DriveId, ct).ConfigureAwait(false)));
        table.Add(
            ControlMethods.AddDrive,
            (c, r, ct) => c.Engine.Drives.AddAsync(r.Definition, r.Secrets, r.Options, ct),
            (_, r, _) => ValueTask.FromResult(new DriveOperationResult { DriveId = r.Definition.Id, Error = LockAnswers.LockedError(r.Definition.Id) }));
        table.Add(
            ControlMethods.UpdateDrive,
            (c, r, ct) => c.Engine.Drives.UpdateAsync(r.Definition, r.Secrets, r.Options, ct),
            (c, r, ct) => LockAnswers.DriveAsync(c, r.Definition.Id, ct));
        table.Add(
            ControlMethods.RemoveDrive,
            (c, r, ct) => c.Engine.Drives.RemoveAsync(r.DriveId, r.Options, ct),
            (c, r, ct) => LockAnswers.DriveAsync(c, r.DriveId, ct));
        table.Add(
            ControlMethods.RemoveAllDrives,
            (c, r, ct) => c.Engine.Drives.RemoveAllAsync(r.Options, ct),
            (_, _, _) => ValueTask.FromResult(new DriveBatchResult { Error = LockAnswers.LockedError() }));
        table.Add(
            ControlMethods.ReorderDrives,
            (c, r, ct) => c.Engine.Drives.ReorderAsync(r.OrderedDriveIds ?? [], ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result()));
        table.Add(
            ControlMethods.ConnectDrive,
            (c, r, ct) => c.Engine.Drives.ConnectAsync(r.DriveId, r.Options, ct),
            (c, r, ct) => LockAnswers.DriveAsync(c, r.DriveId, ct));
        table.Add(
            ControlMethods.DisconnectDrive,
            (c, r, ct) => c.Engine.Drives.DisconnectAsync(r.DriveId, r.Options, ct),
            (c, r, ct) => LockAnswers.DriveAsync(c, r.DriveId, ct));
        table.Add(
            ControlMethods.DisconnectAllDrives,
            (c, r, ct) => c.Engine.Drives.DisconnectAllAsync(r.Options, ct),
            (_, _, _) => ValueTask.FromResult(new DriveBatchResult { Error = LockAnswers.LockedError() }));
        table.Add(ControlMethods.CanDisconnect, (c, r, ct) => c.Engine.Drives.CanDisconnectAsync(r.DriveIds, ct));
        table.Add(
            ControlMethods.CancelDrive,
            (c, r, ct) => c.Engine.Drives.CancelAsync(r.DriveId, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result()));
        table.Add(
            ControlMethods.SignInDrive,
            (c, r, ct) => c.Engine.Drives.SignInAsync(r.DriveId, r.Options, ct),
            (c, r, ct) => LockAnswers.DriveAsync(c, r.DriveId, ct));
        table.Add(ControlMethods.ValidateDraft, (c, r, ct) => c.Engine.Drives.ValidateAsync(r, ct));
        table.Add(
            ControlMethods.TestDraft,
            (c, r, ct) => c.Engine.Drives.TestAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(new DriveTestResult { Error = LockAnswers.LockedError() }));
        table.Add(ControlMethods.GetDriveLetters, async (c, r, ct) =>
            new DriveLettersResponse(await c.Engine.Drives.GetDriveLettersAsync(r.ForDriveId, ct).ConfigureAwait(false)));
        table.Add(ControlMethods.OpenDrive, (c, r, ct) => c.Engine.Drives.OpenInFileManagerAsync(r.DriveId, r.Request, ct));
        table.Add(
            ControlMethods.AuthorizeDraft,
            (c, r, ct) => c.Engine.Drives.AuthorizeAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(new DriveAuthorizationResult { Error = LockAnswers.LockedError() }));
        table.Add(ControlMethods.GetAuthorizationState, (c, r, ct) => c.Engine.Drives.GetAuthorizationStateAsync(r, ct));
        table.Add(ControlMethods.DiscardDraft, (c, r, ct) => c.Engine.Drives.DiscardDraftAsync(r.DriveId, ct));
        table.Add(
            ControlMethods.ListChoices,
            (c, r, ct) =>
            {
                IProgress<CountProgress> progress = c.Progress(ControlEvents.ChoicesProgress);
                var request = new RemoteChoiceRequest
                {
                    ContinuationToken = r.ContinuationToken,
                    SearchText = r.SearchText,
                    Progress = new CountProgressAdapter(progress),
                };
                return c.Engine.Drives.ListChoicesAsync(r.Draft, r.FieldKey, request, ct);
            },
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<RemoteChoiceList>()));
        table.Add(
            ControlMethods.BrowseFolders,
            (c, r, ct) => c.Engine.Drives.BrowseFoldersAsync(r.Draft, r.Request, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<RemoteFolderPage>()));
        table.Add(
            ControlMethods.ResolveFolderLink,
            (c, r, ct) => c.Engine.Drives.ResolveFolderLinkAsync(r.Draft, r.FieldKey, r.Link, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<RemoteFolderLink>()));
        table.Add(ControlMethods.RefreshSpace, (c, r, ct) => c.Engine.Drives.RefreshSpaceAsync(r.DriveId, ct));
        table.Add(ControlMethods.GetDriveSecretKeys, async (c, r, ct) =>
            new SecretKeysResponse(await c.Engine.Drives.GetStoredSecretKeysAsync(r.DriveId, ct).ConfigureAwait(false)));
    }

    private static void AddSettings(ControlDispatchTable table)
    {
        table.Add(
            ControlMethods.GetSettings,
            async (c, _, ct) => c.Connection.RememberSettings(await c.Engine.Settings.GetAsync(ct).ConfigureAwait(false)),
            (c, _, _) => ValueTask.FromResult(c.Connection.NeutralSettings));
        table.Add(
            ControlMethods.UpdateSettings,
            async (c, r, ct) => c.Connection.RememberSettings(await c.Engine.Settings.UpdateAsync(r, ct).ConfigureAwait(false)),
            (c, _, _) => ValueTask.FromResult(LockedUpdate(c)));
        table.Add(
            ControlMethods.UpdateSettingsSections,
            async (c, r, ct) => c.Connection.RememberSettings(
                await c.Engine.Settings.UpdateSectionsAsync(r.Settings, r.Sections, ct).ConfigureAwait(false)),
            (c, _, _) => ValueTask.FromResult(LockedUpdate(c)));
        table.Add(
            ControlMethods.ResetSettingsSections,
            async (c, r, ct) => c.Connection.RememberSettings(await c.Engine.Settings.ResetSectionsAsync(r.Sections, ct).ConfigureAwait(false)),
            (c, _, _) => ValueTask.FromResult(LockedUpdate(c)));
        table.Add(
            ControlMethods.SetApplicationSecret,
            async (c, r, ct) => new SettingsOutcomeResponse(await c.Engine.Settings.SetSecretAsync(r.SecretKey, r.Value, ct).ConfigureAwait(false)),
            (_, _, _) => ValueTask.FromResult(new SettingsOutcomeResponse(SettingsUpdateOutcome.Locked)));
        table.Add(ControlMethods.GetApplicationSecretKeys, async (c, _, ct) =>
        {
            IReadOnlySet<string> keys = await c.Engine.Settings.GetStoredSecretKeysAsync(ct).ConfigureAwait(false);
            string[] ordered = keys.ToArray();
            Array.Sort(ordered, StringComparer.Ordinal);
            return new SecretKeysResponse(ordered);
        });
        table.Add(ControlMethods.ReadSystemProxy, async (c, _, ct) =>
            new SystemProxyResponse(await c.Engine.Settings.ReadSystemProxyAsync(ct).ConfigureAwait(false)));
        table.Add(ControlMethods.CheckProxy, (c, r, ct) => c.Engine.Settings.CheckProxyAsync(r.Endpoint, r.Password, ct));
        table.Add(ControlMethods.GetInstalledBrowsers, async (c, _, ct) =>
            new InstalledBrowsersResponse(await c.Engine.Settings.GetInstalledBrowsersAsync(ct).ConfigureAwait(false)));
        table.Add(ControlMethods.GetAutostartState, async (c, _, ct) =>
            new AutostartStateResponse(await c.Engine.Settings.GetAutostartStateAsync(ct).ConfigureAwait(false)));
        table.Add(ControlMethods.GetPresentation, (c, _, _) => ValueTask.FromResult(c.Engine.Settings.Presentation));
        table.Add(ControlMethods.GetLanguages, async (c, _, ct) =>
            new LanguagesResponse(await c.Engine.Settings.GetLanguagesAsync(ct).ConfigureAwait(false)));
        table.Add(
            ControlMethods.ApplyLanguage,
            async (c, r, ct) => c.Connection.RememberSettings(await c.Engine.Settings.ApplyLanguageAsync(r.Language, ct).ConfigureAwait(false)),
            (c, _, _) => ValueTask.FromResult(LockedUpdate(c)));
        table.Add(
            ControlMethods.ApplyLanguageFile,
            (c, r, ct) => c.Engine.Settings.ApplyLanguageFileAsync(r.FilePath, ct),
            (c, _, _) => ValueTask.FromResult(new LanguageFileResult
            {
                State = c.Engine.Settings.Presentation.LanguageFile,
                Update = LockedUpdate(c),
            }));
        table.Add(ControlMethods.ReloadLanguageFile, (c, _, ct) => c.Engine.Settings.ReloadLanguageFileAsync(ct));
        table.Add(
            ControlMethods.ApplyFont,
            async (c, r, ct) => c.Connection.RememberSettings(await c.Engine.Settings.ApplyFontAsync(r.FontFamily, ct).ConfigureAwait(false)),
            (c, _, _) => ValueTask.FromResult(LockedUpdate(c)));
        table.Add(ControlMethods.CheckForUpdate, (c, _, ct) => c.Engine.Settings.CheckForUpdateAsync(ct));
    }

    private static void AddLock(ControlDispatchTable table)
    {
        table.Add(ControlMethods.GetLockStatus, (c, _, ct) => c.Engine.Lock.GetStatusAsync(ct));
        table.Add(
            ControlMethods.SetPin,
            (c, r, ct) => c.Engine.Lock.SetPinAsync(r.NewPin, r.LockNow, ct),
            (_, _, _) => ValueTask.FromResult(new PinChangeResult { Outcome = PinChangeOutcome.Locked }));
        table.Add(
            ControlMethods.ChangePin,
            (c, r, ct) => c.Engine.Lock.ChangePinAsync(r.CurrentPin, r.NewPin, ct),
            (_, _, _) => ValueTask.FromResult(new PinChangeResult { Outcome = PinChangeOutcome.Locked }));
        table.Add(
            ControlMethods.RemovePin,
            (c, r, ct) => c.Engine.Lock.RemovePinAsync(r.CurrentPin, ct),
            (_, _, _) => ValueTask.FromResult(new PinChangeResult { Outcome = PinChangeOutcome.Locked }));
        table.Add(ControlMethods.VerifyPin, (c, r, ct) => c.Engine.Lock.VerifyPinAsync(r.Pin, ct));
        table.Add(ControlMethods.LockApplication, (c, r, ct) => c.Engine.Lock.LockAsync(r.Request, ct));
        table.Add(ControlMethods.UnlockApplication, (c, r, ct) => c.Engine.Lock.UnlockAsync(r.Pin, ct));
    }

    private static void AddTransfer(ControlDispatchTable table)
    {
        table.Add(
            ControlMethods.ExportConfiguration,
            (c, r, ct) => c.Engine.Transfer.ExportToFileAsync(r.FilePath, r.Options, ct),
            (_, _, _) => ValueTask.FromResult(new ExportFileResult { Error = LockedTransferError() }));
        table.Add(
            ControlMethods.InspectConfiguration,
            (c, r, ct) => c.Engine.Transfer.InspectFileAsync(r.FilePath, ct),
            (_, _, _) => ValueTask.FromResult(new BundleInspection { Error = LockedTransferError() }));
        table.Add(
            ControlMethods.PreviewImport,
            (c, r, ct) => c.Engine.Transfer.PreviewImportAsync(r.FilePath, r.Options, ct),
            (_, r, _) => ValueTask.FromResult(ImportReport.Failed(LockedTransferError(), r.Options?.Mode ?? ImportMode.MergeSkipDuplicates) with
            {
                IsPreview = true,
            }));
        table.Add(
            ControlMethods.ImportConfiguration,
            (c, r, ct) => c.Engine.Transfer.ImportFromFileAsync(r.FilePath, r.Options, c.Progress(ControlEvents.ImportProgress), ct),
            (_, r, _) => ValueTask.FromResult(ImportReport.Failed(LockedTransferError(), r.Options?.Mode ?? ImportMode.MergeSkipDuplicates)));
    }

    private static void AddActivity(ControlDispatchTable table)
    {
        table.Add(ControlMethods.SubscribeActivity, (c, r, ct) => c.Connection.SubscribeActivityAsync(c, r, ct));
        table.Add(ControlMethods.UnsubscribeActivity, (c, r, _) => c.Connection.UnsubscribeActivityAsync(r.SubscriptionId));
        table.Add(
            ControlMethods.GetActivitySnapshots,
            async (c, r, ct) => new ActivitySnapshotsResponse(await c.Engine.Activity.GetSnapshotsAsync(r.DriveId, ct).ConfigureAwait(false)),
            (_, _, _) => ValueTask.FromResult(new ActivitySnapshotsResponse([])));
        table.Add(ControlMethods.GetTransfers, async (c, r, ct) =>
            new TransfersResponse(await c.Engine.Activity.GetTransfersAsync(r.DriveId, ct).ConfigureAwait(false)));
        table.Add(ControlMethods.GetPendingUploads, async (c, r, ct) =>
            new PendingUploadsResponse(await c.Engine.Activity.GetPendingUploadsAsync(r.DriveId, ct).ConfigureAwait(false)));
        table.Add(
            ControlMethods.CancelTransfer,
            (c, r, ct) => c.Engine.Activity.CancelTransferAsync(r.DriveId, r.TransferId, ct),
            (_, r, _) => ValueTask.FromResult(new ActivityActionResult { Error = LockAnswers.LockedError(r.DriveId) }));
        table.Add(
            ControlMethods.RetryUpload,
            (c, r, ct) => c.Engine.Activity.RetryUploadAsync(r.DriveId, r.UploadId, r.ConflictPolicy, ct),
            (_, r, _) => ValueTask.FromResult(new ActivityActionResult { Error = LockAnswers.LockedError(r.DriveId) }));
        table.Add(
            ControlMethods.RetryAllUploads,
            (c, r, ct) => c.Engine.Activity.RetryAllUploadsAsync(r.DriveId, ct),
            (_, _, _) => ValueTask.FromResult(new ActivityBatchResult(0, 0, LockAnswers.LockedError())));
        table.Add(
            ControlMethods.DiscardUpload,
            (c, r, ct) => c.Engine.Activity.DiscardUploadAsync(r.DriveId, r.UploadId, ct),
            (_, r, _) => ValueTask.FromResult(new ActivityActionResult { Error = LockAnswers.LockedError(r.DriveId) }));
        table.Add(
            ControlMethods.SaveUploadCopy,
            (c, r, ct) => c.Engine.Activity.SaveUploadCopyAsync(r.DriveId, r.UploadId, r.DestinationPath, ct),
            (_, r, _) => ValueTask.FromResult(new ActivityActionResult { Error = LockAnswers.LockedError(r.DriveId) }));
        table.Add(ControlMethods.GetSaveStatus, (c, _, ct) => c.Engine.Activity.GetSaveStatusAsync(ct));
        table.Add(ControlMethods.ResolveSaving, (c, r, ct) => c.Engine.Activity.ResolveSavingAsync(r.Decision, r.DriveIds, ct));
    }

    private static void AddNotices(ControlDispatchTable table)
    {
        table.Add(ControlMethods.GetRecentNotices, async (c, r, ct) =>
            new NoticesResponse(await c.Engine.Notifications.GetRecentAsync(r.AfterSequence, r.MaxCount, ct).ConfigureAwait(false)));
        table.Add(ControlMethods.AcknowledgeNotice, (c, r, ct) => c.Engine.Notifications.AcknowledgeAsync(r.RepeatKey, ct));
    }

    private static void AddInteractions(ControlDispatchTable table)
    {
        table.Add(ControlMethods.RegisterInteractionHandler, (c, _, ct) => c.Server.Interactions.RegisterAsync(c.Connection, ct));
        table.Add(ControlMethods.UnregisterInteractionHandler, (c, r, ct) => c.Server.Interactions.UnregisterAsync(c.Connection, r.RegistrationId, ct));
        table.Add(ControlMethods.GetPendingInteractions, async (c, _, ct) =>
            new PendingInteractionsResponse(c.Server.NameHandlingClients(
                await c.Engine.Interactions.GetPendingAsync(ct).ConfigureAwait(false))));
        table.Add(
            ControlMethods.RespondToInteraction,
            (c, r, _) => ValueTask.FromResult(c.Server.Interactions.Respond(c.Connection, r)),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result()));
        table.Add(ControlMethods.CancelInteraction, (c, r, ct) => c.Engine.Interactions.CancelAsync(r.InteractionId, ct));
        table.Add(
            ControlMethods.ExtendInteraction,
            (c, r, ct) => c.Engine.Interactions.ExtendAsync(r.InteractionId, TimeSpan.FromSeconds(Math.Max(0, r.ExtensionSeconds)), ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<InteractionStatus>()));
    }

    private static void AddCache(ControlDispatchTable table)
    {
        table.Add(
            ControlMethods.GetCacheStatistics,
            (c, _, ct) => c.Engine.Cache.GetStatisticsAsync(ct),
            (c, _, _) => ValueTask.FromResult(new CacheStatistics
            {
                RootDirectory = c.Engine.Cache.Settings.RootDirectory,
                Timestamp = c.Server.TimeProvider.GetUtcNow(),
            }));
        table.Add(
            ControlMethods.ListCachedFiles,
            async (c, r, ct) => new CachedFilesResponse(await c.Engine.Cache.ListFilesAsync(r.DriveId, ct).ConfigureAwait(false)),
            (_, _, _) => ValueTask.FromResult(new CachedFilesResponse([])));
        table.Add(
            ControlMethods.DeleteCache,
            (c, r, ct) => c.Engine.Cache.DeleteAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(new CacheDeleteResult()));
    }

    private static void AddItems(ControlDispatchTable table)
    {
        table.Add(
            ControlMethods.GetItemState,
            (c, r, ct) => c.Engine.Items.GetStateAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(new ItemStateResult { Error = LockAnswers.LockedError() }));
        table.Add(
            ControlMethods.GetItemMenu,
            (c, r, ct) => c.Engine.Items.GetMenuAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(new ItemMenuResult { Error = LockAnswers.LockedError() }));
        table.Add(
            ControlMethods.RunItemOperation,
            (c, r, ct) => c.Engine.Items.RunOperationAsync(r, c.Progress(ControlEvents.ItemProgress), ct),
            (_, _, _) => ValueTask.FromResult(LockedItemOperation()));
        foreach (var method in new[] { ControlMethods.RunDriveSpeedTest, ControlMethods.RunDriveFolderSpeedTest })
            table.Add(method,
                (c, r, ct) => c.Engine.Items.RunSpeedTestAsync(r, c.Progress(ControlEvents.DriveSpeedTestProgress), ct),
                (_, _, _) => ValueTask.FromResult(new DriveSpeedTestResult { Error = LockAnswers.LockedError() }));
        table.Add(ControlMethods.CancelDriveSpeedTest, (c, r, ct) => c.Engine.Items.CancelSpeedTestAsync(r, ct));
        table.Add(
            ControlMethods.RetryDriveSpeedTestCleanup,
            (c, r, ct) => c.Engine.Items.RetrySpeedTestCleanupAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(new DriveSpeedTestResult { CleanupError = LockAnswers.LockedError() }));
        table.Add(
            ControlMethods.RefreshFolder,
            (c, r, ct) => c.Engine.Items.RefreshFolderAsync(r.Path, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result()));
        table.Add(
            ControlMethods.ListTrash,
            (c, r, ct) => c.Engine.Items.ListTrashAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<TrashListing>()));
        table.Add(
            ControlMethods.RunTrashAction,
            (c, r, ct) => c.Engine.Items.RunTrashActionAsync(r, c.Progress(ControlEvents.ItemProgress), ct),
            (_, _, _) => ValueTask.FromResult(LockedItemOperation()));
        table.Add(
            ControlMethods.ListRevisions,
            (c, r, ct) => c.Engine.Items.ListRevisionsAsync(r.Path, r.ContinuationToken, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<RevisionListing>()));
        table.Add(
            ControlMethods.GetObjectRetention,
            (c, r, ct) => c.Engine.Items.GetObjectRetentionAsync(r.Path, r.VersionId, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<ObjectRetentionInfo>()));
        table.Add(
            ControlMethods.RunRevisionAction,
            (c, r, ct) => c.Engine.Items.RunRevisionActionAsync(r, c.Progress(ControlEvents.ItemProgress), ct),
            (_, _, _) => ValueTask.FromResult(LockedItemOperation()));
        table.Add(
            ControlMethods.GetItemLinks,
            (c, r, ct) => c.Engine.Items.GetLinksAsync(r.Path, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<ItemLinks>()));
        table.Add(
            ControlMethods.CreateShareLink,
            (c, r, ct) => c.Engine.Items.CreateShareLinkAsync(r.Path, r.Request, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<ShareLink>()));
        table.Add(
            ControlMethods.RevokeShareLink,
            (c, r, ct) => c.Engine.Items.RevokeShareLinkAsync(r.Path, r.LinkId, ct, r.RevocationMarker),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result()));
        table.Add(
            ControlMethods.LockItem,
            (c, r, ct) => c.Engine.Items.LockAsync(r.Path, r.Request, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<ItemLockInfo>()));
        table.Add(
            ControlMethods.UnlockItem,
            (c, r, ct) => c.Engine.Items.UnlockAsync(r.Path, r.BreakForeignLock, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<ItemLockInfo>()));
        table.Add(
            ControlMethods.RunCheckOutAction,
            (c, r, ct) => c.Engine.Items.RunCheckOutActionAsync(r, ct),
            (_, _, _) => ValueTask.FromResult(LockAnswers.Result<CheckOutState>()));
        table.Add(
            ControlMethods.InvokeItemCommand,
            (c, r, ct) => c.Engine.Items.InvokeCommandAsync(r, c.Progress(ControlEvents.ItemProgress), ct),
            (_, _, _) => ValueTask.FromResult(new ItemCommandResult { Error = LockAnswers.LockedError() }));
    }

    private static SettingsUpdateResult LockedUpdate(RequestContext context) =>
        new() { Outcome = SettingsUpdateOutcome.Locked, Settings = context.Connection.NeutralSettings };

    private static TransferError LockedTransferError() =>
        TransferError.Create(TransferErrorKind.AppLocked, "The application is locked.");

    private static ItemOperationResult LockedItemOperation() =>
        new() { Error = LockAnswers.LockedError(), State = ItemOperationState.Failed };

    /// <summary>Turns the plain count the engine reports into the payload of the choices progress event.</summary>
    private sealed class CountProgressAdapter(IProgress<CountProgress> inner) : IProgress<int>
    {
        public void Report(int value) => inner.Report(new CountProgress(value));
    }
}
