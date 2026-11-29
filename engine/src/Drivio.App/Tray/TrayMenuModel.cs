using Drivio.App.Localization;
using Drivio.App.Shell;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Tray;

/// <summary>What a tray menu entry does.</summary>
internal enum TrayCommand
{
    /// <summary>Nothing (separator, note, sub-menu owner).</summary>
    None = 0,

    /// <summary>Show the main window.</summary>
    Open = 1,

    /// <summary>Look for a newer release.</summary>
    CheckForUpdate = 2,

    /// <summary>Open the add-drive form.</summary>
    AddDrive = 3,

    /// <summary>Open the settings.</summary>
    Settings = 4,

    /// <summary>Lock the application.</summary>
    Lock = 5,

    /// <summary>Show the lock screen to unlock.</summary>
    Unlock = 6,

    /// <summary>Connect a drive.</summary>
    Connect = 7,

    /// <summary>Disconnect a drive.</summary>
    Disconnect = 8,

    /// <summary>Open the properties of a drive.</summary>
    Edit = 9,

    /// <summary>Open a drive in the file manager.</summary>
    OpenDrive = 10,

    /// <summary>Exit the application.</summary>
    Exit = 11,
}

/// <summary>The kind of a tray menu entry.</summary>
internal enum TrayItemKind
{
    /// <summary>A command.</summary>
    Command = 1,

    /// <summary>A separator line.</summary>
    Separator = 2,

    /// <summary>A drive entry with its sub-menu.</summary>
    Drive = 3,

    /// <summary>A disabled note ("no drives").</summary>
    Note = 4,
}

/// <summary>One entry of the tray menu. Immutable.</summary>
internal sealed record TrayMenuItem
{
    /// <summary>A stable id (also the accessible name's automation id): <c>Tray_Open</c>, <c>Tray_Drive_&lt;id&gt;_Connect</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The kind.</summary>
    public required TrayItemKind Kind { get; init; }

    /// <summary>The text (localised); empty for a separator.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>The command; <see cref="TrayCommand.None"/> for entries without one.</summary>
    public TrayCommand Command { get; init; }

    /// <summary>The drive the entry is about; <see langword="null"/> for application entries.</summary>
    public Guid? DriveId { get; init; }

    /// <summary>Whether the entry can be chosen.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// The mark drawn in the image margin: <c>Mark.Success</c>, <c>Mark.Busy</c>, <c>Mark.Warning</c> or
    /// <c>Mark.Danger</c> for a drive's state (docs/UI.md, "Status marks"); <see langword="null"/> for none.
    /// </summary>
    public string? Glyph { get; init; }

    /// <summary>True for the default entry (Open Drivio): drawn bold; a double-click on the icon does the same.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The sub-menu entries. Never <see langword="null"/>.</summary>
    public IReadOnlyList<TrayMenuItem> Children { get; init; } = [];
}

/// <summary>What the tray menu is built from.</summary>
internal sealed record TrayMenuInput
{
    /// <summary>The product version.</summary>
    public required string ProductVersion { get; init; }

    /// <summary>The drives in list order.</summary>
    public IReadOnlyList<DriveSnapshot> Drives { get; init; } = [];

    /// <summary>The lock.</summary>
    public AppLockStatus Lock { get; init; } = AppLockStatus.Disabled;

    /// <summary>True while the engine is attached and has started; otherwise the drive entries are disabled.</summary>
    public bool EngineReady { get; init; }

    /// <summary>True while the application exits (every command but Open is disabled).</summary>
    public bool Exiting { get; init; }
}

/// <summary>Builds the tray menu from the drives and the lock. Pure: the same input gives the same menu.</summary>
/// <remarks>
/// Order (docs/UI.md, "Notification-area menu"): the drives first, because connecting and opening them is what
/// the menu is for - one entry per drive "name (X:)" with its state mark and the sub-menu Connect, Disconnect,
/// Edit, Open in File Explorer, each enabled by the drive's state (or a disabled "no drives" note); a line;
/// Open Drivio (bold, the default entry); Add drive; Settings; Check for updates; Lock or Unlock (only while a
/// PIN is set); a line; Exit. No header row. While the application is locked, or the engine is not ready, the
/// drive section and the commands the lock refuses are disabled.
/// </remarks>
internal static class TrayMenuBuilder
{
    /// <summary>Builds the menu.</summary>
    /// <param name="input">The facts.</param>
    /// <param name="localizer">The texts.</param>
    /// <returns>The entries, top to bottom.</returns>
    public static IReadOnlyList<TrayMenuItem> Build(TrayMenuInput input, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(localizer);

        bool locked = input.Lock.IsLocked;
        bool usable = input.EngineReady && !input.Exiting;
        bool driveListEnabled = usable && !locked;
        var items = new List<TrayMenuItem>();
        if (input.Drives.Count == 0)
        {
            items.Add(new TrayMenuItem { Id = "Tray_NoDrives", Kind = TrayItemKind.Note, Text = localizer[UiStringKeys.Tray.DrivesNone], Enabled = false });
        }
        else
        {
            foreach (DriveSnapshot drive in input.Drives)
            {
                items.Add(BuildDrive(drive, driveListEnabled, localizer));
            }
        }

        items.Add(Separator("Tray_Separator_Commands"));
        items.Add(Command("Tray_Open", GetOpenText(localizer), TrayCommand.Open, enabled: true) with { IsDefault = true });
        items.Add(Command("Tray_Add", localizer[UiStringKeys.Tray.Add], TrayCommand.AddDrive, enabled: driveListEnabled));
        items.Add(Command("Tray_Settings", localizer[UiStringKeys.Tray.Settings], TrayCommand.Settings, enabled: usable && !locked));
        items.Add(Command("Tray_CheckForUpdate", localizer[SettingsStringKeys.Update.Check], TrayCommand.CheckForUpdate, enabled: usable));
        if (input.Lock.IsEnabled)
        {
            items.Add(locked
                ? Command("Tray_Unlock", localizer[SecurityStringKeys.Lock.Unlock], TrayCommand.Unlock, enabled: !input.Exiting)
                : Command("Tray_Lock", localizer[SecurityStringKeys.Lock.LockNow], TrayCommand.Lock, enabled: usable));
        }

        items.Add(Separator("Tray_Separator_Exit"));
        items.Add(Command("Tray_Exit", localizer[UiStringKeys.Tray.Exit], TrayCommand.Exit, enabled: !input.Exiting));
        return items.AsReadOnly();
    }

    /// <summary>The key of the default entry's text ("Open Drivio"); the older "open" key stands in while a catalogue lacks it.</summary>
    internal const string OpenDrivioKey = "ui.tray.open.drivio";

    /// <summary>The mark of a drive's state in the image margin; <see langword="null"/> for a drive that is not connected.</summary>
    /// <param name="drive">The drive.</param>
    /// <returns>The glyph name.</returns>
    public static string? GetMark(DriveSnapshot drive) => StatusTones.ForDrive(drive) switch
    {
        StatusTone.Success => "Mark.Success",
        StatusTone.Busy => "Mark.Busy",
        StatusTone.Warning => "Mark.Warning",
        StatusTone.Danger => "Mark.Danger",
        _ => null,
    };

    private static string GetOpenText(ILocalizer localizer) =>
        localizer.TryGetText(OpenDrivioKey, out string? text) && text.Length > 0 ? text : localizer[UiStringKeys.Tray.Open];

    /// <summary>The mount point text of a drive's entry: the letter in use, the stored letter, or the folder.</summary>
    /// <param name="drive">The drive.</param>
    /// <returns>For example <c>R:</c>; empty when the drive takes any free letter and is not mounted.</returns>
    public static string GetMountText(DriveSnapshot drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        if (drive.Status.Mount is { } mount)
        {
            return mount.DisplayText;
        }

        DriveMountOptions options = drive.Definition.Mount;
        return options.Target == Drivio.Core.FileSystem.MountTargetKind.Folder
            ? options.FolderPath ?? string.Empty
            : options.Letter is { } letter ? letter + ":" : string.Empty;
    }

    private static TrayMenuItem BuildDrive(DriveSnapshot drive, bool enabled, ILocalizer localizer)
    {
        Guid id = drive.Definition.Id;
        string prefix = "Tray_Drive_" + id.ToString("N");
        DriveCommands allowed = drive.Status.AllowedCommands;
        string mount = GetMountText(drive);
        string text = mount.Length == 0
            ? drive.Definition.DisplayLabel
            : localizer.Format(UiStringKeys.Tray.DriveEntry, drive.Definition.DisplayLabel, mount);

        TrayMenuItem[] children =
        [
            DriveCommand(prefix + "_Connect", localizer[DriveStringKeys.Commands.Connect], TrayCommand.Connect, id, enabled && allowed.HasFlag(DriveCommands.Connect)),
            DriveCommand(prefix + "_Disconnect", localizer[DriveStringKeys.Commands.Disconnect], TrayCommand.Disconnect, id, enabled && allowed.HasFlag(DriveCommands.Disconnect)),
            DriveCommand(prefix + "_Edit", CommandText.WithEllipsis(localizer[DriveStringKeys.Commands.Edit]), TrayCommand.Edit, id, enabled && allowed.HasFlag(DriveCommands.Edit)),
            DriveCommand(prefix + "_Open", localizer[DriveStringKeys.Commands.Open], TrayCommand.OpenDrive, id, allowed.HasFlag(DriveCommands.Open)),
        ];

        return new TrayMenuItem
        {
            Id = prefix,
            Kind = TrayItemKind.Drive,
            Text = text,
            DriveId = id,
            Enabled = enabled || allowed.HasFlag(DriveCommands.Open),
            Glyph = GetMark(drive),
            Children = children,
        };
    }

    private static TrayMenuItem Command(string id, string text, TrayCommand command, bool enabled) =>
        new() { Id = id, Kind = TrayItemKind.Command, Text = text, Command = command, Enabled = enabled };

    private static TrayMenuItem DriveCommand(string id, string text, TrayCommand command, Guid driveId, bool enabled) =>
        new() { Id = id, Kind = TrayItemKind.Command, Text = text, Command = command, DriveId = driveId, Enabled = enabled };

    private static TrayMenuItem Separator(string id) => new() { Id = id, Kind = TrayItemKind.Separator };
}
