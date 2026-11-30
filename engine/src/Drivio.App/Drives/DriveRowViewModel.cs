using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using MahApps.Metro.IconPacks;
using Drivio.App.Shell;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>What the drive's main button (details panel, row menu) does right now (UIS-022).</summary>
public enum DriveToggleAction
{
    /// <summary>Connect (or sign in, for a drive that needs a sign-in).</summary>
    Connect = 0,

    /// <summary>Disconnect.</summary>
    Disconnect = 1,

    /// <summary>Cancel the running connect, sign-in or save.</summary>
    Cancel = 2,
}

/// <summary>One badge of a drive row (DRV-023): a glyph with its tool-tip, lit or dim, normal, warning or error.</summary>
/// <param name="Kind">The indicator; <see langword="null"/> for the error badge of a drive in error.</param>
/// <param name="Glyph">The glyph.</param>
/// <param name="Tooltip">The tool-tip text (also the badge's accessible name).</param>
/// <param name="IsActive">False for the dim R and W badges while nothing is read or written.</param>
/// <param name="IsWarning">True for badges drawn in the warning colour.</param>
/// <param name="IsError">True for the error badge.</param>
internal sealed record DriveBadgeViewModel(
    DriveIndicatorKind? Kind, PackIconMaterialKind Glyph, string Tooltip, bool IsActive, bool IsWarning, bool IsError)
{
    /// <summary>The tool-tip: what UI Automation announces for the badge's item (not the record's member list).</summary>
    /// <returns>The tool-tip text.</returns>
    public override string ToString() => Tooltip;
}

/// <summary>
/// An action the details panel offers under the error of a failed drive, as a link (docs/UI.md, "Drives"):
/// the same choices as the connection-error dialog (sign in, retry, edit, the application registrations).
/// </summary>
internal sealed partial class DriveErrorActionViewModel : ObservableObject
{
    /// <summary>Creates the action.</summary>
    /// <param name="row">The drive's row.</param>
    /// <param name="choice">The action.</param>
    /// <param name="caption">Its caption.</param>
    public DriveErrorActionViewModel(DriveRowViewModel row, ConnectionErrorChoice choice, string caption)
    {
        Row = row;
        Choice = choice;
        Caption = caption;
        AutomationId = "DriveDetail_Error_" + choice;
    }

    /// <summary>The drive's row.</summary>
    public DriveRowViewModel Row { get; }

    /// <summary>The action.</summary>
    public ConnectionErrorChoice Choice { get; }

    /// <summary>The automation id of the link: <c>DriveDetail_Error_&lt;choice&gt;</c>.</summary>
    public string AutomationId { get; }

    /// <summary>The caption (also the accessible name).</summary>
    [ObservableProperty]
    public partial string Caption { get; set; }

    /// <summary>True when the action can run now.</summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    /// <summary>The visible label: what a screen reader announces for the item.</summary>
    /// <returns>The caption.</returns>
    public override string ToString() => Caption;
}

/// <summary>What a row needs to know besides its own drive.</summary>
/// <param name="Localizer">The texts.</param>
/// <param name="Profile">The capability profile built from the engine's machine facts.</param>
/// <param name="Drives">Every drive, for the validation of the row's definition.</param>
/// <param name="IsReady">True when the engine has started and the application is not locked.</param>
/// <param name="Now">The current time, for the countdown of a reconnect.</param>
internal sealed record DriveRowContext(ILocalizer Localizer, ICapabilityProfile Profile, IReadOnlyList<DriveDefinition> Drives, bool IsReady, DateTimeOffset Now);

/// <summary>
/// One drive of the drive table and its details panel (DRV-022, UIS-020; docs/UI.md "Drives"): the table's cells
/// (glyph and name, drive letter or folder, storage, status mark and text, used amount), the details' texts
/// (subtitle, status line, error with its actions, mount point, address, account, capacity, options) and the
/// state of the drive's commands. Updated in place from the engine's snapshots, so that the row object outlives
/// every change. <see cref="Badges"/> keeps the indicators as a list for the Options line and the tests.
/// </summary>
internal sealed partial class DriveRowViewModel : ObservableObject
{
    /// <summary>Creates the row.</summary>
    /// <param name="snapshot">The drive.</param>
    /// <param name="context">What the row needs besides the drive.</param>
    public DriveRowViewModel(DriveSnapshot snapshot, DriveRowContext context)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Id = snapshot.Definition.Id;
        AutomationPrefix = "Drive_" + Id.ToString("N");
        Snapshot = snapshot;
        Update(snapshot, context);
    }

    /// <summary>The drive's id.</summary>
    public Guid Id { get; }

    /// <summary>The prefix of the row's automation ids: <c>Drive_&lt;id&gt;</c>.</summary>
    public string AutomationPrefix { get; }

    /// <summary>The visible label: what a screen reader announces for the item (never the type name).</summary>
    /// <returns>The drive's name.</returns>
    public override string ToString() => Name;

    /// <summary>The drive as last announced.</summary>
    [ObservableProperty]
    public partial DriveSnapshot Snapshot { get; private set; }

    /// <summary>The storage glyph.</summary>
    [ObservableProperty]
    public partial PackIconMaterialKind Glyph { get; private set; }

    /// <summary>The storage identity used by the themed drive mark.</summary>
    [ObservableProperty]
    public partial string? StorageIconKey { get; private set; }

    /// <summary>The drive's icon choice. Live traffic changes do not reload the selected file.</summary>
    [ObservableProperty]
    public partial DriveIconOptions? IconOptions { get; private set; }

    /// <summary>The mount point in the chip: <c>R:</c>, the folder, or "Auto" for a drive that takes a free letter.</summary>
    [ObservableProperty]
    public partial string MountText { get; private set; } = string.Empty;

    /// <summary>The tool-tip of the chip.</summary>
    [ObservableProperty]
    public partial string? MountTooltip { get; private set; }

    /// <summary>The drive's name (the label the file manager shows).</summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = string.Empty;

    /// <summary>The account text at the right of the first line.</summary>
    [ObservableProperty]
    public partial string AccountText { get; private set; } = string.Empty;

    /// <summary>The tool-tip of the account text (server, port, address in use).</summary>
    [ObservableProperty]
    public partial string? AccountTooltip { get; private set; }

    /// <summary>The remote root shown inside the capacity bar.</summary>
    [ObservableProperty]
    public partial string RemotePath { get; private set; } = string.Empty;

    /// <summary>The used share in per cent (0 to 100); 0 when unknown.</summary>
    [ObservableProperty]
    public partial double CapacityPercent { get; private set; }

    /// <summary>The colour class of the capacity bar.</summary>
    [ObservableProperty]
    public partial CapacityLevel CapacityLevel { get; private set; }

    /// <summary>The text of the third line: the capacity sentence, or what the drive is doing or waiting for.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The tool-tip of the third line (capacity detail or the full error).</summary>
    [ObservableProperty]
    public partial string? StatusTooltip { get; private set; }

    /// <summary>True when the third line reports an error.</summary>
    [ObservableProperty]
    public partial bool IsStatusError { get; private set; }

    /// <summary>The badges, in display order.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DriveBadgeViewModel> Badges { get; private set; } = [];

    /// <summary>True while the drive is connected.</summary>
    [ObservableProperty]
    public partial bool IsConnected { get; private set; }

    /// <summary>True while the drive is mounted (connected or saving).</summary>
    [ObservableProperty]
    public partial bool IsMounted { get; private set; }

    /// <summary>What the first button does.</summary>
    [ObservableProperty]
    public partial DriveToggleAction ToggleAction { get; private set; }

    /// <summary>The caption of the first button (tool-tip and accessible name).</summary>
    [ObservableProperty]
    public partial string ToggleText { get; private set; } = string.Empty;

    /// <summary>True when the first button can be pressed.</summary>
    [ObservableProperty]
    public partial bool CanToggle { get; private set; }

    /// <summary>True while something runs on the drive (busy ring on the first button).</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    /// <summary>True when the edit button can be pressed.</summary>
    [ObservableProperty]
    public partial bool CanEdit { get; private set; }

    /// <summary>True when the open button can be pressed.</summary>
    [ObservableProperty]
    public partial bool CanOpen { get; private set; }

    [ObservableProperty]
    public partial bool CanSpeedTest { get; private set; }

    /// <summary>True when the delete button can be pressed.</summary>
    [ObservableProperty]
    public partial bool CanRemove { get; private set; }

    /// <summary>The tool-tip of the open button.</summary>
    [ObservableProperty]
    public partial string OpenTooltip { get; private set; } = string.Empty;

    /// <summary>The tool-tip of the delete button.</summary>
    [ObservableProperty]
    public partial string RemoveTooltip { get; private set; } = string.Empty;

    /// <summary>False when the storage kind cannot be used in this build (unknown or not implemented): the row is shown disabled with the reason.</summary>
    [ObservableProperty]
    public partial bool IsAvailable { get; private set; } = true;

    /// <summary>True when the stored definition no longer validates (UIS-024).</summary>
    [ObservableProperty]
    public partial bool IsInvalid { get; private set; }

    /// <summary>True while a command of this row runs in the window.</summary>
    [ObservableProperty]
    public partial bool IsCommandRunning { get; set; }

    /// <summary>The status mark of the Status column and of the details (docs/UI.md, "Status marks").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsAttention))]
    public partial StatusTone Tone { get; private set; }

    /// <summary>True when the drive needs attention: its mark is a warning or an error (filter "Needs attention").</summary>
    public bool NeedsAttention => Tone is StatusTone.Warning or StatusTone.Danger;

    /// <summary>
    /// The text of the table's Status column: "Connected", the stage or wait, "Not connected", "Sign-in required",
    /// or the error text of a failed or unusable drive.
    /// </summary>
    [ObservableProperty]
    public partial string StatusCellText { get; private set; } = string.Empty;

    /// <summary>The tool-tip of the Status column (capacity detail, the full error).</summary>
    [ObservableProperty]
    public partial string? StatusCellTooltip { get; private set; }

    /// <summary>The status line of the details: the state's name when the error follows on its own line, otherwise the Status column's text.</summary>
    [ObservableProperty]
    public partial string DetailStatusText { get; private set; } = string.Empty;

    /// <summary>The failure of a drive in error or waiting for a sign-in, shown under the status line of the details; <see langword="null"/> otherwise.</summary>
    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    /// <summary>The actions the failure suggests, as links under the error (sign in, retry, edit, settings).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorBlock))]
    public partial IReadOnlyList<DriveErrorActionViewModel> ErrorActions { get; private set; } = [];

    /// <summary>True when the details show an error line or error actions under the status line.</summary>
    public bool HasErrorBlock => ErrorText is not null || ErrorActions.Count > 0;

    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasErrorBlock));

    /// <summary>The storage kind's name (Storage column).</summary>
    [ObservableProperty]
    public partial string StorageText { get; private set; } = string.Empty;

    /// <summary>The second line of the details: "storage · account".</summary>
    [ObservableProperty]
    public partial string SubtitleText { get; private set; } = string.Empty;

    /// <summary>The Drive column: the letter, the folder's name for a folder mount, or the automatic-letter word.</summary>
    [ObservableProperty]
    public partial string DriveCellText { get; private set; } = string.Empty;

    /// <summary>True for a folder mount: the Drive column shows the folder's name in the text face (a letter is monospace).</summary>
    [ObservableProperty]
    public partial bool IsFolderMount { get; private set; }

    /// <summary>The tool-tip of the Drive column: the full mount point.</summary>
    [ObservableProperty]
    public partial string DriveCellTooltip { get; private set; } = string.Empty;

    /// <summary>The mount point of the details: <c>R:\</c>, the folder, or "automatic".</summary>
    [ObservableProperty]
    public partial string MountPointText { get; private set; } = string.Empty;

    /// <summary>The address of the details: the server address, or the remote folder, bucket or container; empty for a whole account.</summary>
    [ObservableProperty]
    public partial string AddressText { get; private set; } = string.Empty;

    /// <summary>The table's Used column: "12.4 GB of 50 GB", or a dash when nothing is known.</summary>
    [ObservableProperty]
    public partial string UsedText { get; private set; } = string.Empty;

    /// <summary>The capacity sentence of the details ("37.6 GB free of 50 GB"); <see langword="null"/> while nothing is known.</summary>
    [ObservableProperty]
    public partial string? CapacityText { get; private set; }

    /// <summary>The detail of the capacity (used, total, per cent, free) for tool-tips.</summary>
    [ObservableProperty]
    public partial string? CapacityTooltip { get; private set; }

    /// <summary>True when the used share is known (the details draw the 4 DIP bar).</summary>
    [ObservableProperty]
    public partial bool HasCapacity { get; private set; }

    /// <summary>
    /// The Used value of the details: <see cref="UsedText"/>, followed by the used share ("862 GB of 1 TB (86%)")
    /// once the bar turns amber or red, so that the warning is not told by the bar's colour alone.
    /// </summary>
    [ObservableProperty]
    public partial string UsedDetailText { get; private set; } = string.Empty;

    /// <summary>The accessible name of the capacity bar: the capacity sentence, with the used share from the warning level on.</summary>
    [ObservableProperty]
    public partial string? CapacityName { get; private set; }

    /// <summary>
    /// What the drive is doing right now while process monitoring reports it ("Reading…", "Writing…", or both),
    /// the live R and W indicators of the engine; <see langword="null"/> while nothing is read or written.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    public partial string? ActivityText { get; private set; }

    /// <summary>The glyph of the activity mark in the Status column: reading, writing, or both.</summary>
    [ObservableProperty]
    public partial PackIconMaterialKind ActivityGlyph { get; private set; } = PackIconMaterialKind.SwapVertical;

    /// <summary>True while the drive is being read or written (the Status column shows the activity mark).</summary>
    public bool IsActive => ActivityText is not null;

    /// <summary>The Options line of the details: the drive's indicators as one comma-separated sentence, or "no special options".</summary>
    [ObservableProperty]
    public partial string OptionsText { get; private set; } = string.Empty;

    /// <summary>The tool-tip of the Options line: one line per indicator, with the reasons of options that cannot be used.</summary>
    [ObservableProperty]
    public partial string? OptionsTooltip { get; private set; }

    /// <summary>True while the engine accepts commands (started, not locked).</summary>
    [ObservableProperty]
    public partial bool IsReady { get; private set; }

    partial void OnIsCommandRunningChanged(bool value) => UpdateCommands(Snapshot, _lastContext!);

    private DriveRowContext? _lastContext;

    /// <summary>Takes a new snapshot of the drive and recomputes everything shown.</summary>
    /// <param name="snapshot">The drive.</param>
    /// <param name="context">What the row needs besides the drive.</param>
    public void Update(DriveSnapshot snapshot, DriveRowContext context)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(context);
        _lastContext = context;
        Snapshot = snapshot;
        DriveDefinition definition = snapshot.Definition;
        DriveStatus status = snapshot.Status;
        ILocalizer text = context.Localizer;
        ProviderDescriptor? descriptor = definition.FindDescriptor();

        Glyph = DrivePresentation.GetStorageGlyph(descriptor);
        StorageIconKey = definition.StorageKey;
        IconOptions = definition.Advanced.Icon;
        Name = definition.DisplayLabel;
        string mount = Drivio.App.Tray.TrayMenuBuilder.GetMountText(snapshot);
        MountText = mount.Length > 0 ? mount : text[Drivio.Localization.UiStringKeys.Drives.RowLetterAutomatic];
        MountTooltip = status.Mount is { } mounted
            ? text.Format(Drivio.Localization.UiStringKeys.Drives.RowMountPointTooltip, mounted.UncPath ?? mounted.RootPath)
            : mount.Length > 0 ? null : text[DriveStringKeys.Choices.LetterAutomatic];
        AccountText = DrivePresentation.GetAccountText(definition, status);
        AccountTooltip = DrivePresentation.GetAccountTooltip(definition, status, text);
        RemotePath = DrivePresentation.GetRemotePath(definition);
        IsConnected = status.IsConnected;
        IsMounted = status.IsMounted;

        CapabilityAnswer usable = context.Profile.CanUseStorage(definition.StorageKey, definition.SubKind);
        IsAvailable = descriptor is not null && (usable.IsAvailable || context.Profile.Facts.GatheredUtc is null);
        DriveValidationResult validation = descriptor is null
            ? DriveValidationResult.Valid
            : DriveDefinitionValidator.Validate(definition, new DriveValidationContext { Drives = context.Drives, Descriptor = descriptor, ValidateProviderSettings = false });
        IsInvalid = !validation.IsValid;

        CapacityPresentation capacity = DrivePresentation.GetCapacity(definition, status, text);
        CapacityPercent = (capacity.Fraction ?? 0) * 100;
        CapacityLevel = capacity.Level;
        UpdateStatusLine(snapshot, capacity, descriptor, usable, context);
        Badges = BuildBadges(definition, status, text);

        StorageText = DrivePresentation.StorageName(definition);
        SubtitleText = AccountText.Length > 0 ? StorageText + " · " + AccountText : StorageText;
        (DriveCellText, DriveCellTooltip) = DrivePresentation.GetDriveCell(snapshot, text);
        IsFolderMount = DrivePresentation.IsFolderMount(snapshot);
        MountPointText = DrivePresentation.GetMountPoint(snapshot, text);
        AddressText = DrivePresentation.GetAddress(snapshot);
        bool connected = status.State == DriveState.Connected;
        UsedText = connected && capacity.Amount is { } amount ? amount : "—";
        CapacityText = connected && capacity.Amount is not null ? capacity.Text : null;
        CapacityTooltip = connected ? capacity.Tooltip : null;
        HasCapacity = connected && capacity.Fraction is not null;
        string? share = HasCapacity && capacity.Level is CapacityLevel.Warning or CapacityLevel.Critical && capacity.Fraction is { } fraction
            ? fraction.ToString("P0", text.Culture)
            : null;
        UsedDetailText = share is null ? UsedText : text.Format(Drivio.Localization.UiStringKeys.Common.NameWithDetail, UsedText, share);
        CapacityName = share is null || CapacityText is null ? CapacityText : text.Format(Drivio.Localization.UiStringKeys.Common.NameWithDetail, CapacityText, share);
        (ActivityText, ActivityGlyph) = GetActivity(DriveIndicators.Compute(definition, status), status, text);
        UpdateOptions(definition, status, text);
        UpdateStatusCells(snapshot, descriptor, text);
        UpdateCommands(snapshot, context);
    }

    /// <summary>The Status column, the status mark, the details' status line, and the error with its actions.</summary>
    private void UpdateStatusCells(DriveSnapshot snapshot, ProviderDescriptor? descriptor, ILocalizer text)
    {
        DriveStatus status = snapshot.Status;
        bool unusable = descriptor is null || !IsAvailable || (IsInvalid && status.State == DriveState.Disconnected);
        Tone = unusable ? StatusTone.Danger : StatusTones.ForDrive(snapshot);
        string stateName = text[DriveStringKeys.StateName(status.State)];
        StatusCellText = status.State switch
        {
            DriveState.Connected when !unusable => stateName,
            DriveState.SignInRequired => stateName,
            _ => StatusText,
        };

        bool failed = status.State is DriveState.Error or DriveState.SignInRequired;
        string? error = failed && status.Error is { } engineError ? text.GetText(engineError) : null;
        StatusCellTooltip = status.State switch
        {
            DriveState.Connected => StatusTooltip,
            DriveState.SignInRequired => error,
            _ => IsStatusError ? StatusText : StatusTooltip,
        };
        ErrorText = error;
        DetailStatusText = error is not null ? stateName : StatusCellText;
        if (ActivityText is { } activity)
        {
            // The live read and write activity follows the state ("Connected · Reading…").
            DetailStatusText += " · " + activity;
        }

        IReadOnlyList<ConnectionErrorChoice> choices = failed && status.Error is { } failure
            ? DriveCommandRunner.GetChoices(failure)
            : descriptor is not null && IsInvalid && status.State == DriveState.Disconnected ? [ConnectionErrorChoice.Edit] : [];
        if (choices.Count != ErrorActions.Count || choices.Where((choice, index) => ErrorActions[index].Choice != choice).Any())
        {
            ErrorActions = [.. choices.Select(choice => new DriveErrorActionViewModel(this, choice, ErrorActionCaption(text, choice)))];
        }
        else
        {
            foreach (DriveErrorActionViewModel errorAction in ErrorActions)
            {
                errorAction.Caption = ErrorActionCaption(text, errorAction.Choice);
            }
        }
    }

    /// <summary>
    /// One indicator phrase of the Options sentence ("Network drive, secure connection, connects automatically when
    /// Drivio starts"): in English only the first phrase keeps its capital, as in the cross-platform shell; a phrase
    /// that starts with an abbreviation ("SFTP", "TLS") or any other language is left as the catalogue writes it.
    /// </summary>
    /// <param name="phrase">The indicator's label.</param>
    /// <param name="index">Its position in the sentence.</param>
    /// <param name="culture">The language in force.</param>
    /// <returns>The phrase as it stands in the sentence.</returns>
    internal static string OptionsSentencePart(string phrase, int index, System.Globalization.CultureInfo culture) =>
        index > 0 && culture.TwoLetterISOLanguageName == "en" && phrase.Length > 1 && char.IsUpper(phrase[0]) && char.IsLower(phrase[1])
            ? char.ToLowerInvariant(phrase[0]) + phrase[1..]
            : phrase;

    /// <summary>
    /// The caption of an action under a failure: Edit opens the editor, so its link ends with an ellipsis like the
    /// other Edit commands (docs/UI.md), also after a refresh of the same failure.
    /// </summary>
    private static string ErrorActionCaption(ILocalizer text, ConnectionErrorChoice choice) =>
        choice == ConnectionErrorChoice.Edit
            ? Drivio.App.Localization.CommandText.WithEllipsis(DriveCommandRunner.GetCaption(text, choice))
            : DriveCommandRunner.GetCaption(text, choice);

    /// <summary>
    /// The live activity of a mounted drive from its R and W indicators (present while process monitoring is on, lit
    /// during reads and writes): the indicators' words with an ellipsis ("Reading…", "Reading, writing…") and the
    /// glyph of the Status column's mark (down for reading, up for writing, both arrows for both).
    /// </summary>
    /// <param name="indicators">The drive's indicators.</param>
    /// <param name="status">The drive's status.</param>
    /// <param name="text">The texts.</param>
    /// <returns>The words, or <see langword="null"/> while nothing is read or written; and the glyph.</returns>
    internal static (string? Text, PackIconMaterialKind Glyph) GetActivity(IEnumerable<DriveIndicator> indicators, DriveStatus status, ILocalizer text)
    {
        ArgumentNullException.ThrowIfNull(indicators);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(text);
        bool reading = false;
        bool writing = false;
        if (status.IsMounted || status.IsConnected)
        {
            foreach (DriveIndicator indicator in indicators)
            {
                reading |= indicator is { Kind: DriveIndicatorKind.ReadActivity, IsActive: true };
                writing |= indicator is { Kind: DriveIndicatorKind.WriteActivity, IsActive: true };
            }
        }

        if (!reading && !writing)
        {
            return (null, PackIconMaterialKind.SwapVertical);
        }

        var words = new List<string>(2);
        if (reading)
        {
            words.Add(text[DriveStringKeys.Indicators.ReadActivity]);
        }

        if (writing)
        {
            words.Add(OptionsSentencePart(text[DriveStringKeys.Indicators.WriteActivity], words.Count, text.Culture));
        }

        PackIconMaterialKind glyph = reading && writing
            ? PackIconMaterialKind.SwapVertical
            : reading ? PackIconMaterialKind.ArrowDownThin : PackIconMaterialKind.ArrowUpThin;
        return (Drivio.App.Localization.CommandText.WithEllipsis(text.JoinList(words)), glyph);
    }

    /// <summary>The Options line: every indicator but the read and write activity, joined into one sentence.</summary>
    private void UpdateOptions(DriveDefinition definition, DriveStatus status, ILocalizer text)
    {
        var heads = new List<string>();
        var lines = new List<string>();
        foreach (DriveIndicator indicator in DriveIndicators.Compute(definition, status))
        {
            if (indicator.Kind is DriveIndicatorKind.ReadActivity or DriveIndicatorKind.WriteActivity)
            {
                continue;
            }

            heads.Add(OptionsSentencePart(text.Format(indicator.LabelKey, indicator.Arguments), heads.Count, text.Culture));
            lines.Add(IndicatorText(indicator, text));
        }

        OptionsText = heads.Count > 0 ? text.JoinList(heads) : text[Drivio.Localization.UiStringKeys.Drives.DetailNoOptions];
        OptionsTooltip = lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
    }

    private void UpdateStatusLine(DriveSnapshot snapshot, CapacityPresentation capacity, ProviderDescriptor? descriptor, CapabilityAnswer usable, DriveRowContext context)
    {
        ILocalizer text = context.Localizer;
        DriveStatus status = snapshot.Status;
        IsStatusError = false;
        StatusTooltip = null;

        if (descriptor is null)
        {
            StatusText = text[DriveStringKeys.Row.StorageUnavailable];
            StatusTooltip = text.Format(DriveStringKeys.Validation.StorageUnknown, snapshot.Definition.StorageKey);
            IsStatusError = true;
            return;
        }

        if (!IsAvailable)
        {
            StatusText = text.Format(usable.ReasonKey ?? CapabilityStringKeys.Reasons.Unknown, usable.Argument ?? descriptor.DisplayName);
            IsStatusError = true;
            return;
        }

        if (IsInvalid && status.State == DriveState.Disconnected)
        {
            StatusText = text[Drivio.Localization.UiStringKeys.Drives.RowInvalid];
            IsStatusError = true;
            return;
        }

        switch (status.State)
        {
            case DriveState.Connected:
                StatusText = capacity.Text;
                StatusTooltip = capacity.Tooltip;
                return;
            case DriveState.Connecting:
            case DriveState.WaitingForSignIn:
                StatusText = status.Stage is { } stage ? text[DriveStringKeys.StageName(stage)] : text[DriveStringKeys.ActivityName(status.Activity)];
                return;
            case DriveState.SavingPendingUploads:
                StatusText = text.Format(DriveStringKeys.WaitReasons.PendingUploads, status.Transfers.PendingUploads);
                return;
            case DriveState.Disconnecting:
                StatusText = text[DriveStringKeys.Activities.Disconnecting];
                return;
            case DriveState.Reconnecting:
                StatusText = WaitText(status, text, context.Now) ?? text[DriveStringKeys.Activities.Reconnecting];
                StatusTooltip = status.Error is { } lost ? text.Format(Drivio.Localization.UiStringKeys.Drives.RowErrorTooltip, text.GetText(lost)) : null;
                return;
            case DriveState.Error:
            case DriveState.SignInRequired:
                StatusText = status.Error is { } error ? text.GetText(error) : text[DriveStringKeys.StateName(status.State)];
                StatusTooltip = text[DriveStringKeys.StateName(status.State)];
                IsStatusError = true;
                return;
            default:
                StatusText = status.Activity != DriveActivity.Idle
                    ? text[DriveStringKeys.ActivityName(status.Activity)]
                    : text[DriveStringKeys.States.Disconnected];
                return;
        }
    }

    private static string? WaitText(DriveStatus status, ILocalizer text, DateTimeOffset now)
    {
        if (DriveStringKeys.WaitReasonText(status.WaitReason) is not { } key)
        {
            return null;
        }

        return status.WaitReason switch
        {
            DriveWaitReason.RetryDelay or DriveWaitReason.StorageBackoff when status.NextRetryAtUtc is { } next =>
                text.Format(key, text.FormatDuration(next - now)),
            DriveWaitReason.PendingUploads => text.Format(key, status.Transfers.PendingUploads),
            _ => text[key],
        };
    }

    private void UpdateCommands(DriveSnapshot snapshot, DriveRowContext context)
    {
        ILocalizer text = context.Localizer;
        DriveStatus status = snapshot.Status;
        DriveCommands allowed = status.AllowedCommands;
        bool ready = context.IsReady;
        IsReady = ready;

        DriveToggleAction action = allowed.HasFlag(DriveCommands.Cancel)
            ? DriveToggleAction.Cancel
            : status.State is DriveState.Connected or DriveState.Reconnecting
                ? DriveToggleAction.Disconnect
                : DriveToggleAction.Connect;
        ToggleAction = action;
        ToggleText = action switch
        {
            DriveToggleAction.Cancel => text[DriveStringKeys.Commands.Cancel],
            DriveToggleAction.Disconnect => text[DriveStringKeys.Commands.Disconnect],
            _ => status.State == DriveState.SignInRequired ? text[DriveStringKeys.Commands.SignIn] : text[DriveStringKeys.Commands.Connect],
        };

        bool engineBusy = status.State is DriveState.Connecting or DriveState.WaitingForSignIn or DriveState.Disconnecting or DriveState.SavingPendingUploads
            || (status.State == DriveState.Reconnecting && status.WaitReason == DriveWaitReason.None)
            || (status.Activity != DriveActivity.Idle && status.Activity != DriveActivity.Reconnecting);
        IsBusy = IsCommandRunning || engineBusy;

        CanToggle = ready && action switch
        {
            DriveToggleAction.Cancel => true,
            DriveToggleAction.Disconnect => allowed.HasFlag(DriveCommands.Disconnect) && !IsCommandRunning,
            _ => allowed.HasFlag(DriveCommands.Connect) && !IsCommandRunning && IsAvailable,
        };

        // Edit is always offered for a known storage kind: the form opens read-only while the drive is connected.
        CanEdit = ready && snapshot.Definition.FindDescriptor() is not null && !IsCommandRunning;
        CanOpen = allowed.HasFlag(DriveCommands.Open);
        CanSpeedTest = CanOpen && DriveSpeedTestRequest.CanRun(snapshot);
        CanRemove = ready && allowed.HasFlag(DriveCommands.Remove) && !IsCommandRunning && !engineBusy;
        OpenTooltip = CanOpen ? text[DriveStringKeys.Commands.Open] : text[Drivio.Localization.UiStringKeys.Drives.RowOpenDisabledTooltip];
        RemoveTooltip = CanRemove || !status.IsMounted ? text[DriveStringKeys.Commands.Remove] : text[Drivio.Localization.UiStringKeys.Drives.RowRemoveDisabledTooltip];

        // The links under an error follow the row's own gating: connecting again needs what Connect needs.
        bool canConnect = ready && allowed.HasFlag(DriveCommands.Connect) && !IsCommandRunning && IsAvailable;
        foreach (DriveErrorActionViewModel errorAction in ErrorActions)
        {
            errorAction.IsEnabled = errorAction.Choice switch
            {
                ConnectionErrorChoice.Retry or ConnectionErrorChoice.SignIn => canConnect,
                ConnectionErrorChoice.Edit => CanEdit,
                _ => ready,
            };
        }
    }

    private static IReadOnlyList<DriveBadgeViewModel> BuildBadges(DriveDefinition definition, DriveStatus status, ILocalizer text)
    {
        var badges = new List<DriveBadgeViewModel>();
        foreach (DriveIndicator indicator in DriveIndicators.Compute(definition, status))
        {
            badges.Add(new DriveBadgeViewModel(
                indicator.Kind,
                DrivePresentation.GetBadgeGlyph(indicator.Kind),
                IndicatorText(indicator, text),
                indicator.IsActive,
                indicator.IsWarning,
                IsError: false));
        }

        if (status.State is DriveState.Error or DriveState.SignInRequired && status.Error is { } error)
        {
            badges.Add(new DriveBadgeViewModel(
                null,
                PackIconMaterialKind.AlertCircleOutline,
                text.Format(Drivio.Localization.UiStringKeys.Drives.RowErrorTooltip, text.GetText(error)),
                IsActive: true,
                IsWarning: false,
                IsError: true));
        }

        return badges;
    }

    /// <summary>The tool-tip of an indicator; for "option unavailable" one line per option with its reason and what is used instead.</summary>
    /// <param name="indicator">The indicator.</param>
    /// <param name="text">The texts.</param>
    /// <returns>The text.</returns>
    internal static string IndicatorText(DriveIndicator indicator, ILocalizer text)
    {
        string head = text.Format(indicator.LabelKey, indicator.Arguments);
        if (indicator.Details.Count == 0)
        {
            return head;
        }

        var lines = new List<string> { head };
        foreach (UnhonouredOption option in indicator.Details)
        {
            string reason = option.Reason.Argument is { } argument ? text.Format(option.ReasonKey, argument) : text[option.ReasonKey];
            string fallback = option.FallbackKey is { } fallbackKey ? text[fallbackKey] : string.Empty;
            lines.Add(text.Format(DriveStringKeys.Indicators.OptionUnavailableDetail, text[option.LabelKey], reason, fallback).TrimEnd());
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>The automation id of one of the row's buttons.</summary>
    /// <param name="action">The button's name (<c>Toggle</c>, <c>Edit</c>, <c>Open</c>, <c>Remove</c>).</param>
    /// <returns>The id.</returns>
    public string AutomationId(string action) => string.Create(CultureInfo.InvariantCulture, $"{AutomationPrefix}_{action}");
}
