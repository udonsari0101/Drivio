using System.Windows;
using System.Windows.Media;

namespace Drivio.App.Themes;

/// <summary>
/// The run-time switch of the design tokens (docs/UI.md, "Tokens"). The colours themselves live only in
/// <c>Themes/Palette.xaml</c> (<c>Drivio.Light.*</c> and <c>Drivio.Dark.*</c>); this table names the tokens,
/// the older brush keys that follow a token, and the control kit's brushes that take a token's colour, so that
/// every one of them switches with the theme.
/// </summary>
internal static class ThemePalette
{
    /// <summary>The prefix of the light theme's colours in the palette.</summary>
    public const string LightPrefix = "Drivio.Light.";

    /// <summary>The prefix of the dark theme's colours in the palette.</summary>
    public const string DarkPrefix = "Drivio.Dark.";

    /// <summary>The prefix of the live colours.</summary>
    public const string ColorPrefix = "Drivio.Colors.";

    /// <summary>The prefix of the live brushes.</summary>
    public const string BrushPrefix = "Drivio.Brushes.";

    /// <summary>The tokens of the table in docs/UI.md, in its order.</summary>
    public static readonly IReadOnlyList<string> DesignTokens =
    [
        "Chrome", "Canvas", "Pane", "Line", "Text", "TextSecondary", "TextDisabled",
        "Accent", "AccentHover", "AccentPressed", "OnAccent", "Selection", "Hover",
        "Control", "ControlBorder", "Input", "Success", "Warning", "Danger",
    ];

    /// <summary>Every token of the palette: the table of docs/UI.md, then the ones derived from it.</summary>
    public static readonly IReadOnlyList<string> Tokens =
    [
        .. DesignTokens,
        "ControlHover", "ControlPressed", "Overlay", "Scrim",
    ];

    /// <summary>
    /// The brush keys of the palette before the redesign and the token each follows (Palette.xaml declares the same
    /// pairs). Only the original keys are kept, for templates not restyled yet; new code uses the tokens.
    /// </summary>
    public static readonly IReadOnlyList<(string Key, string Token)> Aliases =
    [
        ("Drivio.Brushes.Background", "Canvas"),
        ("Drivio.Brushes.Surface", "Canvas"),
        ("Drivio.Brushes.SurfaceHover", "Hover"),
        ("Drivio.Brushes.Border", "Line"),
        ("Drivio.Brushes.Foreground", "Text"),
        ("Drivio.Brushes.ForegroundDim", "TextSecondary"),
        ("Drivio.Brushes.TitleInactive", "Chrome"),
        ("Drivio.Brushes.LightSurface", "Canvas"),
        ("Drivio.Brushes.LightForeground", "Text"),
        ("Drivio.Brushes.Critical", "Danger"),
        ("Drivio.Brushes.Inert", "Scrim"),
    ];

    /// <summary>
    /// Brushes of the control kit (MahApps) that take a token's colour, so that its dialogs, menus, pop-ups and
    /// inputs use the product's tones in both themes. Accent colours come from the kit theme generated from Accent.
    /// </summary>
    public static readonly IReadOnlyList<(string Key, string Token)> ControlKitBrushes =
    [
        ("MahApps.Brushes.ThemeBackground", "Canvas"),
        ("MahApps.Brushes.ThemeForeground", "Text"),
        ("MahApps.Brushes.Text", "Text"),
        ("MahApps.Brushes.Window.Background", "Canvas"),
        ("MahApps.Brushes.WindowTitle", "Chrome"),
        ("MahApps.Brushes.WindowTitle.NonActive", "Chrome"),
        ("MahApps.Brushes.WindowTitle.Foreground", "Text"),
        ("MahApps.Brushes.Flyout.Background", "Canvas"),
        ("MahApps.Brushes.Flyout.Foreground", "Text"),
        ("MahApps.Brushes.Control.Background", "Input"),
        ("MahApps.Brushes.Control.Border", "ControlBorder"),
        ("MahApps.Brushes.Control.Validation", "Danger"),
        ("MahApps.Brushes.Validation5", "Danger"),
        ("MahApps.Brushes.Text.Validation", "Canvas"),
        ("MahApps.Brushes.TextBox.Background", "Input"),
        ("MahApps.Brushes.TextBox.Border", "ControlBorder"),
        ("MahApps.Brushes.TextBox.Border.Focus", "Accent"),
        ("MahApps.Brushes.TextBox.Border.MouseOver", "TextSecondary"),
        ("MahApps.Brushes.ComboBox.Border.Focus", "Accent"),
        ("MahApps.Brushes.ComboBox.Border.MouseOver", "TextSecondary"),
        ("MahApps.Brushes.ComboBox.PopupBorder", "ControlBorder"),
        ("MahApps.Brushes.Button.Border", "ControlBorder"),
        ("MahApps.Brushes.Button.Border.Focus", "Accent"),
        ("MahApps.Brushes.Button.Border.MouseOver", "TextSecondary"),
        ("MahApps.Brushes.Separator", "Line"),
        ("MahApps.Brushes.MenuSeparator.Border", "Line"),
        ("MahApps.Brushes.Menu.Background", "Canvas"),
        ("MahApps.Brushes.ContextMenu.Background", "Canvas"),
        ("MahApps.Brushes.SubMenu.Background", "Canvas"),
        ("MahApps.Brushes.MenuItem.Background", "Canvas"),
        ("MahApps.Brushes.SubmenuItem.Background", "Canvas"),
        ("MahApps.Brushes.ContextMenu.Border", "ControlBorder"),
        ("MahApps.Brushes.SubMenu.Border", "ControlBorder"),
        ("MahApps.Brushes.MenuItem.SelectionFill", "Hover"),
        ("MahApps.Brushes.MenuItem.SelectionStroke", "Hover"),
        ("MahApps.Brushes.MenuItem.BackgroundHighlighted", "Hover"),
        ("MahApps.Brushes.SubmenuItem.BackgroundHighlighted", "Hover"),
        ("MahApps.Brushes.TopMenuItem.SelectionStroke", "Hover"),
        ("MahApps.Brushes.DataGrid.Selection.Background", "Selection"),
        ("MahApps.Brushes.DataGrid.Selection.Background.Inactive", "Selection"),
        ("MahApps.Brushes.DataGrid.Selection.Background.MouseOver", "Selection"),
        ("MahApps.Brushes.DataGrid.Selection.Text", "Text"),
        ("MahApps.Brushes.DataGrid.Selection.Text.Inactive", "Text"),
        ("MahApps.Brushes.DataGrid.Selection.Text.MouseOver", "Text"),

        // Disabled check boxes, radio buttons and switches fade to TextDisabled in both themes (the kit uses a
        // translucent white or black); a checked box or an "on" switch is a TextDisabled shape with a Canvas mark.
        ("MahApps.Brushes.CheckBox.ForegroundUncheckedDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.ForegroundCheckedDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.ForegroundIndeterminateDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.CheckBackgroundStrokeUncheckedDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.CheckBackgroundStrokeCheckedDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.CheckBackgroundStrokeIndeterminateDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.CheckBackgroundFillCheckedDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.CheckBackgroundFillIndeterminateDisabled", "TextDisabled"),
        ("MahApps.Brushes.CheckBox.CheckGlyphForegroundCheckedDisabled", "Canvas"),
        ("MahApps.Brushes.CheckBox.CheckGlyphForegroundIndeterminateDisabled", "Canvas"),
        ("MahApps.Brushes.RadioButton.ForegroundDisabled", "TextDisabled"),
        ("MahApps.Brushes.RadioButton.OuterEllipseStrokeDisabled", "TextDisabled"),
        ("MahApps.Brushes.RadioButton.OuterEllipseCheckedStrokeDisabled", "TextDisabled"),
        ("MahApps.Brushes.RadioButton.CheckGlyphFillDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.ContentForegroundDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.HeaderForegroundDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.StrokeOffDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.KnobFillOffDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.StrokeOnDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.FillOnDisabled", "TextDisabled"),
        ("MahApps.Brushes.ToggleSwitch.KnobFillOnDisabled", "Canvas"),
    ];

    /// <summary>
    /// Brushes of the control kit that become transparent in both themes: the veil the kit lays over a disabled input
    /// (#A5FFFFFF in every kit theme). A disabled input fades its own text and frame instead (Themes/Shell.xaml).
    /// </summary>
    public static readonly IReadOnlyList<string> TransparentControlKitBrushes =
    [
        "MahApps.Brushes.Control.Disabled",
    ];

    /// <summary>Reads one theme's colour of a token from the palette.</summary>
    /// <param name="find">Finds a resource by key (for example <see cref="FrameworkElement.TryFindResource"/>).</param>
    /// <param name="token">The token.</param>
    /// <param name="light">The light theme's colour when true, the dark theme's otherwise.</param>
    /// <returns>The colour.</returns>
    /// <exception cref="InvalidOperationException">The palette has no such colour.</exception>
    public static Color GetColor(Func<string, object?> find, string token, bool light)
    {
        ArgumentNullException.ThrowIfNull(find);
        string key = (light ? LightPrefix : DarkPrefix) + token;
        return find(key) is Color color ? color : throw new InvalidOperationException($"The palette has no colour {key}.");
    }

    /// <summary>Writes the live colours and brushes of one theme into a dictionary (the application's own resources).</summary>
    /// <param name="target">Where the live keys are written; its entries win over the merged dictionaries.</param>
    /// <param name="find">Finds the palette's theme colours by key.</param>
    /// <param name="light">The light theme when true, the dark theme otherwise.</param>
    public static void Apply(ResourceDictionary target, Func<string, object?> find, bool light)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(find);
        var brushes = new Dictionary<string, SolidColorBrush>(StringComparer.Ordinal);
        foreach (string token in Tokens)
        {
            Color color = GetColor(find, token, light);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            brushes[token] = brush;
            target[ColorPrefix + token] = color;
            target[BrushPrefix + token] = brush;
        }

        foreach ((string key, string token) in Aliases)
        {
            target[key] = brushes[token];
        }

        foreach ((string key, string token) in ControlKitBrushes)
        {
            target[key] = brushes[token];
        }

        foreach (string key in TransparentControlKitBrushes)
        {
            target[key] = Brushes.Transparent;
        }
    }
}
