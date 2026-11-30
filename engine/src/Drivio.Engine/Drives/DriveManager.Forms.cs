using Microsoft.Extensions.Logging;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

internal sealed partial class DriveManager
{
    public async ValueTask<DriveValidationReport> ValidateAsync(DriveDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);

        DriveDefinition definition = DriveDefinitionNormalizer.Normalize(draft.Definition, machinePolicy: _engine.Facts.Policy);
        DriveValidationResult validation = Validate(definition, draft.Secrets);
        ProviderDescriptor? descriptor = FindDescriptor(definition.StorageKey);
        if (descriptor is null)
        {
            return new DriveValidationReport { Validation = validation };
        }

        EffectiveDriveOptions effective = DriveOptionResolver.Resolve(definition, _engine.Profile, _engine.CurrentSettings);
        EngineError? mountProblem = null;
        bool mountedNow = Find(definition.Id) is { Connection: not null };
        if (!mountedNow && effective.MountAnswer.IsAvailable)
        {
            try
            {
                MountRequest request = DriveRuntimeMapper.ToMountRequest(definition, _engine.CreateRuntimeContext(descriptor, null, effective, definition.Advanced.Icon));
                if (await _engine.Mounter.PreflightAsync(request, null, cancellationToken).ConfigureAwait(false) is { } problem)
                {
                    mountProblem = EngineError.FromMount(problem, definition.Id);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                _logger.LogDebug(exception, "The mount point of a draft could not be checked.");
            }
        }
        else if (!effective.MountAnswer.IsAvailable)
        {
            mountProblem = EngineError.Create(EngineErrorKind.MountNotPossible, "No mount is possible on this machine: " + effective.MountAnswer.Reason + ".", definition.Id);
        }

        AuthorizationState authorization = AuthorizationState.NotRequired;
        EndpointSummary? endpoint = null;
        if (_engine.Providers.FindFactoryFor(definition.StorageKey) is { } factory)
        {
            ProviderContext context = CreateDraftMetadataContext(definition, descriptor, draft);
            authorization = factory.GetAuthorizationState(context);
            endpoint = factory.DescribeEndpoint(context);
        }

        return new DriveValidationReport
        {
            Validation = validation,
            Effective = effective,
            MountProblem = mountProblem,
            Authorization = authorization,
            Endpoint = endpoint,
        };
    }

    public async ValueTask<DriveTestResult> TestAsync(DriveDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(FormOperation(draft), draft.Definition.Id) is { } refused)
        {
            return new DriveTestResult { Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        long started = _engine.Time.GetTimestamp();
        DriveDefinition definition = DriveDefinitionNormalizer.Normalize(draft.Definition, machinePolicy: _engine.Facts.Policy);
        DriveValidationResult validation = Validate(definition, draft.Secrets);
        if (!validation.IsValid)
        {
            return new DriveTestResult { Validation = validation, Error = InvalidDefinition(definition, validation).Error };
        }

        (ProviderDescriptor? descriptor, IProviderFactory? factory, EngineError? missing) = ResolveFactory(definition);
        if (missing is not null)
        {
            return new DriveTestResult { Validation = validation, Error = missing };
        }

        if (!_engine.Network.IsNetworkAvailable())
        {
            return new DriveTestResult
            {
                Validation = validation,
                Error = EngineError.Create(EngineErrorKind.NetworkUnavailable, "The machine has no network.", definition.Id),
                Elapsed = _engine.Time.GetElapsedTime(started),
            };
        }

        var subject = new InteractionSubject(definition.Id, definition.Name, definition.StorageKey);
        try
        {
            DraftSecretAccessor secrets = GetDraftSecrets(definition, draft);
            await using IDriveTunnelLease? tunnel = await _engine.AcquireDriveTunnelAsync(
                definition, descriptor!, secrets, null, subject, interactive: true, cancellationToken).ConfigureAwait(false);
            ProviderContext context = ProviderContexts.Create(_engine, definition, descriptor!, secrets, null,
                new BrokerUserPrompt(_engine.Broker, subject), null, tunnel: tunnel);
            ProviderTestResult result = await factory!.TestAsync(context, cancellationToken).ConfigureAwait(false);
            TimeSpan elapsed = _engine.Time.GetElapsedTime(started);
            if (!result.Success)
            {
                return new DriveTestResult
                {
                    Validation = validation,
                    Error = EngineError.FromStorage(result.Error ?? new StorageError { Kind = StorageErrorKind.Unknown, Message = "The test failed." }, definition.Id),
                    Elapsed = elapsed,
                };
            }

            return new DriveTestResult
            {
                Validation = validation,
                Capabilities = result.Info?.Capabilities,
                Account = result.Account,
                Space = result.Space,
                ServerDescription = result.Info?.ServerDescription,
                AddressIndex = result.Info?.AddressIndex,
                Address = result.Info?.Address,
                Elapsed = elapsed,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DriveTestResult
            {
                Validation = validation,
                Error = EngineError.Create(EngineErrorKind.Cancelled, "The test was cancelled.", definition.Id),
                Elapsed = _engine.Time.GetElapsedTime(started),
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new DriveTestResult
            {
                Validation = validation,
                Error = FormError(exception, definition.Id),
                Elapsed = _engine.Time.GetElapsedTime(started),
            };
        }
    }

    public async ValueTask<DriveAuthorizationResult> AuthorizeAsync(DriveDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(FormOperation(draft), draft.Definition.Id) is { } refused)
        {
            return new DriveAuthorizationResult { Error = refused };
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        DriveDefinition definition = DriveDefinitionNormalizer.Normalize(draft.Definition, machinePolicy: _engine.Facts.Policy);
        (ProviderDescriptor? descriptor, IProviderFactory? factory, EngineError? missing) = ResolveFactory(definition);
        if (missing is not null)
        {
            return new DriveAuthorizationResult { Error = missing };
        }

        if (definition.Id == Guid.Empty)
        {
            return new DriveAuthorizationResult
            {
                Error = EngineError.Create(EngineErrorKind.InvalidDriveDefinition, "A draft needs an id.") with { OptionKey = DriveOptionKeys.Id },
            };
        }

        DriveRuntime? runtime = Find(definition.Id);
        using var authorizeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bool activity = runtime?.TryBeginActivity(DriveActivity.Authorizing, authorizeCancellation) ?? false;
        if (runtime is not null && !activity)
        {
            return new DriveAuthorizationResult
            {
                Error = EngineError.Create(EngineErrorKind.DriveBusy, "Another operation on the drive is running.", definition.Id),
            };
        }
        try
        {
            var subject = new InteractionSubject(definition.Id, definition.Name, definition.StorageKey);
            var authorizer = new BrokerAuthorizer(_engine.Broker, subject, () => _engine.CurrentSettings, _logger, _engine.Texts.Find);
            DraftSecretAccessor secrets = GetDraftSecrets(definition, draft);
            await using IDriveTunnelLease? tunnel = await _engine.AcquireDriveTunnelAsync(
                definition, descriptor!, secrets, null, subject, interactive: true, authorizeCancellation.Token).ConfigureAwait(false);
            ProviderContext context = ProviderContexts.Create(_engine, definition, descriptor!, secrets, null, authorizer.Prompt, null,
                tunnel: tunnel);

            AuthorizationResult result = await factory!.AuthorizeAsync(context, authorizer, authorizeCancellation.Token).ConfigureAwait(false);
            authorizeCancellation.Token.ThrowIfCancellationRequested();

            _engine.Secrets.ApplyDrivePersistence(definition.Id, definition.Behavior.SignInOnEachConnection);
            IReadOnlyDictionary<string, string?> changes = secrets.GetChanges();
            if (changes.Count > 0)
            {
                _engine.Secrets.SetMany(SecretScope.ForDrive(definition.Id), changes);
            }

            if (runtime is null)
            {
                _drafts[definition.Id] = 0;
            }

            DriveDefinition updated = definition.WithSettings(result.Settings.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));
            if (result.Account is { } account && !string.IsNullOrWhiteSpace(account.DisplayName))
            {
                updated = updated with { AccountDisplay = account.Email ?? account.DisplayName };
            }

            AuthorizationState state = factory.GetAuthorizationState(
                ProviderContexts.Create(_engine, updated, descriptor!, _engine.Secrets.GetDriveSecrets(definition.Id),
                    null, null, null, metadataOnly: true));
            _logger.LogInformation("The sign-in for drive {DriveId} completed.", definition.Id);
            return new DriveAuthorizationResult
            {
                State = state,
                Account = result.Account,
                Definition = updated,
            };
        }
        catch (OperationCanceledException) when (runtime?.ActivityTimedOut == true)
        {
            return new DriveAuthorizationResult
            {
                Error = EngineError.Create(EngineErrorKind.Timeout, "The sign-in work did not finish within 60 seconds.", definition.Id),
                State = AuthorizationState.Required,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DriveAuthorizationResult
            {
                Error = EngineError.Create(EngineErrorKind.Cancelled, "The sign-in was cancelled.", definition.Id),
                State = AuthorizationState.Required,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EngineError error = FormError(exception, definition.Id);
            _logger.LogInformation("The sign-in for drive {DriveId} failed: {Kind} {StorageKind}.", definition.Id, error.Kind, error.StorageKind);
            return new DriveAuthorizationResult { Error = error, State = AuthorizationState.Required };
        }
        finally
        {
            if (activity)
            {
                runtime!.EndActivity();
            }
        }
    }

    public async ValueTask<DriveAuthorizationInfo> GetAuthorizationStateAsync(DriveDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);

        DriveDefinition definition = draft.Definition;
        ProviderDescriptor? descriptor = FindDescriptor(definition.StorageKey);
        IProviderFactory? factory = _engine.Providers.FindFactoryFor(definition.StorageKey);
        if (descriptor is null)
        {
            return new DriveAuthorizationInfo { State = AuthorizationState.NotRequired };
        }

        AppSettings settings = _engine.CurrentSettings;
        string? missingApplication = MissingApplication(descriptor, settings);

        AuthorizationState state = factory is null
            ? (descriptor.UsesBrowserSignIn ? AuthorizationState.Required : AuthorizationState.NotRequired)
            : factory.GetAuthorizationState(CreateDraftMetadataContext(definition, descriptor, draft));

        return new DriveAuthorizationInfo
        {
            State = state,
            UsesInteractiveSignIn = descriptor.UsesBrowserSignIn,
            MissingApplicationKey = missingApplication,
            AccountDisplay = definition.AccountDisplay ?? Find(definition.Id)?.Definition.AccountDisplay,
        };
    }

    /// <summary>
    /// The registration a storage kind still needs before anybody can sign in, or <see langword="null"/>: an
    /// optional registration (<see cref="ProviderApplicationDescriptor.IsOptional"/>) is never missing; a
    /// required one is missing until every required field of its form is entered (a browser sign-in needs at
    /// least the client id).
    /// </summary>
    internal string? MissingApplication(ProviderDescriptor descriptor, AppSettings settings)
    {
        if (descriptor.Application is not { } applicationKey)
        {
            return null;
        }

        ProviderApplicationDescriptor? registration = StorageCatalog.FindApplication(applicationKey);
        if (registration is { IsOptional: true })
        {
            return null;
        }

        ProviderApplicationSettings? application = DriveRuntimeMapper.ResolveApplication(descriptor, settings, _engine.Secrets);
        bool complete = application is not null
            && (!descriptor.UsesBrowserSignIn || application.ClientId is not null)
            && (registration?.Fields ?? []).Where(field => field.Required).All(field => !string.IsNullOrEmpty(application.Get(field.Key)));
        return complete ? null : applicationKey;
    }

    public async ValueTask<EngineResult> DiscardDraftAsync(Guid draftDriveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (draftDriveId == Guid.Empty || Find(draftDriveId) is not null)
        {
            return EngineResult.Success;
        }

        try
        {
            _engine.Secrets.DeleteScope(SecretScope.ForDrive(draftDriveId));
            _drafts.TryRemove(draftDriveId, out _);
            return EngineResult.Success;
        }
        catch (SecretStoreException exception)
        {
            _logger.LogWarning(exception, "The secrets of an abandoned draft could not be deleted.");
            return EngineResult.Failure(EngineErrorKind.SecretStoreFailed, exception.Message, draftDriveId);
        }
    }

    public ValueTask<EngineResult<RemoteChoiceList>> ListChoicesAsync(
        DriveDraft draft, string fieldKey, RemoteChoiceRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fieldKey);
        return RunFormRequestAsync(draft, cancellationToken, (factory, context) => factory.ListChoicesAsync(context, fieldKey, request, cancellationToken));
    }

    public ValueTask<EngineResult<RemoteFolderPage>> BrowseFoldersAsync(DriveDraft draft, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(request);
        return RunFormRequestAsync(draft, cancellationToken, (factory, context) => factory.BrowseAsync(context, request, cancellationToken));
    }

    public ValueTask<EngineResult<RemoteFolderLink>> ResolveFolderLinkAsync(DriveDraft draft, string fieldKey, string link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(fieldKey);
        ArgumentNullException.ThrowIfNull(link);
        return RunFormRequestAsync(draft, cancellationToken, (factory, context) => factory.ResolveFolderLinkAsync(context, fieldKey, link, cancellationToken));
    }

    public async ValueTask<IReadOnlyList<DriveLetterDescription>> GetDriveLettersAsync(Guid? forDriveId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DriveLetterInfo> letters = await _engine.Mounter.GetDriveLettersAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DriveRuntime> runtimes = GetOrderedRuntimes();

        var mounted = new Dictionary<char, DriveRuntime>();
        foreach (DriveRuntime runtime in runtimes)
        {
            if (runtime.Status.Mount?.Letter is { } letter)
            {
                mounted[char.ToUpperInvariant(letter)] = runtime;
            }
        }

        var reserved = new Dictionary<char, DriveRuntime>();
        foreach (DriveRuntime runtime in runtimes)
        {
            DriveDefinition definition = runtime.Definition;
            if (definition.Mount is { Target: MountTargetKind.DriveLetter, Letter: { } letter }
                && runtime.Id != forDriveId
                && !(runtime.Status.Mount?.Letter is { } current && char.ToUpperInvariant(current) == char.ToUpperInvariant(letter)))
            {
                reserved.TryAdd(char.ToUpperInvariant(letter), runtime);
            }
        }

        var result = new List<DriveLetterDescription>(26);
        for (char letter = 'A'; letter <= 'Z'; letter++)
        {
            DriveLetterInfo info = letters.FirstOrDefault(entry => char.ToUpperInvariant(entry.Letter) == letter)
                ?? new DriveLetterInfo(letter, DriveLetterUse.Free);
            DriveRuntime? mountedDrive = mounted.GetValueOrDefault(letter);
            Guid? mountedId = mountedDrive?.Id ?? (info.Use == DriveLetterUse.OwnMount ? info.DriveId : null);
            DriveRuntime? reservedBy = mountedId is null ? reserved.GetValueOrDefault(letter) : null;
            bool ownCurrent = forDriveId is not null && mountedId == forDriveId;
            bool takenByOther = reserved.ContainsKey(letter) || (mountedId is not null && mountedId != forDriveId);

            result.Add(new DriveLetterDescription
            {
                Letter = letter,
                Use = info.Use,
                IsOffered = letter >= DriveLimits.FirstOfferedLetter && letter <= DriveLimits.LastOfferedLetter,
                IsSelectable = (info.IsAvailable || ownCurrent) && !takenByOther,
                MountedDriveId = mountedId,
                ReservedByDriveId = reservedBy?.Id,
                DriveName = mountedDrive?.Definition.Name ?? (mountedId is { } id ? Find(id)?.Definition.Name : null) ?? reservedBy?.Definition.Name,
                VolumeLabel = info.VolumeLabel,
                RemotePath = info.Use == DriveLetterUse.NetworkDrive ? _engine.Environment.GetRemotePath(letter) : null,
            });
        }

        return result;
    }

    private async ValueTask<EngineResult<T>> RunFormRequestAsync<T>(
        DriveDraft draft, CancellationToken cancellationToken, Func<IProviderFactory, ProviderContext, Task<T>> request)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_engine.Lock.Check(FormOperation(draft), draft.Definition.Id) is { } refused)
        {
            return EngineResult<T>.Failure(refused);
        }

        await WaitLoadedAsync(cancellationToken).ConfigureAwait(false);
        DriveDefinition definition = DriveDefinitionNormalizer.Normalize(draft.Definition, machinePolicy: _engine.Facts.Policy);
        (ProviderDescriptor? descriptor, IProviderFactory? factory, EngineError? missing) = ResolveFactory(definition);
        if (missing is not null)
        {
            return EngineResult<T>.Failure(missing);
        }

        var subject = new InteractionSubject(definition.Id, definition.Name, definition.StorageKey);
        try
        {
            DraftSecretAccessor secrets = GetDraftSecrets(definition, draft);
            await using IDriveTunnelLease? tunnel = await _engine.AcquireDriveTunnelAsync(
                definition, descriptor!, secrets, null, subject, interactive: true, cancellationToken).ConfigureAwait(false);
            ProviderContext context = ProviderContexts.Create(_engine, definition, descriptor!, secrets, null,
                new BrokerUserPrompt(_engine.Broker, subject), null, ProviderTimeouts.Interactive, tunnel);
            return EngineResult<T>.Success(await request(factory!, context).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return EngineResult<T>.Failure(EngineError.Create(EngineErrorKind.Cancelled, "Cancelled.", definition.Id));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return EngineResult<T>.Failure(FormError(exception, definition.Id));
        }
    }

    private ProviderContext CreateDraftMetadataContext(DriveDefinition definition, ProviderDescriptor descriptor, DriveDraft draft) =>
        ProviderContexts.Create(_engine, definition, descriptor, GetDraftSecrets(definition, draft),
            null, null, null, ProviderTimeouts.Interactive, metadataOnly: true);

    private DraftSecretAccessor GetDraftSecrets(DriveDefinition definition, DriveDraft draft)
    {
        ISecretAccessor? stored = definition.Id == Guid.Empty ? null : _engine.Secrets.GetDriveSecrets(definition.Id);
        return new DraftSecretAccessor(draft.Secrets, stored);
    }

    private (ProviderDescriptor? Descriptor, IProviderFactory? Factory, EngineError? Error) ResolveFactory(DriveDefinition definition)
    {
        ProviderDescriptor? descriptor = FindDescriptor(definition.StorageKey);
        if (descriptor is null)
        {
            return (null, null, EngineError.Create(EngineErrorKind.UnknownStorage, "The storage kind is not in this build's catalogue.", definition.Id));
        }

        IProviderFactory? factory = _engine.Providers.FindFactoryFor(definition.StorageKey);
        return factory is null
            ? (descriptor, null, EngineError.Create(EngineErrorKind.StorageNotImplemented, "This build has no provider for the storage kind.", definition.Id))
            : (descriptor, factory, null);
    }

    private static GuardedOperation FormOperation(DriveDraft draft) => draft.IsNew ? GuardedOperation.AddDrive : GuardedOperation.EditDrive;

    private static EngineError FormError(Exception exception, Guid driveId) => exception switch
    {
        InteractionTimeoutException => EngineError.Create(EngineErrorKind.PromptTimeout, exception.Message, driveId),
        SecretStoreException secret => EngineError.Create(EngineErrorKind.SecretStoreFailed, secret.Message, driveId),
        StorageException storage => EngineError.FromStorage(storage.ToError(), driveId),
        _ => EngineError.FromException(exception, driveId),
    };
}
