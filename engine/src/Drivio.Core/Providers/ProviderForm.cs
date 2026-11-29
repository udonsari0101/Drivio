using System.Globalization;
using System.Text.RegularExpressions;

namespace Drivio.Core.Providers;

/// <summary>Why a field's value was rejected.</summary>
public enum FieldValidationCode
{
    /// <summary>A required field has no value.</summary>
    Required = 0,

    /// <summary>The value is not a number, or has more decimal places than allowed.</summary>
    InvalidNumber = 1,

    /// <summary>The number is below <see cref="ProviderField.Minimum"/> or above <see cref="ProviderField.Maximum"/>.</summary>
    OutOfRange = 2,

    /// <summary>The value is longer than <see cref="ProviderField.MaxLength"/>.</summary>
    TooLong = 3,

    /// <summary>The value does not match <see cref="ProviderField.Pattern"/>.</summary>
    PatternMismatch = 4,

    /// <summary>The value is not one of <see cref="ProviderField.Choices"/>.</summary>
    NotAChoice = 5,

    /// <summary>The value is not an absolute http or https address.</summary>
    InvalidUrl = 6,

    /// <summary>The value is not <c>true</c> or <c>false</c>.</summary>
    InvalidBoolean = 7,

    /// <summary>The value of an address-list field cannot be decoded, or has more entries than allowed.</summary>
    InvalidAddress = 8,

    /// <summary>The value of a remote-folder field cannot be decoded.</summary>
    InvalidFolder = 9,

    /// <summary>A rule of the provider itself was violated; <see cref="FieldValidationError.MessageKey"/> names it.</summary>
    Custom = 10,
}

/// <summary>One rejected field.</summary>
public sealed record FieldValidationError
{
    /// <summary>The <see cref="ProviderField.Key"/> of the field at fault.</summary>
    public required string FieldKey { get; init; }

    /// <summary>The rule that was violated.</summary>
    public required FieldValidationCode Code { get; init; }

    /// <summary>
    /// String key of the message. For the built-in rules this is the matching key of
    /// <see cref="ProviderStringKeys.Validation"/>; providers supply their own key with
    /// <see cref="FieldValidationCode.Custom"/>.
    /// </summary>
    public required string MessageKey { get; init; }

    /// <summary>
    /// Values to insert into the message, in the order the message expects them (for
    /// <see cref="FieldValidationCode.OutOfRange"/>: minimum, maximum; for <see cref="FieldValidationCode.TooLong"/>:
    /// the limit). Invariant text.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>The outcome of validating a form.</summary>
/// <param name="Errors">The rejected fields, in form order; at most one error per field. Empty when everything is valid.</param>
public sealed record ProviderValidationResult(IReadOnlyList<FieldValidationError> Errors)
{
    /// <summary>The result of a form without errors.</summary>
    public static ProviderValidationResult Valid { get; } = new([]);

    /// <summary><c>true</c> when there is no error.</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>The error of the given field, or <c>null</c> when that field is valid.</summary>
    public FieldValidationError? GetError(string fieldKey)
    {
        foreach (FieldValidationError error in Errors)
        {
            if (string.Equals(error.FieldKey, fieldKey, StringComparison.Ordinal))
            {
                return error;
            }
        }

        return null;
    }
}

/// <summary>How one field presents itself for the current values of the form.</summary>
/// <param name="Field">The field.</param>
/// <param name="IsVisible">Whether <see cref="ProviderField.VisibleWhen"/> holds.</param>
/// <param name="IsEnabled">Whether the field can be edited: visible, not read-only and <see cref="ProviderField.EnabledWhen"/> holds.</param>
/// <param name="IsRequired">Whether a value is required right now: visible, enabled, and <see cref="ProviderField.Required"/> or <see cref="ProviderField.RequiredWhen"/> applies.</param>
/// <param name="IsManualEntry">For remote-choice fields: whether <see cref="ProviderField.ManualEntryWhen"/> holds and the value is typed.</param>
public sealed record ProviderFieldState(ProviderField Field, bool IsVisible, bool IsEnabled, bool IsRequired, bool IsManualEntry);

/// <summary>
/// The pure logic of a metadata-driven form: defaults, visibility, enabled state, requirement and validation.
/// Used by the user interface while the user types, by the engine before a drive is saved or connected, and by
/// provider factories. Every method is thread-safe and free of side effects.
/// </summary>
public static class ProviderForm
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The values a new form starts with: every field's default, with conditional defaults resolved against
    /// the defaults of the other fields. Fields without a default are absent from the result.
    /// </summary>
    /// <param name="fields">The fields in form order.</param>
    /// <exception cref="FormatException">A condition in the metadata is malformed.</exception>
    public static Dictionary<string, string> GetDefaults(IReadOnlyList<ProviderField> fields) =>
        ApplyDefaults(fields, new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>
    /// The effective values of a form: the given values, completed with the default of every field that has
    /// no (or only a white-space) value. Conditional defaults are resolved against the result, so a default
    /// port follows a stored "secure connection" choice. Keys that belong to no field are kept as they are.
    /// </summary>
    /// <param name="fields">The fields in form order.</param>
    /// <param name="values">The stored or typed values keyed by field key.</param>
    /// <returns>A new dictionary; <paramref name="values"/> is not modified.</returns>
    /// <exception cref="FormatException">A condition in the metadata is malformed.</exception>
    public static Dictionary<string, string> ApplyDefaults(IReadOnlyList<ProviderField> fields, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(values);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in values)
        {
            result[pair.Key] = pair.Value;
        }

        // Two passes so that a conditional default may depend on a field that comes later in the form.
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (ProviderField field in fields)
            {
                if (values.TryGetValue(field.Key, out string? given) && !string.IsNullOrWhiteSpace(given))
                {
                    continue;
                }

                string? value = field.GetDefault(result);
                if (value is null)
                {
                    result.Remove(field.Key);
                }
                else
                {
                    result[field.Key] = value;
                }
            }
        }

        return result;
    }

    /// <summary>Computes visibility, enabled state and requirement of every field for the given values.</summary>
    /// <param name="fields">The fields in form order.</param>
    /// <param name="values">Current values keyed by field key; missing keys count as empty.</param>
    /// <returns>One state per field, in the same order.</returns>
    /// <exception cref="FormatException">A condition in the metadata is malformed.</exception>
    public static IReadOnlyList<ProviderFieldState> GetStates(IReadOnlyList<ProviderField> fields, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(values);
        var states = new ProviderFieldState[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            states[i] = GetState(fields[i], values);
        }

        return states;
    }

    /// <summary>Computes the state of one field for the given values.</summary>
    /// <exception cref="FormatException">A condition in the metadata is malformed.</exception>
    public static ProviderFieldState GetState(ProviderField field, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(values);
        bool visible = FieldCondition.IsSatisfied(field.VisibleWhen, values);
        bool enabled = visible && !field.IsReadOnly && FieldCondition.IsSatisfied(field.EnabledWhen, values);
        bool required = enabled
            && (field.Required || (!string.IsNullOrWhiteSpace(field.RequiredWhen) && FieldCondition.IsSatisfied(field.RequiredWhen, values)));
        bool manual = field.Kind == ProviderFieldKind.RemoteChoice
            && !string.IsNullOrWhiteSpace(field.ManualEntryWhen)
            && FieldCondition.IsSatisfied(field.ManualEntryWhen, values);
        return new ProviderFieldState(field, visible, enabled, required, manual);
    }

    /// <summary>
    /// Validates the values of a form against its metadata.
    /// </summary>
    /// <remarks>
    /// Hidden, disabled and read-only fields are skipped. A required field without a value is reported unless
    /// it is a secret whose key is contained in <paramref name="storedSecrets"/> (an edit form does not get the
    /// stored secret back, so an empty box means "keep it"). Non-empty values are then checked against the
    /// rules of their kind: number syntax and range, boolean syntax, membership in the choice list, absolute
    /// http/https address, address-list and remote-folder encoding, <see cref="ProviderField.MaxLength"/> and
    /// <see cref="ProviderField.Pattern"/>. The first violated rule per field is reported.
    /// </remarks>
    /// <param name="fields">The fields in form order.</param>
    /// <param name="values">Current values keyed by field key (settings and newly typed secrets together); missing keys count as empty.</param>
    /// <param name="storedSecrets">Keys of secret fields that already have a stored value; <c>null</c> for none.</param>
    /// <exception cref="FormatException">A condition in the metadata is malformed.</exception>
    public static ProviderValidationResult Validate(
        IReadOnlyList<ProviderField> fields,
        IReadOnlyDictionary<string, string> values,
        IReadOnlySet<string>? storedSecrets = null)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(values);

        List<FieldValidationError>? errors = null;
        foreach (ProviderField field in fields)
        {
            ProviderFieldState state = GetState(field, values);
            if (!state.IsEnabled)
            {
                continue;
            }

            values.TryGetValue(field.Key, out string? raw);
            string value = field.IsSecret ? raw ?? string.Empty : raw?.Trim() ?? string.Empty;

            FieldValidationError? error;
            if (value.Length == 0)
            {
                bool stored = field.IsSecret && storedSecrets is not null && storedSecrets.Contains(field.Key);
                error = state.IsRequired && !stored
                    ? Error(field, FieldValidationCode.Required, ProviderStringKeys.Validation.Required)
                    : null;
            }
            else
            {
                error = CheckValue(field, value, state.IsManualEntry);
            }

            if (error is not null)
            {
                (errors ??= []).Add(error);
            }
        }

        return errors is null ? ProviderValidationResult.Valid : new ProviderValidationResult(errors);
    }

    private static FieldValidationError? CheckValue(ProviderField field, string value, bool manualEntry)
    {
        if (field.MaxLength is { } maxLength && value.Length > maxLength)
        {
            return Error(field, FieldValidationCode.TooLong, ProviderStringKeys.Validation.TooLong, maxLength.ToString(CultureInfo.InvariantCulture));
        }

        switch (field.Kind)
        {
            case ProviderFieldKind.Number:
                if (!TryParseNumber(value, field.DecimalPlaces, out double number))
                {
                    return Error(field, FieldValidationCode.InvalidNumber, ProviderStringKeys.Validation.InvalidNumber);
                }

                if ((field.Minimum is { } minimum && number < minimum) || (field.Maximum is { } maximum && number > maximum))
                {
                    return Error(
                        field,
                        FieldValidationCode.OutOfRange,
                        ProviderStringKeys.Validation.OutOfRange,
                        FormatBound(field.Minimum),
                        FormatBound(field.Maximum));
                }

                break;

            case ProviderFieldKind.Boolean:
                if (!bool.TryParse(value, out _))
                {
                    return Error(field, FieldValidationCode.InvalidBoolean, ProviderStringKeys.Validation.InvalidBoolean);
                }

                break;

            case ProviderFieldKind.Choice:
                if (!field.Choices.Any(choice => string.Equals(choice.Value, value, StringComparison.Ordinal)))
                {
                    return Error(field, FieldValidationCode.NotAChoice, ProviderStringKeys.Validation.NotAChoice);
                }

                break;

            case ProviderFieldKind.Url:
                if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                    || uri.Host.Length == 0)
                {
                    return Error(field, FieldValidationCode.InvalidUrl, ProviderStringKeys.Validation.InvalidUrl);
                }

                break;

            case ProviderFieldKind.AddressList:
                if (!AddressList.TryParse(value, out IReadOnlyList<AddressEntry>? entries) || entries.Count > field.MaxEntries)
                {
                    return Error(field, FieldValidationCode.InvalidAddress, ProviderStringKeys.Validation.InvalidAddress);
                }

                break;

            case ProviderFieldKind.RemoteFolder:
                if (!RemoteFolderLink.TryParse(value, out _))
                {
                    return Error(field, FieldValidationCode.InvalidFolder, ProviderStringKeys.Validation.InvalidFolder);
                }

                break;

            case ProviderFieldKind.RemoteChoice when !manualEntry:
                // A picked entry is whatever the service returned; nothing to check locally.
                return null;
        }

        if (field.Pattern is { Length: > 0 } pattern && !MatchesPattern(pattern, value))
        {
            return Error(field, FieldValidationCode.PatternMismatch, ProviderStringKeys.Validation.PatternMismatch);
        }

        return null;
    }

    private static bool TryParseNumber(string value, int decimalPlaces, out double number)
    {
        const NumberStyles IntegerStyle = NumberStyles.AllowLeadingSign;
        const NumberStyles DecimalStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

        if (decimalPlaces <= 0)
        {
            bool ok = long.TryParse(value, IntegerStyle, CultureInfo.InvariantCulture, out long integer);
            number = integer;
            return ok;
        }

        if (!double.TryParse(value, DecimalStyle, CultureInfo.InvariantCulture, out number) || !double.IsFinite(number))
        {
            return false;
        }

        int point = value.IndexOf('.', StringComparison.Ordinal);
        return point < 0 || value.Length - point - 1 <= decimalPlaces;
    }

    private static bool MatchesPattern(string pattern, string value)
    {
        try
        {
            // \A and \z anchor at the very start and the very end of the value. "$" would also match before a
            // final line break, so a pasted secret ending in a line break would pass; secrets are not trimmed.
            return Regex.IsMatch(value, @"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant, PatternTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string FormatBound(double? bound) =>
        bound is { } value ? value.ToString("0.############", CultureInfo.InvariantCulture) : string.Empty;

    private static FieldValidationError Error(ProviderField field, FieldValidationCode code, string messageKey, params string[] arguments) =>
        new() { FieldKey = field.Key, Code = code, MessageKey = messageKey, Arguments = arguments };
}
