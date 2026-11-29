using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Extensions.Logging;
using Drivio.Core.Engine;
using Drivio.Localization;

namespace Drivio.App.Localization;

/// <summary>
/// Applies the presentation in force - language, interface font and reading direction - to every window of
/// the process and announces it to the notification-area menu. Runs on the user-interface thread.
/// </summary>
/// <remarks>
/// <para><b>Language.</b> Follows what the engine announces for all clients
/// (<see cref="IEngineSettingsService.PresentationChanged"/>) unless the command line forced a culture for
/// this run (<c>--lang</c>), which then wins for the whole run. The process-wide default interface culture
/// (<see cref="CultureInfo.DefaultThreadCurrentUICulture"/>, which every thread without a culture of its own
/// uses) follows the language; number and date formats (<see cref="CultureInfo.CurrentCulture"/>) stay those
/// of the Windows user.</para>
/// <para><b>Font.</b> The settings name a family or none; none, or a family that is not installed, means
/// the built-in font <see cref="DefaultFontFamilyName"/>. The family replaces the font resources of the
/// control kit, so that every control follows, and is set on every window.</para>
/// <para><b>Direction.</b> Right-to-left languages mirror every window and the notification-area menu.</para>
/// </remarks>
internal sealed class PresentationApplier
{
    /// <summary>The built-in interface font.</summary>
    public const string DefaultFontFamilyName = "Segoe UI";

    /// <summary>The resource keys of the control kit's fonts that the interface font replaces, plus the product's own.</summary>
    internal static readonly string[] FontResourceKeys =
    [
        "Drivio.Fonts.Family",
        "MahApps.Fonts.Family.Window.Title",
        "MahApps.Fonts.Family.Header",
        "MahApps.Fonts.Family.SubHeader",
        "MahApps.Fonts.Family.Content",
        "MahApps.Fonts.Family.Control",
        "MahApps.Fonts.Family.Button",
        "MahApps.Fonts.Family.Flyout.Header",
        "MahApps.Fonts.Family.Dialog.Title",
        "MahApps.Fonts.Family.Dialog.Message",
        "MahApps.Fonts.Family.ToggleSwitch",
        "MahApps.Fonts.Family.ToggleSwitch.Header",
        "MahApps.Fonts.Family.ToolTip",
    ];

    private static bool s_classHandlerRegistered;
    private static PresentationApplier? s_active;

    private readonly ILocalizer _localizer;
    private readonly ILogger _logger;
    private readonly Func<IEnumerable<string>> _installedFamilies;

    /// <summary>Creates the applier.</summary>
    /// <param name="localizer">The localiser.</param>
    /// <param name="cultureOverride">The culture forced on the command line; <see langword="null"/> to follow the engine.</param>
    /// <param name="logger">Logging.</param>
    /// <param name="installedFamilies">Lists the installed font families; <see langword="null"/> for the system's list.</param>
    public PresentationApplier(ILocalizer localizer, string? cultureOverride, ILogger logger, Func<IEnumerable<string>>? installedFamilies = null)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(logger);
        _localizer = localizer;
        CultureOverride = string.IsNullOrWhiteSpace(cultureOverride) ? null : cultureOverride.Trim();
        _logger = logger;
        _installedFamilies = installedFamilies ?? (() => Fonts.SystemFontFamilies.Select(family => family.Source));
        FontFamilyName = DefaultFontFamilyName;
    }

    /// <summary>The culture forced on the command line; <see langword="null"/> when the engine decides.</summary>
    public string? CultureOverride { get; }

    /// <summary>The family name of the interface font in force.</summary>
    public string FontFamilyName { get; private set; }

    /// <summary>The reading direction in force.</summary>
    public FlowDirection FlowDirection => _localizer.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>The culture of the texts in force.</summary>
    public CultureInfo Culture => _localizer.Culture;

    /// <summary>Raised on the user-interface thread after language, font or direction were applied.</summary>
    public event EventHandler? Applied;

    /// <summary>Chooses the font family to use.</summary>
    /// <param name="requested">The family the settings name; <see langword="null"/> or blank for the built-in font.</param>
    /// <param name="installed">The installed families.</param>
    /// <returns>The requested family as installed (its spelling), or <see cref="DefaultFontFamilyName"/>.</returns>
    public static string ResolveFontFamilyName(string? requested, IEnumerable<string> installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        if (string.IsNullOrWhiteSpace(requested))
        {
            return DefaultFontFamilyName;
        }

        string trimmed = requested.Trim();
        return installed.FirstOrDefault(family => string.Equals(family, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? DefaultFontFamilyName;
    }

    /// <summary>Applies the language selected at start (the command line's, or the given fallback) before any window exists.</summary>
    /// <param name="initialLanguage">The language to use when the command line forces none; <see langword="null"/> follows Windows.</param>
    public void ApplyInitialLanguage(string? initialLanguage)
    {
        _localizer.SelectLanguage(CultureOverride ?? initialLanguage);
        ApplyThreadCulture();
        RegisterClassHandler();
        s_active = this;
    }

    /// <summary>Applies what the engine announced.</summary>
    /// <param name="presentation">The presentation in force.</param>
    /// <param name="cancellationToken">Cancels the read of a language file.</param>
    /// <returns>A task that completes when everything was applied.</returns>
    public async Task ApplyAsync(PresentationSettings presentation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        if (CultureOverride is null)
        {
            try
            {
                await _localizer.ApplyAsync(presentation, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The presentation's language could not be applied completely.");
            }
        }

        ApplyFont(presentation.FontFamily);
    }

    /// <summary>Selects a language at once (the settings page's language list) unless the command line forced one.</summary>
    /// <param name="cultureName">The culture name; <see langword="null"/> follows Windows.</param>
    public void SelectLanguage(string? cultureName)
    {
        if (CultureOverride is null)
        {
            _localizer.SelectLanguage(cultureName);
        }

        ApplyAll();
    }

    /// <summary>Selects the interface font at once.</summary>
    /// <param name="fontFamily">The family; <see langword="null"/> for the built-in font.</param>
    public void ApplyFont(string? fontFamily)
    {
        string resolved = ResolveFontFamilyName(fontFamily, _installedFamilies());
        if (!string.Equals(resolved, fontFamily ?? DefaultFontFamilyName, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("The font family {Requested} is not installed; the built-in font is used.", fontFamily);
        }

        FontFamilyName = resolved;
        ApplyAll();
    }

    /// <summary>Applies language, font and direction to every window and raises <see cref="Applied"/>.</summary>
    public void ApplyAll()
    {
        ApplyThreadCulture();
        if (Application.Current is { } application)
        {
            var family = new FontFamily(FontFamilyName);
            foreach (string key in FontResourceKeys)
            {
                application.Resources[key] = family;
            }

            foreach (Window window in application.Windows)
            {
                ApplyTo(window);
            }
        }

        Applied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies language, font and direction to one window.</summary>
    /// <param name="window">The window.</param>
    public void ApplyTo(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.Language = XmlLanguage.GetLanguage(_localizer.Culture.IetfLanguageTag);
        window.FlowDirection = FlowDirection;
        window.FontFamily = new FontFamily(FontFamilyName);
    }

    private void ApplyThreadCulture()
    {
        // Only the process-wide default: a culture set on the thread itself would flow with the asynchronous
        // work that set it and be undone when that work ends, while the default holds for every thread that
        // has none of its own - the user-interface thread included.
        CultureInfo.DefaultThreadCurrentUICulture = _localizer.Culture;
    }

    private static void RegisterClassHandler()
    {
        if (s_classHandlerRegistered)
        {
            return;
        }

        // Windows created later (dialogs, sign-in windows) start in the presentation in force.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window window && s_active is { } applier)
            {
                applier.ApplyTo(window);
            }
        }));
        s_classHandlerRegistered = true;
    }
}
