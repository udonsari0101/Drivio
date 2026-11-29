using System.Windows.Controls;
using MahApps.Metro.Controls.Dialogs;
using Drivio.App.Settings;
using Drivio.Core.Security;
using Drivio.Localization;

namespace Drivio.App.Lock;

/// <summary>What a PIN dialog is for.</summary>
internal enum PinDialogMode
{
    /// <summary>Set the first PIN: new PIN and its repetition.</summary>
    Setup = 0,

    /// <summary>Change the PIN: current PIN, new PIN and its repetition.</summary>
    Change = 1,

    /// <summary>Remove the PIN: current PIN only.</summary>
    Remove = 2,
}

/// <summary>What the user typed into a PIN dialog. Confidential: never logged; <see cref="ToString"/> hides it.</summary>
/// <param name="Current">The current PIN (change and remove); <see langword="null"/> for the set-up.</param>
/// <param name="New">The new PIN (set-up and change); <see langword="null"/> for the removal.</param>
/// <param name="Confirmation">The repetition of the new PIN; <see langword="null"/> for the removal.</param>
internal sealed record PinEntry(string? Current, string? New, string? Confirmation)
{
    /// <summary>Hides the PINs.</summary>
    /// <returns>A text without the PINs.</returns>
    public override string ToString() => "PinEntry { (hidden) }";
}

/// <summary>A request for a PIN dialog.</summary>
internal sealed record PinDialogRequest
{
    /// <summary>What the dialog is for.</summary>
    public required PinDialogMode Mode { get; init; }

    /// <summary>
    /// Carries the entry out when the user pressed OK and the entry has the required form: returns
    /// <see langword="null"/> when it was done (the dialog closes), or the text of the problem (the dialog stays
    /// open and shows it, for example "the current PIN is wrong").
    /// </summary>
    public required Func<PinEntry, Task<string?>> Submit { get; init; }
}

/// <summary>The PIN set-up, change and removal dialogs. View-model first; replaced in tests.</summary>
internal interface IPinDialogs
{
    /// <summary>Shows a PIN dialog until the entry was carried out or the user cancelled.</summary>
    /// <param name="request">What to ask.</param>
    /// <returns><see langword="true"/> when <see cref="PinDialogRequest.Submit"/> succeeded; <see langword="false"/> when the user cancelled.</returns>
    Task<bool> ShowAsync(PinDialogRequest request);
}

/// <summary>The rules every PIN dialog applies before it submits: the form of each entry and the match of the repetition.</summary>
internal static class PinEntryRules
{
    /// <summary>Checks an entry.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="mode">What the dialog is for.</param>
    /// <param name="entry">The entry.</param>
    /// <returns>The text of the first problem; <see langword="null"/> when the entry may be submitted.</returns>
    public static string? Check(ILocalizer localizer, PinDialogMode mode, PinEntry entry)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(entry);
        if (mode != PinDialogMode.Setup && PinPolicy.Check(entry.Current) is var current && current != PinProblem.None)
        {
            return Describe(localizer, current);
        }

        if (mode == PinDialogMode.Remove)
        {
            return null;
        }

        PinProblem problem = PinPolicy.Check(entry.New, entry.Confirmation);
        return problem == PinProblem.None ? null : Describe(localizer, problem);
    }

    /// <summary>The text of a PIN defect, with the limits it names.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="problem">The defect.</param>
    /// <returns>The text.</returns>
    public static string Describe(ILocalizer localizer, PinProblem problem)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string key = SecurityStringKeys.PinProblemMessage(problem);
        return problem switch
        {
            PinProblem.TooShort => localizer.Format(key, PinPolicy.MinLength),
            PinProblem.TooLong => localizer.Format(key, PinPolicy.MaxLength),
            _ => localizer[key],
        };
    }

    /// <summary>The text of the PIN rules.</summary>
    /// <param name="localizer">The texts.</param>
    /// <returns>For example "A PIN has 4 to 12 digits."</returns>
    public static string Rules(ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return localizer.Format(SecurityStringKeys.Pin.Rules, PinPolicy.MinLength, PinPolicy.MaxLength);
    }
}

/// <summary>The PIN dialogs over the main window.</summary>
/// <param name="host">Shows in-window dialogs.</param>
/// <param name="localizer">The texts.</param>
internal sealed class MetroPinDialogs(IScreenDialogHost host, ILocalizer localizer) : IPinDialogs
{
    /// <inheritdoc />
    public Task<bool> ShowAsync(PinDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return host.ShowAsync(settings => new PinSetupDialog(settings, localizer, request));
    }
}

/// <summary>
/// The PIN dialog: an introduction, the PIN rules, the current PIN (change and removal), the new PIN and its
/// repetition (set-up and change), the warning that a forgotten PIN cannot be recovered, a problem line, OK
/// and Cancel. Only digits can be typed. OK checks the form, then submits; a problem keeps the dialog open.
/// </summary>
internal sealed class PinSetupDialog : ScreenDialog<bool>
{
    private readonly PinDialogRequest _request;
    private readonly PasswordBox? _current;
    private readonly PasswordBox? _new;
    private readonly PasswordBox? _confirm;

    /// <summary>Creates the dialog.</summary>
    /// <param name="settings">The dialog settings.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="request">What to ask.</param>
    public PinSetupDialog(MetroDialogSettings settings, ILocalizer localizer, PinDialogRequest request)
        : base(settings, localizer, TitleOf(localizer, request.Mode), "Dialog_PinSetup")
    {
        _request = request;
        AddText(localizer[request.Mode switch
        {
            PinDialogMode.Change => UiStringKeys.Pin.ChangeText,
            PinDialogMode.Remove => UiStringKeys.Pin.RemoveText,
            _ => UiStringKeys.Pin.SetupText,
        }]);
        if (request.Mode != PinDialogMode.Remove)
        {
            AddText(PinEntryRules.Rules(localizer), dim: true, automationId: "Dialog_PinSetup_Rules");
        }

        if (request.Mode != PinDialogMode.Setup)
        {
            _current = AddSecretBox(localizer[SecurityStringKeys.Pin.Current], "Dialog_PinSetup_Current", digitsOnly: true, maxLength: PinPolicy.MaxLength);
        }

        if (request.Mode != PinDialogMode.Remove)
        {
            _new = AddSecretBox(localizer[SecurityStringKeys.Pin.New], "Dialog_PinSetup_New", digitsOnly: true, maxLength: PinPolicy.MaxLength);
            _confirm = AddSecretBox(localizer[SecurityStringKeys.Pin.Confirm], "Dialog_PinSetup_Confirm", digitsOnly: true, maxLength: PinPolicy.MaxLength);
            AddText(localizer[SecurityStringKeys.Pin.NoRecovery], dim: true, automationId: "Dialog_PinSetup_Warning");
        }

        Loaded += (_, _) => (_current ?? _new)?.Focus();
    }

    /// <inheritdoc />
    protected override bool CancelResult => false;

    /// <summary>Fills the boxes (self-test and tests).</summary>
    /// <param name="entry">The entry.</param>
    internal void Fill(PinEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_current is not null)
        {
            _current.Password = entry.Current ?? string.Empty;
        }

        if (_new is not null)
        {
            _new.Password = entry.New ?? string.Empty;
        }

        if (_confirm is not null)
        {
            _confirm.Password = entry.Confirmation ?? string.Empty;
        }
    }

    /// <inheritdoc />
    protected override async Task<(bool Done, bool Value, string? Problem)> AcceptAsync()
    {
        var entry = new PinEntry(_current?.Password, _new?.Password, _confirm?.Password);
        string? problem = PinEntryRules.Check(Localizer, _request.Mode, entry);
        if (problem is not null)
        {
            return (false, false, problem);
        }

        problem = await _request.Submit(entry).ConfigureAwait(true);
        return problem is null ? (true, true, null) : (false, false, problem);
    }

    private static string TitleOf(ILocalizer localizer, PinDialogMode mode) => localizer[mode switch
    {
        PinDialogMode.Change => SecurityStringKeys.Pin.ChangeTitle,
        PinDialogMode.Remove => SecurityStringKeys.Pin.RemoveTitle,
        _ => SecurityStringKeys.Pin.SetupTitle,
    }];
}
