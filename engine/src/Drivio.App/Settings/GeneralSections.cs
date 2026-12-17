using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Engine;
using Drivio.Core.Settings;
using Drivio.Engine.Platform;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>
/// "General": start with Windows (with the button that opens the Windows start-up apps page and the hint when
/// Windows switched the entry off), open File Explorer when a drive connects, storage icons on connected drives.
/// </summary>
internal sealed partial class GeneralSection : SettingsSection
{
    private bool _startPreference;

    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public GeneralSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.General, SettingsStringKeys.Sections.General, "General")
    {
    }

    /// <summary>"Start with Windows", as Windows will do it: off when the preference is off or Windows switched the entry off.</summary>
    [ObservableProperty]
    public partial bool StartWithWindows { get; set; }

    /// <summary>True when the start-up entry exists but the user switched it off in the Windows start-up apps list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLogonTaskDisabled))]
    [NotifyPropertyChangedFor(nameof(IsRunDisabled))]
    public partial bool IsStartupDisabledInWindows { get; private set; }

    public bool CanSelectLogonTask => Services.UpdateInstaller?.IsInstalledApp == true;

    public bool IsLogonTaskDisabled => IsStartupDisabledInWindows && UsesLogonTask;
    public bool IsRunDisabled => IsStartupDisabledInWindows && !UsesLogonTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLogonTaskDisabled))]
    [NotifyPropertyChangedFor(nameof(IsRunDisabled))]
    public partial bool UsesLogonTask { get; private set; }

    [ObservableProperty]
    public partial bool LogonTaskFailed { get; private set; }

    [ObservableProperty]
    public partial bool CanChangeStartup { get; private set; } = true;

    [RelayCommand]
    private async Task ToggleLogonTaskAsync()
    {
        if (!CanSelectLogonTask || !StartWithWindows)
            return;
        CanChangeStartup = false;
        LogonTaskFailed = false;
        try
        {
            bool next = !UsesLogonTask;
            await Task.Run(() => RegistryAutostartRegistration.ForCurrentInstallation().UseLogonTask(next)).ConfigureAwait(true);
            UsesLogonTask = next;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            Logger.LogWarning(ex, "The Windows sign-in method could not be changed.");
            LogonTaskFailed = true;
            OnPropertyChanged(nameof(UsesLogonTask));
        }
        finally
        {
            CanChangeStartup = true;
        }
    }

    /// <summary>Open File Explorer at the drive after the user connected it.</summary>
    [ObservableProperty]
    public partial bool OpenFileManagerOnConnect { get; set; }

    /// <summary>Also open File Explorer after an automatic connection when opening it on connect is enabled.</summary>
    [ObservableProperty]
    public partial bool OpenFileManagerOnAutomaticConnect { get; set; }

    /// <summary>Give connected drives the icon of their storage.</summary>
    [ObservableProperty]
    public partial bool UseStorageDriveIcons { get; set; }

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await RefreshAutostartAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Reads the effective start-up state again (it can be changed in Windows at any time).</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A task.</returns>
    public async Task RefreshAutostartAsync(CancellationToken cancellationToken)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            AutostartState state = await engine.Settings.GetAutostartStateAsync(cancellationToken).ConfigureAwait(true);
            UsesLogonTask = CanSelectLogonTask && RegistryAutostartRegistration.ForCurrentInstallation().UsesLogonTask;
            IsStartupDisabledInWindows = state == AutostartState.DisabledInWindows;
            Load(Editor.Current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Logger.LogWarning(ex, "The Windows sign-in method could not be read.");
            LogonTaskFailed = true;
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        _startPreference = settings.General.StartWithWindows;
        StartWithWindows = _startPreference && !IsStartupDisabledInWindows;
        OpenFileManagerOnConnect = settings.General.OpenFileManagerOnConnect;
        OpenFileManagerOnAutomaticConnect = settings.General.OpenFileManagerOnAutomaticConnect;
        UseStorageDriveIcons = settings.General.UseStorageDriveIcons;
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (IsLoading)
        {
            return;
        }

        _ = ApplyStartAsync(value);
    }

    partial void OnOpenFileManagerOnConnectChanged(bool value) =>
        _ = Change(settings => settings with { General = settings.General with { OpenFileManagerOnConnect = value } });

    partial void OnOpenFileManagerOnAutomaticConnectChanged(bool value) =>
        _ = Change(settings => settings with { General = settings.General with { OpenFileManagerOnAutomaticConnect = value } });

    partial void OnUseStorageDriveIconsChanged(bool value) =>
        _ = Change(settings => settings with { General = settings.General with { UseStorageDriveIcons = value } });

    /// <summary>Opens the Windows start-up apps page, where the entry can be switched on again.</summary>
    [RelayCommand]
    private void OpenStartupApps() => Services.Launcher.OpenStartupApps();

    private async Task ApplyStartAsync(bool value)
    {
        SettingsChangeOutcome outcome = await Change(settings => settings with { General = settings.General with { StartWithWindows = value } }).ConfigureAwait(true);
        if (outcome == SettingsChangeOutcome.Applied)
        {
            await RefreshAutostartAsync(CancellationToken.None).ConfigureAwait(true);
        }
    }
}

/// <summary>"Browser": the browser that opens sign-in pages (the system default or an installed one, with its version) and the private window.</summary>
internal sealed partial class BrowserSection : SettingsSection
{
    private IReadOnlyList<InstalledBrowser> _installed = [];

    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public BrowserSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Browser, SettingsStringKeys.Sections.Browser, "Browser")
    {
        Browsers = [new Choice<string>(BrowserSettings.DefaultBrowserId, l => l[SettingsStringKeys.Browser.SystemDefault], services.Localizer)];
    }

    /// <summary>The browsers to choose from: the system default first, then the installed ones.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<string>> Browsers { get; private set; }

    /// <summary>The id of the chosen browser.</summary>
    [ObservableProperty]
    public partial string BrowserId { get; set; } = BrowserSettings.DefaultBrowserId;

    /// <summary>Open the sign-in page in a private window.</summary>
    [ObservableProperty]
    public partial bool UsePrivateWindow { get; set; }

    /// <summary>True when the private window is asked for but the chosen browser has no known switch for it.</summary>
    [ObservableProperty]
    public partial bool IsPrivateNotSupported { get; private set; }

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            _installed = await engine.Settings.GetInstalledBrowsersAsync(cancellationToken).ConfigureAwait(true);
            Load(Editor.Current);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <inheritdoc />
    public override void RefreshTexts() => Refresh(Browsers);

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        string stored = settings.Browser.BrowserId;
        var choices = new List<Choice<string>>
        {
            new(BrowserSettings.DefaultBrowserId, l => l[SettingsStringKeys.Browser.SystemDefault], Localizer),
        };
        foreach (InstalledBrowser browser in _installed)
        {
            choices.Add(new Choice<string>(
                browser.Id,
                l => browser.Version is { Length: > 0 } version ? l.Format(UiStringKeys.Common.NameWithDetail, browser.Name, version) : browser.Name,
                Localizer));
        }

        if (!choices.Any(choice => string.Equals(choice.Value, stored, StringComparison.Ordinal)))
        {
            // The stored browser is no longer installed: the system default is used, the stored value is kept.
            choices.Add(new Choice<string>(stored, l => l.Format(UiStringKeys.Common.NameWithDetail, stored, l[UiStringKeys.Common.NotAvailable]), Localizer));
        }

        bool same = Browsers.Select(choice => choice.Value).SequenceEqual(choices.Select(choice => choice.Value), StringComparer.Ordinal);
        if (!same)
        {
            Browsers = choices;
        }

        BrowserId = stored;
        if (!same)
        {
            OnPropertyChanged(nameof(BrowserId));
        }
        UsePrivateWindow = settings.Browser.UsePrivateWindow;
        UpdateHint();
    }

    partial void OnBrowserIdChanged(string value)
    {
        UpdateHint();
        if (value is not null)
        {
            _ = Change(settings => settings with { Browser = settings.Browser with { BrowserId = value } });
        }
    }

    partial void OnUsePrivateWindowChanged(bool value)
    {
        UpdateHint();
        _ = Change(settings => settings with { Browser = settings.Browser with { UsePrivateWindow = value } });
    }

    private void UpdateHint()
    {
        InstalledBrowser? browser = Drivio.Engine.Platform.BrowserSignInLaunch.Select(BrowserId, UsePrivateWindow, _installed);
        IsPrivateNotSupported = UsePrivateWindow && !Drivio.Engine.Platform.BrowserSignInLaunch.CanOpenPrivateWindow(browser);
    }
}

/// <summary>
/// "Language and appearance": the interface language (Windows' or a built-in one), the user's own language file with
/// load, reload and stop, the problems found in it, and the interface font with "built-in". Each applies at
/// once through the engine, which announces it to every window and the notification-area menu.
/// </summary>
internal sealed partial class LanguageSection : SettingsSection
{
    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    public LanguageSection(SettingsServices services, SettingsEditor editor)
        : base(services, editor, SettingsSections.Language | SettingsSections.Appearance, SettingsStringKeys.Sections.Language, "Language")
    {
        Languages = BuildLanguages(services.Localizer.AvailableLanguages);
        Fonts = [new Choice<string>(string.Empty, l => l[SettingsStringKeys.Appearance.FontBuiltIn], services.Localizer)];
        Themes = [.. Enum.GetValues<AppTheme>().Select(theme =>
            new Choice<AppTheme>(theme, l => l[SettingsStringKeys.ThemeLabel(theme)], services.Localizer))];
    }

    /// <summary>The languages: "same as Windows" (empty value) first, then the built-in ones in their own names.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<string>> Languages { get; private set; }

    /// <summary>The chosen language; empty to follow Windows.</summary>
    [ObservableProperty]
    public partial string Language { get; set; } = string.Empty;

    /// <summary>The font families: "built-in" (empty value) first, then the installed families.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Choice<string>> Fonts { get; private set; }

    /// <summary>The chosen font family; empty for the built-in font.</summary>
    [ObservableProperty]
    public partial string Font { get; set; } = string.Empty;

    /// <summary>The offered application color schemes.</summary>
    public IReadOnlyList<Choice<AppTheme>> Themes { get; }

    /// <summary>The selected color scheme.</summary>
    [ObservableProperty]
    public partial AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>The state line of the language file.</summary>
    [ObservableProperty]
    public partial string LanguageFileText { get; private set; } = string.Empty;

    /// <summary>The line about ignored entries of the language file; empty when none were ignored.</summary>
    [ObservableProperty]
    public partial string LanguageFileIgnoredText { get; private set; } = string.Empty;

    /// <summary>True when a language file is configured (reload and stop are possible).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReloadLanguageFileCommand), nameof(RemoveLanguageFileCommand))]
    public partial bool HasLanguageFile { get; private set; }

    /// <summary>True when the last read of the language file found problems that can be listed.</summary>
    [ObservableProperty]
    public partial bool HasLanguageFileProblems { get; private set; }

    /// <inheritdoc />
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        Fonts =
        [
            new Choice<string>(string.Empty, l => l[SettingsStringKeys.Appearance.FontBuiltIn], Localizer),
            .. Services.Fonts.GetFamilies().Select(family => new Choice<string>(family, _ => family, Localizer)),
        ];
        if (Editor.Engine is { } engine)
        {
            try
            {
                IReadOnlyList<LanguageInfo> languages = await engine.Settings.GetLanguagesAsync(cancellationToken).ConfigureAwait(true);
                Languages = BuildLanguages(languages);
            }
            catch (EngineException exception)
            {
                Editor.ReportUnreachable(exception);
            }
        }

        Load(Editor.Current);

        // Both lists were replaced: announce the values again so that the lists select them among the new entries.
        OnPropertyChanged(nameof(Language));
        OnPropertyChanged(nameof(Font));
    }

    /// <inheritdoc />
    public override void RefreshTexts()
    {
        Refresh(Languages);
        Refresh(Fonts);
        Refresh(Themes);
        UpdateFileText();
    }

    /// <summary>Shows the language file state again (the engine announced a new presentation).</summary>
    public void OnPresentationChanged() => UpdateFileText();

    /// <inheritdoc />
    protected override void OnLoad(AppSettings settings)
    {
        string language = settings.Language.Language ?? string.Empty;
        bool languageOffered = Languages.Any(choice => string.Equals(choice.Value, language, StringComparison.OrdinalIgnoreCase));
        if (!languageOffered)
        {
            Languages = [.. Languages, new Choice<string>(language, _ => language, Localizer)];
        }

        Language = Languages.First(choice => string.Equals(choice.Value, language, StringComparison.OrdinalIgnoreCase)).Value;
        if (!languageOffered)
        {
            OnPropertyChanged(nameof(Language));
        }

        string font = settings.Appearance.FontFamily ?? string.Empty;
        bool fontOffered = Fonts.Any(choice => string.Equals(choice.Value, font, StringComparison.OrdinalIgnoreCase));
        if (!fontOffered)
        {
            // A family that is not installed is shown as stored; the built-in font is used meanwhile.
            Fonts = [.. Fonts, new Choice<string>(font, l => l.Format(UiStringKeys.Common.NameWithDetail, font, l[UiStringKeys.Common.NotAvailable]), Localizer)];
        }

        Font = Fonts.First(choice => string.Equals(choice.Value, font, StringComparison.OrdinalIgnoreCase)).Value;
        Theme = settings.Appearance.Theme;
        if (!fontOffered)
        {
            OnPropertyChanged(nameof(Font));
        }
        UpdateFileText();
    }

    partial void OnLanguageChanged(string value)
    {
        if (!IsLoading && value is not null)
        {
            _ = ApplyLanguageAsync(value.Length == 0 ? null : value);
        }
    }

    partial void OnFontChanged(string value)
    {
        if (!IsLoading && value is not null)
        {
            _ = ApplyFontAsync(value.Length == 0 ? null : value);
        }
    }

    partial void OnThemeChanged(AppTheme value) =>
        _ = Change(SettingsSections.Appearance,
            settings => settings with { Appearance = settings.Appearance with { Theme = value } });

    /// <summary>Applies a language: the engine stores it and announces it to every client.</summary>
    /// <param name="cultureName">The culture; <see langword="null"/> follows Windows.</param>
    /// <returns>A task.</returns>
    public async Task ApplyLanguageAsync(string? cultureName)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            SettingsUpdateResult result = await engine.Settings.ApplyLanguageAsync(cultureName, CancellationToken.None).ConfigureAwait(true);
            Logger.LogInformation("Language {Language}: {Outcome}.", cultureName ?? "(Windows)", result.Outcome);
            Editor.AcceptResult(result, SettingsSections.Language);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <summary>Applies a font: the engine stores it and announces it to every client.</summary>
    /// <param name="family">The family; <see langword="null"/> for the built-in font.</param>
    /// <returns>A task.</returns>
    public async Task ApplyFontAsync(string? family)
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            SettingsUpdateResult result = await engine.Settings.ApplyFontAsync(family, CancellationToken.None).ConfigureAwait(true);
            Logger.LogInformation("Font {Font}: {Outcome}.", family ?? "(built-in)", result.Outcome);
            Editor.AcceptResult(result, SettingsSections.Appearance);
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <summary>Restores the built-in font.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task DefaultFontAsync()
    {
        await ApplyFontAsync(null).ConfigureAwait(true);
        Load(Editor.Current);
    }

    /// <summary>Lets the user pick a language file and applies it.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private async Task LoadLanguageFileAsync()
    {
        string? path = Services.Dialogs.PickOpenFile(new FileDialogRequest
        {
            Title = Localizer[UiStringKeys.Settings.LanguageFileDialogTitle],
            Filters =
            [
                new FileFilter(Localizer[UiStringKeys.Settings.LanguageFileFilter], ["*.json"]),
                new FileFilter(Localizer[UiStringKeys.Common.FilterAllFiles], ["*.*"]),
            ],
            InitialDirectory = Editor.Current.Language.CustomLanguageFile is { } current ? Path.GetDirectoryName(current) : null,
        });
        if (path is null)
        {
            return;
        }

        await ApplyLanguageFileAsync(path).ConfigureAwait(true);
    }

    /// <summary>Applies a language file, or stops using one.</summary>
    /// <param name="path">The file; <see langword="null"/> to stop using one.</param>
    /// <returns>The engine's answer; <see langword="null"/> when it could not be asked.</returns>
    public async Task<LanguageFileResult?> ApplyLanguageFileAsync(string? path)
    {
        if (Editor.Engine is not { } engine)
        {
            return null;
        }

        try
        {
            LanguageFileResult result = await engine.Settings.ApplyLanguageFileAsync(path, CancellationToken.None).ConfigureAwait(true);
            Logger.LogInformation("Language file: {State} ({Entries} texts).", result.State, result.EntryCount);
            ShowFileResult(result, path);
            if (result.Update is { } update)
            {
                Editor.AcceptResult(update, SettingsSections.Language);
            }

            UpdateFileText();
            return result;
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
            return null;
        }
    }

    private bool CanUseFile() => HasLanguageFile;

    /// <summary>Reads the configured language file again (after the user edited it).</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanUseFile))]
    private async Task ReloadLanguageFileAsync()
    {
        if (Editor.Engine is not { } engine)
        {
            return;
        }

        try
        {
            LanguageFileResult result = await engine.Settings.ReloadLanguageFileAsync(CancellationToken.None).ConfigureAwait(true);
            Logger.LogInformation("Language file reloaded: {State} ({Entries} texts).", result.State, result.EntryCount);
            ShowFileResult(result, Editor.Current.Language.CustomLanguageFile);
            UpdateFileText();
        }
        catch (EngineException exception)
        {
            Editor.ReportUnreachable(exception);
        }
    }

    /// <summary>Stops using the language file.</summary>
    /// <returns>A task.</returns>
    [RelayCommand(CanExecute = nameof(CanUseFile))]
    private Task RemoveLanguageFileAsync() => ApplyLanguageFileAsync(null);

    /// <summary>Lists the problems the localiser found in the language file.</summary>
    /// <returns>A task.</returns>
    [RelayCommand]
    private Task ShowLanguageFileProblemsAsync()
    {
        LanguageFileReadResult? read = Localizer.CustomLanguageFileResult;
        if (read is null || read.Problems.Count == 0)
        {
            return Task.CompletedTask;
        }

        string lines = string.Join(Environment.NewLine, read.Problems.Select(problem => "• " + Localizer.Format(problem.MessageKey, problem.Arguments)));
        return Services.Dialogs.ShowMessageAsync(new MessageRequest
        {
            Title = Localizer[UiStringKeys.LanguageFile.ProblemsTitle],
            Message = lines,
            Severity = DialogSeverity.Warning,
        });
    }

    private void ShowFileResult(LanguageFileResult result, string? path)
    {
        if (result.Succeeded)
        {
            if (result.State == LanguageFileState.Loaded && path is not null)
            {
                Editor.ShowStatus(Localizer.Format(UiStringKeys.LanguageFile.Loaded, result.EntryCount, Path.GetFileName(path)));
            }

            return;
        }

        string text = result.MessageKey is { } key
            ? Localizer.Format(key, path is null ? string.Empty : Path.GetFileName(path))
            : Localizer[UiStringKeys.LanguageFile.ProblemUnreadable];
        Editor.ShowStatus(text, isError: true);
    }

    private void UpdateFileText()
    {
        PresentationSettings presentation = Services.Session.Presentation;
        string? path = Editor.Current.Language.CustomLanguageFile ?? presentation.LanguageFilePath;
        HasLanguageFile = path is not null;
        LanguagePack? pack = Localizer.CustomLanguage;
        if (path is null)
        {
            LanguageFileText = Localizer[UiStringKeys.Settings.LanguageCustomNone];
        }
        else if (pack is not null && presentation.LanguageFile == LanguageFileState.Loaded)
        {
            LanguageFileText = Localizer.Format(UiStringKeys.Settings.LanguageCustomLoaded, pack.DisplayName, pack.CultureName, pack.Count);
        }
        else if (presentation.LanguageFile is LanguageFileState.NotFound or LanguageFileState.Unreadable or LanguageFileState.InvalidFormat)
        {
            LanguageFileText = Localizer.Format(EngineStringKeys.LanguageFile(presentation.LanguageFile)!, Path.GetFileName(path));
        }
        else
        {
            LanguageFileText = Path.GetFileName(path);
        }

        LanguageFileReadResult? read = Localizer.CustomLanguageFileResult;
        LanguageFileIgnoredText = read is { IgnoredEntryCount: > 0 } ? Localizer.Format(UiStringKeys.Settings.LanguageCustomIgnored, read.IgnoredEntryCount) : string.Empty;
        HasLanguageFileProblems = read is { Problems.Count: > 0 };
    }

    private IReadOnlyList<Choice<string>> BuildLanguages(IEnumerable<LanguageInfo> languages) =>
    [
        new Choice<string>(string.Empty, l => l[SettingsStringKeys.Language.FollowSystem], Localizer),
        .. languages.Select(language => new Choice<string>(language.CultureName, _ => language.NativeName, Localizer)),
    ];
}
