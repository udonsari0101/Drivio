using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MahApps.Metro.Controls.Dialogs;
using Drivio.App.Settings;
using Drivio.Core.Transfer;
using Drivio.Localization;

namespace Drivio.App.Tools;

/// <summary>What the user chose in the export dialog. The password is confidential; <see cref="ToString"/> hides it.</summary>
/// <param name="IncludeSettings">Include the application settings.</param>
/// <param name="IncludeSecrets">Include sign-in data.</param>
/// <param name="Password">The password that protects the file; <see langword="null"/> for a plain file.</param>
internal sealed record ExportChoice(bool IncludeSettings, bool IncludeSecrets, string? Password)
{
    /// <summary>The options for the engine.</summary>
    /// <returns>The export options.</returns>
    public ExportOptions ToOptions() => new() { IncludeSettings = IncludeSettings, IncludeSecrets = IncludeSecrets, Password = Password };

    /// <summary>Hides the password.</summary>
    /// <returns>A text without the password.</returns>
    public override string ToString() => $"ExportChoice {{ IncludeSettings = {IncludeSettings}, IncludeSecrets = {IncludeSecrets}, HasPassword = {!string.IsNullOrEmpty(Password)} }}";
}

/// <summary>What the user chose in the import dialog. The password is confidential; <see cref="ToString"/> hides it.</summary>
/// <param name="Options">Mode, password and what to import.</param>
/// <param name="Preview">The engine's preview for those options (the password was right).</param>
internal sealed record ImportChoice(ImportOptions Options, ImportReport Preview);

/// <summary>A request for the import dialog.</summary>
internal sealed record ImportDialogRequest
{
    /// <summary>The file's header facts.</summary>
    public required BundleInspection Inspection { get; init; }

    /// <summary>The number of drives the user has now (for the replace choice).</summary>
    public int ExistingDriveCount { get; init; }

    /// <summary>
    /// Checks the options with the engine before the dialog closes: returns the preview, or the problem to show
    /// (a wrong password keeps the dialog open).
    /// </summary>
    public required Func<ImportOptions, Task<(ImportReport? Preview, string? Problem)>> Check { get; init; }
}

/// <summary>One drive's line of an import report.</summary>
/// <param name="Drive">The drive's name.</param>
/// <param name="Outcome">What happened to it.</param>
/// <param name="Notes">The remarks, one per line; empty for none.</param>
/// <param name="IsProblem">True for a drive that was skipped or failed.</param>
internal sealed record ImportReportLine(string Drive, string Outcome, string Notes, bool IsProblem);

/// <summary>An import report as the report dialog shows it: every text composed in the language in force.</summary>
/// <param name="Title">The dialog title.</param>
/// <param name="Summary">Imported, skipped and failed counts.</param>
/// <param name="Details">Lines about removed drives and the settings; empty for none.</param>
/// <param name="Lines">One line per drive of the file.</param>
/// <param name="UnhonouredTitle">The heading of the options that cannot be used here; empty when there are none.</param>
/// <param name="Unhonoured">The options that cannot be used here, one per line.</param>
internal sealed record ImportReportView(
    string Title,
    string Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<ImportReportLine> Lines,
    string UnhonouredTitle,
    IReadOnlyList<string> Unhonoured);

/// <summary>The dialogs of export and import. View-model first; replaced in tests.</summary>
internal interface IConfigurationDialogs
{
    /// <summary>Asks what to export and with which password.</summary>
    /// <returns>The choice; <see langword="null"/> when the user cancelled.</returns>
    Task<ExportChoice?> AskExportAsync();

    /// <summary>Asks how to import a file: password, merge or replace, settings and sign-in data.</summary>
    /// <param name="request">The file and the check of the options.</param>
    /// <returns>The choice with the engine's preview; <see langword="null"/> when the user cancelled.</returns>
    Task<ImportChoice?> AskImportAsync(ImportDialogRequest request);

    /// <summary>Shows the report of an import.</summary>
    /// <param name="report">The report.</param>
    /// <returns>A task that completes when the user closed it.</returns>
    Task ShowImportReportAsync(ImportReportView report);
}

/// <summary>The export and import dialogs over the main window.</summary>
/// <param name="host">Shows in-window dialogs.</param>
/// <param name="localizer">The texts.</param>
internal sealed class MetroConfigurationDialogs(IScreenDialogHost host, ILocalizer localizer) : IConfigurationDialogs
{
    /// <inheritdoc />
    public Task<ExportChoice?> AskExportAsync() => host.ShowAsync(settings => new ExportDialog(settings, localizer));

    /// <inheritdoc />
    public Task<ImportChoice?> AskImportAsync(ImportDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return host.ShowAsync(settings => new ImportDialog(settings, localizer, request));
    }

    /// <inheritdoc />
    public Task ShowImportReportAsync(ImportReportView report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return host.ShowAsync(settings => new ImportReportDialog(settings, localizer, report));
    }
}

/// <summary>The rules of the export dialog's entries.</summary>
internal static class ExportRules
{
    /// <summary>Checks the password entries.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="includeSecrets">Whether sign-in data is included (the password is then required).</param>
    /// <param name="password">The password; empty for none.</param>
    /// <param name="confirmation">Its repetition.</param>
    /// <returns>The problem text; <see langword="null"/> when the entries are acceptable.</returns>
    public static string? Check(ILocalizer localizer, bool includeSecrets, string? password, string? confirmation)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string? value = string.IsNullOrEmpty(password) ? null : password;
        PasswordProblem problem = BundleRules.CheckPassword(value, includeSecrets);
        if (TransferStringKeys.PasswordProblemText(problem) is { } key)
        {
            return problem switch
            {
                PasswordProblem.TooShort => localizer.Format(key, BundleFormat.MinPasswordLength),
                PasswordProblem.TooLong => localizer.Format(key, BundleFormat.MaxPasswordLength),
                _ => localizer[key],
            };
        }

        return value is not null && !string.Equals(value, confirmation ?? string.Empty, StringComparison.Ordinal)
            ? localizer[TransferStringKeys.Export.PasswordMismatch]
            : null;
    }
}

/// <summary>The export dialog: what the file contains, include the settings, include sign-in data (with its warning, which makes the password mandatory), password and its repetition.</summary>
internal sealed class ExportDialog : ScreenDialog<ExportChoice?>
{
    private readonly CheckBox _settings;
    private readonly CheckBox _secrets;
    private readonly TextBlock _warning;
    private readonly PasswordBox _password;
    private readonly PasswordBox _confirm;

    /// <summary>Creates the dialog.</summary>
    /// <param name="settings">The dialog settings.</param>
    /// <param name="localizer">The texts.</param>
    public ExportDialog(MetroDialogSettings settings, ILocalizer localizer)
        : base(settings, localizer, localizer[TransferStringKeys.Export.Title], "Dialog_Export", localizer[UiStringKeys.Transfer.ExportAction])
    {
        AddText(localizer[TransferStringKeys.Export.Description], dim: true);
        _settings = AddCheckBox(localizer[TransferStringKeys.Export.IncludeSettings], true, "Dialog_Export_Settings");
        _secrets = AddCheckBox(localizer[TransferStringKeys.Export.IncludeSecrets], false, "Dialog_Export_Secrets");
        _warning = AddText(localizer[TransferStringKeys.Export.IncludeSecretsWarning], dim: false, automationId: "Dialog_Export_SecretsWarning");
        Tint(_warning, "Warning");
        _warning.Visibility = Visibility.Collapsed;
        _secrets.Checked += (_, _) => _warning.Visibility = Visibility.Visible;
        _secrets.Unchecked += (_, _) => _warning.Visibility = Visibility.Collapsed;
        _password = AddSecretBox(localizer[TransferStringKeys.Export.Password], "Dialog_Export_Password", maxLength: BundleFormat.MaxPasswordLength);
        _confirm = AddSecretBox(localizer[TransferStringKeys.Export.PasswordConfirm], "Dialog_Export_PasswordConfirm", maxLength: BundleFormat.MaxPasswordLength);
        Loaded += (_, _) => _password.Focus();
    }

    /// <inheritdoc />
    protected override ExportChoice? CancelResult => null;

    /// <summary>Fills the dialog (tests and the self-test).</summary>
    /// <param name="choice">The choice.</param>
    internal void Fill(ExportChoice choice)
    {
        _settings.IsChecked = choice.IncludeSettings;
        _secrets.IsChecked = choice.IncludeSecrets;
        _password.Password = choice.Password ?? string.Empty;
        _confirm.Password = choice.Password ?? string.Empty;
    }

    /// <inheritdoc />
    protected override Task<(bool Done, ExportChoice? Value, string? Problem)> AcceptAsync()
    {
        bool secrets = _secrets.IsChecked == true;
        string? problem = ExportRules.Check(Localizer, secrets, _password.Password, _confirm.Password);
        return Task.FromResult<(bool, ExportChoice?, string?)>(problem is null
            ? (true, new ExportChoice(_settings.IsChecked == true, secrets, _password.Password.Length == 0 ? null : _password.Password), null)
            : (false, null, problem));
    }
}

/// <summary>
/// The import dialog: what the file holds, its password when it is protected, merge or replace (replace asks
/// again after this dialog), and whether to import the settings and the sign-in data the file carries. OK
/// asks the engine for a preview, so that a wrong password is reported here.
/// </summary>
internal sealed class ImportDialog : ScreenDialog<ImportChoice?>
{
    private readonly ImportDialogRequest _request;
    private readonly PasswordBox? _password;
    private readonly RadioButton _merge;
    private readonly RadioButton _replace;
    private readonly CheckBox? _settings;
    private readonly CheckBox? _secrets;

    /// <summary>Creates the dialog.</summary>
    /// <param name="settings">The dialog settings.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="request">The file and the check.</param>
    public ImportDialog(MetroDialogSettings settings, ILocalizer localizer, ImportDialogRequest request)
        : base(settings, localizer, localizer[TransferStringKeys.Import.Title], "Dialog_Import", localizer[UiStringKeys.Transfer.ImportAction])
    {
        _request = request;
        BundleInspection file = request.Inspection;
        AddText(
            localizer.Format(TransferStringKeys.Import.FileSummary, file.DriveCount, file.CreatedUtc?.ToLocalTime().ToString("g", localizer.Culture) ?? localizer[UiStringKeys.Common.Unknown]),
            automationId: "Dialog_Import_Summary");
        if (file.Contents.HasFlag(BundleContents.Settings))
        {
            AddText(localizer[UiStringKeys.Transfer.ImportContainsSettings], dim: true);
        }

        if (file.Contents.HasFlag(BundleContents.Secrets))
        {
            AddText(localizer[UiStringKeys.Transfer.ImportContainsSecrets], dim: true);
        }

        if (file.IsProtected)
        {
            AddText(localizer[UiStringKeys.Transfer.ImportProtected], dim: true);
            _password = AddSecretBox(localizer[TransferStringKeys.Import.Password], "Dialog_Import_Password", maxLength: BundleFormat.MaxPasswordLength);
        }

        _merge = AddRadio(localizer[TransferStringKeys.Import.ModeMerge], true, "Dialog_Import_Merge");
        _replace = AddRadio(localizer[TransferStringKeys.Import.ModeReplace], false, "Dialog_Import_Replace");
        if (file.Contents.HasFlag(BundleContents.Settings))
        {
            _settings = AddCheckBox(localizer[TransferStringKeys.Import.ImportSettings], true, "Dialog_Import_Settings");
        }

        if (file.Contents.HasFlag(BundleContents.Secrets))
        {
            _secrets = AddCheckBox(localizer[TransferStringKeys.Import.ImportSecrets], true, "Dialog_Import_Secrets");
        }

        Loaded += (_, _) => _password?.Focus();
    }

    /// <inheritdoc />
    protected override ImportChoice? CancelResult => null;

    /// <summary>Fills the dialog (tests and the self-test).</summary>
    /// <param name="options">The options.</param>
    internal void Fill(ImportOptions options)
    {
        if (_password is not null)
        {
            _password.Password = options.Password ?? string.Empty;
        }

        _replace.IsChecked = options.Mode == ImportMode.ReplaceAll;
        _merge.IsChecked = options.Mode != ImportMode.ReplaceAll;
        _settings?.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, options.ImportSettings);
        _secrets?.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, options.ImportSecrets);
    }

    /// <inheritdoc />
    protected override async Task<(bool Done, ImportChoice? Value, string? Problem)> AcceptAsync()
    {
        string? password = _password?.Password;
        if (_password is not null && string.IsNullOrEmpty(password))
        {
            return (false, null, Localizer[TransferStringKeys.Errors.PasswordRequired]);
        }

        var options = new ImportOptions
        {
            Mode = _replace.IsChecked == true ? ImportMode.ReplaceAll : ImportMode.MergeSkipDuplicates,
            Password = string.IsNullOrEmpty(password) ? null : password,
            ImportSettings = _settings?.IsChecked ?? true,
            ImportSecrets = _secrets?.IsChecked ?? true,
        };
        (ImportReport? preview, string? problem) = await _request.Check(options).ConfigureAwait(true);
        return preview is not null && problem is null ? (true, new ImportChoice(options, preview), null) : (false, null, problem);
    }

    private RadioButton AddRadio(string text, bool isChecked, string automationId)
    {
        var radio = new RadioButton { Content = text, IsChecked = isChecked, GroupName = "ImportMode", Margin = new Thickness(0, 0, 0, 6) };
        AutomationProperties.SetAutomationId(radio, automationId);
        AutomationProperties.SetName(radio, text);
        Body.Children.Add(radio);
        return radio;
    }
}

/// <summary>The report of an import: counts, removed drives and settings, one line per drive with its outcome and remarks, and the options that cannot be used here.</summary>
internal sealed class ImportReportDialog : ScreenDialog<bool>
{
    /// <summary>Creates the dialog.</summary>
    /// <param name="settings">The dialog settings.</param>
    /// <param name="localizer">The texts.</param>
    /// <param name="report">The report.</param>
    public ImportReportDialog(MetroDialogSettings settings, ILocalizer localizer, ImportReportView report)
        : base(settings, localizer, report.Title, "Dialog_ImportReport", localizer[UiStringKeys.Common.Close])
    {
        AddText(report.Summary, automationId: "Dialog_ImportReport_Summary").FontWeight = FontWeights.SemiBold;
        foreach (string detail in report.Details)
        {
            AddText(detail, dim: true);
        }

        if (report.Lines.Count > 0)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            AddRow(grid, 0, localizer[UiStringKeys.Transfer.ImportColumnDrive], localizer[UiStringKeys.Transfer.ImportColumnOutcome], localizer[UiStringKeys.Transfer.ImportColumnNote], header: true, problem: false);
            for (int index = 0; index < report.Lines.Count; index++)
            {
                ImportReportLine line = report.Lines[index];
                AddRow(grid, index + 1, line.Drive, line.Outcome, line.Notes, header: false, problem: line.IsProblem);
            }

            AutomationProperties.SetAutomationId(grid, "Dialog_ImportReport_Drives");
            Body.Children.Add(grid);
        }

        if (report.Unhonoured.Count > 0)
        {
            AddText(report.UnhonouredTitle).FontWeight = FontWeights.SemiBold;
            foreach (string line in report.Unhonoured)
            {
                AddText("• " + line, dim: true);
            }
        }
    }

    /// <inheritdoc />
    protected override bool CancelResult => false;

    /// <inheritdoc />
    protected override Task<(bool Done, bool Value, string? Problem)> AcceptAsync() => Task.FromResult<(bool, bool, string?)>((true, true, null));

    private void AddRow(Grid grid, int row, string drive, string outcome, string notes, bool header, bool problem)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] cells = [drive, outcome, notes];
        for (int column = 0; column < cells.Length; column++)
        {
            var text = new TextBlock
            {
                Text = cells[column],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 8, 2),
            };
            if (header)
            {
                // Column headers: the secondary text at the secondary size, like a table's header.
                text.FontSize = 12;
                Tint(text, "TextSecondary");
            }
            else if (problem && column == 1)
            {
                Tint(text, "Warning");
            }

            Grid.SetRow(text, row);
            Grid.SetColumn(text, column);
            grid.Children.Add(text);
        }
    }
}
