using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Drivio.Core.Settings;

namespace Drivio.Desktop;

/// <summary>
/// The Settings page (docs/UI.md "Settings"): a category list on the leading side (General, Language and appearance,
/// Cache) and one scrolling form with a heading and a line per category; rows are check boxes (28 DIP apart) or
/// label-above inputs no wider than 360 DIP. The Avalonia shell keeps its Save button in the footer. The page is built
/// from a snapshot of the settings, and Save writes the same four sections with the same values as before the
/// redesign. Choosing a category scrolls to it; Tab, Enter or Space on the list then moves into that category.
/// </summary>
internal sealed partial class MainWindow
{
    private const double SettingsInputWidth = 360;

    private TextBlock? _settingsMessage;

    /// <summary>The category list of the Settings page shown last (for the smoke run).</summary>
    private ListBox? _settingsIndex;

    private Control SettingsPage()
    {
        AppSettings existing = _settings;
        bool windows = OperatingSystem.IsWindows();
        bool live = _engine is not null;

        // The demo keeps the form enabled, so it shows the real styling; Save answers with the demo message.
        bool editable = live || _options.Demo;
        var form = new StackPanel { Spacing = 0, Margin = new Thickness(24, 16, 24, 24) };
        if (!editable)
        {
            var preview = Ui.Text(U("Connect to the engine to load settings.", "설정을 불러오려면 엔진에 연결하십시오."), "secondary");
            preview.Margin = new Thickness(0, 0, 0, 16);
            AutomationProperties.SetAutomationId(preview, "Settings_Preview");
            form.Children.Add(preview);
        }

        // General
        var open = new CheckBox
        {
            Content = windows ? T("settings.general.open.file.manager", U("Open File Explorer after connecting a drive", "드라이브 연결 후 파일 탐색기 열기"))
                : U("Open the file manager after connecting", "연결 후 파일 관리자 열기"),
            IsChecked = existing.General.OpenFileManagerOnConnect,
        };
        AutomationProperties.SetAutomationId(open, "Settings_General_OpenFileManager");
        var start = new CheckBox
        {
            Content = T("settings.general.start.with.windows", U("Start Drivio with Windows", "Windows와 함께 Drivio 시작")),
            IsChecked = existing.General.StartWithWindows,
            IsVisible = windows,
        };
        AutomationProperties.SetAutomationId(start, "Settings_General_StartWithWindows");
        string generalTitle = T("settings.section.general", U("General", "일반"));
        var general = Section("Settings_Section_General", generalTitle, open, start);

        // Appearance
        Choice<AppTheme>[] themes =
        [
            new(AppTheme.System, windows ? T("settings.appearance.theme.system", U("Same as Windows", "Windows와 동일")) : U("Follow system", "시스템 설정 사용")),
            new(AppTheme.Light, T("settings.appearance.theme.light", U("Light", "밝게"))),
            new(AppTheme.Dark, T("settings.appearance.theme.dark", U("Dark", "어둡게"))),
        ];
        var theme = new ComboBox { ItemsSource = themes, SelectedItem = themes.FirstOrDefault(item => item.Value == existing.Appearance.Theme) ?? themes[0] };
        AutomationProperties.SetAutomationId(theme, "Settings_Language_Theme");
        var languages = new List<Choice<string?>>
        {
            new(null, windows ? T("settings.language.follow.system", U("Same as Windows", "Windows와 동일")) : U("Follow system", "시스템 설정 사용")),
        };
        languages.AddRange(_text.AvailableLanguages.Select(language => new Choice<string?>(language.CultureName, language.NativeName)));
        var languageChoice = new ComboBox
        {
            ItemsSource = languages,
            SelectedItem = languages.FirstOrDefault(item => string.Equals(item.Value, existing.Language.Language, StringComparison.OrdinalIgnoreCase)) ?? languages[0],
        };
        AutomationProperties.SetAutomationId(languageChoice, "Settings_Language_Select");
        // The category the Windows client calls by the same key ("Language and font" there).
        string appearanceTitle = T("settings.section.language", U("Language and appearance", "언어 및 화면"));
        var appearance = Section("Settings_Section_Language", appearanceTitle,
            Ui.Labelled(T("settings.language.select", U("Language", "언어")), languageChoice, SettingsInputWidth),
            Ui.Labelled(T("settings.appearance.theme", U("Color scheme", "색 구성표")), theme, SettingsInputWidth));

        // Cache
        var cacheFolder = new TextBox { Text = existing.Cache.Folder, PlaceholderText = U("Default location", "기본 위치") };
        AutomationProperties.SetAutomationId(cacheFolder, "Settings_Cache_Folder");
        var read = new TextBox { Text = existing.Cache.ReadLifetimeSeconds.ToString(CultureInfo.InvariantCulture), MaxLength = 10, Width = 120 };
        var write = new TextBox { Text = existing.Cache.WriteLifetimeSeconds.ToString(CultureInfo.InvariantCulture), MaxLength = 10, Width = 120 };
        AutomationProperties.SetAutomationId(read, "Settings_Cache_ReadLifetime");
        AutomationProperties.SetAutomationId(write, "Settings_Cache_WriteLifetime");
        var keep = new CheckBox
        {
            Content = T("settings.cache.retain", U("Keep cached content after Drivio exits", "Drivio 종료 후에도 캐시 유지")),
            IsChecked = existing.Cache.RetainAcrossSessions,
        };
        AutomationProperties.SetAutomationId(keep, "Settings_Cache_Retain");
        string cacheTitle = T("settings.section.cache", U("Cache", "캐시"));
        var caching = Section("Settings_Section_Cache", cacheTitle,
            Ui.Labelled(T("settings.cache.folder", U("Cache folder", "캐시 폴더")), cacheFolder, SettingsInputWidth),
            Seconds(T("settings.cache.read.lifetime", U("Read cache: keep content for", "읽기 캐시 보존 시간")), read),
            Seconds(T("settings.cache.write.lifetime", U("Write cache: keep content for", "쓰기 캐시 보존 시간")), write),
            keep);

        form.Children.Add(general);
        form.Children.Add(appearance);
        form.Children.Add(caching);
        general.IsEnabled = appearance.IsEnabled = caching.IsEnabled = editable;

        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = new FormColumn(688) { Child = form } };
        AutomationProperties.SetAutomationId(scroll, "Settings_Scroll");

        // Category list: choosing a category scrolls to its heading.
        var index = new ListBox { Classes = { "list" }, SelectionMode = SelectionMode.Single, Margin = new Thickness(8, 12) };
        AutomationProperties.SetAutomationId(index, "Settings_Index");
        AutomationProperties.SetName(index, T("ui.settings.index", U("Sections", "섹션")));
        foreach ((string id, string title, Control section) in new[]
        {
            ("Settings_Index_General", generalTitle, (Control)general),
            ("Settings_Index_Language", appearanceTitle, appearance),
            ("Settings_Index_Cache", cacheTitle, caching),
        })
        {
            var item = new ListBoxItem { Content = title, Tag = section };
            AutomationProperties.SetAutomationId(item, id);
            AutomationProperties.SetName(item, title);
            index.Items.Add(item);
        }
        index.SelectedIndex = 0;
        index.SelectionChanged += (_, _) =>
        {
            if (index.SelectedItem is ListBoxItem { Tag: Control section })
                section.BringIntoView(new Rect(0, 0, section.Bounds.Width, scroll.Viewport.Height));
        };
        // Tab (or Enter, Space) on the category list enters the chosen category: without this the next tab stop is
        // the first control of General, and focusing it scrolls the form back to the top.
        index.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.KeyModifiers != KeyModifiers.None || args.Key is not (Key.Tab or Key.Enter or Key.Space)) return;
            if (index.SelectedItem is ListBoxItem { Tag: Control section } && FirstFocusable(section) is { } target)
            {
                args.Handled = true;
                target.Focus(NavigationMethod.Tab);
            }
        }, RoutingStrategies.Tunnel);
        _settingsIndex = index;

        // Footer: message line and Save.
        var save = Ui.Button("Settings_Save", T("ui.common.save", U("Save", "저장")), "primary dialog");
        save.IsEnabled = editable && Idle;
        save.Click += async (_, _) => await SaveAsync();
        _settingsMessage = Ui.Text(string.Empty, "caption");
        _settingsMessage.VerticalAlignment = VerticalAlignment.Center;
        _settingsMessage.MaxLines = 2;
        _settingsMessage.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(_settingsMessage, "Settings_Status");
        AutomationProperties.SetLiveSetting(_settingsMessage, AutomationLiveSetting.Polite);
        var footerGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"), ColumnSpacing = 16, Margin = new Thickness(24, 10), Children = { _settingsMessage, save } };
        Grid.SetColumn(save, 1);
        var footer = new Border { Classes = { "topline" }, Child = footerGrid };

        var main = new Grid { RowDefinitions = RowDefinitions.Parse("*,Auto"), Children = { scroll, footer } };
        Grid.SetRow(footer, 1);
        var indexPane = new Border { Classes = { "pane", "endline" }, Child = index };
        var page = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("200,*"), Children = { indexPane, main } };
        Grid.SetColumn(main, 1);
        AutomationProperties.SetAutomationId(page, "Page_Settings");
        return page;

        async Task SaveAsync()
        {
            if (_options.Demo)
            {
                ShowDemoMessage();
                return;
            }
            bool saved = false;
            await RunAsync(UpdateAsync, U("Saving settings…", "설정 저장 중…"), renderPage: false);
            if (saved) Render();

            async Task UpdateAsync(CancellationToken token)
            {
                if (_engine is null) return;
                if (!int.TryParse(read.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int readSeconds)
                    || !int.TryParse(write.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int writeSeconds)
                    || readSeconds > AppCacheSettings.MaxLifetimeSeconds || writeSeconds > AppCacheSettings.MaxLifetimeSeconds)
                {
                    SetMessage(U("Enter cache retention in seconds between 0 and 15,552,000.",
                        "캐시 보존 시간은 0부터 15,552,000초 사이로 입력하십시오."), error: true);
                    return;
                }
                string? path = cacheFolder.Text?.Trim();
                if (!string.IsNullOrEmpty(path) && (!Path.IsPathFullyQualified(path) || !AppSettingsValidator.IsLocalAbsolutePath(path)))
                {
                    SetMessage(U("Enter an absolute path for the cache folder.", "캐시 폴더의 절대 경로를 입력하십시오."), error: true);
                    return;
                }
                if (theme.SelectedItem is not Choice<AppTheme> currentTheme ||
                    languageChoice.SelectedItem is not Choice<string?> currentLanguage)
                {
                    return;
                }

                AppSettings update = existing with
                {
                    General = existing.General with { StartWithWindows = OperatingSystem.IsWindows()
                        ? start.IsChecked == true : existing.General.StartWithWindows, OpenFileManagerOnConnect = open.IsChecked == true },
                    Appearance = existing.Appearance with { Theme = currentTheme.Value },
                    Language = existing.Language with { Language = currentLanguage.Value },
                    Cache = existing.Cache with
                    {
                        Folder = string.IsNullOrEmpty(path) ? null : path,
                        ReadLifetimeSeconds = readSeconds,
                        WriteLifetimeSeconds = writeSeconds,
                        RetainAcrossSessions = keep.IsChecked == true
                    }
                };
                var result = await _engine.Settings.UpdateSectionsAsync(update,
                    SettingsSections.General | SettingsSections.Appearance | SettingsSections.Language | SettingsSections.Cache, token);
                if (result.Succeeded)
                {
                    _settings = await _engine.Settings.GetAsync(token);
                    ApplyAppearance();
                    SetMessage(U("Settings saved.", "설정을 저장했습니다."));
                    saved = true;
                }
                else
                    SetMessage(U($"Settings could not be saved ({result.Outcome}).", $"설정을 저장하지 못했습니다 ({result.Outcome})."), error: true);
            }
        }

        Control Seconds(string label, TextBox box)
        {
            var unit = Ui.Text(T("unit.seconds", "s"), "secondary", wrap: false);
            unit.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(box, label);
            return new StackPanel
            {
                Spacing = 4,
                Children = { Ui.Text(label), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { box, unit } } },
            };
        }
    }

    /// <summary>
    /// A settings category: heading, a line, then its rows. Neighbouring check boxes form one list with rows 28 DIP
    /// apart; inputs keep 12 DIP between them.
    /// </summary>
    private static StackPanel Section(string id, string title, params Control[] rows)
    {
        var heading = Ui.Text(title, "heading");
        AutomationProperties.SetHeadingLevel(heading, 2);
        var section = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 0, 28) };
        section.Children.Add(new StackPanel { Spacing = 6, Children = { heading, Ui.HLine() } });
        StackPanel? checks = null;
        foreach (Control row in rows)
        {
            if (row is CheckBox)
            {
                if (checks is null)
                {
                    checks = new StackPanel { Spacing = 0 };
                    section.Children.Add(checks);
                }
                checks.Children.Add(row);
                continue;
            }
            checks = null;
            section.Children.Add(row);
        }
        AutomationProperties.SetAutomationId(section, id);
        return section;
    }

    /// <summary>The first control of a category that takes keyboard focus.</summary>
    private static InputElement? FirstFocusable(Control root) =>
        root.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(element => element.Focusable && element.IsEffectivelyEnabled && element.IsEffectivelyVisible);
}
