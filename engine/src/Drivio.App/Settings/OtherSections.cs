using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Hosting;
using Drivio.Core.Capabilities;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>
/// "Update": check now, download and install a verified official release for this installed app, or open the
/// release page; check automatically with its interval, include pre-releases, and show the last check time.
/// </summary>
internal sealed partial class UpdateSection : SettingsSection
{
    /// <summary>The intervals offered for automatic checks, in hours.</summary>
    public static readonly IReadOnlyList<int> IntervalChoicesHours = [1, 6, 12, 24, 48, 168, 720];

    private UpdateCheckResult? _result;
    private int _releasePreferencesRevision;

    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public UpdateSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Update, SettingsStringKeys.Sections.Update, "Update")
    {
        Intervals = BuildIntervals(24);
    }

    /// <summary>Check by itself every <see cref="IntervalHours"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableInstallOnExit))]
    public partial bool CheckAutomatically { get; set; }

    [ObservableProperty]
    public partial bool InstallOnExit { get; set; }

    public bool ShowInstallOnExit => Services.UpdateInstaller?.IsInstalledApp == true;
    public bool CanEnableInstallOnExit => CheckAutomatically && !IncludePrereleases && AutomaticUpdate.Official(FeedAddress);

    /// <summary>The intervals to choose from.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<int>> Intervals { get; private set; }

    /// <summary>Hours between two automatic checks.</summary>
    [ObservableProperty]
    public partial int IntervalHours { get; set; }

    /// <summary>Count pre-releases as newer versions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableInstallOnExit))]
    public partial bool IncludePrereleases { get; set; }

    /// <summary>The HTTPS release feed chosen by the user; empty to disable checks without an environment feed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableInstallOnExit))]
    public partial string FeedAddress { get; set; } = string.Empty;

    /// <summary>The result sentence of the last check; empty before one.</summary>
    [ObservableProperty]
    public partial string ResultText { get; private set; } = string.Empty;

    /// <summary>When the last check completed; empty when none has.</summary>
    [ObservableProperty]
    public partial string LastCheckedText { get; private set; } = string.Empty;

    /// <summary>True while a check runs.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadAndInstallCommand))]
    public partial bool IsChecking { get; private set; }

    /// <summary>True when the last check found a newer release with a download page.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenDownloadPageCommand))]
    public partial bool CanOpenDownloadPage { get; private set; }

    /// <summary>True when the currently offered version can be ignored in future automatic notices.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipVersionCommand))]
    public partial bool CanSkipVersion { get; private set; }

    /// <inheritdoc />
    public override void RefreshTexts()
    {
        Refresh(Intervals);
        RefreshAutomaticStatus();
        UpdateTexts(Editor.Current);
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        UpdateSettings update = settings.Update;
        CheckAutomatically = update.CheckAutomatically;
        Show(Intervals, update.IntervalHours, () => BuildIntervals(update.IntervalHours), list => Intervals = list, value => IntervalHours = value, nameof(IntervalHours));
        IncludePrereleases = update.IncludePrereleases;
        FeedAddress = update.FeedAddress ?? string.Empty;
        InstallOnExit = update.InstallOnExit && CanEnableInstallOnExit;
        UpdateTexts(settings);
    }

    partial void OnCheckAutomaticallyChanged(bool value)
    {
        if (!IsLoading && !value) InstallOnExit = false;
        _ = Change(settings => settings with { Update = settings.Update with
            { CheckAutomatically = value, InstallOnExit = value && settings.Update.InstallOnExit } });
    }

    partial void OnInstallOnExitChanged(bool value)
    {
        // A parent option turning this off already saves both values in the same settings change.
        if (!IsLoading && CanEnableInstallOnExit && (!value || ShowInstallOnExit))
            _ = SetInstallOnExitAsync(value);
    }

    private async Task SetInstallOnExitAsync(bool value)
    {
        SettingsChangeOutcome outcome = await Change(settings => settings with
        {
            Update = settings.Update with { InstallOnExit = value },
        }).ConfigureAwait(true);
        if (outcome == SettingsChangeOutcome.Applied && value && InstallOnExit && CanCheck())
            await CheckAsync().ConfigureAwait(true);
    }

    partial void OnIntervalHoursChanged(int value) =>
        _ = Change(settings => settings with { Update = settings.Update with { IntervalHours = value } });

    partial void OnIncludePrereleasesChanged(bool value)
    {
        InvalidateOffer();
        if (!IsLoading && value) InstallOnExit = false;
        _ = Change(settings => settings with { Update = settings.Update with
            { IncludePrereleases = value, InstallOnExit = !value && settings.Update.InstallOnExit, AvailableVersion = null } });
    }

    partial void OnFeedAddressChanged(string value)
    {
        InvalidateOffer();
        if (!IsLoading && !AutomaticUpdate.Official(value)) InstallOnExit = false;
        _ = Change(settings => settings with { Update = settings.Update with
            { FeedAddress = string.IsNullOrWhiteSpace(value) ? null : value.Trim(), AvailableVersion = null,
              InstallOnExit = AutomaticUpdate.Official(value) && settings.Update.InstallOnExit } });
    }

    private void InvalidateOffer()
    {
        _releasePreferencesRevision++;
        _result = null;
        _downloadCancellation?.Cancel();
        InstallStatusText = string.Empty;
        UpdateTexts(Editor.Current);
    }

    private bool CanCheck() => !IsChecking && !IsDownloading;

    /// <summary>Asks the release feed now.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    public async Task CheckAsync()
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        int revision = _releasePreferencesRevision;
        IsChecking = true;
        _result = null;
        CanOpenDownloadPage = CanSkipVersion = CanInstallUpdate = false;
        ResultText = Localizer[SettingsStringKeys.Update.Checking];
        try
        {
            UpdateCheckResult result = await engine.Settings.CheckForUpdateAsync(CancellationToken.None).ConfigureAwait(true);
            if (revision != _releasePreferencesRevision) return;
            _result = result;
            Logger.LogInformation("Update check: up to date {UpToDate}, latest {Latest}, failure {Failure}.", _result.IsUpToDate, _result.LatestVersion, _result.FailureKey);
            await Editor.LoadAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
        finally
        {
            IsChecking = false;
            UpdateTexts(Editor.Current);
        }
    }

    private bool CanOpenPage() => CanOpenDownloadPage;

    private bool CanSkip() => CanSkipVersion;

    /// <summary>Suppresses automatic notices for the version found by the last check.</summary>
    [RelayCommand(CanExecute = nameof(CanSkip))]
    private async Task SkipVersionAsync()
    {
        if (_result?.LatestVersion is not { } version)
            return;

        await Change(settings => settings with { Update = settings.Update with { SkippedVersion = version } }).ConfigureAwait(true);
        UpdateTexts(Editor.Current);
    }

    /// <summary>Opens the page of the newer release.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenPage))]
    private void OpenDownloadPage()
    {
        if (_result?.DownloadPage is { } page)
        {
            Services.Launcher.OpenWebPage(page);
        }
    }

    private void UpdateTexts(AppSettings settings)
    {
        LastCheckedText = settings.Update.LastCheckedUtc is { } checkedAt
            ? Localizer.Format(UiStringKeys.Settings.UpdateLastChecked, checkedAt.ToLocalTime().ToString("g", Localizer.Culture))
            : string.Empty;
        if (IsChecking)
        {
            return;
        }

        UpdateCheckResult? result = _result;
        CanOpenDownloadPage = result is { FailureKey: null, IsUpToDate: false, DownloadPage: not null };
        RefreshInstallAvailability();
        CanSkipVersion = result is { FailureKey: null, IsUpToDate: false, LatestVersion: not null }
            && !string.Equals(result.LatestVersion, settings.Update.SkippedVersion, StringComparison.Ordinal);
        ResultText = result switch
        {
            null => string.Empty,
            { FailureKey: { } failure } => Localizer[failure],
            { IsUpToDate: true } => Localizer[SettingsStringKeys.Update.UpToDate],
            _ => Localizer.Format(
                SettingsStringKeys.Update.Available,
                result.LatestVersion ?? string.Empty,
                result.ReleaseDate?.ToLocalTime().ToString("d", Localizer.Culture) ?? Localizer[UiStringKeys.Common.Unknown]),
        };
    }

    private IReadOnlyList<Choice<int>> BuildIntervals(int current) =>
    [
        .. IntervalChoicesHours.Append(current).Where(hours => hours > 0).Distinct().Order()
            .Select(hours => new Choice<int>(hours, l => DurationText.Format(l, hours * 3_600, SettingsStringKeys.Durations.Off), Localizer)),
    ];
}

/// <summary>
/// "Quick copy, move and delete": use the File Explorer integration, operations at the same time, who handles
/// copy, move and delete inside a drive, and what happens when a name is taken (preselected for new drives).
/// Shown when this build and machine have the integration.
/// </summary>
internal sealed partial class QuickOperationsSection : SettingsSection
{
    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public QuickOperationsSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.QuickOperations, SettingsStringKeys.Sections.QuickOperations, "QuickOps")
    {
        Parallelisms =
        [
            .. Enumerable.Range(QuickOperationSettings.MinParallelism, QuickOperationSettings.MaxParallelism - QuickOperationSettings.MinParallelism + 1)
                .Select(count => new Choice<int>(count, l => count.ToString(l.Culture), services.Localizer)),
        ];
        Actions = [.. Enum.GetValues<QuickOperationDefaultAction>().Select(action => new Choice<QuickOperationDefaultAction>(action, l => l[SettingsStringKeys.DefaultActionLabel(action)], services.Localizer))];
        Conflicts = [.. QuickOperationSettings.ConflictChoices.Select(policy => new Choice<QuickOperationConflictPolicy>(policy, l => l[SettingsStringKeys.ConflictPolicyLabel(policy)], services.Localizer))];
    }

    /// <summary>True when the integration exists in this build and on this machine.</summary>
    public bool IsAvailable => (Services.Session.Status.Facts.Features & EngineFeatures.QuickOperations) != 0;

    /// <inheritdoc />
    public override bool IsShown => IsAvailable;

    /// <summary>Use the File Explorer integration.</summary>
    [ObservableProperty]
    public partial bool Enabled { get; set; }

    /// <summary>The counts to choose from.</summary>
    public IReadOnlyList<Choice<int>> Parallelisms { get; }

    /// <summary>Items one operation processes at the same time.</summary>
    [ObservableProperty]
    public partial int Parallelism { get; set; }

    /// <summary>The default actions to choose from.</summary>
    public IReadOnlyList<Choice<QuickOperationDefaultAction>> Actions { get; }

    /// <summary>Who handles copy, move and delete inside a drive.</summary>
    [ObservableProperty]
    public partial QuickOperationDefaultAction DefaultAction { get; set; }

    /// <summary>The conflict policies to choose from.</summary>
    public IReadOnlyList<Choice<QuickOperationConflictPolicy>> Conflicts { get; }

    /// <summary>What happens when the target name exists (preselected for new drives).</summary>
    [ObservableProperty]
    public partial QuickOperationConflictPolicy ConflictPolicy { get; set; }

    /// <inheritdoc />
    public override void RefreshTexts()
    {
        Refresh(Parallelisms);
        Refresh(Actions);
        Refresh(Conflicts);
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        QuickOperationSettings quick = settings.QuickOperations;
        Enabled = quick.Enabled;
        Parallelism = Math.Clamp(quick.Parallelism, QuickOperationSettings.MinParallelism, QuickOperationSettings.MaxParallelism);
        DefaultAction = quick.DefaultAction;
        ConflictPolicy = quick.ConflictPolicy;
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(IsShown));
    }

    partial void OnEnabledChanged(bool value) =>
        _ = Change(settings => settings with { QuickOperations = settings.QuickOperations with { Enabled = value } });

    partial void OnParallelismChanged(int value) =>
        _ = Change(settings => settings with { QuickOperations = settings.QuickOperations with { Parallelism = value } });

    partial void OnDefaultActionChanged(QuickOperationDefaultAction value) =>
        _ = Change(settings => settings with { QuickOperations = settings.QuickOperations with { DefaultAction = value } });

    partial void OnConflictPolicyChanged(QuickOperationConflictPolicy value) =>
        _ = Change(settings => settings with { QuickOperations = settings.QuickOperations with { ConflictPolicy = value } });
}

/// <summary>"Diagnostics": how much is logged, masking of hosts, accounts and paths, and the log folder.</summary>
internal sealed partial class DiagnosticsSection : SettingsSection
{
    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public DiagnosticsSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Logging, SettingsStringKeys.Sections.Diagnostics, "Diagnostics")
    {
        Levels = [.. Enum.GetValues<AppLogLevel>().Select(level => new Choice<AppLogLevel>(level, l => l[SettingsStringKeys.LogLevelLabel(level)], services.Localizer))];
    }

    /// <summary>The levels to choose from.</summary>
    public IReadOnlyList<Choice<AppLogLevel>> Levels { get; }

    /// <summary>How much is logged.</summary>
    [ObservableProperty]
    public partial AppLogLevel Level { get; set; }

    /// <summary>Mask hosts, accounts and paths in log files.</summary>
    [ObservableProperty]
    public partial bool RedactSensitiveData { get; set; }

    /// <summary>The folder of the log files.</summary>
    public string LogFolder => Services.Environment.Paths.LogsDirectory;

    /// <inheritdoc />
    public override void RefreshTexts() => Refresh(Levels);

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        Level = settings.Logging.Level;
        RedactSensitiveData = settings.Logging.RedactSensitiveData;
    }

    partial void OnLevelChanged(AppLogLevel value) =>
        _ = Change(settings => settings with { Logging = settings.Logging with { Level = value } });

    partial void OnRedactSensitiveDataChanged(bool value) =>
        _ = Change(settings => settings with { Logging = settings.Logging with { RedactSensitiveData = value } });

    /// <summary>Opens the log folder in File Explorer.</summary>
    [RelayCommand]
    private void OpenLogFolder() => Services.Launcher.OpenFolder(LogFolder);
}

/// <summary>
/// The about block at the end of the page: product and version, the engine's version, the state of the
/// file-system driver, the data folder, and the open-source components the product is built with and their
/// licences.
/// </summary>
internal sealed partial class AboutSection : SettingsSection
{
    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public AboutSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.None, SettingsStringKeys.Tools.About, "About")
    {
        Update();
    }

    /// <summary>The product's name.</summary>
    public string ProductName => AppEnvironment.ProductName;

    /// <summary>"Version x".</summary>
    [ObservableProperty]
    public partial string VersionText { get; private set; } = string.Empty;

    /// <summary>"Engine version x"; empty before the engine answered.</summary>
    [ObservableProperty]
    public partial string EngineVersionText { get; private set; } = string.Empty;

    /// <summary>"File-system driver: state (version x)".</summary>
    [ObservableProperty]
    public partial string DriverText { get; private set; } = string.Empty;

    /// <summary>The folder where the product keeps its data.</summary>
    public string DataFolder => Services.Environment.Paths.DataRoot;

    /// <summary>The open-source components with their licences.</summary>
    public IReadOnlyList<OpenSourceComponent> Components => OpenSourceComponents.All;

    /// <summary>Drivio's own entry above the components: its name and version ("Drivio 1.2.3").</summary>
    [ObservableProperty]
    public partial string ProductEntryText { get; private set; } = string.Empty;

    /// <summary>Drivio's copyright line (<see cref="DrivioLicense.CopyrightLine"/>); never translated.</summary>
    public string CopyrightText => DrivioLicense.CopyrightLine;

    /// <summary>"Licensed under the GNU General Public License, version 3 (GPL-3.0-only)".</summary>
    [ObservableProperty]
    public partial string LicenseText { get; private set; } = string.Empty;

    /// <summary>"This program comes with ABSOLUTELY NO WARRANTY."</summary>
    [ObservableProperty]
    public partial string WarrantyText { get; private set; } = string.Empty;

    /// <summary>Where the licence text opens (<see cref="DrivioLicense.LicenseUri"/>).</summary>
    public Uri LicenseUri => DrivioLicense.LicenseUri;

    /// <inheritdoc />
    public override void RefreshTexts() => Update();

    /// <summary>Recomputes the lines (the engine's status changed).</summary>
    public void Update()
    {
        VersionText = Localizer.Format(SettingsStringKeys.About.Version, Services.Environment.ProductVersion);
        ProductEntryText = DrivioLicense.EntryTitle(Services.Environment.ProductVersion);
        LicenseText = Localizer[UiStringKeys.About.LicenseNotice];
        WarrantyText = Localizer[UiStringKeys.About.NoWarranty];
        EngineVersionText = Services.Session.Info is { } info ? Localizer.Format(UiStringKeys.About.EngineVersion, info.ProductVersion) : string.Empty;
        DriverText = DescribeDriver(Localizer, Services.Session.Status.Facts);
    }

    /// <summary>The driver line.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="facts">The machine facts.</param>
    /// <returns>The line.</returns>
    public static string DescribeDriver(ILocalizer localizer, MachineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(facts);
        string state = localizer[facts.Driver switch
        {
            DriverState.Ready => UiStringKeys.About.DriverStateReady,
            DriverState.NotInstalled => UiStringKeys.About.DriverStateMissing,
            DriverState.VersionUnsupported => UiStringKeys.About.DriverStateOutdated,
            DriverState.RebootRequired => UiStringKeys.About.DriverStateReboot,
            _ => UiStringKeys.About.DriverStateUnusable,
        }];
        return localizer.Format(SettingsStringKeys.About.Driver, state, facts.DriverVersion?.ToString() ?? localizer[UiStringKeys.Common.Unknown]);
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings) => Update();

    /// <summary>Opens the data folder in File Explorer.</summary>
    [RelayCommand]
    private void OpenDataFolder() => Services.Launcher.OpenFolder(DataFolder);

    /// <summary>Opens the text of Drivio's licence, the GNU General Public License version 3, in the browser.</summary>
    [RelayCommand]
    private void OpenLicense() => Services.Launcher.OpenWebPage(DrivioLicense.LicenseUri);

    /// <summary>Opens the project page of a component.</summary>
    /// <param name="component">The component.</param>
    [RelayCommand]
    private void OpenComponent(OpenSourceComponent? component)
    {
        if (component?.ProjectUri is { } uri)
        {
            Services.Launcher.OpenWebPage(uri);
        }
    }
}

/// <summary>
/// Drivio's own licence entry, the "appropriate legal notices" of GPLv3 section 5(d): shown in the about block
/// of the settings above the open-source components and in the about message. The copyright line and the
/// licence's identifier are never translated, so that no language file can change the notice; the licence
/// sentence and the disclaimer of warranty are texts of the language package.
/// </summary>
internal static class DrivioLicense
{
    /// <summary>Drivio's copyright line.</summary>
    public const string CopyrightLine = "Copyright (C) 2026 udonsari0101";

    /// <summary>The SPDX identifier of Drivio's licence.</summary>
    public const string SpdxId = "GPL-3.0-only";

    /// <summary>The text of the GNU General Public License, version 3, at its publisher (the licence link of the about block).</summary>
    public static Uri LicenseUri { get; } = new("https://www.gnu.org/licenses/gpl-3.0.html");

    /// <summary>The first line of the entry: the product's name and version.</summary>
    /// <param name="productVersion">The version.</param>
    /// <returns>"Drivio 1.2.3".</returns>
    public static string EntryTitle(string productVersion) => AppEnvironment.ProductName + " " + productVersion;

    /// <summary>The lines of the entry as the about message writes them: name and version, copyright, licence with its address, disclaimer.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="productVersion">The version.</param>
    /// <returns>The lines, in order.</returns>
    public static IReadOnlyList<string> Lines(ILocalizer localizer, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return
        [
            EntryTitle(productVersion),
            CopyrightLine,
            localizer[UiStringKeys.About.LicenseNotice] + " - " + LicenseUri.AbsoluteUri,
            localizer[UiStringKeys.About.NoWarranty],
        ];
    }
}

/// <summary>An open-source component the product ships with.</summary>
/// <param name="Name">The component's name. Not translated.</param>
/// <param name="License">The licence, as an SPDX identifier or expression. Not translated.</param>
/// <param name="ProjectUri">The component's public project page.</param>
/// <param name="Notice">A notice the component's licence asks the user interface to show word for word; <see langword="null"/> for none. Not translated.</param>
internal sealed record OpenSourceComponent(string Name, string License, Uri ProjectUri, string? Notice = null)
{
    /// <summary>The line shown: name and licence.</summary>
    public string Text => Name + " - " + License;

    /// <summary>The line with the notice, when the component has one: what the about message and the screen reader show.</summary>
    public string FullText => Notice is null ? Text : Text + " (" + Notice + ")";

    /// <summary>What a screen reader announces for the entry (never the record's generated text).</summary>
    /// <returns><see cref="FullText"/>.</returns>
    public override string ToString() => FullText;
}

/// <summary>
/// The open-source components of the product, in step with <c>THIRD-PARTY-NOTICES.md</c>: the runtime, the driver
/// and the packages the shipped executables carry. Components that are not distributed (test-only packages, the
/// test kit, build-time analyzers) are not listed. Licences are SPDX expressions; an exception that is not on the
/// SPDX list is written with the SPDX <c>AdditionRef-</c> form, as the notices file writes it.
/// </summary>
internal static class OpenSourceComponents
{
    /// <summary>
    /// The notice the WinFsp FLOSS exception asks the user interface to show, together with a link to the WinFsp
    /// repository (the component's project page). Whether the product meets the exception's other conditions is a
    /// decision of the product owner (see <c>THIRD-PARTY-NOTICES.md</c>).
    /// </summary>
    public const string WinFspNotice = "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos";

    /// <summary>Every component, by name.</summary>
    public static IReadOnlyList<OpenSourceComponent> All { get; } =
    [
        new(".NET", "MIT", new Uri("https://github.com/dotnet/runtime")),
        new("AWS SDK for .NET (S3)", "Apache-2.0", new Uri("https://github.com/aws/aws-sdk-net")),
        new("BouncyCastle.Cryptography", "MIT", new Uri("https://github.com/bcgit/bc-csharp")),
        new("CommunityToolkit.Mvvm", "MIT", new Uri("https://github.com/CommunityToolkit/dotnet")),
        new("ControlzEx", "MIT", new Uri("https://github.com/ControlzEx/ControlzEx")),
        new("FluentFTP", "MIT", new Uri("https://github.com/robinrodricks/FluentFTP")),
        new("MahApps.Metro", "MIT", new Uri("https://github.com/MahApps/MahApps.Metro")),
        new("Microsoft.Extensions", "MIT", new Uri("https://github.com/dotnet/runtime")),
        new("Microsoft.Xaml.Behaviors.Wpf", "MIT", new Uri("https://github.com/microsoft/XamlBehaviorsWpf")),
        new("Serilog", "Apache-2.0", new Uri("https://github.com/serilog/serilog")),
        new("SSH.NET", "MIT", new Uri("https://github.com/sshnet/SSH.NET")),
        new("WinFsp", "GPL-3.0-only WITH AdditionRef-WinFsp-FLOSS-exception", new Uri("https://github.com/winfsp/winfsp"), WinFspNotice),
    ];
}
