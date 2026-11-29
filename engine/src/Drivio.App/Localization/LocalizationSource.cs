using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using Drivio.Localization;

namespace Drivio.App.Localization;

/// <summary>
/// The binding source of every text in XAML: an indexer by string key over the runtime localiser, whose
/// change notifications always arrive on the user-interface thread.
/// </summary>
/// <remarks>
/// <para>XAML binds to the indexer through <see cref="TextExtension"/> (<c>{loc:Text ui.titlebar.add}</c>) or,
/// when the key itself comes from a view model, through <see cref="KeyExtension"/>. A language switch raises
/// <c>Item[]</c> and <see cref="Revision"/>, so every bound text renders again without re-creating a window.</para>
/// <para>The localiser raises its events on whichever thread made the change; this source posts them to the
/// thread that created it (the user-interface thread).</para>
/// </remarks>
internal sealed class LocalizationSource : INotifyPropertyChanged
{
    private static LocalizationSource? s_current;
    private readonly System.Windows.Threading.Dispatcher? _dispatcher;
    private long _revision;

    /// <summary>Creates a source over a localiser, bound to the current thread's dispatcher.</summary>
    /// <param name="localizer">The localiser.</param>
    public LocalizationSource(ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        Localizer = localizer;
        _dispatcher = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
        localizer.Changed += OnLocalizerChanged;
    }

    /// <summary>
    /// The source XAML binds to. Set once at start-up (and by tests); until then a source over the built-in
    /// English texts, so that designers and early errors still render text.
    /// </summary>
    public static LocalizationSource Current
    {
        get => s_current ??= new LocalizationSource(new Localizer(new LocalizerOptions { Language = "en" }));
        set => s_current = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The localiser behind the source.</summary>
    public ILocalizer Localizer { get; }

    /// <summary>Grows by one with every change of the texts in force; MultiBindings include it so that they evaluate again.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>The text of a key; <c>!key!</c> when no language has it.</summary>
    /// <param name="key">The string key.</param>
    /// <returns>The text.</returns>
    public string this[string key] => Localizer[key];

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the user-interface thread after the texts in force changed.</summary>
    public event EventHandler? Changed;

    private void OnLocalizerChanged(object? sender, LocalizerChangedEventArgs e)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            RaiseChanged();
        }
        else if (!_dispatcher.HasShutdownStarted)
        {
            _dispatcher.BeginInvoke(RaiseChanged);
        }
    }

    private void RaiseChanged()
    {
        Interlocked.Increment(ref _revision);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Revision)));
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// <c>{loc:Text ui.titlebar.add}</c>: a one-way binding to the text of a fixed key that follows language
/// switches. Usable on any dependency property, in templates and in setters.
/// </summary>
[System.Windows.Markup.MarkupExtensionReturnType(typeof(object))]
internal sealed class TextExtension : System.Windows.Markup.MarkupExtension
{
    /// <summary>Creates the extension without a key.</summary>
    public TextExtension()
    {
    }

    /// <summary>Creates the extension for a key.</summary>
    /// <param name="key">The string key.</param>
    public TextExtension(string key) => Key = key;

    /// <summary>The string key.</summary>
    [System.Windows.Markup.ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// <see langword="true"/> for a command that opens more UI before it acts (an editor, a window, a confirmation):
    /// the text gets a trailing ellipsis unless the catalogue text already ends with one (<see cref="CommandText"/>).
    /// </summary>
    public bool Ellipsis { get; set; }

    /// <inheritdoc />
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationSource.Current,
            Mode = BindingMode.OneWay,
            Converter = Ellipsis ? EllipsisConverter.Instance : null,
        };
        return binding.ProvideValue(serviceProvider);
    }
}

/// <summary>Texts of commands in the platform's convention.</summary>
internal static class CommandText
{
    /// <summary>The ellipsis a command text ends with when the command opens more UI before it acts.</summary>
    public const string Ellipsis = "\u2026";

    /// <summary>
    /// The text of a command that opens more UI before it acts (Edit…, Remove…): the text with a trailing ellipsis,
    /// unless it already ends with one ("…" or "...") or is empty. The catalogue keeps one text per command for every
    /// place it appears, so the ellipsis is added where the command opens more UI.
    /// </summary>
    /// <param name="text">The catalogue text.</param>
    /// <returns>The text with its ellipsis.</returns>
    public static string WithEllipsis(string? text)
    {
        string value = (text ?? string.Empty).TrimEnd();
        return value.Length == 0 || value.EndsWith(Ellipsis, StringComparison.Ordinal) || value.EndsWith("...", StringComparison.Ordinal)
            ? value
            : value + Ellipsis;
    }
}

/// <summary>Adds the trailing ellipsis of <see cref="CommandText.WithEllipsis"/> to a bound text.</summary>
internal sealed class EllipsisConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static EllipsisConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        CommandText.WithEllipsis(value as string);

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// <c>{loc:Key {Binding TitleKey}}</c>: the text of a key that a view model supplies, re-evaluated when the
/// key or the language changes. Optional <see cref="Arguments"/> fill the text's placeholders.
/// </summary>
[System.Windows.Markup.MarkupExtensionReturnType(typeof(object))]
internal sealed class KeyExtension : System.Windows.Markup.MarkupExtension
{
    /// <summary>Creates the extension.</summary>
    public KeyExtension()
    {
    }

    /// <summary>Creates the extension for a key binding.</summary>
    /// <param name="key">The binding that yields the key.</param>
    public KeyExtension(BindingBase key) => Key = key;

    /// <summary>The binding that yields the key.</summary>
    [System.Windows.Markup.ConstructorArgument("key")]
    public BindingBase? Key { get; set; }

    /// <summary>A binding that yields the first value for the text's placeholders; <see langword="null"/> for none.</summary>
    public BindingBase? Argument { get; set; }

    /// <summary>A binding that yields the second value for the text's placeholders; <see langword="null"/> for none.</summary>
    public BindingBase? Argument2 { get; set; }

    /// <inheritdoc />
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var multi = new MultiBinding { Converter = LocalizedKeyConverter.Instance, Mode = BindingMode.OneWay };
        multi.Bindings.Add(Key ?? new Binding());
        multi.Bindings.Add(new Binding(nameof(LocalizationSource.Revision)) { Source = LocalizationSource.Current });
        if (Argument is not null)
        {
            multi.Bindings.Add(Argument);
        }

        if (Argument2 is not null)
        {
            multi.Bindings.Add(Argument2);
        }

        return multi.ProvideValue(serviceProvider);
    }
}

/// <summary>Turns a key (the first value) into its text, filled with the values after the second (the revision).</summary>
internal sealed class LocalizedKeyConverter : IMultiValueConverter
{
    /// <summary>The shared instance.</summary>
    public static LocalizedKeyConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (values.Length == 0 || values[0] is not string key || key.Length == 0)
        {
            return string.Empty;
        }

        ILocalizer localizer = LocalizationSource.Current.Localizer;
        if (values.Length <= 2)
        {
            return localizer[key];
        }

        object?[] arguments = new object?[values.Length - 2];
        for (int index = 2; index < values.Length; index++)
        {
            arguments[index - 2] = values[index] == DependencyProperty.UnsetValue ? null : values[index];
        }

        return localizer.Format(key, arguments);
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>A page title: the page's own title text when it has one, otherwise the text of its title key (values: text, key, revision).</summary>
internal sealed class TitleConverter : IMultiValueConverter
{
    /// <summary>The shared instance.</summary>
    public static TitleConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (values.Length > 0 && values[0] is string { Length: > 0 } text)
        {
            return text;
        }

        return values.Length > 1 && values[1] is string { Length: > 0 } key ? LocalizationSource.Current[key] : string.Empty;
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
