using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Drivio.App.Engine;
using Drivio.App.Hosting;
using Drivio.App.Lock;
using Drivio.App.Shell.Dialogs;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>Everything the settings page and its sections use, bundled for construction (one registration in the container, one argument in tests).</summary>
/// <param name="Session">The engine session.</param>
/// <param name="Localizer">The texts.</param>
/// <param name="Dialogs">The shell's dialogs (messages, confirmations, file and folder pickers).</param>
/// <param name="Applications">The dialog of an application registration.</param>
/// <param name="Pins">The PIN set-up, change and removal.</param>
/// <param name="Launcher">Opens folders and web pages.</param>
/// <param name="Fonts">The installed font families.</param>
/// <param name="Environment">Version and paths of this process.</param>
/// <param name="Ui">The user-interface thread.</param>
/// <param name="Time">The clock.</param>
/// <param name="LoggerFactory">Logging.</param>
internal sealed record SettingsServices(
    IEngineSession Session,
    ILocalizer Localizer,
    IDialogService Dialogs,
    IApplicationDialogs Applications,
    PinFlows Pins,
    ISystemLauncher Launcher,
    IFontCatalog Fonts,
    AppEnvironment Environment,
    IUiDispatcher Ui,
    TimeProvider Time,
    ILoggerFactory LoggerFactory)
{
    /// <summary>Installed-app update handoff; absent in isolated view-model tests.</summary>
    internal UpdateInstallCoordinator? UpdateInstaller { get; init; }
}

/// <summary>The installed font families, for the font list of the settings.</summary>
internal interface IFontCatalog
{
    /// <summary>Lists the families installed on this machine.</summary>
    /// <returns>Family names, distinct, sorted by the current culture.</returns>
    IReadOnlyList<string> GetFamilies();
}

/// <summary>The font families Windows reports.</summary>
internal sealed class SystemFontCatalog : IFontCatalog
{
    /// <inheritdoc />
    public IReadOnlyList<string> GetFamilies() =>
    [
        .. System.Windows.Media.Fonts.SystemFontFamilies
            .Select(family => family.Source)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Create(CultureInfo.CurrentCulture, ignoreCase: true)),
    ];
}

/// <summary>One entry of a choice list whose text follows the language.</summary>
/// <typeparam name="T">The value type.</typeparam>
internal sealed partial class Choice<T> : ObservableObject
{
    private readonly Func<ILocalizer, string> _text;

    /// <summary>Creates the entry.</summary>
    /// <param name="value">The value.</param>
    /// <param name="text">Renders the text in the language in force.</param>
    /// <param name="localizer">The texts.</param>
    public Choice(T value, Func<ILocalizer, string> text, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(localizer);
        Value = value;
        _text = text;
        Text = text(localizer);
    }

    /// <summary>The value.</summary>
    public T Value { get; }

    /// <summary>The text shown.</summary>
    [ObservableProperty]
    public partial string Text { get; private set; }

    /// <summary>Renders the text again.</summary>
    /// <param name="localizer">The texts.</param>
    public void Refresh(ILocalizer localizer) => Text = _text(localizer);

    /// <inheritdoc />
    public override string ToString() => Text;
}

/// <summary>Texts for durations of the choice lists. Pure.</summary>
internal static class DurationText
{
    /// <summary>One second short of a day, the value the cache lifetimes offer as the longest below a day.</summary>
    public const int AlmostADay = 86_399;

    /// <summary>
    /// The text of a duration choice: the zero text, whole days, hours, minutes or seconds - a count of one with
    /// the singular text (<see cref="SettingsStringKeys.Durations.ForCount"/>) - or <c>23:59:59</c>.
    /// </summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="seconds">The duration in seconds.</param>
    /// <param name="zeroKey">The key of the text for 0 (<see cref="SettingsStringKeys.Durations.None"/> or <see cref="SettingsStringKeys.Durations.Off"/>).</param>
    /// <returns>The text.</returns>
    public static string Format(ILocalizer localizer, int seconds, string zeroKey)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return seconds switch
        {
            <= 0 => localizer[zeroKey],
            AlmostADay => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture),
            _ when seconds % 86_400 == 0 => Count(localizer, SettingsStringKeys.Durations.Days, seconds / 86_400),
            _ when seconds % 3_600 == 0 => Count(localizer, SettingsStringKeys.Durations.Hours, seconds / 3_600),
            _ when seconds % 60 == 0 => Count(localizer, SettingsStringKeys.Durations.Minutes, seconds / 60),
            _ => Count(localizer, SettingsStringKeys.Durations.Seconds, seconds),
        };
    }

    private static string Count(ILocalizer localizer, string pluralKey, int count) =>
        localizer.Format(SettingsStringKeys.Durations.ForCount(pluralKey, count), count);

    /// <summary>The choice list of a duration setting: the offered values, plus the stored value when it is not one of them.</summary>
    /// <param name="localizer">The texts.</param>
    /// <param name="offered">The offered values in seconds, ascending.</param>
    /// <param name="current">The stored value.</param>
    /// <param name="zeroKey">The key of the text for 0.</param>
    /// <returns>The choices, ascending.</returns>
    public static IReadOnlyList<Choice<int>> Choices(ILocalizer localizer, IEnumerable<int> offered, int current, string zeroKey) =>
    [
        .. offered.Append(current).Distinct().Order().Select(value => new Choice<int>(value, l => Format(l, value, zeroKey), localizer)),
    ];
}

/// <summary>
/// The base of a section of the settings page: shows its part of the document in force, applies each change of
/// the user at once through the <see cref="SettingsEditor"/>, and shows the document again when a change was
/// refused or another client changed the settings.
/// </summary>
internal abstract partial class SettingsSection : ObservableObject
{
    /// <summary>Creates the section.</summary>
    /// <param name="services">The services.</param>
    /// <param name="editor">The editor of the page.</param>
    /// <param name="section">The sections of the document this section edits.</param>
    /// <param name="titleKey">The string key of the section title.</param>
    /// <param name="name">The section's name in automation ids (<c>Settings_&lt;name&gt;_...</c>).</param>
    protected SettingsSection(SettingsServices services, SettingsEditor editor, SettingsSections section, string titleKey, string name)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(editor);
        Services = services;
        Editor = editor;
        Section = section;
        TitleKey = titleKey;
        Name = name;
        Logger = services.LoggerFactory.CreateLogger(GetType());
    }

    /// <summary>The sections of the document this section edits.</summary>
    public SettingsSections Section { get; }

    /// <summary>The string key of the section title.</summary>
    public string TitleKey { get; }

    /// <summary>The visible label: what a screen reader announces for the section (never the type name).</summary>
    /// <returns>The section's title in the language in force.</returns>
    public override string ToString() => Localizer[TitleKey];

    /// <summary>The section's name in automation ids.</summary>
    public string Name { get; }

    /// <summary>True when the page shows the section; a section this machine does not offer is left out of the form and the category list.</summary>
    public virtual bool IsShown => true;

    /// <summary>The validation messages of the page, by setting.</summary>
    public SettingErrors Errors => Editor.Errors;

    /// <summary>The editor of the page.</summary>
    public SettingsEditor Editor { get; }

    /// <summary>The services.</summary>
    protected SettingsServices Services { get; }

    /// <summary>The texts.</summary>
    protected ILocalizer Localizer => Services.Localizer;

    /// <summary>Logging.</summary>
    protected ILogger Logger { get; }

    /// <summary>True while the section shows a document; property changes then are not changes of the user.</summary>
    protected bool IsLoading { get; private set; }

    /// <summary>Shows the section's part of a document.</summary>
    /// <param name="settings">The document.</param>
    public void Load(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IsLoading = true;
        try
        {
            OnLoad(settings);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Reads what the section needs beyond the document (browsers, start-up state, cache usage). Called when the page opens.</summary>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>A task.</returns>
    public virtual Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Renders texts that view models compose (after a language switch).</summary>
    public virtual void RefreshTexts()
    {
    }

    /// <summary>Called when the page closes; the section releases what it holds.</summary>
    public virtual void Close()
    {
    }

    /// <summary>Shows the section's part of a document.</summary>
    /// <param name="settings">The document.</param>
    protected abstract void OnLoad(AppSettings settings);

    /// <summary>Applies a change of the user, unless the section is showing a document.</summary>
    /// <param name="change">Builds the new document.</param>
    /// <returns>The outcome; <see cref="SettingsChangeOutcome.Applied"/> without a call while loading.</returns>
    protected Task<SettingsChangeOutcome> Change(Func<AppSettings, AppSettings> change) =>
        IsLoading ? Task.FromResult(SettingsChangeOutcome.Applied) : Editor.ApplyAsync(Section, change);

    /// <summary>Applies a change of the user to one section of the document, unless the section is showing a document.</summary>
    /// <param name="section">The section.</param>
    /// <param name="change">Builds the new document.</param>
    /// <returns>The outcome.</returns>
    protected Task<SettingsChangeOutcome> Change(SettingsSections section, Func<AppSettings, AppSettings> change) =>
        IsLoading ? Task.FromResult(SettingsChangeOutcome.Applied) : Editor.ApplyAsync(section, change);

    /// <summary>
    /// Shows a value in a choice list: keeps the list when it offers the value, otherwise replaces it by one
    /// that does; then sets the value and, when the list was replaced, announces the value again so that the
    /// list selects it among the new entries.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="choices">The list in use.</param>
    /// <param name="value">The value to show.</param>
    /// <param name="rebuild">Builds a list that offers the value.</param>
    /// <param name="setList">Puts a new list in place.</param>
    /// <param name="setValue">Sets the value property.</param>
    /// <param name="valueName">The name of the value property.</param>
    protected void Show<T>(
        IReadOnlyList<Choice<T>> choices,
        T value,
        Func<IReadOnlyList<Choice<T>>> rebuild,
        Action<IReadOnlyList<Choice<T>>> setList,
        Action<T> setValue,
        string valueName)
    {
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentNullException.ThrowIfNull(rebuild);
        ArgumentNullException.ThrowIfNull(setList);
        ArgumentNullException.ThrowIfNull(setValue);
        bool offered = choices.Any(choice => EqualityComparer<T>.Default.Equals(choice.Value, value));
        if (!offered)
        {
            setList(rebuild());
        }

        setValue(value);
        if (!offered)
        {
            OnPropertyChanged(valueName);
        }
    }

    /// <summary>Renders the texts of choice lists again.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="choices">The choices.</param>
    protected void Refresh<T>(IEnumerable<Choice<T>> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        foreach (Choice<T> choice in choices)
        {
            choice.Refresh(Localizer);
        }
    }
}
