using System.Collections.ObjectModel;
using Drivio.Core.Storage;

namespace Drivio.Core.Providers;

/// <summary>The four tabs of the "add drive" gallery.</summary>
public enum ProviderCategory
{
    /// <summary>Cloud accounts of individuals.</summary>
    Personal = 0,

    /// <summary>Cloud accounts of organisations and teams.</summary>
    Business = 1,

    /// <summary>Object storage and other enterprise back ends.</summary>
    Enterprise = 2,

    /// <summary>Standard protocols and NAS presets. Shown as "NAS".</summary>
    Nas = 3,
}

/// <summary>Whether and why a catalogue entry appears in the gallery.</summary>
public enum ProviderVisibility
{
    /// <summary>Offered in the gallery at <see cref="ProviderDescriptor.GalleryOrder"/>.</summary>
    Shown = 0,

    /// <summary>A working or dormant storage kind that the gallery does not offer (regional variant, dormant vendor preset, unreleased entry). Drives of this kind can exist and are editable.</summary>
    Hidden = 1,

    /// <summary>An older kind whose function moved into another entry or one of its sub-kinds (<see cref="ProviderDescriptor.SupersededBy"/>). Not offered for new drives.</summary>
    Legacy = 2,

    /// <summary>The service itself was discontinued or shut its interface. Never offered.</summary>
    Retired = 3,
}

/// <summary>The ways a storage kind signs in. Flags combine: a kind may accept several.</summary>
[Flags]
public enum ProviderAuthStyles
{
    /// <summary>No sign-in at all.</summary>
    None = 0,

    /// <summary>An "anonymous" check box allows connecting without an account.</summary>
    Anonymous = 1 << 0,

    /// <summary>User name (or e-mail address) and password typed into the form.</summary>
    Password = 1 << 1,

    /// <summary>A key pair of the service typed into the form: access key id and secret key, account name and account key, key id and application key.</summary>
    AccessKey = 1 << 2,

    /// <summary>A private-key file, optionally protected by a passphrase.</summary>
    KeyFile = 1 << 3,

    /// <summary>Consent in the system browser with a loopback redirect; tokens are stored afterwards. Needs an application registration (<see cref="ProviderDescriptor.Application"/>).</summary>
    Browser = 1 << 4,

    /// <summary>Sign-in inside an embedded browser window of the application, for services whose sign-in cannot complete in the system browser.</summary>
    EmbeddedBrowser = 1 << 5,

    /// <summary>The service may ask for a one-time or two-factor code during sign-in, answered in an in-app prompt.</summary>
    OneTimeCode = 1 << 6,

    /// <summary>Additional identifiers issued by the service operator are typed into the form (service key, company code, tenant id, application token).</summary>
    ServiceKey = 1 << 7,
}

/// <summary>
/// A part of an account that a storage kind can mount (for example "my drive", "shared with me", "shared
/// drives"), and at the same time a source of the remote folder browser.
/// </summary>
public sealed record ProviderSubKind
{
    /// <summary>Stable key of the sub-kind, unique within the storage kind; stored as the value of the location field or in <see cref="RemoteFolderLink.Source"/>.</summary>
    public required string Key { get; init; }

    /// <summary>String key of the caption.</summary>
    public required string LabelKey { get; init; }

    /// <summary>The sub-kind a new drive starts with.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The sub-kind is one of the choices of the form's location selector.</summary>
    public bool IsSelectable { get; init; } = true;

    /// <summary>The sub-kind is a tab of the remote folder browser.</summary>
    public bool IsFolderSource { get; init; }

    /// <summary>The sub-kind is reached by pasting a link rather than by browsing.</summary>
    public bool IsLinkOnly { get; init; }

    /// <summary>The default drive name when this sub-kind is chosen; <c>null</c> to keep the descriptor's <see cref="ProviderDescriptor.DriveName"/>.</summary>
    public string? DriveName { get; init; }
}

/// <summary>How the endpoint of an object store is determined.</summary>
public enum EndpointMode
{
    /// <summary>The storage kind has no endpoint notion (protocol servers, consumer clouds with fixed API hosts).</summary>
    None = 0,

    /// <summary>The user types the endpoint address.</summary>
    UserSupplied = 1,

    /// <summary>One fixed endpoint (<see cref="ProviderPreset.EndpointTemplate"/> without placeholders).</summary>
    Fixed = 2,

    /// <summary>The endpoint is built from <see cref="ProviderPreset.EndpointTemplate"/> and the region, account id or namespace.</summary>
    Template = 3,
}

/// <summary>Where the list of regions of an object store comes from.</summary>
public enum RegionSource
{
    /// <summary>The storage kind has no regions, or one implied region.</summary>
    None = 0,

    /// <summary><see cref="ProviderPreset.Regions"/> is the list to offer.</summary>
    Preset = 1,

    /// <summary>
    /// The provider package brings its own region catalogue and finds the bucket's region by asking the
    /// service; <see cref="ProviderPreset.Regions"/> is empty or a seed.
    /// </summary>
    Discovered = 2,

    /// <summary>The user types the region (optional field).</summary>
    UserSupplied = 3,
}

/// <summary>One region or regional endpoint of an object store.</summary>
/// <param name="Code">The region code used for request signing and in endpoint templates.</param>
/// <param name="Endpoint">The endpoint address of the region when it does not follow the template; <c>null</c> to build it from the template.</param>
/// <param name="Location">Untranslated place name for display next to the code; <c>null</c> for none.</param>
public sealed record EndpointRegion(string Code, string? Endpoint = null, string? Location = null);

/// <summary>
/// The fixed parameters that distinguish one catalogue entry from the other entries of its provider family:
/// default ports and paths of a NAS preset, endpoint pattern and regions of an object store, national cloud of
/// a Microsoft or Azure entry. Factories read presets instead of hard-coding per-vendor knowledge.
/// </summary>
/// <remarks>
/// Endpoint data comes from the vendors' public documentation and must be re-checked against it when a
/// provider package is written or updated. Members that do not apply to a family keep their defaults.
/// </remarks>
public sealed record ProviderPreset
{
    /// <summary>A preset without any parameter.</summary>
    public static ProviderPreset Empty { get; } = new();

    // ---- address-based protocols

    /// <summary>Brand of the server the preset targets, lower-case (for example <c>synology</c>, <c>nextcloud</c>); <c>null</c> for the generic entry. Lets a provider apply brand-specific behaviour.</summary>
    public string? ServerBrand { get; init; }

    /// <summary>Whether "secure connection" starts ticked; <c>null</c> when the family has no such switch.</summary>
    public bool? Secure { get; init; }

    /// <summary>Whether the secure-connection switch is fixed (protocols that are always encrypted).</summary>
    public bool SecureLocked { get; init; }

    /// <summary>Default port with the secure scheme; <c>null</c> when unknown or not applicable.</summary>
    public int? SecurePort { get; init; }

    /// <summary>Default port with the plain scheme; <c>null</c> when unknown or not applicable.</summary>
    public int? PlainPort { get; init; }

    /// <summary>Default remote path; <c>null</c> or empty for the server root (or the account's home).</summary>
    public string? Path { get; init; }

    /// <summary>Domain suffix the vendor's dynamic-DNS names end with, including the leading dot; <c>null</c> for none.</summary>
    public string? HostSuffix { get; init; }

    // ---- object storage

    /// <summary>How the endpoint is determined.</summary>
    public EndpointMode EndpointMode { get; init; }

    /// <summary>
    /// The endpoint address or its pattern. Placeholders: <c>{region}</c>, <c>{accountId}</c>,
    /// <c>{namespace}</c>, <c>{account}</c>, <c>{service}</c>, <c>{zone}</c>. With
    /// <see cref="EndpointMode.UserSupplied"/> this is the vendor's documented pattern, kept as a hint and for
    /// plausibility checks, or <c>null</c> when there is no pattern.
    /// </summary>
    public string? EndpointTemplate { get; init; }

    /// <summary>The endpoint pattern of directory buckets, for kinds that have them; <c>null</c> otherwise.</summary>
    public string? DirectoryEndpointTemplate { get; init; }

    /// <summary>Where the region list comes from.</summary>
    public RegionSource RegionSource { get; init; }

    /// <summary>Known regions, in display order; empty when there are none or the provider discovers them.</summary>
    public IReadOnlyList<EndpointRegion> Regions { get; init; } = [];

    /// <summary>The region a new drive starts with, or the signing region of a single-endpoint store; <c>null</c> for none.</summary>
    public string? DefaultRegion { get; init; }

    /// <summary>
    /// Older region codes the service still answers under another host pattern, mapped to the code of the
    /// entry of <see cref="Regions"/> that serves them now (ordinal keys). A stored or imported value equal
    /// to an alias is read as its target (<see cref="ResolveRegion"/>); the form never offers an alias.
    /// <see cref="AliasEndpointTemplate"/> builds the alias's own address. Empty for most entries.
    /// </summary>
    public IReadOnlyDictionary<string, string> RegionAliases { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// The address pattern of the codes in <see cref="RegionAliases"/> (placeholder <c>{region}</c>), for
    /// display and plausibility checks of a typed endpoint; <c>null</c> when the entry has no aliases.
    /// </summary>
    public string? AliasEndpointTemplate { get; init; }

    /// <summary>Address buckets as a path segment instead of a host-name prefix.</summary>
    public bool ForcePathStyle { get; init; }

    /// <summary>The entry is typically self-hosted: certificates of private authorities and self-signed certificates are offered for acceptance instead of being rejected outright.</summary>
    public bool AcceptsPrivateCertificates { get; init; }

    /// <summary>At connect the provider verifies that the endpoint really is the named product and reports an invalid endpoint otherwise.</summary>
    public bool ValidatesServerProduct { get; init; }

    // ---- anything else

    /// <summary>
    /// Further fixed values of the entry that are not shown in the form, keyed by <see cref="PresetKeys"/>
    /// (national cloud, API hosts, account type). Never contains secrets.
    /// </summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The value stored under <paramref name="key"/> in <see cref="Values"/>, or <c>null</c>.</summary>
    public string? GetValue(string key) => Values.TryGetValue(key, out string? value) ? value : null;

    /// <summary>The default port for the given scheme; <c>null</c> when the preset does not say.</summary>
    public int? GetPort(bool secure) => secure ? SecurePort : PlainPort;

    /// <summary>Reads a stored region code: an alias of <see cref="RegionAliases"/> becomes its target, any other value is returned unchanged.</summary>
    /// <param name="code">The stored code; <c>null</c> gives <c>null</c>.</param>
    /// <returns>The code to use.</returns>
    public string? ResolveRegion(string? code) =>
        code is not null && RegionAliases.TryGetValue(code, out string? target) ? target : code;
}

/// <summary>
/// Describes one storage kind: one tile of the gallery, one kind of drive. The catalogue
/// (<see cref="StorageCatalog"/>) holds one descriptor per kind; the add / edit form is rendered from
/// <see cref="Fields"/>, and the factory of <see cref="Family"/> builds providers for it.
/// </summary>
/// <remarks>
/// A descriptor is immutable data without behaviour and without user-interface text: captions are string
/// keys, except <see cref="DisplayName"/> and <see cref="DriveName"/>, which are product and service names
/// that are never translated.
/// </remarks>
public sealed record ProviderDescriptor
{
    /// <summary>Stable key of the storage kind, lower-case with hyphens (for example <c>google-drive</c>, <c>s3-compatible</c>, <c>synology-webdav</c>). Persisted in drive definitions; never changes.</summary>
    public required string Key { get; init; }

    /// <summary>Key of the provider family whose factory serves this kind (see <see cref="ProviderFamilies"/>).</summary>
    public required string Family { get; init; }

    /// <summary>Name on the gallery tile and in the form title. Not translated.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The gallery tab. Entries that are not shown carry the tab of their family.</summary>
    public required ProviderCategory Category { get; init; }

    /// <summary>One-based position inside the tab for <see cref="ProviderVisibility.Shown"/> entries; <c>null</c> for all others.</summary>
    public int? GalleryOrder { get; init; }

    /// <summary>Whether the gallery offers the entry.</summary>
    public ProviderVisibility Visibility { get; init; } = ProviderVisibility.Shown;

    /// <summary>
    /// <c>false</c> for kinds that are listed for completeness only and will not get a provider: the service is
    /// gone, or the kind never had a working back end. The gallery never offers them, whatever their visibility.
    /// </summary>
    public bool IsImplementable { get; init; } = true;

    /// <summary>For <see cref="ProviderVisibility.Legacy"/> entries: the <see cref="Key"/> of the entry that replaces this one; <c>null</c> otherwise.</summary>
    public string? SupersededBy { get; init; }

    /// <summary>For legacy entries that became a sub-kind: the <see cref="ProviderSubKind.Key"/> within <see cref="SupersededBy"/>.</summary>
    public string? SupersededBySubKind { get; init; }

    /// <summary>String key of a short note explaining why the entry is hidden, legacy or retired; <c>null</c> for shown entries.</summary>
    public string? NoteKey { get; init; }

    /// <summary>How the kind signs in.</summary>
    public ProviderAuthStyles Auth { get; init; }

    /// <summary>
    /// Key of the application registration (see <see cref="StorageCatalog.Applications"/>) whose user-supplied
    /// client id and secret, or developer keys, the provider needs - or, for a registration marked
    /// <see cref="ProviderApplicationDescriptor.IsOptional"/>, can use; <c>null</c> when the kind needs none.
    /// </summary>
    public string? Application { get; init; }

    /// <summary>Key of the glyph drawn on the tile and, optionally, on the mounted drive. Defaults to <see cref="Key"/> when <c>null</c>; see <see cref="Icon"/>.</summary>
    public string? IconKey { get; init; }

    /// <summary>Suggested drive name (volume label) when it differs from <see cref="DisplayName"/>; see <see cref="DriveName"/>.</summary>
    public string? DefaultDriveName { get; init; }

    /// <summary>The parts of an account this kind can mount; empty for kinds that always mount the whole account, bucket or path.</summary>
    public IReadOnlyList<ProviderSubKind> SubKinds { get; init; } = [];

    /// <summary>The fixed parameters of this entry within its family.</summary>
    public ProviderPreset Preset { get; init; } = ProviderPreset.Empty;

    /// <summary>
    /// The connection fields of the add / edit form, in display order and grouped by
    /// <see cref="ProviderField.Group"/> (ascending). The common fields (letter, name, reconnect, read-only,
    /// proxy and the advanced block) are added by the application and are not part of this list.
    /// </summary>
    public IReadOnlyList<ProviderField> Fields { get; init; } = [];

    /// <summary>
    /// What a typical connection of this kind can do, for decisions the form takes before any connection
    /// exists (offer the capacity override, enable "keep modified dates"). The connected provider's
    /// <see cref="IStorageProvider.Info"/> has the final word.
    /// </summary>
    public ProviderCapabilities TypicalCapabilities { get; init; }

    /// <summary>Whether the form shows a read-only preview of the resulting server address with an "open in browser" action (address-based kinds).</summary>
    public bool ShowsAddressPreview { get; init; }

    /// <summary>Whether the advanced block offers the refresh-interval list next to "update storage changes asynchronously".</summary>
    public bool OffersRefreshInterval { get; init; }

    /// <summary>
    /// Topic key of the product's own help page for this kind, opened by the form's Help button; <c>null</c>
    /// to derive it from <see cref="Key"/> (see <see cref="Help"/>). Vendor presets that share one page with
    /// their generic entry name that entry's key here.
    /// </summary>
    public string? HelpTopic { get; init; }

    /// <summary>The help topic of the kind: <see cref="HelpTopic"/>, or <see cref="Key"/> when none is set.</summary>
    public string Help => HelpTopic ?? Key;

    /// <summary>The glyph key: <see cref="IconKey"/>, or <see cref="Key"/> when none is set.</summary>
    public string Icon => IconKey ?? Key;

    /// <summary>The suggested drive name: <see cref="DefaultDriveName"/>, or <see cref="DisplayName"/> when none is set. The application appends " (n)" when the name is taken.</summary>
    public string DriveName => DefaultDriveName ?? DisplayName;

    /// <summary><c>true</c> when the gallery offers the entry: shown and implementable.</summary>
    public bool IsInGallery => Visibility == ProviderVisibility.Shown && IsImplementable;

    /// <summary><c>true</c> when the kind signs in through a browser (system or embedded).</summary>
    public bool UsesBrowserSignIn => (Auth & (ProviderAuthStyles.Browser | ProviderAuthStyles.EmbeddedBrowser)) != 0;

    /// <summary>The sub-kind a new drive starts with, or <c>null</c> when the kind has no sub-kinds.</summary>
    public ProviderSubKind? DefaultSubKind
    {
        get
        {
            foreach (ProviderSubKind subKind in SubKinds)
            {
                if (subKind.IsDefault)
                {
                    return subKind;
                }
            }

            return SubKinds.Count > 0 ? SubKinds[0] : null;
        }
    }

    /// <summary>The field with the given key, or <c>null</c> when the form has none.</summary>
    public ProviderField? GetField(string key)
    {
        foreach (ProviderField field in Fields)
        {
            if (string.Equals(field.Key, key, StringComparison.Ordinal))
            {
                return field;
            }
        }

        return null;
    }

    /// <summary>The sub-kind with the given key, or <c>null</c>.</summary>
    public ProviderSubKind? GetSubKind(string key)
    {
        foreach (ProviderSubKind subKind in SubKinds)
        {
            if (string.Equals(subKind.Key, key, StringComparison.Ordinal))
            {
                return subKind;
            }
        }

        return null;
    }
}

/// <summary>What kind of registration a service asks an application to hold.</summary>
public enum ProviderApplicationKind
{
    /// <summary>An OAuth 2.0 client: client id, optionally a client secret, and a registered redirect address.</summary>
    OAuth2 = 0,

    /// <summary>Developer keys of another shape (application id plus key pair, application token).</summary>
    ApiKey = 1,
}

/// <summary>
/// Describes an application registration a service requires before any user can sign in: the developer-side
/// credentials (client id, client secret, API keys). They are never part of the source code or the installer;
/// the user supplies them once in the settings, they are kept in the secret store, and they reach a provider
/// through <see cref="ProviderContext.Application"/>.
/// </summary>
public sealed record ProviderApplicationDescriptor
{
    /// <summary>Stable key of the registration (for example <c>google</c>, <c>microsoft</c>), referenced by <see cref="ProviderDescriptor.Application"/>.</summary>
    public required string Key { get; init; }

    /// <summary>Name of the service or developer platform the registration is made with. Not translated.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The shape of the registration.</summary>
    public ProviderApplicationKind Kind { get; init; }

    /// <summary>The inputs of the registration form, with keys from <see cref="ApplicationFieldKeys"/>.</summary>
    public required IReadOnlyList<ProviderField> Fields { get; init; }

    /// <summary>String key of the instructions shown with the form (where to register, which redirect address and permissions to enter).</summary>
    public string? HelpKey { get; init; }

    /// <summary>
    /// True when the storage kinds that name this registration work without it: the provider uses it when it
    /// is entered (for example for a further way to sign in) and connects without it otherwise. The engine
    /// then passes <see cref="ProviderContext.Application"/> as <see langword="null"/> when nothing is entered
    /// and never reports "registration required" for it; the settings show it as optional.
    /// </summary>
    public bool IsOptional { get; init; }
}
