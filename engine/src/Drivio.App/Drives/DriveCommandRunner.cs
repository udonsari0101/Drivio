using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>What the user chose in the connection-error dialog (DRV-029).</summary>
internal enum ConnectionErrorChoice
{
    /// <summary>Close the dialog.</summary>
    Close = 0,

    /// <summary>Try the connection again.</summary>
    Retry = 1,

    /// <summary>Sign in to the storage again.</summary>
    SignIn = 2,

    /// <summary>Open the drive's properties.</summary>
    Edit = 3,

    /// <summary>Open the application registrations of the settings: the storage needs a registration the user has not entered.</summary>
    OpenApplications = 4,
}

/// <summary>
/// The drive commands of the row, of the edit form and of the error dialog, with the questions they ask:
/// connect (and the connection-error dialog with retry, sign in, edit), disconnect (with the "files in use"
/// confirmation), cancel, remove (with the confirmation that names the drive), open in the file manager.
/// Members run on the user-interface thread.
/// </summary>
internal sealed class DriveCommandRunner
{
    private readonly DriveScreenServices _services;
    private readonly ILogger _logger;

    /// <summary>Creates the runner.</summary>
    /// <param name="services">The drive screens' services.</param>
    public DriveCommandRunner(DriveScreenServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _logger = services.LoggerFactory.CreateLogger<DriveCommandRunner>();
    }

    private ILocalizer Text => _services.Localizer;

    private IDialogService Dialogs => _services.Dialogs;

    /// <summary>Connects a drive and, when that fails for a reason that needs the user, shows the connection-error dialog.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="cancellationToken">Cancels the attempt (the engine returns the drive to "not connected").</param>
    /// <param name="openFileManager">Whether to open the connected mount. Null follows the general setting.</param>
    /// <returns>The outcome; <see langword="null"/> when there is no engine or it could not be reached.</returns>
    public async Task<DriveOperationResult?> ConnectAsync(Guid driveId, CancellationToken cancellationToken = default, bool? openFileManager = null)
    {
        DriveOperationResult? result = await CallAsync(engine => engine.Drives.ConnectAsync(driveId,
            DriveConnectOptions.Default with { OpenFileManager = openFileManager }, cancellationToken)).ConfigureAwait(true);
        if (result is { Succeeded: false, Error: { } error } && ShouldReport(result))
        {
            await ReportConnectFailureAsync(driveId, NameOf(result.Drive, driveId), error).ConfigureAwait(true);
        }

        return result;
    }

    /// <summary>Signs in to a drive's storage again and connects it.</summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="openFileManager">Whether to open the connected mount. Null follows the general setting.</param>
    /// <returns>The outcome; <see langword="null"/> when there is no engine.</returns>
    public async Task<DriveOperationResult?> SignInAsync(Guid driveId, bool? openFileManager = null)
    {
        DriveOperationResult? result = await CallAsync(engine => engine.Drives.SignInAsync(driveId,
            DriveConnectOptions.Default with { OpenFileManager = openFileManager }, CancellationToken.None)).ConfigureAwait(true);
        if (result is { Succeeded: false, Error: { } error } && ShouldReport(result))
        {
            await ReportConnectFailureAsync(driveId, NameOf(result.Drive, driveId), error).ConfigureAwait(true);
        }

        return result;
    }

    /// <summary>
    /// Disconnects a drive. When programs have files open on it the user is shown which and asked whether to
    /// disconnect anyway (DRV-011); pending uploads are saved first by the engine.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <returns><see langword="true"/> when the drive was disconnected (or its error state cleared).</returns>
    public async Task<bool> DisconnectAsync(Guid driveId)
    {
        if (_services.Session.Engine is not { } engine)
        {
            return false;
        }

        bool force = false;
        try
        {
            DisconnectCheck check = await engine.Drives.CanDisconnectAsync([driveId], CancellationToken.None).ConfigureAwait(true);
            if (check.Drives.FirstOrDefault(drive => drive.DriveId == driveId) is { HasNoOpenFiles: false } busy)
            {
                if (!await ConfirmForcedDisconnectAsync(busy).ConfigureAwait(true))
                {
                    return false;
                }

                force = true;
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
            return false;
        }

        DriveOperationResult? result = await CallAsync(e => e.Drives.DisconnectAsync(driveId, new DriveDisconnectOptions { Force = force }, CancellationToken.None)).ConfigureAwait(true);
        if (result is { Error.Kind: EngineErrorKind.DriveInUse, InUse: { } inUse } && !force)
        {
            // Files were opened between the check and the request.
            if (!await ConfirmForcedDisconnectAsync(inUse).ConfigureAwait(true))
            {
                return false;
            }

            result = await CallAsync(e => e.Drives.DisconnectAsync(driveId, new DriveDisconnectOptions { Force = true }, CancellationToken.None)).ConfigureAwait(true);
        }

        if (result is { Succeeded: false, Error: { IsSilent: false } error })
        {
            await ShowErrorAsync(NameOf(result.Drive, driveId), error).ConfigureAwait(true);
        }

        return result?.Succeeded == true;
    }

    /// <summary>Cancels what runs on a drive: a connect, a sign-in, a wait for pending uploads.</summary>
    /// <param name="driveId">The drive.</param>
    /// <returns>A task.</returns>
    public async Task CancelAsync(Guid driveId)
    {
        if (_services.Session.Engine is not { } engine)
        {
            return;
        }

        try
        {
            EngineResult result = await engine.Drives.CancelAsync(driveId, CancellationToken.None).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.LogInformation("Cancelling the drive's operation failed: {Kind}.", result.Error!.Kind);
            }
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
        }
    }

    /// <summary>
    /// Removes a drive after a confirmation that names it (DRV-013, UIS-062). Changes that were never uploaded
    /// are named in the question and discarded only when the user confirms.
    /// </summary>
    /// <param name="drive">The drive as the list shows it.</param>
    /// <returns><see langword="true"/> when the drive was removed.</returns>
    public async Task<bool> RemoveAsync(DriveSnapshot drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        if (_services.Session.Engine is null)
        {
            return false;
        }

        Guid id = drive.Definition.Id;
        string name = drive.Definition.DisplayLabel;
        int pending = drive.Status.Transfers.PendingUploads;
        string message = Text.Format(UiStringKeys.Drives.RemoveConfirmText, name);
        if (pending > 0)
        {
            message += Environment.NewLine + Environment.NewLine + Text.Format(UiStringKeys.Drives.RemoveConfirmPending, pending);
        }

        if (!await Dialogs.ConfirmAsync(Text[UiStringKeys.Drives.RemoveConfirmTitle], message, Text[DriveStringKeys.Commands.Remove], Text[UiStringKeys.Common.Cancel]).ConfigureAwait(true))
        {
            return false;
        }

        var options = new DriveRemoveOptions { DiscardPendingUploads = pending > 0 };
        DriveOperationResult? result = await CallAsync(engine => engine.Drives.RemoveAsync(id, options, CancellationToken.None)).ConfigureAwait(true);
        if (result is { Error.Kind: EngineErrorKind.DriveInUse, InUse: { PendingUploads: > 0 } inUse } && !options.DiscardPendingUploads)
        {
            string again = Text.Format(UiStringKeys.Drives.RemoveConfirmPending, inUse.PendingUploads);
            if (!await Dialogs.ConfirmAsync(Text[UiStringKeys.Drives.RemoveConfirmTitle], again, Text[DriveStringKeys.Commands.Remove], Text[UiStringKeys.Common.Cancel]).ConfigureAwait(true))
            {
                return false;
            }

            result = await CallAsync(engine => engine.Drives.RemoveAsync(id, options with { DiscardPendingUploads = true }, CancellationToken.None)).ConfigureAwait(true);
        }

        if (result is { Succeeded: false, Error: { IsSilent: false } error })
        {
            await ShowErrorAsync(name, error).ConfigureAwait(true);
        }

        return result?.Succeeded == true;
    }

    /// <summary>Opens a mounted drive in the file manager; when the engine cannot open windows in this session the window opens the drive's root itself.</summary>
    /// <param name="drive">The drive.</param>
    /// <returns><see langword="true"/> when a window was asked to open.</returns>
    public async Task<bool> OpenAsync(DriveSnapshot drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        if (_services.Session.Engine is not { } engine)
        {
            return false;
        }

        try
        {
            EngineResult result = await engine.Drives.OpenInFileManagerAsync(drive.Definition.Id, null, CancellationToken.None).ConfigureAwait(true);
            if (result.Succeeded)
            {
                return true;
            }

            if (result.Error!.Kind == EngineErrorKind.NotSupported && drive.Status.Mount?.RootPath is { Length: > 0 } root)
            {
                return _services.Shell.OpenFolder(root);
            }

            await ShowErrorAsync(drive.Definition.DisplayLabel, result.Error).ConfigureAwait(true);
            return false;
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
            return false;
        }
    }

    /// <summary>
    /// Shows the connection-error dialog (DRV-029): the failure's text and the actions it suggests - retry, sign
    /// in, the drive's properties - and carries the chosen one out.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="driveName">Its name.</param>
    /// <param name="error">The failure; a silent failure (the user cancelled) shows nothing.</param>
    /// <returns>The user's choice.</returns>
    public async Task<ConnectionErrorChoice> ReportConnectFailureAsync(Guid driveId, string driveName, EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.IsSilent)
        {
            return ConnectionErrorChoice.Close;
        }

        ConnectionErrorChoice choice = await AskConnectionErrorAsync(driveName, error).ConfigureAwait(true);
        await RunChoiceAsync(driveId, choice).ConfigureAwait(true);
        return choice;
    }

    /// <summary>
    /// Carries out an action the connection-error dialog or the details panel offered for a failed drive: connect
    /// again, sign in again, open the drive's properties, or open the application registrations of the settings.
    /// </summary>
    /// <param name="driveId">The drive.</param>
    /// <param name="choice">The action.</param>
    /// <returns>A task.</returns>
    public async Task RunChoiceAsync(Guid driveId, ConnectionErrorChoice choice)
    {
        switch (choice)
        {
            case ConnectionErrorChoice.Retry:
                await ConnectAsync(driveId).ConfigureAwait(true);
                break;
            case ConnectionErrorChoice.SignIn:
                await SignInAsync(driveId).ConfigureAwait(true);
                break;
            case ConnectionErrorChoice.Edit:
                await _services.Navigation.OpenEditDriveAsync(driveId).ConfigureAwait(true);
                break;
            case ConnectionErrorChoice.OpenApplications:
                string? applicationKey = _services.Session.Drives
                    .FirstOrDefault(drive => drive.Definition.Id == driveId)?
                    .Definition.FindDescriptor()?.Application;
                if (applicationKey is not null && _services.ApplicationRegistration is { } registration)
                    await registration.OpenAsync(applicationKey).ConfigureAwait(true);
                else
                    await _services.Navigation.OpenSettingsAsync(SettingsSections.Applications).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>
    /// The actions a failure suggests, in the order the connection-error dialog offers them (the first is its
    /// primary button): entering the application registration the storage needs, signing in again when the
    /// storage refused the credentials, retrying, editing the drive.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns>The actions; empty when the failure suggests none.</returns>
    public static IReadOnlyList<ConnectionErrorChoice> GetChoices(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        ErrorActions actions = error.GetSuggestedActions();
        var offered = new List<ConnectionErrorChoice>();
        if (IsRegistrationRequired(error))
        {
            offered.Add(ConnectionErrorChoice.OpenApplications);
        }

        if (actions.HasFlag(ErrorActions.SignIn))
        {
            offered.Add(ConnectionErrorChoice.SignIn);
        }

        if (actions.HasFlag(ErrorActions.Retry))
        {
            offered.Add(ConnectionErrorChoice.Retry);
        }

        if (actions.HasFlag(ErrorActions.EditDrive))
        {
            offered.Add(ConnectionErrorChoice.Edit);
        }

        return offered;
    }

    /// <summary>The caption of an action of the connection-error dialog and of the details panel.</summary>
    /// <param name="text">The texts.</param>
    /// <param name="choice">The action.</param>
    /// <returns>The caption.</returns>
    public static string GetCaption(ILocalizer text, ConnectionErrorChoice choice)
    {
        ArgumentNullException.ThrowIfNull(text);
        return choice switch
        {
            ConnectionErrorChoice.OpenApplications => text[SettingsStringKeys.Sections.Applications],
            ConnectionErrorChoice.Retry => text[UiStringKeys.Common.Retry],
            ConnectionErrorChoice.SignIn => text[DriveStringKeys.Commands.SignIn],
            ConnectionErrorChoice.Edit => text[DriveStringKeys.Commands.Edit],
            _ => text[UiStringKeys.Common.Close],
        };
    }

    /// <summary>Asks the connection-error question without acting on the answer.</summary>
    /// <param name="driveName">The drive's name.</param>
    /// <param name="error">The failure.</param>
    /// <returns>The user's choice.</returns>
    public async Task<ConnectionErrorChoice> AskConnectionErrorAsync(string driveName, EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        IReadOnlyList<ConnectionErrorChoice> offered = GetChoices(error);

        var request = new MessageRequest
        {
            Title = Text.Format(UiStringKeys.Drives.ConnectErrorTitle, driveName),
            Message = Describe(error),
            Severity = DialogSeverity.Error,
            PrimaryText = offered.Count > 0 ? Caption(offered[0]) : null,
            SecondaryText = offered.Count > 0 ? Text[UiStringKeys.Common.Cancel] : null,
            Auxiliary1Text = offered.Count > 1 ? Caption(offered[1]) : null,
            Auxiliary2Text = offered.Count > 2 ? Caption(offered[2]) : null,
            DefaultButton = DialogButton.Primary,
        };

        DialogButton button = await Dialogs.ShowMessageAsync(request).ConfigureAwait(true);
        int index = button switch
        {
            DialogButton.Primary => 0,
            DialogButton.Auxiliary1 => 1,
            DialogButton.Auxiliary2 => 2,
            _ => -1,
        };
        return index >= 0 && index < offered.Count ? offered[index] : ConnectionErrorChoice.Close;
    }

    /// <summary>Shows a failure that offers no action of its own.</summary>
    /// <param name="driveName">The drive's name.</param>
    /// <param name="error">The failure.</param>
    /// <returns>A task.</returns>
    public Task ShowErrorAsync(string driveName, EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.IsSilent)
        {
            return Task.CompletedTask;
        }

        return Dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = driveName,
            Message = Describe(error),
            Severity = DialogSeverity.Error,
        });
    }

    /// <summary>The text of a failure, with the storage's own reason when it differs.</summary>
    /// <param name="error">The failure.</param>
    /// <returns>The text.</returns>
    public string Describe(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return Text.GetText(error);
    }

    private static bool ShouldReport(DriveOperationResult result) =>
        result.Error is { IsSilent: false } && result.Drive?.Status.State is not DriveState.Reconnecting;

    /// <summary>True when a failure says that the storage needs an application registration the user has not entered (<see cref="Drivio.Core.Storage.StorageError.IsRegistrationRequired"/>).</summary>
    /// <param name="error">The failure.</param>
    /// <returns><see langword="true"/> for "registration required".</returns>
    public static bool IsRegistrationRequired(EngineError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Storage is { IsRegistrationRequired: true };
    }

    private string Caption(ConnectionErrorChoice choice) => GetCaption(Text, choice);

    private string NameOf(DriveSnapshot? drive, Guid driveId) =>
        drive?.Definition.DisplayLabel
        ?? _services.Session.Drives.FirstOrDefault(candidate => candidate.Definition.Id == driveId)?.Definition.DisplayLabel
        ?? string.Empty;

    private async Task<bool> ConfirmForcedDisconnectAsync(DriveDisconnectCheck check)
    {
        var lines = new List<string>();
        foreach (ProcessOpenFiles process in check.Processes)
        {
            string program = string.IsNullOrEmpty(process.ProcessName)
                ? process.ProcessId.ToString(CultureInfo.InvariantCulture)
                : Text.Format(UiStringKeys.Common.NameWithDetail, process.ProcessName, process.ProcessId.ToString(CultureInfo.InvariantCulture));
            string files = Text.JoinList(process.Files.Take(3).Select(file => file.WindowsPath ?? file.Path));
            if (process.Files.Count > 3)
            {
                files += Text[UiStringKeys.Common.ListSeparator] + "…";
            }

            lines.Add(Text[UiStringKeys.Drives.DisconnectConfirmColumnProgram] + ": " + program);
            lines.Add("    " + Text[UiStringKeys.Drives.DisconnectConfirmColumnFiles] + ": " + files);
        }

        if (check.PendingUploads > 0)
        {
            lines.Add(Text.Format(UiStringKeys.Drives.DisconnectConfirmPending, check.PendingUploads));
        }

        DialogButton choice = await Dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = Text[UiStringKeys.Drives.DisconnectConfirmTitle],
            Message = check.Name + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, lines),
            Severity = DialogSeverity.Warning,
            PrimaryText = Text[UiStringKeys.Drives.DisconnectConfirmAction],
            SecondaryText = Text[UiStringKeys.Common.Cancel],
            DefaultButton = DialogButton.Secondary,
        }).ConfigureAwait(true);
        return choice == DialogButton.Primary;
    }

    private async Task<DriveOperationResult?> CallAsync(Func<IDrivioEngine, ValueTask<DriveOperationResult>> call)
    {
        if (_services.Session.Engine is not { } engine)
        {
            return null;
        }

        try
        {
            DriveOperationResult result = await call(engine).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.LogInformation("A drive command failed: {Kind}.", result.Error!.Kind);
            }

            return result;
        }
        catch (EngineException exception)
        {
            _services.Session.ReportUnreachable(exception);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
