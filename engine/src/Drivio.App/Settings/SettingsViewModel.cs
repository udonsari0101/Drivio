using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.Logging;
using Drivio.App.Shell.Navigation;
using Drivio.Core.Engine;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.App.Settings;

/// <summary>
/// The Settings tab: a category list beside one scrolling form of sections in a fixed order - general, browser,
/// language and appearance, cache, update, proxy, application lock, quick operations, application registrations,
/// diagnostics - and About at the end. There is no page-level OK: every change applies at once through the engine
/// (the proxy with its own Apply), with the validation messages under the controls and the engine's refusals in
/// the status line over the form.
/// </summary>
internal sealed partial class SettingsViewModel : FlyoutPageBase
{
    private readonly SettingsServices _services;
    private readonly ILogger _logger;
    private CancellationTokenSource? _opened;

    /// <summary>Creates the page.</summary>
    /// <param name="request">The request (the sections to bring into view).</param>
    /// <param name="services">The services.</param>
    public SettingsViewModel(FlyoutRequest request, SettingsServices services)
        : base(FlyoutKind.Settings, SettingsStringKeys.Sections.Title)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _logger = services.LoggerFactory.CreateLogger<SettingsViewModel>();
        Section = request.SettingsSection;
        Editor = new SettingsEditor(services.Session, services.Localizer, _logger);
        General = new GeneralSection(services, Editor);
        Browser = new BrowserSection(services, Editor);
        Language = new LanguageSection(services, Editor);
        Cache = new CacheSection(services, Editor);
        Update = new UpdateSection(services, Editor);
        Proxy = new ProxySection(services, Editor);
        Lock = new LockSection(services, Editor);
        QuickOperations = new QuickOperationsSection(services, Editor);
        Applications = new ApplicationsSection(services, Editor);
        Diagnostics = new DiagnosticsSection(services, Editor);
        About = new AboutSection(services, Editor);

        // An administrator policy may hide the app-wide proxy settings section.
        Sections = services.Session.Status.Facts.Policy is { ShowProxySettings: false }
            ? [General, Browser, Language, Cache, Update, Lock, QuickOperations, Applications, Diagnostics, About]
            : [General, Browser, Language, Cache, Update, Proxy, Lock, QuickOperations, Applications, Diagnostics, About];
        ScrollTarget = TargetOf(request.SettingsSection);
        Editor.Reload += OnReload;
        LoadAll(SettingsEditor.SettingsSectionsAll);
        Initialization = Task.CompletedTask;
    }

    /// <summary>The sections the page was opened for.</summary>
    public SettingsSections Section { get; }

    /// <summary>The name of the section to bring into view (<see cref="SettingsSection.Name"/>); <see langword="null"/> for the top.</summary>
    public string? ScrollTarget { get; }

    /// <summary>The editor that applies the changes.</summary>
    public SettingsEditor Editor { get; }

    /// <summary>Every section, in page order.</summary>
    public IReadOnlyList<SettingsSection> Sections { get; }

    /// <summary>General.</summary>
    public GeneralSection General { get; }

    /// <summary>Browser.</summary>
    public BrowserSection Browser { get; }

    /// <summary>Language and appearance (language, language file, font, colour scheme).</summary>
    public LanguageSection Language { get; }

    /// <summary>Cache.</summary>
    public CacheSection Cache { get; }

    /// <summary>Update.</summary>
    public UpdateSection Update { get; }

    /// <summary>Proxy.</summary>
    public ProxySection Proxy { get; }

    /// <summary>Application lock.</summary>
    public LockSection Lock { get; }

    /// <summary>Quick copy, move and delete.</summary>
    public QuickOperationsSection QuickOperations { get; }

    /// <summary>Application registrations.</summary>
    public ApplicationsSection Applications { get; }

    /// <summary>Diagnostics.</summary>
    public DiagnosticsSection Diagnostics { get; }

    /// <summary>About.</summary>
    public AboutSection About { get; }

    /// <summary>Completes when the page has read what it shows after it opened (for tests and the self-test).</summary>
    public Task Initialization { get; private set; }

    /// <summary>The section name of a sections flag.</summary>
    /// <param name="sections">The sections.</param>
    /// <returns>The name of the first section the flags name; <see langword="null"/> for none.</returns>
    public static string? TargetOf(SettingsSections sections) => sections switch
    {
        SettingsSections.None => null,
        _ when sections.HasFlag(SettingsSections.General) => "General",
        _ when sections.HasFlag(SettingsSections.Browser) => "Browser",
        _ when (sections & (SettingsSections.Language | SettingsSections.Appearance)) != 0 => "Language",
        _ when sections.HasFlag(SettingsSections.Cache) => "Cache",
        _ when sections.HasFlag(SettingsSections.Update) => "Update",
        _ when sections.HasFlag(SettingsSections.Proxy) => "Proxy",
        _ when sections.HasFlag(SettingsSections.Lock) => "Lock",
        _ when sections.HasFlag(SettingsSections.QuickOperations) => "QuickOps",
        _ when sections.HasFlag(SettingsSections.Applications) => "Applications",
        _ when sections.HasFlag(SettingsSections.Logging) => "Diagnostics",
        _ => null,
    };

    /// <inheritdoc />
    protected override void Opened()
    {
        _opened = new CancellationTokenSource();
        _services.Session.SettingsChanged += OnSettingsChanged;
        _services.Session.PresentationChanged += OnPresentationChanged;
        _services.Session.LockChanged += OnLockChanged;
        _services.Session.StatusChanged += OnStatusChanged;
        _services.Localizer.Changed += OnLanguageChanged;
        Initialization = InitializeAsync(_opened.Token);
    }

    /// <inheritdoc />
    protected override void Closed()
    {
        _services.Session.SettingsChanged -= OnSettingsChanged;
        _services.Session.PresentationChanged -= OnPresentationChanged;
        _services.Session.LockChanged -= OnLockChanged;
        _services.Session.StatusChanged -= OnStatusChanged;
        _services.Localizer.Changed -= OnLanguageChanged;
        _opened?.Cancel();
        _opened?.Dispose();
        _opened = null;
        foreach (SettingsSection section in Sections)
        {
            section.Close();
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Editor.LoadAsync(cancellationToken).ConfigureAwait(true);
            foreach (SettingsSection section in Sections)
            {
                await section.InitializeAsync(cancellationToken).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The page closed while it was still reading.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The settings page could not read everything it shows.");
            Editor.ShowStatus(_services.Localizer.Format(UiStringKeys.Settings.SaveFailed, exception.GetType().Name), isError: true);
        }
    }

    private void LoadAll(SettingsSections sections)
    {
        foreach (SettingsSection section in Sections)
        {
            if (section.Section == SettingsSections.None || (section.Section & sections) != 0)
            {
                section.Load(Editor.Current);
            }
        }
    }

    private void OnReload(object? sender, SettingsSections sections) => LoadAll(sections);

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        if (e is not null)
        {
            Editor.OnExternalChange(e.Current);
        }
    }

    private void OnPresentationChanged(object? sender, PresentationSettings e) => Language.OnPresentationChanged();

    private void OnLockChanged(object? sender, AppLockChangedEventArgs e) => Lock.OnLockChanged(e.Current);

    private void OnStatusChanged(object? sender, EngineStatus e)
    {
        About.Update();
        OnPropertyChanged(nameof(QuickOperations));
    }

    private void OnLanguageChanged(object? sender, LocalizerChangedEventArgs e) => _services.Ui.Post(() =>
    {
        if (!IsOpen)
        {
            return;
        }

        foreach (SettingsSection section in Sections)
        {
            section.RefreshTexts();
        }

        Editor.Errors.Raise();
    });
}

/// <summary>
/// Brings a section of the settings page into view: <c>settings:SectionScroll.Target="{Binding ScrollTarget}"</c>
/// on the scroll viewer, <c>settings:SectionScroll.Name="Cache"</c> on each section.
/// </summary>
internal static class SectionScroll
{
    /// <summary>The name of the section to show.</summary>
    public static readonly DependencyProperty TargetProperty = DependencyProperty.RegisterAttached(
        "Target", typeof(string), typeof(SectionScroll), new PropertyMetadata(null, OnTargetChanged));

    /// <summary>The name of a section.</summary>
    public static readonly DependencyProperty NameProperty = DependencyProperty.RegisterAttached(
        "Name", typeof(string), typeof(SectionScroll), new PropertyMetadata(null));

    /// <summary>Gets the target.</summary>
    /// <param name="element">The scroll viewer.</param>
    /// <returns>The name.</returns>
    public static string? GetTarget(DependencyObject element) => (string?)element.GetValue(TargetProperty);

    /// <summary>Sets the target.</summary>
    /// <param name="element">The scroll viewer.</param>
    /// <param name="value">The name.</param>
    public static void SetTarget(DependencyObject element, string? value) => element.SetValue(TargetProperty, value);

    /// <summary>Gets a section's name.</summary>
    /// <param name="element">The section.</param>
    /// <returns>The name.</returns>
    public static string? GetName(DependencyObject element) => (string?)element.GetValue(NameProperty);

    /// <summary>Sets a section's name.</summary>
    /// <param name="element">The section.</param>
    /// <param name="value">The name.</param>
    public static void SetName(DependencyObject element, string? value) => element.SetValue(NameProperty, value);

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer || e.NewValue is not string { Length: > 0 } target)
        {
            return;
        }

        void Bring()
        {
            if (Find(viewer, target) is FrameworkElement section)
            {
                Point offset = section.TransformToAncestor(viewer).Transform(new Point(0, 0));
                viewer.ScrollToVerticalOffset(viewer.VerticalOffset + offset.Y);
            }
        }

        if (viewer.IsLoaded)
        {
            viewer.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, Bring);
        }
        else
        {
            viewer.Loaded += (_, _) => viewer.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, Bring);
        }
    }

    /// <summary>Finds the element of a section by its name (a depth-first search of the visual tree).</summary>
    /// <param name="root">Where to search.</param>
    /// <param name="name">The section's name.</param>
    /// <returns>The element; <see langword="null"/> when no element has the name.</returns>
    internal static DependencyObject? Find(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (string.Equals(GetName(child), name, StringComparison.Ordinal))
            {
                return child;
            }

            if (Find(child, name) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
