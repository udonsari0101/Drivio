using System.IO;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Dialogs;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Engine.Platform;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>The commands of the drive form: connect, OK, apply, the connection toggle, sign-in, remote lists, the folder picker.</summary>
internal sealed partial class DriveFormViewModel
{
    /// <summary>The longest a browser sign-in waits before the user is asked again: the engine's own limit can be extended by this much.</summary>
    public static readonly TimeSpan SignInExtension = TimeSpan.FromMinutes(5);

    private const int MaxChoicePages = 100;

    // ------------------------------------------------------------------ add: Connect

    private bool CanConnect() => IsNew && IsValid && !IsBusy && _services.Session.Engine is not null;

    /// <summary>
    /// The add form's primary button (DRV-002): signs in with the browser when the kind needs it, stores the drive
    /// and connects it. A definition the engine refuses keeps the form open with the findings; a drive that was
    /// stored but did not connect closes the form and shows the connection-error dialog.
    /// </summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        using CancellationTokenSource operation = BeginOperation();
        CancellationToken token = operation.Token;
        try
        {
            if (!await EnsureSignedInAsync(token).ConfigureAwait(true))
            {
                return;
            }

            (DriveSecrets stored, DriveSecrets session) = await CollectSecretsAsync(token).ConfigureAwait(true);
            DriveDefinition definition = BuildDefinition();
            DriveOperationResult result = await engine.Drives.AddAsync(
                definition,
                stored,
                new DriveAddOptions
                {
                    ConnectAfterAdd = true,
                    Connect = DriveConnectOptions.Default with { SessionSecrets = session.IsEmpty ? null : session },
                },
                token).ConfigureAwait(true);

            _added |= result.Drive is not null;
            if (result.Succeeded)
            {
                await CloseAfterSaveAsync().ConfigureAwait(true);
                return;
            }

            EngineError error = result.Error!;
            if (!_added)
            {
                ShowFailure(error, result.Validation);
                return;
            }

            // The drive is stored; only its first connection failed (it may be retried on its own).
            await CloseAfterSaveAsync().ConfigureAwait(true);
            if (result.Drive?.Status.State is not DriveState.Reconnecting)
            {
                await _runner.ReportConnectFailureAsync(DriveId, definition.Name, error).ConfigureAwait(true);
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // The user cancelled the sign-in or closed the form.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetKeyFileError(exception);
        }
        finally
        {
            EndOperation(operation);
        }
    }

    // ------------------------------------------------------------------ edit: OK, Apply, toggle

    private bool CanOk() => IsEdit && !IsBusy && (!IsDirty || (IsValid && !IsLocked));

    /// <summary>The edit form's primary button: stores the changes (when there are any) and closes.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOk))]
    private async Task OkAsync()
    {
        if (!IsDirty)
        {
            await CloseAfterSaveAsync().ConfigureAwait(true);
            return;
        }

        if (await SaveAsync().ConfigureAwait(true))
        {
            await CloseAfterSaveAsync().ConfigureAwait(true);
        }
    }

    private bool CanApply() => IsEdit && IsDirty && IsValid && !IsLocked && !IsBusy && _services.Session.Engine is not null;

    /// <summary>Stores the changes and keeps the form open (enabled only for a changed and valid form).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanApply))]
    private Task ApplyAsync() => SaveAsync();

    private bool CanToggleConnection()
    {
        if (!IsEdit || IsBusy || Drive is not { } drive || _services.Session.Engine is null)
        {
            return false;
        }

        DriveCommands allowed = drive.Status.AllowedCommands;
        return drive.Status.State is DriveState.Connected or DriveState.Reconnecting
            ? allowed.HasFlag(DriveCommands.Disconnect)
            : allowed.HasFlag(DriveCommands.Cancel) || (allowed.HasFlag(DriveCommands.Connect) && (!IsDirty || IsValid));
    }

    /// <summary>The edit form's connect / disconnect toggle: unsaved changes are stored before the drive connects.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanToggleConnection))]
    private async Task ToggleConnectionAsync()
    {
        if (Drive is not { } drive)
        {
            return;
        }

        DriveCommands allowed = drive.Status.AllowedCommands;
        if (drive.Status.State is DriveState.Connected or DriveState.Reconnecting)
        {
            IsBusy = true;
            try
            {
                await _runner.DisconnectAsync(DriveId).ConfigureAwait(true);
            }
            finally
            {
                IsBusy = false;
            }

            return;
        }

        if (allowed.HasFlag(DriveCommands.Cancel))
        {
            await _runner.CancelAsync(DriveId).ConfigureAwait(true);
            return;
        }

        if (IsDirty && !await SaveAsync().ConfigureAwait(true))
        {
            return;
        }

        using CancellationTokenSource operation = BeginOperation();
        try
        {
            DriveSecrets session = SignInEachTime ? (await CollectSecretsAsync(operation.Token).ConfigureAwait(true)).Session : DriveSecrets.None;
            if (_services.Session.Engine is not { } engine)
            {
                return;
            }

            DriveOperationResult result = await engine.Drives.ConnectAsync(
                DriveId,
                DriveConnectOptions.Default with { SessionSecrets = session.IsEmpty ? null : session },
                operation.Token).ConfigureAwait(true);
            if (!result.Succeeded && result.Error is { IsSilent: false } error && result.Drive?.Status.State is not DriveState.Reconnecting)
            {
                ErrorText = _runner.Describe(error);
                EndOperation(operation);
                ConnectionErrorChoice choice = await _runner.AskConnectionErrorAsync(Name, error).ConfigureAwait(true);
                if (choice == ConnectionErrorChoice.Retry)
                {
                    await _runner.ConnectAsync(DriveId).ConfigureAwait(true);
                }
                else if (choice == ConnectionErrorChoice.SignIn)
                {
                    await _runner.SignInAsync(DriveId).ConfigureAwait(true);
                }
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // The form closed.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetKeyFileError(exception);
        }
        finally
        {
            EndOperation(operation);
        }
    }

    /// <summary>Stores the edited definition and its secrets.</summary>
    /// <returns><see langword="true"/> when the drive was updated.</returns>
    private async Task<bool> SaveAsync()
    {
        if (_services.Session.Engine is not { } engine || !IsValid)
        {
            return false;
        }

        using CancellationTokenSource operation = BeginOperation();
        try
        {
            (DriveSecrets stored, _) = await CollectSecretsAsync(operation.Token).ConfigureAwait(true);
            DriveDefinition definition = BuildDefinition() with { ModifiedUtc = _services.Time.GetUtcNow() };
            DriveOperationResult result = await engine.Drives.UpdateAsync(definition, stored, null, operation.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                ShowFailure(result.Error!, result.Validation);
                return false;
            }

            if (result.Drive is { } updated)
            {
                Rebase(updated);
            }

            return true;
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetKeyFileError(exception);
            return false;
        }
        finally
        {
            EndOperation(operation);
        }
    }

    /// <summary>Makes a stored drive the new starting point of the form: the typed secrets are stored now, nothing is unsaved.</summary>
    private void Rebase(DriveSnapshot updated)
    {
        _base = updated.Definition;
        Drive = updated;
        RebaseVpnGatewaySecret();
        foreach (SecretFieldViewModel secret in _fields.OfType<SecretFieldViewModel>())
        {
            if (secret.Value.Length > 0)
            {
                _storedSecretKeys.Add(secret.Key);
                secret.HasStoredValue = true;
                secret.Load(string.Empty, edited: false);
            }
        }

        _userChanged = false;
        UpdateDriveState();
        Recompute();
    }

    // ------------------------------------------------------------------ cancel, sign-in

    private bool CanCancel() => true;

    /// <summary>The Cancel button: closes the form (asking first when there are unsaved changes); a running operation is cancelled.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private async Task CancelAsync()
    {
        if (IsSigningIn)
        {
            await CancelSignInAsync().ConfigureAwait(true);
            return;
        }

        await _services.Navigation.CloseAsync().ConfigureAwait(true);
    }

    /// <summary>Cancels a browser sign-in that waits for the user (UIS-034).</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task CancelSignInAsync()
    {
        _operation?.Cancel();
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            if (_signInInteraction is { } interaction)
            {
                await engine.Interactions.CancelAsync(interaction, CancellationToken.None).ConfigureAwait(true);
            }

            if (IsEdit)
            {
                await engine.Drives.CancelAsync(DriveId, CancellationToken.None).ConfigureAwait(true);
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
    }

    private bool CanExtendSignIn() => _signInInteraction is not null;

    private bool CanReopenSignInPage() => _signInInteraction is not null && _browserSignInRequest is not null && IsSigningIn;

    /// <summary>Opens the still-active browser sign-in page again without starting another authorization.</summary>
    [RelayCommand(CanExecute = nameof(CanReopenSignInPage))]
    private async Task ReopenSignInPageAsync()
    {
        if (_browserSignInRequest is not { } request || _services.Session.Engine is not { } engine)
            return;

        InstalledBrowser? browser = null;
        bool systemDefault = string.Equals(request.BrowserId, BrowserSettings.DefaultBrowserId, StringComparison.OrdinalIgnoreCase);
        if (!systemDefault || request.UsePrivateWindow)
        {
            try
            {
                IReadOnlyList<InstalledBrowser> browsers = await engine.Settings.GetInstalledBrowsersAsync(_lifetime.Token).ConfigureAwait(true);
                browser = BrowserSignInLaunch.Select(request.BrowserId, request.UsePrivateWindow, browsers);
            }
            catch (EngineException exception)
            {
                _services.Session.ReportUnreachable(exception);
            }
        }

        if (request.UsePrivateWindow && !BrowserSignInLaunch.CanOpenPrivateWindow(browser))
        {
            ErrorText = Localizer[EngineStringKeys.Interactions.PrivateBrowserUnavailable];
            return;
        }

        if (!systemDefault && browser is null)
        {
            ErrorText = Localizer[EngineStringKeys.Interactions.BrowserNotStarted];
            return;
        }

        if (!_services.Shell.OpenSignInPage(request, browser))
            ErrorText = Localizer[EngineStringKeys.Interactions.BrowserNotStarted];
    }

    /// <summary>Gives the browser sign-in more time.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanExtendSignIn))]
    private async Task ExtendSignInAsync()
    {
        if (_signInInteraction is not { } interaction || _services.Session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            EngineResult<InteractionStatus> result = await engine.Interactions.ExtendAsync(interaction, SignInExtension, CancellationToken.None).ConfigureAwait(true);
            if (result.Succeeded && result.Value is { } status)
            {
                UpdateSignInWait(status);
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
    }

    private bool CanSignIn() => UsesBrowserSignIn && !IsBusy && !IsLocked && _services.Session.Engine is not null;

    /// <summary>Signs in with the browser now: before the first connect of a new drive, or with another account for a stored one.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        using CancellationTokenSource operation = BeginOperation();
        try
        {
            if (await AuthorizeAsync(operation.Token).ConfigureAwait(true))
            {
                MarkChanged();
                Recompute();
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user.
        }
        finally
        {
            EndOperation(operation);
        }
    }

    /// <summary>Makes sure a kind with browser sign-in has its tokens before something needs them.</summary>
    private async Task<bool> EnsureSignedInAsync(CancellationToken cancellationToken)
    {
        if (!UsesBrowserSignIn || _services.Session.Engine is not { } engine)
        {
            return true;
        }

        DriveAuthorizationInfo info = await engine.Drives.GetAuthorizationStateAsync(CreateDraft(), cancellationToken).ConfigureAwait(true);
        IsApplicationMissing = info.MissingApplicationKey is not null;
        if (IsApplicationMissing)
        {
            ErrorText = Localizer[ProviderStringKeys.Notes.ApplicationRequired];
            return false;
        }

        if (info.State != AuthorizationState.Required)
        {
            SignedInAccount ??= info.AccountDisplay;
            return true;
        }

        return await AuthorizeAsync(cancellationToken).ConfigureAwait(true);
    }

    private async Task<bool> AuthorizeAsync(CancellationToken cancellationToken)
    {
        if (_services.Session.Engine is not { } engine || Descriptor is not { } descriptor)
        {
            return false;
        }

        IsSigningIn = true;
        SignInText = Localizer.Format(EngineStringKeys.Interactions.WaitingForBrowser, descriptor.DisplayName);
        DriveAuthorizationResult result;
        try
        {
            result = await engine.Drives.AuthorizeAsync(CreateDraft(), cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            IsSigningIn = false;
            ClearSignInWait();
        }

        if (result.Succeeded)
        {
            if (result.Definition is { } signedIn)
            {
                // What the sign-in learned (the account's display text, a regional address) is kept with the drive.
                foreach (KeyValuePair<string, string> setting in signedIn.Settings)
                {
                    if (Descriptor.GetField(setting.Key) is null)
                    {
                        _extraSettings[setting.Key] = setting.Value;
                    }
                }

                _base = _base with { AccountDisplay = signedIn.AccountDisplay ?? _base.AccountDisplay };
            }

            SignedInAccount = result.Account?.Email ?? result.Account?.DisplayName ?? result.Definition?.AccountDisplay ?? SignedInAccount;
            return true;
        }

        if (result.Error is { Storage.ProviderCode: "access_denied" } && descriptor.Application == ApplicationKeys.Google)
        {
            ErrorText = Localizer[UiStringKeys.SignIn.GoogleAccessDenied];
        }
        else if (result.Error is { IsSilent: false } error)
        {
            ErrorText = _runner.Describe(error);
            IsApplicationMissing |= RequiresRegistration(error, descriptor);
        }

        return false;
    }

    private async Task RefreshAuthorizationAsync()
    {
        if (!UsesBrowserSignIn || _services.Session.Engine is not { } engine)
        {
            IsApplicationMissing = false;
            return;
        }

        try
        {
            DriveAuthorizationInfo info = await engine.Drives.GetAuthorizationStateAsync(CreateDraft(), _lifetime.Token).ConfigureAwait(true);
            IsApplicationMissing = info.MissingApplicationKey is not null;
            if (info.State == AuthorizationState.Authorized)
            {
                SignedInAccount ??= info.AccountDisplay;
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // The form closed.
        }
    }

    // ------------------------------------------------------------------ remote lists and folders

    /// <inheritdoc />
    async Task IFormFieldHost.LoadChoicesAsync(RemoteChoiceFieldViewModel field)
    {
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            if (field.Field.RequiresSignIn && !await EnsureSignedInAsync(load.Token).ConfigureAwait(true))
            {
                field.FailLoad(ErrorText ?? Localizer[UiStringKeys.DriveForm.RemoteNeedsCredentials]);
                return;
            }

            field.BeginLoad(Localizer[UiStringKeys.DriveForm.RemoteLoading]);
            DriveDraft draft = CreateDraft();
            var entries = new List<RemoteChoice>();
            string? continuation = null;
            for (int page = 0; page < MaxChoicePages; page++)
            {
                EngineResult<RemoteChoiceList> result = await engine.Drives.ListChoicesAsync(
                    draft,
                    field.Key,
                    new RemoteChoiceRequest { ContinuationToken = continuation },
                    load.Token).ConfigureAwait(true);
                if (!result.Succeeded)
                {
                    field.FailLoad(Localizer.Format(UiStringKeys.DriveForm.RemoteFailed, _runner.Describe(result.Error!)));
                    return;
                }

                entries.AddRange(result.Value!.Items);
                continuation = result.Value.ContinuationToken;
                if (continuation is null)
                {
                    break;
                }
            }

            field.CompleteLoad(entries, Localizer[UiStringKeys.DriveForm.RemoteEmpty]);
            UpdateRemoteChoiceSettings(field);
            Recompute();
        }
        catch (EngineException exception)
        {
            field.CancelLoad();
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            field.CancelLoad();
        }
    }

    /// <inheritdoc />
    async Task IFormFieldHost.ChooseFolderAsync(RemoteFolderFieldViewModel field)
    {
        try
        {
            if (field.Field.RequiresSignIn && !await EnsureSignedInAsync(_lifetime.Token).ConfigureAwait(true))
            {
                return;
            }

            var request = new FolderPickerRequest
            {
                Draft = CreateDraft(),
                FieldKey = field.Key,
                Sources = field.Field.FolderSources,
                Current = field.Link,
            };
            RemoteFolderLink? chosen = await _services.Navigation.OpenFolderPickerAsync(request, _lifetime.Token).ConfigureAwait(true);
            if (chosen is not null)
            {
                field.Link = chosen;
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
        catch (OperationCanceledException)
        {
            // The form closed.
        }
    }

    /// <inheritdoc />
    string? IFormFieldHost.BrowsePath(PathFieldViewModel field)
    {
        if (field.IsFolder)
        {
            return _services.Dialogs.PickFolder(new FileDialogRequest { Title = Localizer[field.LabelKey], InitialDirectory = ExistingDirectory(field.Text) });
        }

        IReadOnlyList<FileFilter> filters = field.Field.FileExtensions.Count == 0
            ? []
            :
            [
                new FileFilter(
                    field.IsKeyFile ? Localizer[UiStringKeys.DriveForm.KeyfileFilter] : Localizer[field.LabelKey],
                    [.. field.Field.FileExtensions.Select(extension => "*" + extension)]),
                new FileFilter(Localizer[UiStringKeys.Common.FilterAllFiles], ["*.*"]),
            ];
        return _services.Dialogs.PickOpenFile(new FileDialogRequest
        {
            Title = field.IsKeyFile ? Localizer[UiStringKeys.DriveForm.KeyfileDialogTitle] : Localizer[field.LabelKey],
            InitialDirectory = ExistingDirectory(Path.GetDirectoryName(field.Text)),
            Filters = filters,
        });
    }

    private static string? ExistingDirectory(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ the "Drive" block

    private bool CanChooseMountFolder() => CanEditInputs && !UseLetter;

    /// <summary>Lets the user pick the empty folder to mount into (DRV-005).</summary>
    [RelayCommand(CanExecute = nameof(CanChooseMountFolder))]
    private void ChooseMountFolder()
    {
        string? folder = _services.Dialogs.PickFolder(new FileDialogRequest
        {
            Title = Localizer[UiStringKeys.DriveForm.MountFolderDialogTitle],
            InitialDirectory = ExistingDirectory(FolderPath),
        });
        if (!string.IsNullOrEmpty(folder))
        {
            FolderPath = folder;
        }
    }

    private bool CanOpenProxySettings() => UseProxy;

    /// <summary>Opens the proxy section of the settings (the small button next to "use proxy").</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanOpenProxySettings))]
    private Task OpenProxySettingsAsync() => _services.Navigation.OpenSettingsAsync(SettingsSections.Proxy);

    /// <summary>
    /// True when a failure of a sign-in or a test means that the storage needs an application registration the
    /// user has not entered: the storage said so (<see cref="StorageError.IsRegistrationRequired"/>), or - for a
    /// provider that only reports an invalid configuration - the kind names a registration that is not optional.
    /// An optional registration (<see cref="ProviderApplicationDescriptor.IsOptional"/>) is never reported missing.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <param name="descriptor">The storage kind.</param>
    /// <returns><see langword="true"/> when the form should point to the application registrations.</returns>
    internal static bool RequiresRegistration(EngineError error, ProviderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Application is not { } applicationKey || StorageCatalog.FindApplication(applicationKey) is { IsOptional: true })
        {
            return false;
        }

        return DriveCommandRunner.IsRegistrationRequired(error)
            || (error.StorageKind == StorageErrorKind.InvalidConfiguration && error.Storage?.DetailKey is null && error.Storage?.SettingKey is null);
    }

    /// <summary>Edits this storage's application registration over the form, then resumes browser sign-in.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task OpenApplicationSettingsAsync()
    {
        if (Descriptor?.Application is not { } key || _services.ApplicationRegistration is not { } registration)
            return;

        bool saved = await registration.OpenAsync(key).ConfigureAwait(true);
        if (!saved || !IsOpen)
            return;

        await RefreshAuthorizationAsync().ConfigureAwait(true);
        if (!IsApplicationMissing && IsOpen)
            await SignInAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Opens the Options step (the place of the former advanced block), or goes back to the Mount step from it.
    /// Opening Options sets <see cref="IsAdvancedExpanded"/>, which stays set.
    /// </summary>
    [RelayCommand]
    private void ToggleAdvanced() => ShowStep(Step == DriveFormStep.Options ? DriveFormStep.Mount : DriveFormStep.Options, moveFocus: true);

    private bool CanOpenAddress() => AddressUri is not null && !UseWireGuard;

    /// <summary>Opens the address preview in the browser.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenAddress))]
    private void OpenAddress()
    {
        if (AddressUri is { } uri && !_services.Shell.OpenAddress(uri))
        {
            _logger.LogInformation("The browser could not be started for the address preview.");
        }
    }

    private bool CanShowProperties() => IsMounted;

    /// <summary>Opens the Windows properties of the mounted drive (DRV-033).</summary>
    [RelayCommand(CanExecute = nameof(CanShowProperties))]
    private void Properties()
    {
        if (Drive?.Status.Mount?.RootPath is { Length: > 0 } root && !_services.Shell.ShowProperties(root))
        {
            _logger.LogInformation("The properties of the drive could not be shown.");
        }
    }

    // ------------------------------------------------------------------ letters

    private async Task RefreshLettersAsync()
    {
        IReadOnlyList<DriveLetterOption> letters;
        if (_services.Session.Engine is { } engine)
        {
            try
            {
                // The add form already has its final id. Its own reservation can appear before the first connection returns.
                IReadOnlyList<DriveLetterDescription> described = await engine.Drives.GetDriveLettersAsync(DriveId, _lifetime.Token).ConfigureAwait(true);
                letters = DriveLetterOption.FromEngine(described, Localizer);
            }
            catch (EngineException exception)
            {
                _services.Session.ReportUnreachable(exception);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        else
        {
            letters = DriveLetterOption.FromDefinitions(OtherDefinitions(), IsNew ? null : DriveId, Localizer);
        }

        char? current = SelectedLetter?.Letter;
        bool wasDefault = IsNew && !_userChanged;
        _loading = true;
        try
        {
            Letters = letters;
            if (wasDefault)
            {
                SelectDefaultLetter();
            }
            else
            {
                SelectLetter(current);
            }
        }
        finally
        {
            _loading = false;
        }

        Recompute();
    }

    /// <summary>Chooses the highest letter that is free (DRV-004).</summary>
    private void SelectDefaultLetter() =>
        SelectedLetter = Letters.FirstOrDefault(option => option.Letter is not null && option.IsSelectable)
            ?? Letters.FirstOrDefault(option => option.Letter is null);

    private void SelectLetter(char? letter)
    {
        DriveLetterOption? option = Letters.FirstOrDefault(candidate => candidate.Letter == letter);
        if (option is null && letter is { } missing)
        {
            // A stored letter outside the offered range stays visible and selected.
            option = new DriveLetterOption(missing, missing + ":", true);
            Letters = [.. Letters, option];
        }

        SelectedLetter = option ?? Letters.FirstOrDefault();
    }

    // ------------------------------------------------------------------ engine events

    private void OnDriveChanged(object? sender, DriveChange change)
    {
        if (!IsEdit || (change.DriveId != DriveId && change.Kind is not (DriveChangeKind.Reset or DriveChangeKind.Reordered)))
        {
            return;
        }

        DriveSnapshot? current = _services.Session.Drives.FirstOrDefault(drive => drive.Definition.Id == DriveId);
        if (current is null)
        {
            // The drive was removed elsewhere: there is nothing left to edit.
            _closeWithoutAsking = true;
            _ = _services.Navigation.CloseAsync();
            return;
        }

        Drive = current;
        UpdateDriveState();
    }

    private void OnStatusChanged(object? sender, EngineStatus status)
    {
        _profile = new CapabilityProfile(status.Facts);
        ApplyCapabilities();
        Recompute();
    }

    private void OnInteractionChanged(object? sender, InteractionStatus status)
    {
        if (status?.Request is not { Kind: InteractionKind.BrowserSignIn } request || request.DriveId != DriveId)
        {
            return;
        }

        if (status.IsFinished)
        {
            if (_signInInteraction == request.Id)
            {
                ClearSignInWait();
            }

            return;
        }

        _signInInteraction = request.Id;
        _browserSignInRequest = request.BrowserSignIn;
        UpdateSignInWait(status);

        ExtendSignInCommand.NotifyCanExecuteChanged();
        ReopenSignInPageCommand.NotifyCanExecuteChanged();
    }

    private void UpdateSignInWait(InteractionStatus status)
    {
        if (status.Request.Id != _signInInteraction || status.IsFinished)
        {
            return;
        }

        if (status.Request.ExpiresUtc is null)
        {
            _signInExpiresUtc = null;
            _signInTimer?.Dispose();
            _signInTimer = null;
            SignInTimeLeft = null;
            SignInTimeLeftFraction = 0;
            return;
        }

        _signInStartedUtc ??= _services.Time.GetUtcNow();
        _signInExpiresUtc = status.Request.ExpiresUtc;
        TickSignInWait();
        if (_signInExpiresUtc > _services.Time.GetUtcNow())
        {
            TimeSpan interval = TimeSpan.FromSeconds(1);
            _signInTimer ??= _services.Time.CreateTimer(_ => Post(TickSignInWait), null, interval, interval);
        }
    }

    private void TickSignInWait()
    {
        if (_signInExpiresUtc is not { } expires || _signInStartedUtc is not { } started)
        {
            return;
        }

        TimeSpan remaining = expires - _services.Time.GetUtcNow();
        TimeSpan shown = TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling(remaining.TotalSeconds)));
        SignInTimeLeft = Localizer.Format(EngineStringKeys.Interactions.TimeRemaining, Localizer.FormatDuration(shown));
        SignInTimeLeftFraction = Math.Clamp(remaining.TotalSeconds / Math.Max(1, (expires - started).TotalSeconds), 0, 1);
        if (remaining <= TimeSpan.Zero)
        {
            _signInTimer?.Dispose();
            _signInTimer = null;
        }
    }

    private void ClearSignInWait()
    {
        _signInStartedUtc = null;
        _signInExpiresUtc = null;
        _signInTimer?.Dispose();
        _signInTimer = null;
        _signInInteraction = null;
        _browserSignInRequest = null;
        SignInTimeLeft = null;
        SignInTimeLeftFraction = 0;
        ExtendSignInCommand.NotifyCanExecuteChanged();
        ReopenSignInPageCommand.NotifyCanExecuteChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Letters = _services.Session.Engine is null
            ? DriveLetterOption.FromDefinitions(OtherDefinitions(), IsNew ? null : DriveId, Localizer)
            : Letters;
        UpdateDriveState();
        ApplyCapabilities();
        Recompute();
        OnPropertyChanged(nameof(HeaderHint));
        OnPropertyChanged(nameof(StepCounterText));
        _ = RefreshLettersAsync();
    }

    /// <summary>Follows the stored drive's live state: inputs are locked while it is connected or busy; the toggle shows connect or disconnect.</summary>
    private void UpdateDriveState()
    {
        if (Drive is not { } drive)
        {
            IsLocked = false;
            IsMounted = false;
            return;
        }

        DriveStatus status = drive.Status;
        IsLocked = !status.AllowedCommands.HasFlag(DriveCommands.Edit);
        IsMounted = status.IsMounted;
        ToggleConnectionText = status.State is DriveState.Connected or DriveState.Reconnecting
            ? Localizer[DriveStringKeys.Commands.Disconnect]
            : status.AllowedCommands.HasFlag(DriveCommands.Cancel)
                ? Localizer[DriveStringKeys.Commands.Cancel]
                : Localizer[DriveStringKeys.Commands.Connect];
        ToggleConnectionCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------------------ helpers

    private CancellationTokenSource BeginOperation()
    {
        _operation?.Cancel();
        var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = operation;
        IsBusy = true;
        ErrorText = null;
        return operation;
    }

    private void EndOperation(CancellationTokenSource operation)
    {
        if (ReferenceEquals(_operation, operation))
        {
            _operation = null;
            IsBusy = false;
        }
    }

    private async Task CloseAfterSaveAsync()
    {
        _closeWithoutAsking = true;
        await _services.Navigation.CloseAsync().ConfigureAwait(true);
    }

    private void ShowFailure(EngineError error, DriveValidationResult? validation)
    {
        if (error.IsSilent)
        {
            return;
        }

        ErrorText = _runner.Describe(error);
        if (validation is null)
        {
            return;
        }

        // The engine's findings point at options or at fields of the connection form.
        foreach (DriveValidationError issue in validation.Errors)
        {
            string message = Localizer.Format(issue.MessageKey, issue.Arguments);
            if (issue.Key.StartsWith(DriveOptionKeys.SettingPrefix, StringComparison.Ordinal)
                && _fields.FirstOrDefault(field => field.Key == issue.Key[DriveOptionKeys.SettingPrefix.Length..]) is { } field)
            {
                field.SetError(message);
            }
            else if (issue.Key == DriveOptionKeys.Name)
            {
                NameError = message;
            }
            else if (issue.Key == DriveOptionKeys.MountFolder)
            {
                FolderError = message;
            }
            else if (issue.Key is DriveOptionKeys.MountLetter or DriveOptionKeys.MountUseLetter)
            {
                LetterError = message;
            }
        }

        UpdateSteps();
    }

    private void SetKeyFileError(Exception exception)
    {
        _logger.LogInformation("The private key file could not be read: {Error}", exception.GetType().Name);
        if (_fields.OfType<PathFieldViewModel>().FirstOrDefault(field => field.IsKeyFile) is { } keyFile)
        {
            _unreadableKeyFile = keyFile.Text.Trim();
            keyFile.SetError(Localizer[DriveStringKeys.Validation.InvalidValue]);
        }

        ErrorText = Localizer[UiStringKeys.DriveForm.ValidationSummary];
    }

    private void Post(Action action)
    {
        if (_ui is { } context)
        {
            context.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    private async Task DiscardDraftAsync(IDrivioEngine engine)
    {
        try
        {
            EngineResult result = await engine.Drives.DiscardDraftAsync(DriveId, CancellationToken.None).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _logger.LogInformation("What the cancelled add form stored could not be removed: {Kind}.", result.Error!.Kind);
            }
        }
        catch (EngineException exception)
        {
            _logger.LogInformation(exception, "What the cancelled add form stored is removed at the engine's next start.");
        }
    }
}
