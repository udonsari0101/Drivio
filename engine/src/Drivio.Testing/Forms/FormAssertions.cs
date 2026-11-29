using System.Globalization;
using Drivio.Core.Providers;
using Xunit;

namespace Drivio.Testing.Forms;

/// <summary>
/// The AT-FORM helper: fluent assertions over the add / edit form of one storage kind - its fields in order,
/// their kinds and defaults, their visibility, enabled and requirement conditions, and the rule that the
/// primary action stays disabled until every required field is valid. Failures are xUnit assertion failures
/// that name the storage kind and the field.
/// </summary>
/// <remarks>
/// The form is evaluated with <see cref="ProviderForm"/>, the same pure logic the user interface and the
/// engine use. A user-interface test can pass its own view model's judgement of the primary action to
/// <see cref="PrimaryActionIsGated(IReadOnlyDictionary{string, string}, Func{IReadOnlyDictionary{string, string}, bool})"/>
/// to prove that the screen follows the same rule.
/// </remarks>
public sealed class FormAssertions
{
    private FormAssertions(ProviderDescriptor descriptor)
    {
        Descriptor = descriptor;
    }

    /// <summary>The descriptor under test.</summary>
    public ProviderDescriptor Descriptor { get; }

    /// <summary>The form's fields in order.</summary>
    public IReadOnlyList<ProviderField> Fields => Descriptor.Fields;

    /// <summary>The values a new form starts with (<see cref="ProviderForm.GetDefaults"/>).</summary>
    public IReadOnlyDictionary<string, string> Defaults => ProviderForm.GetDefaults(Descriptor.Fields);

    /// <summary>Starts the assertions for a catalogue entry.</summary>
    /// <param name="storageKey">The catalogue key.</param>
    /// <returns>The assertions.</returns>
    public static FormAssertions For(string storageKey)
    {
        ArgumentNullException.ThrowIfNull(storageKey);
        ProviderDescriptor? descriptor = StorageCatalog.Find(storageKey);
        Assert.True(descriptor is not null, $"The catalogue has no storage kind '{storageKey}'.");
        return new FormAssertions(descriptor);
    }

    /// <summary>Starts the assertions for any descriptor.</summary>
    /// <param name="descriptor">The descriptor.</param>
    /// <returns>The assertions.</returns>
    public static FormAssertions For(ProviderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return new FormAssertions(descriptor);
    }

    /// <summary>The form shows exactly these fields, in this order.</summary>
    /// <param name="keys">The field keys in form order.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasFieldsInOrder(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        string expected = string.Join(", ", keys);
        string actual = string.Join(", ", Fields.Select(field => field.Key));
        Assert.True(expected == actual, $"{Descriptor.Key}: expected the fields [{expected}], the form has [{actual}].");
        return this;
    }

    /// <summary>The form contains these fields in this relative order (other fields may stand between them).</summary>
    /// <param name="keys">Field keys in their expected relative order.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasFieldsInRelativeOrder(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        int previous = -1;
        foreach (string key in keys)
        {
            int index = IndexOf(key);
            Assert.True(index > previous, $"{Descriptor.Key}: '{key}' is not after the fields listed before it.");
            previous = index;
        }

        return this;
    }

    /// <summary>A field has the given kind.</summary>
    /// <param name="key">The field key.</param>
    /// <param name="kind">The expected kind.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasKind(string key, ProviderFieldKind kind)
    {
        ProviderField field = Field(key);
        Assert.True(field.Kind == kind, $"{Descriptor.Key}.{key}: expected kind {kind}, found {field.Kind}.");
        return this;
    }

    /// <summary>A field starts with the given value in a new form; <see langword="null"/> for "empty".</summary>
    /// <param name="key">The field key.</param>
    /// <param name="value">The expected default.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasDefault(string key, string? value)
    {
        Field(key);
        Defaults.TryGetValue(key, out string? actual);
        Assert.True(value == actual, $"{Descriptor.Key}.{key}: expected the default '{value ?? "(empty)"}', found '{actual ?? "(empty)"}'.");
        return this;
    }

    /// <summary>A field's default follows other values (a conditional default).</summary>
    /// <param name="key">The field key.</param>
    /// <param name="values">Values of other fields.</param>
    /// <param name="value">The default expected under those values; <see langword="null"/> for "empty".</param>
    /// <returns>This object.</returns>
    public FormAssertions HasDefaultWhen(string key, IReadOnlyDictionary<string, string> values, string? value)
    {
        ArgumentNullException.ThrowIfNull(values);
        Field(key);
        var given = new Dictionary<string, string>(values, StringComparer.Ordinal);
        given.Remove(key);
        ProviderForm.ApplyDefaults(Fields, given).TryGetValue(key, out string? actual);
        Assert.True(value == actual, $"{Descriptor.Key}.{key}: with {Describe(values)} expected the default '{value ?? "(empty)"}', found '{actual ?? "(empty)"}'.");
        return this;
    }

    /// <summary>A field is always required (in the new form, with its defaults).</summary>
    /// <param name="key">The field key.</param>
    /// <returns>This object.</returns>
    public FormAssertions IsRequired(string key) => IsRequiredWhen(key, Defaults, true);

    /// <summary>A field is optional in the new form, with its defaults.</summary>
    /// <param name="key">The field key.</param>
    /// <returns>This object.</returns>
    public FormAssertions IsOptional(string key) => IsRequiredWhen(key, Defaults, false);

    /// <summary>A field is secret: never shown back, never part of the stored settings.</summary>
    /// <param name="key">The field key.</param>
    /// <param name="secret">The expected answer.</param>
    /// <returns>This object.</returns>
    public FormAssertions IsSecret(string key, bool secret = true)
    {
        ProviderField field = Field(key);
        Assert.True(field.IsSecret == secret, $"{Descriptor.Key}.{key}: expected {(secret ? "a secret" : "a plain")} field.");
        return this;
    }

    /// <summary>A choice field offers exactly these values, in this order.</summary>
    /// <param name="key">The field key.</param>
    /// <param name="values">The expected choice values.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasChoices(string key, params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ProviderField field = Field(key);
        string expected = string.Join(", ", values);
        string actual = string.Join(", ", field.Choices.Select(choice => choice.Value));
        Assert.True(expected == actual, $"{Descriptor.Key}.{key}: expected the choices [{expected}], found [{actual}].");
        return this;
    }

    /// <summary>A number field has this range.</summary>
    /// <param name="key">The field key.</param>
    /// <param name="minimum">The expected minimum; <see langword="null"/> for none.</param>
    /// <param name="maximum">The expected maximum; <see langword="null"/> for none.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasRange(string key, double? minimum, double? maximum)
    {
        ProviderField field = Field(key);
        Assert.True(field.Minimum == minimum && field.Maximum == maximum, $"{Descriptor.Key}.{key}: expected the range {minimum}..{maximum}, found {field.Minimum}..{field.Maximum}.");
        return this;
    }

    /// <summary>Whether a field is visible under the given values (completed with the defaults).</summary>
    /// <param name="key">The field key.</param>
    /// <param name="values">Values of the form.</param>
    /// <param name="visible">The expected answer.</param>
    /// <returns>This object.</returns>
    public FormAssertions IsVisibleWhen(string key, IReadOnlyDictionary<string, string> values, bool visible)
    {
        ProviderFieldState state = State(key, values);
        Assert.True(state.IsVisible == visible, $"{Descriptor.Key}.{key}: with {Describe(values)} expected the field {(visible ? "shown" : "hidden")}.");
        return this;
    }

    /// <summary>Whether a field can be edited under the given values (completed with the defaults).</summary>
    /// <param name="key">The field key.</param>
    /// <param name="values">Values of the form.</param>
    /// <param name="enabled">The expected answer.</param>
    /// <returns>This object.</returns>
    public FormAssertions IsEnabledWhen(string key, IReadOnlyDictionary<string, string> values, bool enabled)
    {
        ProviderFieldState state = State(key, values);
        Assert.True(state.IsEnabled == enabled, $"{Descriptor.Key}.{key}: with {Describe(values)} expected the field {(enabled ? "enabled" : "disabled")}.");
        return this;
    }

    /// <summary>Whether a field needs a value under the given values (completed with the defaults).</summary>
    /// <param name="key">The field key.</param>
    /// <param name="values">Values of the form.</param>
    /// <param name="required">The expected answer.</param>
    /// <returns>This object.</returns>
    public FormAssertions IsRequiredWhen(string key, IReadOnlyDictionary<string, string> values, bool required)
    {
        ProviderFieldState state = State(key, values);
        Assert.True(state.IsRequired == required, $"{Descriptor.Key}.{key}: with {Describe(values)} expected the field {(required ? "required" : "optional")}.");
        return this;
    }

    /// <summary>A value is rejected for a field, with a given rule.</summary>
    /// <param name="key">The field key.</param>
    /// <param name="value">The value.</param>
    /// <param name="code">The rule that must reject it.</param>
    /// <param name="values">Other values of the form; <see langword="null"/> for the defaults.</param>
    /// <returns>This object.</returns>
    public FormAssertions Rejects(string key, string value, FieldValidationCode code, IReadOnlyDictionary<string, string>? values = null)
    {
        var all = new Dictionary<string, string>(Complete(values ?? Defaults), StringComparer.Ordinal) { [key] = value };
        FieldValidationError? error = ProviderForm.Validate(Fields, all).GetError(key);
        Assert.True(error?.Code == code, $"{Descriptor.Key}.{key}: expected '{value}' to be rejected with {code}, found {(error is null ? "no error" : error.Code.ToString())}.");
        return this;
    }

    /// <summary>
    /// The primary action ("add" / "save") is disabled until every required field is valid, judged with
    /// <see cref="ProviderForm.Validate"/>: enabled for the complete <paramref name="validValues"/>, disabled
    /// for the new form when it has a required field without default, and disabled whenever one of the fields
    /// that are required under <paramref name="validValues"/> is emptied.
    /// </summary>
    /// <param name="validValues">A complete, valid set of values (secrets included).</param>
    /// <returns>This object.</returns>
    public FormAssertions PrimaryActionIsGated(IReadOnlyDictionary<string, string> validValues) =>
        PrimaryActionIsGated(validValues, values => ProviderForm.Validate(Fields, values).IsValid);

    /// <summary>
    /// The primary action is disabled until every required field is valid, judged by the caller's own logic
    /// (for example a view model's "can add"), which must agree with <see cref="ProviderForm.Validate"/> for
    /// every value set tried.
    /// </summary>
    /// <param name="validValues">A complete, valid set of values (secrets included).</param>
    /// <param name="isPrimaryEnabled">Puts the values into the screen and tells whether its primary action is enabled.</param>
    /// <returns>This object.</returns>
    public FormAssertions PrimaryActionIsGated(
        IReadOnlyDictionary<string, string> validValues, Func<IReadOnlyDictionary<string, string>, bool> isPrimaryEnabled)
    {
        ArgumentNullException.ThrowIfNull(validValues);
        ArgumentNullException.ThrowIfNull(isPrimaryEnabled);
        IReadOnlyDictionary<string, string> complete = Complete(validValues);
        ProviderValidationResult validation = ProviderForm.Validate(Fields, complete);
        Assert.True(validation.IsValid, $"{Descriptor.Key}: the values meant to be valid are not: {string.Join(", ", validation.Errors.Select(error => error.FieldKey + "=" + error.Code))}.");
        Assert.True(isPrimaryEnabled(complete), $"{Descriptor.Key}: the primary action is disabled although every field is valid.");

        IReadOnlyDictionary<string, string> defaults = Defaults;
        bool defaultsValid = ProviderForm.Validate(Fields, defaults).IsValid;
        Assert.True(isPrimaryEnabled(defaults) == defaultsValid, $"{Descriptor.Key}: for the new form the primary action is {(defaultsValid ? "disabled" : "enabled")}, but the form is {(defaultsValid ? "valid" : "invalid")}.");

        foreach (ProviderFieldState state in ProviderForm.GetStates(Fields, complete).Where(state => state.IsRequired))
        {
            var without = new Dictionary<string, string>(complete, StringComparer.Ordinal);
            without.Remove(state.Field.Key);
            if (state.Field.DefaultValue is not null || state.Field.ConditionalDefaults.Count > 0)
            {
                // An emptied field with a default is filled again by the form; blank it explicitly instead.
                without[state.Field.Key] = string.Empty;
            }

            ProviderValidationResult missing = ProviderForm.Validate(Fields, without);
            Assert.True(missing.GetError(state.Field.Key)?.Code == FieldValidationCode.Required, $"{Descriptor.Key}.{state.Field.Key}: an empty required field is not rejected as missing.");
            Assert.False(isPrimaryEnabled(without), $"{Descriptor.Key}.{state.Field.Key}: the primary action stays enabled while the required field is empty.");
        }

        return this;
    }

    /// <summary>
    /// Every text key of the form - fields, their placeholders, descriptions and help, choices, folder sources,
    /// sub-kinds and the descriptor's note - has a text in each of the given languages.
    /// </summary>
    /// <param name="languages">Per language (for example "en", "ko"), the lookup of a key's text; <see langword="null"/> or empty for a missing text.</param>
    /// <returns>This object.</returns>
    public FormAssertions HasTexts(IReadOnlyDictionary<string, Func<string, string?>> languages)
    {
        ArgumentNullException.ThrowIfNull(languages);
        List<string> keys = [.. TextKeys()];
        foreach ((string language, Func<string, string?> lookup) in languages)
        {
            List<string> missing = [.. keys.Where(key => string.IsNullOrWhiteSpace(lookup(key)))];
            Assert.True(missing.Count == 0, $"{Descriptor.Key}: no {language} text for {string.Join(", ", missing)}.");
        }

        return this;
    }

    /// <summary>The text keys the form shows, de-duplicated, in form order.</summary>
    /// <returns>The keys.</returns>
    public IEnumerable<string> TextKeys()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? key in Keys())
        {
            if (!string.IsNullOrEmpty(key) && seen.Add(key))
            {
                yield return key;
            }
        }

        IEnumerable<string?> Keys()
        {
            yield return Descriptor.NoteKey;
            foreach (ProviderSubKind subKind in Descriptor.SubKinds)
            {
                yield return subKind.LabelKey;
            }

            foreach (ProviderField field in Fields)
            {
                yield return field.LabelKey;
                yield return field.PlaceholderKey;
                yield return field.DescriptionKey;
                yield return field.HelpKey;
                foreach (ProviderFieldChoice choice in field.Choices)
                {
                    yield return choice.LabelKey;
                    yield return choice.DescriptionKey;
                }

                foreach (RemoteFolderSource source in field.FolderSources)
                {
                    yield return source.LabelKey;
                }
            }
        }
    }

    private ProviderField Field(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        int index = IndexOf(key);
        return Fields[index];
    }

    private int IndexOf(string key)
    {
        for (int i = 0; i < Fields.Count; i++)
        {
            if (string.Equals(Fields[i].Key, key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        Assert.Fail($"{Descriptor.Key}: the form has no field '{key}' (fields: {string.Join(", ", Fields.Select(field => field.Key))}).");
        return -1;
    }

    private ProviderFieldState State(string key, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return ProviderForm.GetState(Field(key), Complete(values));
    }

    private IReadOnlyDictionary<string, string> Complete(IReadOnlyDictionary<string, string> values) => ProviderForm.ApplyDefaults(Fields, values);

    private static string Describe(IReadOnlyDictionary<string, string> values) =>
        values.Count == 0 ? "no values" : string.Join(", ", values.Select(pair => pair.Key + "=" + pair.Value.ToString(CultureInfo.InvariantCulture)));
}
