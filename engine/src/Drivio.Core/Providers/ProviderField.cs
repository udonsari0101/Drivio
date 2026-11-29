namespace Drivio.Core.Providers;

/// <summary>The control a connection field is rendered with, and the shape of its stored value.</summary>
/// <remarks>
/// Every value is stored as text (see <see cref="ProviderField"/>): booleans as <c>true</c> / <c>false</c>,
/// numbers in invariant notation. The kinds with structured values name their codec.
/// </remarks>
public enum ProviderFieldKind
{
    /// <summary>A single-line text box.</summary>
    Text = 0,

    /// <summary>A masked single-line box. Fields of this kind set <see cref="ProviderField.IsSecret"/>.</summary>
    Password = 1,

    /// <summary>A number box; integer unless <see cref="ProviderField.DecimalPlaces"/> is greater than zero. Digits only while typing.</summary>
    Number = 2,

    /// <summary>A check box; value <c>true</c> or <c>false</c>.</summary>
    Boolean = 3,

    /// <summary>
    /// One of the fixed list <see cref="ProviderField.Choices"/>, drawn as a drop-down or as a radio group as
    /// <see cref="ProviderField.ChoicePresentation"/> says; the value is the chosen <see cref="ProviderFieldChoice.Value"/>.
    /// </summary>
    Choice = 4,

    /// <summary>A text box for an absolute http or https address.</summary>
    Url = 5,

    /// <summary>A path to a local file with a browse button.</summary>
    FilePath = 6,

    /// <summary>A path to a local folder with a browse button.</summary>
    FolderPath = 7,

    /// <summary>A multi-line text box.</summary>
    Multiline = 8,

    /// <summary>
    /// A drop-down whose entries are loaded from the service through
    /// <see cref="IProviderFactory.ListChoicesAsync"/>: a refresh button, a busy state and a counter of loaded
    /// entries belong to it (bucket, container, share, project, site). The value is the chosen
    /// <see cref="RemoteChoice.Value"/>; its display text is stored next to it under
    /// <see cref="ProviderField.DisplayValueKey"/>.
    /// </summary>
    RemoteChoice = 9,

    /// <summary>
    /// A folder of the remote store picked in the folder browser, which has one tab per entry of
    /// <see cref="ProviderField.FolderSources"/> and accepts a pasted folder link. Browsing goes through
    /// <see cref="IProviderFactory.BrowseAsync"/>, a pasted link through
    /// <see cref="IProviderFactory.ResolveFolderLinkAsync"/>. The value is a <see cref="RemoteFolderLink"/>
    /// encoded with <see cref="RemoteFolderLink.ToSettingValue"/>.
    /// </summary>
    RemoteFolder = 10,

    /// <summary>
    /// Zero to <see cref="ProviderField.MaxEntries"/> alternate server addresses added with a "+" button and
    /// tried in order when the primary address fails. The value is encoded with <see cref="AddressList"/>.
    /// </summary>
    AddressList = 11,

    /// <summary>
    /// A private-key file chosen with a browse button. The value is the path for display; the content of the
    /// file is copied into the secret store under <see cref="ProviderField.ContentSecretKey"/> when the drive
    /// is saved, so the drive keeps working when the file moves.
    /// </summary>
    KeyFile = 12,

    /// <summary>
    /// A short code that is valid once (authenticator code, code sent by the service). Never stored
    /// (<see cref="ProviderField.IsPersisted"/> is <c>false</c>); asked for in a sign-in prompt.
    /// </summary>
    OneTimeCode = 13,
}

/// <summary>
/// The part of the add / edit form a field belongs to. A form lists its fields group by group, in ascending
/// order of this enumeration, so rendering the fields in list order and starting a new section whenever the
/// group changes gives the intended layout.
/// </summary>
public enum ProviderFieldGroup
{
    /// <summary>Where the drive appears in Windows (letter, folder, name). Used by the common fields the application adds; providers do not declare fields here.</summary>
    Mount = 0,

    /// <summary>How to reach the server: address, port, path, endpoint, region.</summary>
    Connection = 1,

    /// <summary>Who signs in: account, password, keys, key file.</summary>
    SignIn = 2,

    /// <summary>Which part of the account is mounted: bucket, container, site, project, folder, area.</summary>
    Location = 3,

    /// <summary>Protocol options shown in the basic form: encoding, transfer mode, TLS version, time-out, chunked upload.</summary>
    Options = 4,

    /// <summary>Options that belong to the collapsed "advanced options" block.</summary>
    Advanced = 5,
}

/// <summary>How a <see cref="ProviderFieldKind.Choice"/> field is drawn.</summary>
public enum ChoicePresentation
{
    /// <summary>A drop-down list showing the chosen entry.</summary>
    DropDown = 0,

    /// <summary>One radio button per entry, all visible at once (location and area selectors).</summary>
    RadioGroup = 1,
}

/// <summary>The unit shown after a numeric field or a numeric choice.</summary>
public enum FieldUnit
{
    /// <summary>No unit.</summary>
    None = 0,

    /// <summary>Seconds.</summary>
    Seconds = 1,

    /// <summary>Minutes.</summary>
    Minutes = 2,

    /// <summary>Megabytes (1 MB = 1,048,576 bytes).</summary>
    Megabytes = 3,

    /// <summary>Gigabytes (1 GB = 1,073,741,824 bytes).</summary>
    Gigabytes = 4,

    /// <summary>Megabytes per second.</summary>
    MegabytesPerSecond = 5,

    /// <summary>A count of things (connections, threads).</summary>
    Count = 6,
}

/// <summary>One entry of a fixed choice list.</summary>
/// <remarks>Exactly one of <see cref="LabelKey"/> and <see cref="Label"/> is set.</remarks>
public sealed record ProviderFieldChoice
{
    /// <summary>The value stored when the entry is chosen. Unique within the list, compared ordinally.</summary>
    public required string Value { get; init; }

    /// <summary>String key of the caption, for entries whose caption is translated.</summary>
    public string? LabelKey { get; init; }

    /// <summary>The caption itself, for entries that are never translated: numbers, protocol versions, encoding names, host names, region codes.</summary>
    public string? Label { get; init; }

    /// <summary>String key of a secondary text shown next to the caption (for example the script an encoding covers); <c>null</c> for none.</summary>
    public string? DescriptionKey { get; init; }

    /// <summary>Untranslated secondary text shown next to the caption (for example a code-page number or an endpoint host); <c>null</c> for none.</summary>
    public string? Detail { get; init; }

    /// <summary>An entry with a translated caption.</summary>
    public static ProviderFieldChoice Keyed(string value, string labelKey) => new() { Value = value, LabelKey = labelKey };

    /// <summary>An entry whose caption is shown as is; the caption defaults to the value.</summary>
    public static ProviderFieldChoice Literal(string value, string? label = null, string? detail = null) =>
        new() { Value = value, Label = label ?? value, Detail = detail };
}

/// <summary>
/// A default that applies while a condition holds: the form shows <see cref="Value"/> as the field's default
/// as long as the user has not edited the field and <see cref="When"/> is satisfied.
/// </summary>
/// <param name="When">A condition in the grammar of <see cref="FieldCondition"/>.</param>
/// <param name="Value">The default value while the condition holds.</param>
public sealed record ConditionalDefault(string When, string Value);

/// <summary>One tab of the remote folder browser.</summary>
/// <param name="Key">Identifier of the source, passed as <see cref="RemoteFolderRequest.Source"/> and stored in <see cref="RemoteFolderLink.Source"/>.</param>
/// <param name="LabelKey">String key of the tab caption.</param>
/// <param name="AcceptsLink">
/// <c>true</c> for the tab that shows an input for a pasted folder link instead of a list
/// (resolved through <see cref="IProviderFactory.ResolveFolderLinkAsync"/>).
/// </param>
public sealed record RemoteFolderSource(string Key, string LabelKey, bool AcceptsLink = false);

/// <summary>
/// One input of a connection form. The add / edit form, the application-registration form and the sign-in
/// prompts are rendered purely from this metadata, so a new storage type never needs user-interface code.
/// </summary>
/// <remarks>
/// <para>
/// <b>Values.</b> The value of a field is text stored under <see cref="Key"/>: in the drive's settings, or in
/// the protected secret store when <see cref="IsSecret"/> is set. An absent or empty value means "not set".
/// Leading and trailing white space is not significant except for secrets.
/// </para>
/// <para>
/// <b>Text.</b> Every caption, placeholder and explanation is a string key (dot-separated lower-case); the
/// text lives in the application's resources. <see cref="Example"/> and literal choice labels are technical
/// samples, not prose, and are never translated.
/// </para>
/// <para>
/// <b>Conditions.</b> <see cref="VisibleWhen"/>, <see cref="EnabledWhen"/>, <see cref="RequiredWhen"/> and
/// <see cref="ManualEntryWhen"/> use the grammar of <see cref="FieldCondition"/> over the current values of
/// the other fields of the same form. A field that is hidden or disabled is not validated and its value is
/// not used by the provider.
/// </para>
/// </remarks>
public sealed record ProviderField
{
    /// <summary>Suffix appended to <see cref="Key"/> to form <see cref="DisplayValueKey"/>.</summary>
    public const string DisplayValueSuffix = ".display";

    /// <summary>
    /// Key under which the value is stored. Letters, digits, '.', '_' and '-' only (so that it can appear in
    /// conditions); unique within the form. See <see cref="FieldKeys"/> for the keys of the catalogue.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>String key of the caption.</summary>
    public required string LabelKey { get; init; }

    /// <summary>The control and value shape.</summary>
    public ProviderFieldKind Kind { get; init; } = ProviderFieldKind.Text;

    /// <summary>The part of the form the field belongs to.</summary>
    public ProviderFieldGroup Group { get; init; } = ProviderFieldGroup.Connection;

    /// <summary>The unit shown after the input.</summary>
    public FieldUnit Unit { get; init; }

    /// <summary>The field must have a value whenever it is visible and enabled.</summary>
    public bool Required { get; init; }

    /// <summary>The field must have a value while this condition holds (and it is visible and enabled). <c>null</c> adds no conditional requirement.</summary>
    public string? RequiredWhen { get; init; }

    /// <summary>
    /// The value is confidential: it is kept in the protected secret store, never in the drive definition,
    /// never returned to the user interface once saved and never logged.
    /// </summary>
    public bool IsSecret { get; init; }

    /// <summary>The value is shown but cannot be edited: it is filled in by the application or learned by the provider (accepted host-key fingerprint, pinned certificate).</summary>
    public bool IsReadOnly { get; init; }

    /// <summary><c>false</c> for values that are used once and never stored, such as one-time codes.</summary>
    public bool IsPersisted { get; init; } = true;

    /// <summary>The value a new form starts with; <c>null</c> for empty. <see cref="ConditionalDefaults"/> take precedence while they apply.</summary>
    public string? DefaultValue { get; init; }

    /// <summary>
    /// Defaults that depend on other fields, evaluated in order; the first whose condition holds wins. Used
    /// for a default port that follows the "secure connection" box. Empty for most fields.
    /// </summary>
    public IReadOnlyList<ConditionalDefault> ConditionalDefaults { get; init; } = [];

    /// <summary>String key of the hint shown inside the empty input; <c>null</c> for none.</summary>
    public string? PlaceholderKey { get; init; }

    /// <summary>
    /// An untranslated sample of a valid value (host name, address pattern), shown as the hint when there is
    /// no <see cref="PlaceholderKey"/>. Uses reserved example names only.
    /// </summary>
    public string? Example { get; init; }

    /// <summary>Text that completes the value and is pre-filled after the caret, such as a vendor's domain suffix; <c>null</c> for none.</summary>
    public string? SuggestedSuffix { get; init; }

    /// <summary>String key of a longer explanation shown below the input; <c>null</c> for none.</summary>
    public string? DescriptionKey { get; init; }

    /// <summary>String key of the text behind the field's help button ("?"); <c>null</c> when the field has no help button.</summary>
    public string? HelpKey { get; init; }

    /// <summary>The entries of a <see cref="ProviderFieldKind.Choice"/> field, in display order; empty for other kinds.</summary>
    public IReadOnlyList<ProviderFieldChoice> Choices { get; init; } = [];

    /// <summary>For <see cref="ProviderFieldKind.Choice"/>: whether the entries are drawn as a drop-down (the default) or as a radio group. Ignored by every other kind.</summary>
    public ChoicePresentation ChoicePresentation { get; init; }

    /// <summary>Smallest allowed number; <c>null</c> for no lower bound.</summary>
    public double? Minimum { get; init; }

    /// <summary>Largest allowed number; <c>null</c> for no upper bound.</summary>
    public double? Maximum { get; init; }

    /// <summary>For numbers: digits allowed after the decimal point; 0 means an integer.</summary>
    public int DecimalPlaces { get; init; }

    /// <summary>Longest allowed value in characters; <c>null</c> for no limit.</summary>
    public int? MaxLength { get; init; }

    /// <summary>
    /// A regular expression the whole value must match (.NET syntax, culture-invariant, implicitly anchored
    /// at both ends with <c>\A</c> and <c>\z</c>, so a final line break is part of the value and must match
    /// too); <c>null</c> for none.
    /// </summary>
    public string? Pattern { get; init; }

    /// <summary>The field belongs to the collapsed "advanced" part of the form.</summary>
    public bool IsAdvanced { get; init; }

    /// <summary>The field is shown only while this condition holds; <c>null</c> means always.</summary>
    public string? VisibleWhen { get; init; }

    /// <summary>The field can be edited only while this condition holds; <c>null</c> means always. A disabled field stays visible.</summary>
    public string? EnabledWhen { get; init; }

    /// <summary>Layout hint: place the field on the same row as the one before it (port after host, a check box before its list).</summary>
    public bool JoinsPreviousRow { get; init; }

    /// <summary>
    /// For <see cref="ProviderFieldKind.RemoteChoice"/> and <see cref="ProviderFieldKind.RemoteFolder"/>: keys
    /// of the fields whose values the service needs before it can answer. The refresh action stays disabled
    /// until all of them validate, and a loaded list is discarded when one of them changes.
    /// </summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>
    /// For the two remote kinds on storages with browser sign-in: the list can only be loaded after sign-in,
    /// so the refresh action runs <see cref="IProviderFactory.AuthorizeAsync"/> first when needed.
    /// </summary>
    public bool RequiresSignIn { get; init; }

    /// <summary>
    /// For <see cref="ProviderFieldKind.RemoteChoice"/>: while this condition holds the field is rendered as a
    /// plain text box and the value is typed instead of picked (keys that may not list buckets). <c>null</c>
    /// means the value can only be picked.
    /// </summary>
    public string? ManualEntryWhen { get; init; }

    /// <summary>For <see cref="ProviderFieldKind.RemoteFolder"/>: the tabs of the folder browser, in display order.</summary>
    public IReadOnlyList<RemoteFolderSource> FolderSources { get; init; } = [];

    /// <summary>For <see cref="ProviderFieldKind.AddressList"/>: the largest number of alternate addresses.</summary>
    public int MaxEntries { get; init; } = 1;

    /// <summary>For <see cref="ProviderFieldKind.KeyFile"/>: the secret-store key that receives the content of the chosen file.</summary>
    public string? ContentSecretKey { get; init; }

    /// <summary>For <see cref="ProviderFieldKind.FilePath"/> and <see cref="ProviderFieldKind.KeyFile"/>: file extensions offered by the browse dialog, with dot and lower-case; empty for all files.</summary>
    public IReadOnlyList<string> FileExtensions { get; init; } = [];

    /// <summary>
    /// The settings key under which the display text of a picked <see cref="ProviderFieldKind.RemoteChoice"/>
    /// entry is stored, so that the form can show the selection without loading the list: <see cref="Key"/>
    /// followed by <see cref="DisplayValueSuffix"/>.
    /// </summary>
    public string DisplayValueKey => Key + DisplayValueSuffix;

    /// <summary>
    /// The default that applies for the given values of the other fields: the first matching entry of
    /// <see cref="ConditionalDefaults"/>, else <see cref="DefaultValue"/>. Pure.
    /// </summary>
    /// <param name="values">Current values of the form, keyed by field key; missing keys count as empty.</param>
    /// <exception cref="FormatException">A condition of <see cref="ConditionalDefaults"/> is malformed.</exception>
    public string? GetDefault(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (ConditionalDefault candidate in ConditionalDefaults)
        {
            if (FieldCondition.IsSatisfied(candidate.When, values))
            {
                return candidate.Value;
            }
        }

        return DefaultValue;
    }
}

/// <summary>String keys of the captions of <see cref="FieldUnit"/> and <see cref="ProviderFieldGroup"/>.</summary>
public static class ProviderFieldExtensions
{
    /// <summary>The string key of the unit's caption, or <c>null</c> for <see cref="FieldUnit.None"/>.</summary>
    public static string? GetLabelKey(this FieldUnit unit) => unit switch
    {
        FieldUnit.Seconds => ProviderStringKeys.Units.Seconds,
        FieldUnit.Minutes => ProviderStringKeys.Units.Minutes,
        FieldUnit.Megabytes => ProviderStringKeys.Units.Megabytes,
        FieldUnit.Gigabytes => ProviderStringKeys.Units.Gigabytes,
        FieldUnit.MegabytesPerSecond => ProviderStringKeys.Units.MegabytesPerSecond,
        FieldUnit.Count => ProviderStringKeys.Units.Count,
        _ => null,
    };

    /// <summary>The string key of the group's heading.</summary>
    public static string GetLabelKey(this ProviderFieldGroup group) => group switch
    {
        ProviderFieldGroup.Mount => ProviderStringKeys.Groups.Mount,
        ProviderFieldGroup.Connection => ProviderStringKeys.Groups.Connection,
        ProviderFieldGroup.SignIn => ProviderStringKeys.Groups.SignIn,
        ProviderFieldGroup.Location => ProviderStringKeys.Groups.Location,
        ProviderFieldGroup.Options => ProviderStringKeys.Groups.Options,
        _ => ProviderStringKeys.Groups.Advanced,
    };
}
