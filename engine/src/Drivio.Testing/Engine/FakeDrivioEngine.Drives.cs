using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Storage;
using Drivio.Testing.Storage;

namespace Drivio.Testing.Engine;

public sealed partial class FakeDrivioEngine
{
    /// <summary>The drive list, the drives' live state and the commands on them.</summary>
    internal sealed class DriveManager(FakeDrivioEngine engine) : IDriveManager
    {
        private static readonly TimeSpan CounterInterval = TimeSpan.FromMilliseconds(500);
        private readonly List<(Guid DriveId, OpenInFileManagerRequest? Request)> _opened = [];

        public event EventHandler<EngineEventArgs<DriveChange>>? DriveChanged;

        internal IReadOnlyList<(Guid DriveId, OpenInFileManagerRequest? Request)> Opened
        {
            get
            {
                lock (engine.Gate)
                {
                    return [.. _opened];
                }
            }
        }

        private Dictionary<Guid, DriveEntry> Entries => engine.DriveEntries;

        internal void RaiseChanged(DriveChange change) => engine.Raise(DriveChanged, engine, change);

        // ------------------------------------------------------------------ list

        public ValueTask<IReadOnlyList<DriveSnapshot>> GetDrivesAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult<IReadOnlyList<DriveSnapshot>>([.. engine.OrderedEntries().Select(entry => entry.Snapshot)]);
            }
        }

        public ValueTask<DriveSnapshot?> GetDriveAsync(Guid driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult(Entries.TryGetValue(driveId, out DriveEntry? entry) ? entry.Snapshot : null);
            }
        }

        public async ValueTask<DriveOperationResult> AddAsync(
            DriveDefinition definition, DriveSecrets? secrets, DriveAddOptions? options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(definition);
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = definition.Id;
            DriveDefinition stored;
            DriveValidationResult validation;
            List<DriveDefinition> list;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.AddDrive, id) is { } locked)
                {
                    return Failure(id, locked);
                }

                if (Entries.TryGetValue(id, out DriveEntry? existing))
                {
                    return Failure(id, Error(EngineErrorKind.DriveAlreadyExists, "A drive with this id exists.", id), existing.Snapshot);
                }

                if (StorageCatalog.Find(definition.StorageKey) is not { } descriptor)
                {
                    return Failure(id, Error(EngineErrorKind.UnknownStorage, "The storage kind is unknown.", id));
                }

                DateTimeOffset now = engine.Now;
                int order = Entries.Count == 0 ? 0 : Entries.Values.Max(entry => entry.Definition.Order) + 1;
                stored = DriveDefinitionNormalizer.Normalize(definition, descriptor) with
                {
                    Order = order,
                    CreatedUtc = now,
                    ModifiedUtc = now,
                    SchemaVersion = DriveSchema.CurrentVersion,
                };
                if (!TryValidate(stored, secrets, descriptor, out validation, out EngineError? secretFailure))
                {
                    return Failure(id, secretFailure!);
                }

                if (!validation.IsValid)
                {
                    return Failure(id, Error(EngineErrorKind.InvalidDriveDefinition, "The definition has errors.", id)) with { Validation = validation };
                }

                list = [.. Entries.Values.Select(entry => entry.Definition), stored];
            }

            if (StoreSecrets(id, secrets, stored.Behavior.SignInOnEachConnection) is { } secretError)
            {
                return Failure(id, secretError) with { Validation = validation };
            }

            if (await engine.DriveStore.SaveAsync(list, cancellationToken).ConfigureAwait(false) is { } storeError)
            {
                return Failure(id, EngineError.FromStore(storeError) with { DriveId = id }) with { Validation = validation };
            }

            DriveSnapshot snapshot;
            lock (engine.Gate)
            {
                var entry = new DriveEntry(stored, DriveStatus.Disconnected(id, engine.Now));
                Entries[id] = entry;
                engine.RaiseDriveChange(DriveChangeKind.Added, entry, null);
                snapshot = entry.Snapshot;
            }

            if (options?.ConnectAfterAdd == true)
            {
                DriveOperationResult connected = await ConnectAsync(id, options.Connect, cancellationToken).ConfigureAwait(false);
                return connected with { Validation = validation };
            }

            return new DriveOperationResult { DriveId = id, Drive = snapshot, Validation = validation };
        }

        public async ValueTask<DriveOperationResult> UpdateAsync(
            DriveDefinition definition, DriveSecrets? secrets, DriveUpdateOptions? options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(definition);
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = definition.Id;
            bool reconnect = false;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.EditDrive, id) is { } locked)
                {
                    return Failure(id, locked, SnapshotOf(id));
                }

                if (!Entries.TryGetValue(id, out DriveEntry? entry))
                {
                    return Failure(id, Error(EngineErrorKind.DriveNotFound, "No drive has this id.", id));
                }

                DriveState state = entry.Status.State;
                if (state is DriveState.Connected && options?.WhenConnected == ConnectedDriveUpdate.Reconnect)
                {
                    reconnect = true;
                }
                else if (state is DriveState.Connected or DriveState.Reconnecting or DriveState.SavingPendingUploads)
                {
                    return Failure(id, Error(EngineErrorKind.AlreadyConnected, "Disconnect the drive first.", id), entry.Snapshot);
                }
                else if (DriveStateMachine.IsBusy(state) || entry.Status.Activity != DriveActivity.Idle)
                {
                    return Failure(id, Error(EngineErrorKind.DriveBusy, "Another operation runs on the drive.", id), entry.Snapshot);
                }
            }

            if (reconnect)
            {
                DriveOperationResult disconnected = await DisconnectAsync(id, DriveDisconnectOptions.Default, cancellationToken).ConfigureAwait(false);
                if (!disconnected.Succeeded)
                {
                    return disconnected;
                }
            }

            DriveOperationResult updated = await StoreUpdateAsync(definition, secrets, cancellationToken).ConfigureAwait(false);
            if (!reconnect || !updated.Succeeded)
            {
                return updated;
            }

            DriveOperationResult connected = await ConnectAsync(id, DriveConnectOptions.Default, cancellationToken).ConfigureAwait(false);
            return connected with { Validation = updated.Validation };
        }

        public async ValueTask<DriveOperationResult> RemoveAsync(Guid driveId, DriveRemoveOptions? options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            options ??= new DriveRemoveOptions();
            bool disconnectFirst = false;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.RemoveDrive, driveId) is { } locked)
                {
                    return Failure(driveId, locked, SnapshotOf(driveId));
                }

                if (!Entries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return Failure(driveId, Error(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                DriveState state = entry.Status.State;
                if (state is DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.Disconnecting or DriveState.SavingPendingUploads
                    || entry.Status.Activity is not (DriveActivity.Idle or DriveActivity.Reconnecting))
                {
                    return Failure(driveId, Error(EngineErrorKind.DriveBusy, "Another operation runs on the drive.", driveId), entry.Snapshot);
                }

                if (state is DriveState.Connected or DriveState.Reconnecting)
                {
                    if (!options.DisconnectFirst)
                    {
                        return Failure(driveId, Error(EngineErrorKind.AlreadyConnected, "Disconnect the drive first.", driveId), entry.Snapshot);
                    }

                    disconnectFirst = true;
                }

                if (entry.ActivePendingUploads > 0 && !options.DiscardPendingUploads)
                {
                    return Failure(driveId, Error(EngineErrorKind.DriveInUse, "The drive has changes that are not uploaded.", driveId), entry.Snapshot)
                        with { InUse = CheckOf(entry) };
                }
            }

            if (disconnectFirst)
            {
                DriveOperationResult disconnected = await DisconnectCoreAsync(
                    driveId,
                    new DriveDisconnectOptions { Force = options.Force, PendingUploads = PendingUploadHandling.LeaveForLater },
                    cancellationToken,
                    guard: false).ConfigureAwait(false);
                if (!disconnected.Succeeded)
                {
                    return disconnected;
                }
            }

            List<DriveDefinition> list;
            lock (engine.Gate)
            {
                list = [.. Entries.Values.Where(entry => entry.Definition.Id != driveId).Select(entry => entry.Definition)];
            }

            if (await engine.DriveStore.SaveAsync(list, cancellationToken).ConfigureAwait(false) is { } storeError)
            {
                return Failure(driveId, EngineError.FromStore(storeError) with { DriveId = driveId }, SnapshotOf(driveId));
            }

            try
            {
                engine.Secrets.DeleteScope(SecretScope.ForDrive(driveId));
            }
            catch (SecretStoreException exception)
            {
                // The definition is gone; leftover secrets are removed at the next start. Logged, not hidden.
                engine.Logger.LogWarning(exception, "The secrets of a removed drive could not be deleted.");
            }

            lock (engine.Gate)
            {
                if (Entries.Remove(driveId, out DriveEntry? entry))
                {
                    entry.RetryTimer?.Dispose();
                    entry.CountersTimer?.Dispose();
                    engine.RaiseDriveChange(DriveChangeKind.Removed, entry, entry.Status.State);
                }
            }

            return new DriveOperationResult { DriveId = driveId };
        }

        public async ValueTask<DriveBatchResult> RemoveAllAsync(DriveRemoveOptions? options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid[] ids;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.RemoveDrive) is { } locked)
                {
                    return new DriveBatchResult { Error = locked };
                }

                ids = [.. engine.OrderedEntries().Select(entry => entry.Definition.Id)];
            }

            var results = new List<DriveOperationResult>();
            foreach (Guid id in ids)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                results.Add(await RemoveAsync(id, options, cancellationToken).ConfigureAwait(false));
            }

            return new DriveBatchResult { Results = results };
        }

        public async ValueTask<EngineResult> ReorderAsync(IReadOnlyList<Guid> orderedDriveIds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(orderedDriveIds);
            cancellationToken.ThrowIfCancellationRequested();
            List<DriveDefinition> reordered;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.EditDrive) is { } locked)
                {
                    return EngineResult.Failure(locked);
                }

                IReadOnlyList<DriveEntry> current = engine.OrderedEntries();
                var seen = new HashSet<Guid>();
                var order = new List<DriveEntry>();
                foreach (Guid id in orderedDriveIds)
                {
                    if (Entries.TryGetValue(id, out DriveEntry? entry) && seen.Add(id))
                    {
                        order.Add(entry);
                    }
                }

                order.AddRange(current.Where(entry => !seen.Contains(entry.Definition.Id)));
                reordered = [.. order.Select((entry, index) => entry.Definition with { Order = index })];
                if (reordered.Select(drive => drive.Id).SequenceEqual(current.Select(entry => entry.Definition.Id))
                    && reordered.All(drive => Entries[drive.Id].Definition.Order == drive.Order))
                {
                    return EngineResult.Success;
                }
            }

            if (await engine.DriveStore.SaveAsync(reordered, cancellationToken).ConfigureAwait(false) is { } storeError)
            {
                return EngineResult.Failure(EngineError.FromStore(storeError));
            }

            lock (engine.Gate)
            {
                foreach (DriveDefinition drive in reordered)
                {
                    if (Entries.TryGetValue(drive.Id, out DriveEntry? entry))
                    {
                        entry.Definition = entry.Definition with { Order = drive.Order };
                    }
                }

                engine.RaiseDriveChange(DriveChangeKind.Reordered, null, null, [.. engine.OrderedEntries().Select(entry => entry.Definition.Id)]);
            }

            return EngineResult.Success;
        }

        // ------------------------------------------------------------------ connect and disconnect

        public ValueTask<DriveOperationResult> ConnectAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken) =>
            ConnectCoreAsync(driveId, options ?? DriveConnectOptions.Default, cancellationToken, signIn: false, guard: true);

        public ValueTask<DriveOperationResult> DisconnectAsync(Guid driveId, DriveDisconnectOptions? options, CancellationToken cancellationToken) =>
            DisconnectCoreAsync(driveId, options ?? DriveDisconnectOptions.Default, cancellationToken, guard: true);

        public async ValueTask<DriveBatchResult> DisconnectAllAsync(DriveDisconnectOptions? options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid[] ids;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.DisconnectDrive) is { } locked)
                {
                    return new DriveBatchResult { Error = locked };
                }

                ids = [.. engine.OrderedEntries()
                    .Where(entry => DriveStateMachine.IsMounted(entry.Status.State) || entry.Status.State == DriveState.Reconnecting)
                    .Select(entry => entry.Definition.Id)];
            }

            DriveOperationResult[] results = await Task.WhenAll(ids.Select(id => DisconnectAsync(id, options, cancellationToken).AsTask())).ConfigureAwait(false);
            return new DriveBatchResult { Results = results };
        }

        public ValueTask<DisconnectCheck> CanDisconnectAsync(IReadOnlyList<Guid>? driveIds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                return ValueTask.FromResult(new DisconnectCheck
                {
                    Drives = [.. engine.OrderedEntries()
                        .Where(entry => entry.Status.Mount is not null && (driveIds is null || driveIds.Contains(entry.Definition.Id)))
                        .Select(CheckOf)],
                });
            }
        }

        public ValueTask<EngineResult> CancelAsync(Guid driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.ConnectDrive, driveId) is { } locked)
                {
                    return ValueTask.FromResult(EngineResult.Failure(locked));
                }

                if (!Entries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return ValueTask.FromResult(EngineResult.Failure(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                entry.SaveDecision?.TrySetResult(SaveDecision.Cancel);
                entry.Operation?.Cancel();
                if (entry.Status.State == DriveState.Reconnecting && entry.Operation is null)
                {
                    StopRetries(entry);
                    Transition(entry, DriveTrigger.CancelRequested);
                    FinishDisconnect(entry);
                }
            }

            return ValueTask.FromResult(EngineResult.Success);
        }

        public async ValueTask<DriveOperationResult> SignInAsync(Guid driveId, DriveConnectOptions? options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProviderDescriptor? descriptor;
            lock (engine.Gate)
            {
                if (engine.Guard(GuardedOperation.ConnectDrive, driveId) is { } locked)
                {
                    return Failure(driveId, locked, SnapshotOf(driveId));
                }

                if (!Entries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return Failure(driveId, Error(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                descriptor = StorageCatalog.Find(entry.Definition.StorageKey);
            }

            if (descriptor is { UsesBrowserSignIn: true })
            {
                OAuthToken.Clear(engine.Secrets.GetDriveSecrets(driveId));
            }
            else if (descriptor is not null
                && descriptor.Fields.Where(field => field.IsSecret && field.Group == ProviderFieldGroup.SignIn).ToList() is { Count: > 0 } credentials)
            {
                // Typed credentials are asked for anew through the broker.
                DriveDefinition definition = engine.DriveEntries[driveId].Definition;
                if (!engine.InteractionsImpl.HasHandler)
                {
                    return Failure(driveId, EngineError.FromStorage(StorageException.InteractionRequired("the credentials").ToError(), driveId), SnapshotOf(driveId));
                }

                InteractionResponse? answer = await engine.InteractionsImpl.AskAsync(
                    new InteractionRequest
                    {
                        Id = Guid.NewGuid(),
                        Kind = InteractionKind.Prompt,
                        DriveId = driveId,
                        DriveName = definition.Name,
                        StorageKey = definition.StorageKey,
                        Prompt = new UserPromptRequest
                        {
                            Kind = UserPromptKind.Credentials,
                            Fields = [.. credentials.Select(field => new UserPromptField { Key = field.Key, Kind = field.Kind, LabelKey = field.LabelKey, IsSecret = true })],
                        },
                    },
                    cancellationToken).ConfigureAwait(false);
                if (answer?.Prompt is not { } typed)
                {
                    return Failure(driveId, Error(EngineErrorKind.Cancelled, "The sign-in was cancelled.", driveId), SnapshotOf(driveId));
                }

                if (StoreSecrets(driveId, new DriveSecrets { Values = typed.Values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal) }, definition.Behavior.SignInOnEachConnection) is { } secretError)
                {
                    return Failure(driveId, secretError, SnapshotOf(driveId));
                }
            }

            return await ConnectCoreAsync(driveId, options ?? DriveConnectOptions.Default, cancellationToken, signIn: true, guard: true).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ form support

        public ValueTask<DriveValidationReport> ValidateAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                ProviderDescriptor? descriptor = StorageCatalog.Find(draft.Definition.StorageKey);
                TryValidate(draft.Definition, draft.Secrets, descriptor, out DriveValidationResult validation, out _);
                EngineError? mountProblem = null;
                if (draft.Definition.Mount.Target == MountTargetKind.DriveLetter && draft.Definition.Mount.Letter is { } letter
                    && LetterHolder(char.ToUpperInvariant(letter), draft.Definition.Id) is { } holder)
                {
                    mountProblem = Error(EngineErrorKind.MountPointInUse, $"The letter is used by {holder}.", draft.Definition.Id);
                }

                return ValueTask.FromResult(new DriveValidationReport
                {
                    Validation = validation,
                    Effective = descriptor is null ? null : Effective(draft.Definition),
                    MountProblem = mountProblem,
                    Authorization = AuthorizationOf(draft.Definition.Id, descriptor),
                });
            }
        }

        public async ValueTask<DriveTestResult> TestAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = draft.Definition.Id;
            DateTimeOffset started = engine.Now;
            ProviderDescriptor? descriptor;
            DriveValidationResult validation;
            lock (engine.Gate)
            {
                if (engine.Guard(draft.IsNew ? GuardedOperation.AddDrive : GuardedOperation.EditDrive, id) is { } locked)
                {
                    return new DriveTestResult { Error = locked };
                }

                descriptor = StorageCatalog.Find(draft.Definition.StorageKey);
                if (descriptor is null)
                {
                    return new DriveTestResult { Error = Error(EngineErrorKind.UnknownStorage, "The storage kind is unknown.", id) };
                }

                TryValidate(draft.Definition, draft.Secrets, descriptor, out validation, out _);
                if (!validation.IsValid)
                {
                    return new DriveTestResult { Error = Error(EngineErrorKind.InvalidDriveDefinition, "The definition has errors.", id), Validation = validation };
                }
            }

            InMemoryStorageProvider provider = CreateProvider(id, descriptor);
            await using (provider.ConfigureAwait(false))
            {
                try
                {
                    await provider.ConnectAsync(cancellationToken).ConfigureAwait(false);
                    await provider.GetRootAsync(cancellationToken).ConfigureAwait(false);
                    AccountInfo? account = await provider.GetAccountAsync(cancellationToken).ConfigureAwait(false);
                    SpaceInfo? space = await provider.GetSpaceAsync(cancellationToken).ConfigureAwait(false);
                    return new DriveTestResult
                    {
                        Validation = validation,
                        Capabilities = provider.Info.Capabilities,
                        Account = account,
                        Space = space,
                        ServerDescription = provider.Info.ServerDescription,
                        AddressIndex = provider.Info.AddressIndex,
                        Address = provider.Info.Address,
                        Elapsed = engine.Now - started,
                    };
                }
                catch (StorageException exception)
                {
                    return new DriveTestResult { Error = EngineError.FromStorage(exception.ToError(), id), Validation = validation, Elapsed = engine.Now - started };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new DriveTestResult { Error = Error(EngineErrorKind.Cancelled, "The test was cancelled.", id), Validation = validation };
                }
            }
        }

        public ValueTask<IReadOnlyList<DriveLetterDescription>> GetDriveLettersAsync(Guid? forDriveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                var letters = new List<DriveLetterDescription>(26);
                for (char letter = 'A'; letter <= 'Z'; letter++)
                {
                    DriveEntry? mounted = engine.DriveEntries.Values.FirstOrDefault(entry => entry.Status.Mount?.Letter == letter);
                    DriveEntry? reserved = mounted is null
                        ? engine.DriveEntries.Values.FirstOrDefault(entry => entry.Definition.Id != forDriveId
                            && entry.Definition.Mount.Target == MountTargetKind.DriveLetter && entry.Definition.Mount.Letter is { } stored
                            && char.ToUpperInvariant(stored) == letter)
                        : null;
                    DriveLetterUse use = mounted is not null
                        ? DriveLetterUse.OwnMount
                        : engine.Options.OccupiedLetters.TryGetValue(letter, out DriveLetterUse occupied) ? occupied : DriveLetterUse.Free;
                    bool own = mounted is not null && mounted.Definition.Id == forDriveId;
                    letters.Add(new DriveLetterDescription
                    {
                        Letter = letter,
                        Use = use,
                        IsOffered = letter >= 'D',
                        IsSelectable = letter >= 'D' && reserved is null
                            && (use is DriveLetterUse.Free or DriveLetterUse.StaleOwnMount || own),
                        MountedDriveId = mounted?.Definition.Id,
                        ReservedByDriveId = reserved?.Definition.Id,
                        DriveName = (mounted ?? reserved)?.Definition.Name,
                    });
                }

                return ValueTask.FromResult<IReadOnlyList<DriveLetterDescription>>(letters);
            }
        }

        public ValueTask<EngineResult> OpenInFileManagerAsync(Guid driveId, OpenInFileManagerRequest? request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (!Entries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return ValueTask.FromResult(EngineResult.Failure(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                if (entry.Status.Mount is null)
                {
                    return ValueTask.FromResult(EngineResult.Failure(EngineErrorKind.NotConnected, "The drive is not mounted.", driveId));
                }

                _opened.Add((driveId, request));
                return ValueTask.FromResult(EngineResult.Success);
            }
        }

        public async ValueTask<DriveAuthorizationResult> AuthorizeAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = draft.Definition.Id;
            ProviderDescriptor? descriptor;
            lock (engine.Gate)
            {
                if (engine.Guard(draft.IsNew ? GuardedOperation.AddDrive : GuardedOperation.EditDrive, id) is { } locked)
                {
                    return new DriveAuthorizationResult { Error = locked, State = AuthorizationState.Required };
                }

                descriptor = StorageCatalog.Find(draft.Definition.StorageKey);
                if (descriptor is null)
                {
                    return new DriveAuthorizationResult { Error = Error(EngineErrorKind.UnknownStorage, "The storage kind is unknown.", id) };
                }
            }

            if (!descriptor.UsesBrowserSignIn)
            {
                return new DriveAuthorizationResult { State = AuthorizationState.NotRequired, Definition = draft.Definition };
            }

            EngineError? failure = await engine.InteractionsImpl.BrowserSignInAsync(id, draft.Definition.Name, descriptor, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return new DriveAuthorizationResult { Error = failure, State = AuthorizationOf(id, descriptor) };
            }

            AccountInfo account = new InMemoryProviderOptions().Account;
            if (StoreSecrets(id, draft.Secrets, draft.Definition.Behavior.SignInOnEachConnection) is { } secretError)
            {
                return new DriveAuthorizationResult { Error = secretError, State = AuthorizationState.Required };
            }

            try
            {
                new OAuthToken { AccessToken = "access-" + Guid.NewGuid().ToString("N"), RefreshToken = "refresh-" + Guid.NewGuid().ToString("N"), Subject = account.Id }
                    .Save(engine.Secrets.GetDriveSecrets(id));
            }
            catch (SecretStoreException exception)
            {
                return new DriveAuthorizationResult { Error = Error(EngineErrorKind.SecretStoreFailed, exception.Message, id), State = AuthorizationState.Required };
            }

            return new DriveAuthorizationResult
            {
                State = AuthorizationState.Authorized,
                Account = account,
                Definition = draft.Definition with { AccountDisplay = account.DisplayName },
            };
        }

        public ValueTask<DriveAuthorizationInfo> GetAuthorizationStateAsync(DriveDraft draft, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            cancellationToken.ThrowIfCancellationRequested();
            ProviderDescriptor? descriptor = StorageCatalog.Find(draft.Definition.StorageKey);
            string? applicationKey = descriptor?.Application;
            return ValueTask.FromResult(new DriveAuthorizationInfo
            {
                State = AuthorizationOf(draft.Definition.Id, descriptor),
                UsesInteractiveSignIn = descriptor?.UsesBrowserSignIn == true,
                MissingApplicationKey = applicationKey is not null && engine.SettingsImpl.Current.GetApplication(applicationKey) is null ? applicationKey : null,
                AccountDisplay = draft.Definition.AccountDisplay,
            });
        }

        public ValueTask<EngineResult> DiscardDraftAsync(Guid draftDriveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (engine.Gate)
            {
                if (Entries.ContainsKey(draftDriveId))
                {
                    return ValueTask.FromResult(EngineResult.Success);
                }
            }

            try
            {
                engine.Secrets.DeleteScope(SecretScope.ForDrive(draftDriveId));
                return ValueTask.FromResult(EngineResult.Success);
            }
            catch (SecretStoreException exception)
            {
                return ValueTask.FromResult(EngineResult.Failure(EngineErrorKind.SecretStoreFailed, exception.Message, draftDriveId));
            }
        }

        public ValueTask<EngineResult<RemoteChoiceList>> ListChoicesAsync(
            DriveDraft draft, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(fieldKey);
            return FormQueryAsync(draft, cancellationToken, store => InMemoryProviderFactory.ListChoices(store, request?.SearchText));
        }

        public ValueTask<EngineResult<RemoteFolderPage>> BrowseFoldersAsync(DriveDraft draft, RemoteFolderRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(request);
            return FormQueryAsync(draft, cancellationToken, store => InMemoryProviderFactory.Browse(store, request));
        }

        public ValueTask<EngineResult<RemoteFolderLink>> ResolveFolderLinkAsync(DriveDraft draft, string fieldKey, string link, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(fieldKey);
            ArgumentNullException.ThrowIfNull(link);
            return FormQueryAsync(draft, cancellationToken, store => InMemoryProviderFactory.ResolveLink(store, fieldKey, link));
        }

        public async ValueTask<EngineResult<SpaceInfo>> RefreshSpaceAsync(Guid driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InMemoryStorageProvider? provider;
            lock (engine.Gate)
            {
                if (!Entries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return EngineResult<SpaceInfo>.Failure(Error(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                provider = entry.Status.State == DriveState.Connected ? entry.Provider : null;
                if (provider is null)
                {
                    return EngineResult<SpaceInfo>.Failure(Error(EngineErrorKind.NotConnected, "The drive is not connected.", driveId));
                }
            }

            try
            {
                SpaceInfo space = await provider.GetSpaceAsync(cancellationToken).ConfigureAwait(false) ?? SpaceInfo.Unknown;
                lock (engine.Gate)
                {
                    if (Entries.TryGetValue(driveId, out DriveEntry? entry) && entry.Provider == provider)
                    {
                        SetStatus(entry, entry.Status with { Space = space, SpaceAsOfUtc = engine.Now });
                    }
                }

                return EngineResult<SpaceInfo>.Success(space);
            }
            catch (StorageException exception)
            {
                return EngineResult<SpaceInfo>.Failure(EngineError.FromStorage(exception.ToError(), driveId));
            }
        }

        public ValueTask<IReadOnlyList<string>> GetStoredSecretKeysAsync(Guid driveId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IReadOnlyList<string>>([.. engine.Secrets.GetKeys(SecretScope.ForDrive(driveId)).Order(StringComparer.Ordinal)]);
        }

        // ------------------------------------------------------------------ the connect machinery

        internal async ValueTask<DriveOperationResult> ConnectCoreAsync(
            Guid driveId, DriveConnectOptions options, CancellationToken cancellationToken, bool signIn, bool guard)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CancellationTokenSource operation;
            ProviderDescriptor descriptor;
            lock (engine.Gate)
            {
                if (guard && engine.Guard(GuardedOperation.ConnectDrive, driveId) is { } locked)
                {
                    return Failure(driveId, locked, SnapshotOf(driveId));
                }

                if (!Entries.TryGetValue(driveId, out DriveEntry? entry))
                {
                    return Failure(driveId, Error(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                switch (entry.Status.State)
                {
                    case DriveState.Connected:
                        return Failure(driveId, Error(EngineErrorKind.AlreadyConnected, "The drive is connected.", driveId), entry.Snapshot);
                    case DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.SavingPendingUploads or DriveState.Disconnecting:
                        return Failure(driveId, Error(EngineErrorKind.DriveBusy, "Another operation runs on the drive.", driveId), entry.Snapshot);
                    case DriveState.Reconnecting when entry.Operation is not null:
                        return Failure(driveId, Error(EngineErrorKind.DriveBusy, "A reconnect attempt is running.", driveId), entry.Snapshot);
                }

                if (engine.LifetimeImpl.BlockingProblem is { } problem)
                {
                    return Failure(driveId, problem with { DriveId = driveId }, entry.Snapshot);
                }

                if (StorageCatalog.Find(entry.Definition.StorageKey) is not { } found)
                {
                    return Failure(driveId, Error(EngineErrorKind.UnknownStorage, "The storage kind is unknown.", driveId), entry.Snapshot);
                }

                descriptor = found;
                TryValidate(entry.Definition, null, descriptor, out DriveValidationResult validation, out _, ignoreSignInFields: true);
                if (!validation.IsValid)
                {
                    return Failure(driveId, Error(EngineErrorKind.InvalidDriveDefinition, "The definition has errors.", driveId), entry.Snapshot)
                        with { Validation = validation };
                }

                StopRetries(entry);
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                entry.Operation = operation;
                bool retrying = entry.Status.State == DriveState.Reconnecting;
                Transition(entry, DriveTrigger.ConnectRequested, status => status with
                {
                    Activity = retrying ? DriveActivity.Reconnecting : DriveActivity.Connecting,
                    Stage = DriveConnectStage.Preparing,
                    WaitReason = DriveWaitReason.None,
                    NextRetryAtUtc = null,
                    Error = retrying ? status.Error : null,
                });
            }

            Task<DriveOperationResult> attempt = RunAttemptAsync(driveId, descriptor, options, operation, signIn);
            if (options.WaitForCompletion)
            {
                return await attempt.ConfigureAwait(false);
            }

            _ = attempt.ContinueWith(
                task => engine.Logger.LogError(task.Exception, "A background connect of the fake engine failed unexpectedly."),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return new DriveOperationResult { DriveId = driveId, Drive = SnapshotOf(driveId) };
        }

        internal async ValueTask<DriveOperationResult> DisconnectCoreAsync(
            Guid driveId, DriveDisconnectOptions options, CancellationToken cancellationToken, bool guard)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool save = false;
            DriveEntry entry;
            lock (engine.Gate)
            {
                if (guard && engine.Guard(GuardedOperation.DisconnectDrive, driveId) is { } locked)
                {
                    return Failure(driveId, locked, SnapshotOf(driveId));
                }

                if (!Entries.TryGetValue(driveId, out DriveEntry? found))
                {
                    return Failure(driveId, Error(EngineErrorKind.DriveNotFound, "No drive has this id.", driveId));
                }

                entry = found;
                switch (entry.Status.State)
                {
                    case DriveState.Disconnected:
                        return Failure(driveId, Error(EngineErrorKind.NotConnected, "The drive is not connected.", driveId), entry.Snapshot);
                    case DriveState.Error or DriveState.SignInRequired:
                        Transition(entry, DriveTrigger.Reset, status => status with { Error = null });
                        return Success(entry);
                    case DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.SavingPendingUploads or DriveState.Disconnecting:
                        return Failure(driveId, Error(EngineErrorKind.DriveBusy, "Another operation runs on the drive.", driveId), entry.Snapshot);
                    case DriveState.Reconnecting:
                        StopRetries(entry);
                        entry.Operation?.Cancel();
                        Transition(entry, DriveTrigger.DisconnectRequested);
                        break;
                    default:
                        if (entry.OpenFiles.Count > 0 && !options.Force)
                        {
                            return Failure(driveId, Error(EngineErrorKind.DriveInUse, "Programs have files open on the drive.", driveId), entry.Snapshot)
                                with { InUse = CheckOf(entry) };
                        }

                        if (entry.ActivePendingUploads > 0 && options.PendingUploads == PendingUploadHandling.Wait)
                        {
                            save = true;
                            entry.SaveDecision = new TaskCompletionSource<SaveDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                            Transition(entry, DriveTrigger.SaveStarted, status => status with { WaitReason = DriveWaitReason.PendingUploads });
                            engine.ActivityImpl.PublishSaving(SaveReason.Disconnect);
                        }
                        else
                        {
                            Transition(entry, DriveTrigger.DisconnectRequested);
                        }

                        break;
                }
            }

            if (save)
            {
                SaveDecision decision = await WaitForSaveAsync(entry, cancellationToken).ConfigureAwait(false);
                lock (engine.Gate)
                {
                    entry.SaveDecision = null;
                    if (decision == SaveDecision.Cancel)
                    {
                        Transition(entry, DriveTrigger.CancelRequested, status => status with { WaitReason = DriveWaitReason.None });
                        engine.ActivityImpl.PublishSaving(null);
                        return Failure(driveId, Error(EngineErrorKind.Cancelled, "The disconnect was cancelled.", driveId), entry.Snapshot);
                    }

                    Transition(entry, DriveTrigger.SaveCompleted, status => status with { WaitReason = DriveWaitReason.None });
                    engine.ActivityImpl.PublishSaving(null);
                }
            }

            await engine.StepDelayAsync(CancellationToken.None).ConfigureAwait(false);
            lock (engine.Gate)
            {
                FinishDisconnect(entry);
                engine.NotificationsImpl.Raise(EngineNoticeKind.DriveDisconnected, driveId, ("name", entry.Definition.Name));
                return Success(entry);
            }
        }

        internal void ConnectionLost(Guid driveId, EngineError error)
        {
            lock (engine.Gate)
            {
                DriveEntry entry = engine.Entry(driveId);
                if (entry.Status.State is not (DriveState.Connected or DriveState.SavingPendingUploads))
                {
                    throw new InvalidOperationException("Only a connected drive can lose its connection.");
                }

                entry.SaveDecision?.TrySetResult(SaveDecision.Cancel);
                entry.LastError = error;
                Transition(entry, DriveTrigger.ConnectionLost, status => status with { Error = error, RetryAttempt = 0 });
                engine.NotificationsImpl.Raise(EngineNoticeKind.DriveReconnecting, driveId, ("name", entry.Definition.Name));
                ScheduleRetry(entry, error);
            }
        }

        /// <summary>Every reconnecting drive that waits for the network tries again now.</summary>
        internal void NetworkReturned()
        {
            lock (engine.Gate)
            {
                foreach (DriveEntry entry in engine.DriveEntries.Values.Where(entry => entry.Status.State == DriveState.Reconnecting && entry.Operation is null))
                {
                    StartRetry(entry.Definition.Id);
                }
            }
        }

        internal void UpdateCounters(DriveEntry entry)
        {
            DriveTransferCounters counters = CountersOf(entry);
            if (counters == entry.Status.Transfers)
            {
                return;
            }

            DateTimeOffset now = engine.Now;
            if (now - entry.LastCountersRaise >= CounterInterval)
            {
                entry.LastCountersRaise = now;
                SetStatus(entry, entry.Status with { Transfers = counters });
                return;
            }

            entry.CountersTimer ??= engine.Clock.CreateTimer(
                _ =>
                {
                    lock (engine.Gate)
                    {
                        entry.CountersTimer?.Dispose();
                        entry.CountersTimer = null;
                        if (engine.DriveEntries.ContainsKey(entry.Definition.Id))
                        {
                            entry.LastCountersRaise = engine.Now;
                            DriveTransferCounters latest = CountersOf(entry);
                            if (latest != entry.Status.Transfers)
                            {
                                SetStatus(entry, entry.Status with { Transfers = latest });
                            }
                        }
                    }
                },
                null,
                CounterInterval - (now - entry.LastCountersRaise),
                Timeout.InfiniteTimeSpan);
        }

        internal static DriveDisconnectCheck CheckOf(DriveEntry entry) => new()
        {
            DriveId = entry.Definition.Id,
            Name = entry.Definition.Name,
            MountPoint = entry.Status.Mount?.DisplayText,
            Processes = [.. entry.OpenFiles
                .GroupBy(file => file.ProcessId)
                .Select(group => new ProcessOpenFiles
                {
                    ProcessId = group.Key,
                    ProcessName = group.First().ProcessName,
                    Files = [.. group.Reverse().Select(file => new OpenFileUse(
                        file.Path,
                        entry.Status.Mount is { } mount ? mount.RootPath.TrimEnd('\\') + file.Path : null,
                        file.IsFolder,
                        file.IsWriting))],
                })
                .OrderByDescending(process => process.Files.Count)],
            PendingUploads = entry.ActivePendingUploads,
            PendingUploadBytes = entry.Uploads.Where(upload => !upload.IsFinished).Sum(upload => upload.LocalSize - upload.UploadedBytes),
            FailedUploads = entry.Uploads.Count(upload => upload.State == PendingUploadState.Failed),
            ActiveTransfers = entry.Transfers.Count(transfer => !transfer.IsFinished),
        };

        internal void SetStatus(DriveEntry entry, DriveStatus status)
        {
            DriveState previous = entry.Status.State;
            entry.Status = status;
            engine.RaiseDriveChange(DriveChangeKind.StatusChanged, entry, previous);
        }

        internal DriveSnapshot? SnapshotOf(Guid driveId)
        {
            lock (engine.Gate)
            {
                return Entries.TryGetValue(driveId, out DriveEntry? entry) ? entry.Snapshot : null;
            }
        }

        /// <summary>Moves a drive by a trigger of the state machine and announces the new status.</summary>
        internal void Transition(DriveEntry entry, DriveTrigger trigger, Func<DriveStatus, DriveStatus>? adjust = null)
        {
            DriveState from = entry.Status.State;
            if (!DriveStateMachine.TryTransition(from, trigger, out DriveState next))
            {
                throw new InvalidOperationException($"The fake engine tried the transition {from} + {trigger}, which the state machine does not have.");
            }

            DriveStatus status = entry.Status with
            {
                State = next,
                SinceUtc = next != from ? engine.Now : entry.Status.SinceUtc,
                Activity = DriveStateMachine.GetDefaultActivity(next),
                Stage = next is DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.Reconnecting ? entry.Status.Stage : null,
            };
            SetStatus(entry, adjust?.Invoke(status) ?? status);
        }

        private async Task<DriveOperationResult> RunAttemptAsync(
            Guid driveId, ProviderDescriptor descriptor, DriveConnectOptions options, CancellationTokenSource operation, bool signIn)
        {
            CancellationToken token = operation.Token;
            InMemoryStorageProvider? provider = null;
            DriveEntry entry;
            lock (engine.Gate)
            {
                entry = engine.Entry(driveId);
            }

            try
            {
                await engine.StepDelayAsync(token).ConfigureAwait(false);
                EngineError? failure = null;
                bool needsSignIn = descriptor.UsesBrowserSignIn && (signIn || OAuthToken.Load(engine.Secrets.GetDriveSecrets(driveId)) is null);
                if (needsSignIn)
                {
                    if (!options.Interactive || !engine.InteractionsImpl.HasHandler)
                    {
                        failure = EngineError.FromStorage(StorageException.InteractionRequired("a browser sign-in").ToError(), driveId);
                    }
                    else
                    {
                        lock (engine.Gate)
                        {
                            Transition(entry, DriveTrigger.SignInStarted, status => status with { Stage = DriveConnectStage.SigningIn, WaitReason = DriveWaitReason.BrowserSignIn });
                        }

                        failure = await engine.InteractionsImpl.BrowserSignInAsync(driveId, entry.Definition.Name, descriptor, token).ConfigureAwait(false);
                        if (failure is null)
                        {
                            new OAuthToken { AccessToken = "access-" + Guid.NewGuid().ToString("N"), RefreshToken = "refresh-" + Guid.NewGuid().ToString("N") }
                                .Save(engine.Secrets.GetDriveSecrets(driveId));
                            lock (engine.Gate)
                            {
                                Transition(entry, DriveTrigger.SignInCompleted, status => status with { Stage = DriveConnectStage.Authenticating, WaitReason = DriveWaitReason.None });
                            }
                        }
                        else if (failure.IsSilent)
                        {
                            // The user gave up the sign-in: the attempt ends as a cancel, without an error.
                            await operation.CancelAsync().ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                        }
                    }
                }

                lock (engine.Gate)
                {
                    if (failure is null && entry.ConnectFailures.TryDequeue(out EngineError? scripted))
                    {
                        failure = scripted;
                    }
                }

                if (failure is null)
                {
                    await StageAsync(entry, DriveConnectStage.Authenticating, token).ConfigureAwait(false);
                    provider = CreateProvider(driveId, descriptor);
                    try
                    {
                        await provider.ConnectAsync(token).ConfigureAwait(false);
                        await provider.GetRootAsync(token).ConfigureAwait(false);
                    }
                    catch (StorageException exception)
                    {
                        failure = EngineError.FromStorage(exception.ToError(), driveId);
                    }
                }

                DriveMountInfo? mount = null;
                if (failure is null)
                {
                    await StageAsync(entry, DriveConnectStage.StartingFileSystem, token).ConfigureAwait(false);
                    await StageAsync(entry, DriveConnectStage.Mounting, token).ConfigureAwait(false);
                    lock (engine.Gate)
                    {
                        mount = entry.Status.Mount ?? AllocateMount(entry, out failure);
                    }
                }

                if (failure is not null)
                {
                    if (provider is not null)
                    {
                        await provider.DisposeAsync().ConfigureAwait(false);
                    }

                    return Fail(entry, failure, options.Interactive, operation);
                }

                await StageAsync(entry, DriveConnectStage.AnnouncingDrive, token).ConfigureAwait(false);
                await StageAsync(entry, DriveConnectStage.ReadingSpace, token).ConfigureAwait(false);
                AccountInfo? account = await provider!.GetAccountAsync(token).ConfigureAwait(false);
                SpaceInfo? space = await provider.GetSpaceAsync(token).ConfigureAwait(false);
                lock (engine.Gate)
                {
                    if (entry.Operation != operation)
                    {
                        token.ThrowIfCancellationRequested();
                    }

                    entry.Operation = null;
                    operation.Dispose();
                    bool wasMounted = entry.Status.Mount is not null;
                    entry.Provider = provider;
                    if (wasMounted)
                    {
                        entry.ReconnectCount++;
                    }

                    DateTimeOffset now = engine.Now;
                    Transition(entry, DriveTrigger.ConnectSucceeded, status => status with
                    {
                        Stage = null,
                        WaitReason = DriveWaitReason.None,
                        Mount = mount,
                        Error = null,
                        Space = space ?? SpaceInfo.Unknown,
                        SpaceAsOfUtc = now,
                        Account = account,
                        ConnectedSinceUtc = now,
                        Capabilities = provider.Info.Capabilities,
                        ServerDescription = provider.Info.ServerDescription,
                        AddressIndex = provider.Info.AddressIndex,
                        Address = provider.Info.Address,
                        RetryAttempt = 0,
                        NextRetryAtUtc = null,
                        Access = entry.Definition.Behavior.ReadOnly
                            ? DriveAccessMode.ReadOnlyByOption
                            : provider.Info.IsReadOnly ? DriveAccessMode.ReadOnlyByStorage : DriveAccessMode.ReadWrite,
                        UnhonouredOptions = Effective(entry.Definition, provider.Info).Unhonoured,
                        Transfers = CountersOf(entry),
                    });
                    engine.NotificationsImpl.Raise(EngineNoticeKind.DriveConnected, driveId, ("name", entry.Definition.Name));
                    return Success(entry);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (provider is not null)
                {
                    await provider.DisposeAsync().ConfigureAwait(false);
                }

                lock (engine.Gate)
                {
                    if (entry.Operation == operation)
                    {
                        entry.Operation = null;
                    }

                    operation.Dispose();
                    if (engine.DriveEntries.ContainsKey(driveId) && entry.Status.State is DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.Reconnecting)
                    {
                        Transition(entry, DriveTrigger.CancelRequested, status => status with { Stage = null, WaitReason = DriveWaitReason.None, Error = null });
                        if (entry.Status.State == DriveState.Disconnecting)
                        {
                            FinishDisconnect(entry);
                        }
                    }

                    return Failure(driveId, Error(EngineErrorKind.Cancelled, "The connect was cancelled.", driveId), entry.Snapshot);
                }
            }
        }

        private DriveOperationResult Fail(DriveEntry entry, EngineError error, bool interactive, CancellationTokenSource operation)
        {
            lock (engine.Gate)
            {
                Guid id = entry.Definition.Id;
                if (entry.Operation == operation)
                {
                    entry.Operation = null;
                }

                operation.Dispose();
                entry.LastError = error;
                DriveTrigger trigger = DriveStateMachine.GetFailureTrigger(error, interactive);
                if (!DriveStateMachine.TryTransition(entry.Status.State, trigger, out _))
                {
                    trigger = DriveTrigger.ConnectFailed;
                }

                Transition(entry, trigger, status => status with
                {
                    Stage = null,
                    WaitReason = DriveWaitReason.None,
                    Error = trigger == DriveTrigger.CancelRequested ? null : error,
                    Mount = trigger == DriveTrigger.ConnectFailedTransient ? status.Mount : null,
                });
                switch (entry.Status.State)
                {
                    case DriveState.Reconnecting:
                        engine.NotificationsImpl.Raise(EngineNoticeKind.DriveReconnecting, id, ("name", entry.Definition.Name));
                        ScheduleRetry(entry, error);
                        break;
                    case DriveState.SignInRequired:
                        engine.NotificationsImpl.Raise(EngineNoticeKind.DriveSignInRequired, id, ("name", entry.Definition.Name));
                        break;
                    case DriveState.Error:
                        engine.NotificationsImpl.Raise(EngineNoticeKind.DriveConnectFailed, id, ("name", entry.Definition.Name));
                        break;
                    case DriveState.Disconnecting:
                        FinishDisconnect(entry);
                        break;
                }

                return Failure(id, error, entry.Snapshot);
            }
        }

        private async ValueTask StageAsync(DriveEntry entry, DriveConnectStage stage, CancellationToken token)
        {
            lock (engine.Gate)
            {
                token.ThrowIfCancellationRequested();
                SetStatus(entry, entry.Status with { Stage = stage });
            }

            await engine.StepDelayAsync(token).ConfigureAwait(false);
        }

        private void ScheduleRetry(DriveEntry entry, EngineError error)
        {
            StopRetries(entry);
            int attempt = entry.Status.RetryAttempt + 1;
            if (engine.LifetimeImpl.Status.Connectivity == ConnectivityState.Offline)
            {
                SetStatus(entry, entry.Status with { RetryAttempt = attempt, WaitReason = DriveWaitReason.Network, NextRetryAtUtc = null });
                return;
            }

            bool backoff = error.Storage is { Kind: StorageErrorKind.Throttled, RetryAfter: not null };
            TimeSpan delay = backoff ? error.Storage!.RetryAfter!.Value : DriveStateMachine.GetRetryDelay(attempt);
            Guid id = entry.Definition.Id;
            SetStatus(entry, entry.Status with
            {
                RetryAttempt = attempt,
                WaitReason = backoff ? DriveWaitReason.StorageBackoff : DriveWaitReason.RetryDelay,
                NextRetryAtUtc = engine.Now + delay,
            });
            entry.RetryTimer = engine.Clock.CreateTimer(_ => StartRetry(id), null, delay, Timeout.InfiniteTimeSpan);
        }

        private void StartRetry(Guid driveId)
        {
            ValueTask<DriveOperationResult> retry = ConnectCoreAsync(
                driveId,
                new DriveConnectOptions { Interactive = false, Origin = DriveCommandOrigin.Automatic },
                CancellationToken.None,
                signIn: false,
                guard: false);
            if (!retry.IsCompleted)
            {
                _ = retry.AsTask().ContinueWith(
                    task => engine.Logger.LogError(task.Exception, "An automatic reconnect of the fake engine failed unexpectedly."),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        private static void StopRetries(DriveEntry entry)
        {
            entry.RetryTimer?.Dispose();
            entry.RetryTimer = null;
        }

        internal void FinishDisconnect(DriveEntry entry)
        {
            InMemoryStorageProvider? provider = entry.Provider;
            entry.Provider = null;
            entry.OpenFiles.Clear();
            entry.Transfers.Clear();
            StopRetries(entry);
            if (provider is not null)
            {
                _ = provider.DisposeAsync();
            }

            try
            {
                engine.Secrets.ClearMemory(SecretScope.ForDrive(entry.Definition.Id));
            }
            catch (SecretStoreException exception)
            {
                engine.Logger.LogWarning(exception, "The session secrets of a drive could not be dropped.");
            }

            Transition(entry, DriveTrigger.DisconnectCompleted, status => DriveStatus.Disconnected(entry.Definition.Id, engine.Now) with
            {
                UnhonouredOptions = status.UnhonouredOptions,
            });
        }

        private async Task<SaveDecision> WaitForSaveAsync(DriveEntry entry, CancellationToken cancellationToken)
        {
            TaskCompletionSource<SaveDecision> decision = entry.SaveDecision!;
            TimeSpan duration = engine.Options.SaveDuration;
            Task saved = duration == Timeout.InfiniteTimeSpan
                ? Task.Delay(Timeout.Infinite, CancellationToken.None)
                : duration <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(duration, engine.Clock, CancellationToken.None);
            Task canceled = Task.Delay(Timeout.Infinite, cancellationToken);
            Task first = await Task.WhenAny(saved, decision.Task, canceled).ConfigureAwait(false);
            if (first == canceled)
            {
                return SaveDecision.Cancel;
            }

            if (first == saved && !decision.Task.IsCompleted)
            {
                engine.ActivityImpl.CompleteUploads(entry.Definition.Id);
                return SaveDecision.LeaveForLater;
            }

            return await decision.Task.ConfigureAwait(false);
        }

        private DriveMountInfo? AllocateMount(DriveEntry entry, out EngineError? failure)
        {
            failure = null;
            DriveMountOptions options = entry.Definition.Mount;
            Guid id = entry.Definition.Id;
            var kind = new MountKind(options.Target, options.Appearance, options.Scope);
            if (options.Target == MountTargetKind.Folder)
            {
                string folder = (options.FolderPath ?? string.Empty).TrimEnd('\\');
                if (engine.DriveEntries.Values.Any(other => other != entry && string.Equals(other.Status.Mount?.FolderPath, folder, StringComparison.OrdinalIgnoreCase)))
                {
                    failure = Error(EngineErrorKind.MountPointInUse, "The folder is used by another drive.", id);
                    return null;
                }

                return new DriveMountInfo { Kind = kind, FolderPath = folder, RootPath = folder + "\\", MountedUtc = engine.Now };
            }

            char? letter = options.Letter is { } fixedLetter ? char.ToUpperInvariant(fixedLetter) : null;
            if (letter is { } wanted)
            {
                if (LetterHolder(wanted, id) is { } holder)
                {
                    failure = Error(EngineErrorKind.MountPointInUse, $"The letter is used by {holder}.", id);
                    return null;
                }
            }
            else
            {
                for (char candidate = 'Z'; candidate >= 'D' && letter is null; candidate--)
                {
                    bool reserved = engine.DriveEntries.Values.Any(other => other != entry && other.Definition.Mount.Letter is { } stored
                        && char.ToUpperInvariant(stored) == candidate);
                    if (!reserved && LetterHolder(candidate, id) is null)
                    {
                        letter = candidate;
                    }
                }

                if (letter is null)
                {
                    failure = Error(EngineErrorKind.NoFreeDriveLetter, "No drive letter is free.", id);
                    return null;
                }
            }

            string? unc = options.Appearance == MountAppearance.NetworkDrive
                ? @"\\" + (options.UncServerName ?? "Drivio") + @"\" + (options.UncShareName ?? new string([.. entry.Definition.Name.Where(char.IsLetterOrDigit)]))
                : null;
            return new DriveMountInfo { Kind = kind, Letter = letter, RootPath = letter + @":\", UncPath = unc, MountedUtc = engine.Now };
        }

        /// <summary>What holds a letter right now, other than the given drive; <see langword="null"/> when it is free for it.</summary>
        private string? LetterHolder(char letter, Guid forDriveId)
        {
            if (engine.Options.OccupiedLetters.TryGetValue(letter, out DriveLetterUse use) && use is not (DriveLetterUse.Free or DriveLetterUse.StaleOwnMount))
            {
                return use.ToString();
            }

            DriveEntry? mounted = engine.DriveEntries.Values.FirstOrDefault(entry => entry.Definition.Id != forDriveId && entry.Status.Mount?.Letter == letter);
            return mounted?.Definition.Name;
        }

        /// <summary>How the drive's options are honoured on the simulated machine.</summary>
        private EffectiveDriveOptions Effective(DriveDefinition definition, ProviderInfo? provider = null) =>
            DriveOptionResolver.Resolve(definition, new Core.Capabilities.CapabilityProfile(engine.LifetimeImpl.Status.Facts), engine.SettingsImpl.Stored, provider);

        private InMemoryStorageProvider CreateProvider(Guid driveId, ProviderDescriptor descriptor) =>
            engine.GetStore(driveId).CreateProvider(new InMemoryProviderOptions { Family = descriptor.Family, StorageKey = descriptor.Key });

        private DriveTransferCounters CountersOf(DriveEntry entry) =>
            entry.Status.Mount is null && entry.Status.State != DriveState.Connected
                ? DriveTransferCounters.Empty
                : new DriveTransferCounters
                {
                    PendingUploads = entry.ActivePendingUploads,
                    PendingUploadBytes = entry.Uploads.Where(upload => !upload.IsFinished).Sum(upload => upload.LocalSize - upload.UploadedBytes),
                    FailedUploads = entry.Uploads.Count(upload => upload.State == PendingUploadState.Failed),
                    ActiveUploads = entry.Transfers.Count(transfer => transfer is { Direction: TransferDirection.Upload, State: TransferState.Running }),
                    ActiveDownloads = entry.Transfers.Count(transfer => transfer is { Direction: TransferDirection.Download, State: TransferState.Running }),
                    UploadBytesPerSecond = entry.Transfers.Where(transfer => transfer.Direction == TransferDirection.Upload && !transfer.IsFinished).Sum(transfer => transfer.BytesPerSecond),
                    DownloadBytesPerSecond = entry.Transfers.Where(transfer => transfer.Direction == TransferDirection.Download && !transfer.IsFinished).Sum(transfer => transfer.BytesPerSecond),
                    OpenFiles = entry.OpenFiles.Where(file => !file.IsFolder).Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                };

        private async ValueTask<DriveOperationResult> StoreUpdateAsync(DriveDefinition definition, DriveSecrets? secrets, CancellationToken cancellationToken)
        {
            Guid id = definition.Id;
            DriveDefinition stored;
            DriveValidationResult validation;
            List<DriveDefinition> list;
            lock (engine.Gate)
            {
                if (!Entries.TryGetValue(id, out DriveEntry? entry))
                {
                    return Failure(id, Error(EngineErrorKind.DriveNotFound, "No drive has this id.", id));
                }

                if (StorageCatalog.Find(definition.StorageKey) is not { } descriptor)
                {
                    return Failure(id, Error(EngineErrorKind.UnknownStorage, "The storage kind is unknown.", id), entry.Snapshot);
                }

                stored = DriveDefinitionNormalizer.Normalize(definition, descriptor) with
                {
                    Order = entry.Definition.Order,
                    CreatedUtc = entry.Definition.CreatedUtc,
                    ModifiedUtc = entry.Definition.ModifiedUtc,
                    SchemaVersion = DriveSchema.CurrentVersion,
                };
                if (!TryValidate(stored, secrets, descriptor, out validation, out EngineError? secretFailure))
                {
                    return Failure(id, secretFailure!, entry.Snapshot);
                }

                if (!validation.IsValid)
                {
                    return Failure(id, Error(EngineErrorKind.InvalidDriveDefinition, "The definition has errors.", id), entry.Snapshot) with { Validation = validation };
                }

                if (SameContent(stored, entry.Definition) && (secrets is null || secrets.IsEmpty))
                {
                    return new DriveOperationResult { DriveId = id, Drive = entry.Snapshot, Validation = validation };
                }

                stored = stored with { ModifiedUtc = engine.Now };
                list = [.. Entries.Values.Select(other => other.Definition.Id == id ? stored : other.Definition)];
            }

            if (StoreSecrets(id, secrets, stored.Behavior.SignInOnEachConnection) is { } secretError)
            {
                return Failure(id, secretError, SnapshotOf(id)) with { Validation = validation };
            }

            if (await engine.DriveStore.SaveAsync(list, cancellationToken).ConfigureAwait(false) is { } storeError)
            {
                return Failure(id, EngineError.FromStore(storeError) with { DriveId = id }, SnapshotOf(id)) with { Validation = validation };
            }

            lock (engine.Gate)
            {
                DriveEntry entry = engine.Entry(id);
                DriveState previous = entry.Status.State;
                entry.Definition = stored;
                if (previous is DriveState.Error or DriveState.SignInRequired)
                {
                    entry.Status = entry.Status with { State = DriveState.Disconnected, SinceUtc = engine.Now, Error = null, Activity = DriveActivity.Idle };
                }

                engine.RaiseDriveChange(DriveChangeKind.Updated, entry, previous);
                return new DriveOperationResult { DriveId = id, Drive = entry.Snapshot, Validation = validation };
            }
        }

        private async ValueTask<EngineResult<T>> FormQueryAsync<T>(DriveDraft draft, CancellationToken cancellationToken, Func<InMemoryStore, T> query)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid id = draft.Definition.Id;
            lock (engine.Gate)
            {
                if (engine.Guard(draft.IsNew ? GuardedOperation.AddDrive : GuardedOperation.EditDrive, id) is { } locked)
                {
                    return EngineResult<T>.Failure(locked);
                }
            }

            if (StorageCatalog.Find(draft.Definition.StorageKey) is null)
            {
                return EngineResult<T>.Failure(Error(EngineErrorKind.UnknownStorage, "The storage kind is unknown.", id));
            }

            await engine.StepDelayAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return EngineResult<T>.Success(query(engine.GetStore(id)));
            }
            catch (StorageException exception)
            {
                return EngineResult<T>.Failure(EngineError.FromStorage(exception.ToError(), id));
            }
        }

        private bool TryValidate(
            DriveDefinition definition,
            DriveSecrets? secrets,
            ProviderDescriptor? descriptor,
            out DriveValidationResult validation,
            out EngineError? failure,
            bool ignoreSignInFields = false)
        {
            failure = null;
            IReadOnlySet<string> stored;
            try
            {
                stored = engine.Secrets.GetKeys(SecretScope.ForDrive(definition.Id));
            }
            catch (SecretStoreException exception)
            {
                validation = DriveValidationResult.Valid;
                failure = Error(EngineErrorKind.SecretStoreFailed, exception.Message, definition.Id);
                return false;
            }

            Dictionary<string, string> typed = secrets?.Values
                .Where(pair => !string.IsNullOrEmpty(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal) ?? [];
            HashSet<string> present = [.. stored];
            if (ignoreSignInFields && descriptor is not null)
            {
                // Before a connect the secret fields are judged by the store only; a missing secret surfaces at sign-in.
                present.UnionWith(descriptor.Fields.Where(field => field.IsSecret).Select(field => field.Key));
            }

            validation = DriveDefinitionValidator.Validate(definition, new DriveValidationContext
            {
                Drives = [.. Entries.Values.Select(entry => entry.Definition)],
                Descriptor = descriptor,
                StoredSecrets = present,
                NewSecrets = typed,
            });
            return true;
        }

        private EngineError? StoreSecrets(Guid driveId, DriveSecrets? secrets, bool memoryOnly)
        {
            try
            {
                engine.Secrets.ApplyDrivePersistence(driveId, memoryOnly);
                if (secrets is { IsEmpty: false })
                {
                    engine.Secrets.SetMany(SecretScope.ForDrive(driveId), secrets.Values);
                }

                return null;
            }
            catch (SecretStoreException exception)
            {
                return Error(EngineErrorKind.SecretStoreFailed, exception.Message, driveId);
            }
        }

        private AuthorizationState AuthorizationOf(Guid driveId, ProviderDescriptor? descriptor)
        {
            if (descriptor is not { UsesBrowserSignIn: true })
            {
                return AuthorizationState.NotRequired;
            }

            return OAuthToken.Load(engine.Secrets.GetDriveSecrets(driveId)) is null ? AuthorizationState.Required : AuthorizationState.Authorized;
        }

        private static bool SameContent(DriveDefinition a, DriveDefinition b) =>
            JsonSerializer.Serialize(a with { ModifiedUtc = default }) == JsonSerializer.Serialize(b with { ModifiedUtc = default });

        private static DriveOperationResult Success(DriveEntry entry) => new() { DriveId = entry.Definition.Id, Drive = entry.Snapshot };

        private static DriveOperationResult Failure(Guid driveId, EngineError error, DriveSnapshot? drive = null) =>
            new() { DriveId = driveId, Drive = drive, Error = error.DriveId is null ? error with { DriveId = driveId } : error };

        private EngineError Error(EngineErrorKind kind, string message, Guid driveId) =>
            EngineError.Create(kind, message, driveId) with { OccurredUtc = engine.Now };
    }
}
