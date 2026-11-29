using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Drivio.Desktop;

/// <summary>
/// The states a mark can show (docs/UI.md "Status marks"): none, a turning ring, a filled dot, a warning triangle, a
/// cross, and the information mark of dialogs and notices.
/// </summary>
internal enum StatusTone
{
    Neutral,
    Busy,
    Success,
    Warning,
    Danger,
    Info,
}

/// <summary>
/// A Material Design icon from Icons.axaml, drawn in its 24 x 24 box and scaled to the control's size. The colour is
/// the inherited foreground, so icons follow the text colour and the theme. Never mirrored: callers pick the arrow for
/// right-to-left layouts themselves.
/// </summary>
internal sealed class Glyph : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<Glyph, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<Glyph>();

    static Glyph()
    {
        AffectsRender<Glyph>(DataProperty, ForegroundProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<Glyph>(false);
        FocusableProperty.OverrideDefaultValue<Glyph>(false);
    }

    public Glyph(string icon, double size = 16)
    {
        Icon = icon;
        Width = size;
        Height = size;
        VerticalAlignment = VerticalAlignment.Center;
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>The icon name: the PackIconMaterialKind name without the "Icon." prefix.</summary>
    public string Icon
    {
        get => field;
        set
        {
            field = value;
            Data = Application.Current?.TryGetResource("Icon." + value, null, out object? data) == true ? data as Geometry : null;
        }
    } = string.Empty;

    protected override bool BypassFlowDirectionPolicies => true;

    public override void Render(DrawingContext context)
    {
        if (Data is not { } data || Foreground is not { } brush) return;
        double scale = Math.Min(Bounds.Width, Bounds.Height) / 24;
        if (scale <= 0) return;
        var transform = Matrix.CreateScale(scale, scale) *
            Matrix.CreateTranslation((Bounds.Width - (24 * scale)) / 2, (Bounds.Height - (24 * scale)) / 2);
        using (context.PushTransform(transform))
        {
            context.DrawGeometry(brush, null, data);
        }
    }
}

/// <summary>
/// The mark before a state text (docs/UI.md "Status marks"): a filled dot (connected), a small turning ring (busy),
/// a warning triangle (sign-in required, needs attention), a cross (error) or nothing (not connected). The text next to
/// it carries the meaning, so the mark is hidden from assistive technology.
/// </summary>
internal sealed class StatusMark : Panel
{
    private readonly Ellipse _dot = new() { Classes = { "dot" } };
    private readonly Arc _ring = new() { Width = 10, Height = 10, StartAngle = 0, SweepAngle = 280, Classes = { "ring" }, RenderTransform = new RotateTransform() };
    private readonly Glyph _icon = new("AlertOutline", 14);
    private StatusTone? _tone;

    public StatusMark() : this(14)
    {
    }

    public StatusMark(double size)
    {
        Width = size;
        Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        _dot.HorizontalAlignment = _ring.HorizontalAlignment = _icon.HorizontalAlignment = HorizontalAlignment.Center;
        _dot.VerticalAlignment = _ring.VerticalAlignment = VerticalAlignment.Center;
        _icon.Width = _icon.Height = size;
        Children.Add(_dot);
        Children.Add(_ring);
        Children.Add(_icon);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Tone = StatusTone.Neutral;
    }

    public StatusTone Tone
    {
        get => _tone ?? StatusTone.Neutral;
        set
        {
            if (_tone == value) return;
            _tone = value;
            IsVisible = value != StatusTone.Neutral;
            _dot.IsVisible = value == StatusTone.Success;
            _ring.IsVisible = value == StatusTone.Busy;
            _icon.IsVisible = value is StatusTone.Warning or StatusTone.Danger or StatusTone.Info;
            _icon.Icon = value switch
            {
                StatusTone.Danger => "Close",
                StatusTone.Info => "InformationOutline",
                _ => "AlertOutline",
            };
            Ui.SetTone(_icon, value);
        }
    }
}

/// <summary>Small builders for the shell's controls. Colours come from Theme.axaml classes only.</summary>
internal static class Ui
{
    private static readonly string[] ToneClasses = ["secondary", "success", "warning", "danger"];

    /// <summary>Sets the colour class of a text or glyph for a state; neutral and busy use the secondary text colour.</summary>
    public static void SetTone(StyledElement element, StatusTone? tone)
    {
        foreach (string name in ToneClasses) element.Classes.Remove(name);
        string? wanted = tone switch
        {
            StatusTone.Success => "success",
            StatusTone.Warning => "warning",
            StatusTone.Danger => "danger",
            StatusTone.Busy or StatusTone.Info or StatusTone.Neutral => "secondary",
            _ => null,
        };
        if (wanted is not null) element.Classes.Add(wanted);
    }

    /// <summary>A text block; a wrapping one keeps Korean words whole (<see cref="WordWrap"/>).</summary>
    public static TextBlock Text(string text, string? style = null, bool wrap = true)
    {
        TextBlock block = wrap ? new WrappingText() : new TextBlock();
        block.Text = text;
        block.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        if (!wrap) block.TextTrimming = TextTrimming.CharacterEllipsis;
        AddClasses(block, style);
        return block;
    }

    /// <summary>A text button (plain, "primary", "link" or "link danger"). The label is its accessible name.</summary>
    public static Button Button(string id, string label, string? style = null)
    {
        var button = new Button { Content = label };
        AddClasses(button, style);
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, label);
        return button;
    }

    /// <summary>Changes the label of a text button and its accessible name.</summary>
    public static void SetButton(Button button, string label)
    {
        if (!Equals(button.Content, label)) button.Content = label;
        AutomationProperties.SetName(button, label);
    }

    public static void SetLabel(Control control, string label)
    {
        AutomationProperties.SetName(control, label);
        ToolTip.SetTip(control, label);
    }

    public static Border HLine() => new() { Classes = { "hline" } };

    public static Border VLine() => new() { Classes = { "vline" } };

    /// <summary>
    /// A label above an input (docs/UI.md: labels above inputs; long translations wrap), at most
    /// <paramref name="maxWidth"/> wide and aligned to the leading edge.
    /// </summary>
    public static Control Labelled(string label, Control input, double maxWidth = double.PositiveInfinity)
    {
        AutomationProperties.SetName(input, label);
        var caption = Text(label);
        var block = new StackPanel { Spacing = 4, Children = { caption, input } };
        return double.IsInfinity(maxWidth) ? block : new FormColumn(maxWidth) { Child = block };
    }

    /// <summary>
    /// The centred column used for the lock screen and the engine states: one heading, one sentence, the actions and,
    /// where there is progress, a thin progress bar. No icons (docs/UI.md "Lock and engine states").
    /// </summary>
    public static Control StateColumn(string title, string? text, bool progress, params Control[] actions)
    {
        var body = new StackPanel { Spacing = 8, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };
        var heading = Text(title, "title");
        heading.TextAlignment = TextAlignment.Center;
        AutomationProperties.SetHeadingLevel(heading, 1);
        body.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var detail = Text(text, "secondary");
            detail.TextAlignment = TextAlignment.Center;
            body.Children.Add(detail);
        }
        if (progress)
        {
            body.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 240, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
        }
        if (actions.Length > 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
            foreach (Control action in actions) row.Children.Add(action);
            body.Children.Add(row);
        }
        return body;
    }

    private static void AddClasses(StyledElement element, string? style)
    {
        if (style is null) return;
        foreach (string name in style.Split(' ', StringSplitOptions.RemoveEmptyEntries)) element.Classes.Add(name);
    }
}

/// <summary>
/// Lays its child out at the available width but no wider than <see cref="MaxColumnWidth"/>, on the leading edge
/// (a plain Stretch with MaxWidth would centre it). Used for forms and inputs that must not grow across wide windows.
/// </summary>
internal sealed class FormColumn(double maxColumnWidth) : Decorator
{
    public double MaxColumnWidth { get; } = maxColumnWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;
        child.Measure(availableSize.WithWidth(Math.Min(availableSize.Width, MaxColumnWidth)));
        return child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(0, 0, Math.Min(finalSize.Width, MaxColumnWidth), finalSize.Height));
        return finalSize;
    }
}

/// <summary>
/// Line breaking at spaces only for Korean (the CSS "keep-all" rule): Avalonia breaks Hangul between any two syllables,
/// so "보안 연결" can end a line after "보". While <see cref="KeepWords"/> is on (the interface language is Korean), the
/// texts of <see cref="WrappingText"/> and <see cref="WrappingSelectableText"/> get a WORD JOINER (U+2060, no break, no
/// width) between the letters of every word that contains Hangul, so lines break at spaces as Korean readers expect.
/// </summary>
internal static class WordWrap
{
    public const char Joiner = '⁠';

    public static bool KeepWords { get; set; }

    /// <summary>The text as displayed: unchanged unless <see cref="KeepWords"/> is on and it contains Hangul.</summary>
    public static string? Apply(string? text)
    {
        if (!KeepWords || string.IsNullOrEmpty(text) || !text.Any(IsHangul)) return text;
        var result = new System.Text.StringBuilder(text.Length * 2);
        for (int i = 0; i < text.Length; i++)
        {
            char current = text[i];
            result.Append(current);
            if (i + 1 >= text.Length) break;
            char next = text[i + 1];
            if (current == Joiner || next == Joiner || char.IsWhiteSpace(current) || char.IsWhiteSpace(next)) continue;
            if (char.IsHighSurrogate(current)) continue;
            if (IsHangul(current) || IsHangul(next)) result.Append(Joiner);
        }
        return result.ToString();
    }

    /// <summary>The text without the joiners <see cref="Apply"/> added (for the clipboard).</summary>
    public static string Strip(string? text) => text?.Replace(Joiner.ToString(), string.Empty, StringComparison.Ordinal) ?? string.Empty;

    private static bool IsHangul(char c) => c is (>= '가' and <= '힣') or (>= 'ᄀ' and <= 'ᇿ') or (>= '㄰' and <= '㆏');
}

/// <summary>A wrapping text block that keeps Korean words whole (<see cref="WordWrap"/>); styled as a TextBlock.</summary>
internal sealed class WrappingText : TextBlock
{
    static WrappingText() =>
        TextProperty.OverrideMetadata<WrappingText>(new StyledPropertyMetadata<string?>(coerce: (_, value) => WordWrap.Apply(value)));

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override AutomationPeer OnCreateAutomationPeer() => new NamedTextPeer(this);
}

/// <summary>A wrapping selectable text block that keeps Korean words whole; styled as a SelectableTextBlock.</summary>
internal sealed class WrappingSelectableText : SelectableTextBlock
{
    static WrappingSelectableText() =>
        TextProperty.OverrideMetadata<WrappingSelectableText>(new StyledPropertyMetadata<string?>(coerce: (_, value) => WordWrap.Apply(value)));

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override AutomationPeer OnCreateAutomationPeer() => new NamedTextPeer(this);
}

/// <summary>
/// The automation peer of the shell's text blocks. Avalonia's text peer always answers with the text, so a name set
/// with <see cref="AutomationProperties.SetName"/> ("Mount point: R:\") never reached assistive technology; this one
/// answers with that name when there is one, otherwise with the text without the joiners of <see cref="WordWrap"/>.
/// </summary>
internal sealed class NamedTextPeer(TextBlock owner) : TextBlockAutomationPeer(owner)
{
    protected override string GetNameCore() =>
        AutomationProperties.GetName(Owner) is { Length: > 0 } name ? name : WordWrap.Strip(base.GetNameCore());
}

/// <summary>
/// A heading inside a list (the group headings of the wizard's storage list). It stays a disabled, unfocusable item, so
/// that it can be neither chosen nor reached with the arrow keys; assistive technology sees a heading (text with its
/// heading level), not an unavailable option.
/// </summary>
internal sealed class ListHeadingItem : ListBoxItem
{
    public ListHeadingItem()
    {
        IsEnabled = false;
        Focusable = false;
        AutomationProperties.SetHeadingLevel(this, 2);
    }

    protected override Type StyleKeyOverride => typeof(ListBoxItem);

    protected override AutomationPeer OnCreateAutomationPeer() => new HeadingPeer(this);

    private sealed class HeadingPeer(ListHeadingItem owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override bool IsEnabledCore() => true;

        protected override bool IsKeyboardFocusableCore() => false;

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;

        // The heading's name is its text; its label and line would only repeat it.
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
    }
}

/// <summary>
/// A text tab (the main tabs, docs/UI.md "Window"; the Activity sub-tabs): a button that is the current tab or not.
/// Assistive technology sees a tab item with its selected state (the SelectionItem pattern) inside a
/// <see cref="NavigationStrip"/>. Only the current tab is a tab stop; the arrow keys move between the tabs and Enter or
/// Space activates the focused one, as the Windows client's NavigationTab does.
/// </summary>
internal sealed class NavigationTab : Button
{
    private bool _isCurrent;

    public NavigationTab() => KeyboardNavigation.SetIsTabStop(this, false);

    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>The current tab: the "current" style class, the only tab stop of the strip, and selected for UIA.</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            Classes.Set("current", value);
            KeyboardNavigation.SetIsTabStop(this, value);
            (ControlAutomationPeer.FromElement(this) as NavigationTabPeer)?.RaiseSelected(!value, value);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new NavigationTabPeer(this);

    internal sealed class NavigationTabPeer(NavigationTab owner) : ButtonAutomationPeer(owner), ISelectionItemProvider
    {
        private NavigationTab Tab => (NavigationTab)base.Owner;

        public bool IsSelected => Tab.IsCurrent;

        public ISelectionProvider? SelectionContainer =>
            Tab.Parent is Control strip ? ControlAutomationPeer.CreatePeerForElement(strip) as ISelectionProvider : null;

        public void Select()
        {
            if (!Tab.IsCurrent && Tab.IsEffectivelyEnabled) Invoke();
        }

        public void AddToSelection() => Select();

        public void RemoveFromSelection()
        {
        }

        internal void RaiseSelected(bool before, bool now) =>
            RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, before, now);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;
    }
}

/// <summary>
/// The strip of <see cref="NavigationTab"/>s: one tab stop (the current tab), Left and Right (mirrored in a right-to-left
/// layout), Home and End move the focus between the enabled tabs without switching the page. A tab list for UIA.
/// </summary>
internal sealed class NavigationStrip : StackPanel
{
    public NavigationStrip()
    {
        Orientation = Orientation.Horizontal;
        AddHandler(KeyDownEvent, HandleKey, RoutingStrategies.Tunnel);
    }

    private void HandleKey(object? sender, KeyEventArgs args)
    {
        if (args.Handled || args.KeyModifiers != KeyModifiers.None) return;
        List<NavigationTab> tabs = [.. Children.OfType<NavigationTab>().Where(tab => tab.IsVisible && tab.IsEffectivelyEnabled)];
        int index = tabs.FindIndex(tab => tab.IsFocused);
        if (index < 0) return;
        bool rtl = FlowDirection == FlowDirection.RightToLeft;
        int? target = args.Key switch
        {
            Key.Right => index + (rtl ? -1 : 1),
            Key.Left => index + (rtl ? 1 : -1),
            Key.Home => 0,
            Key.End => tabs.Count - 1,
            _ => null,
        };
        if (target is not { } next) return;
        args.Handled = true;
        tabs[(next + tabs.Count) % tabs.Count].Focus(NavigationMethod.Directional);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StripPeer(this);

    private sealed class StripPeer(NavigationStrip owner) : ControlAutomationPeer(owner), ISelectionProvider
    {
        public bool CanSelectMultiple => false;

        public bool IsSelectionRequired => false;

        public IReadOnlyList<AutomationPeer> GetSelection() =>
            [.. ((NavigationStrip)Owner).Children.OfType<NavigationTab>().Where(tab => tab.IsCurrent).Select(ControlAutomationPeer.CreatePeerForElement)];

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tab;

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>A combo-box entry: a value and its visible label.</summary>
internal sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}
