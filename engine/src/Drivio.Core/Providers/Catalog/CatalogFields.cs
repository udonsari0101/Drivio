using System.Globalization;
using Keys = Drivio.Core.Providers.ProviderStringKeys;

namespace Drivio.Core.Providers;

/// <summary>
/// Builders for the connection fields of the catalogue. One method per field, so that the same field looks
/// and validates the same in every form it appears in.
/// </summary>
internal static class CatalogFields
{
    internal const string True = "true";
    internal const string False = "false";

    internal const string SecureOn = FieldKeys.Secure + "=true";
    internal const string SecureOff = FieldKeys.Secure + "!=true";
    internal const string NotAnonymous = FieldKeys.Anonymous + "!=true";
    internal const string BucketIsManual = FieldKeys.BucketManual + "=true";
    internal const string LocationIsFolder = FieldKeys.Location + "=" + ChoiceValues.LocationFolder;
    internal const string SiteScopeIsUrl = FieldKeys.SiteScope + "=" + ChoiceValues.SiteScopeUrl;

    /// <summary>
    /// Host name, IPv4 address or bracketed IPv6 address; no scheme, port, path or white space. A name cannot
    /// start with a dot, so a pre-filled domain suffix alone (<see cref="ProviderField.SuggestedSuffix"/>) is
    /// not a valid host yet.
    /// </summary>
    private const string HostPattern = @"[^\s/\\:@?#\[\].][^\s/\\:@?#\[\]]*|\[[0-9A-Fa-f:.]+(?:%[0-9A-Za-z_.~-]+)?\]";

    /// <summary>Standard Base64 text with optional padding (account keys).</summary>
    internal const string Base64Pattern = @"[A-Za-z0-9+/]+={0,2}";

    /// <summary>An address without query and without fragment; applied after the rule of <see cref="ProviderFieldKind.Url"/>.</summary>
    private const string NoQueryPattern = @"[^?#]+";

    /// <summary>An https address; applied after the rule of <see cref="ProviderFieldKind.Url"/>.</summary>
    private const string HttpsPattern = @"(?i)https://.+";

    private const string NoWhiteSpacePattern = @"\S+";
    private const string BucketPattern = @"[^/\s]+";
    private const string RegionPattern = "[a-z0-9-]+";

    // ------------------------------------------------------------------------------------ address block

    public static ProviderField AlternateAddress() => new()
    {
        Key = FieldKeys.AlternateAddress,
        LabelKey = Keys.Fields.AlternateAddress,
        DescriptionKey = Keys.Fields.AlternateAddressDescription,
        Kind = ProviderFieldKind.AddressList,
        Group = ProviderFieldGroup.Connection,
        MaxEntries = 1,
    };

    public static ProviderField Secure(bool defaultOn, bool locked = false) => new()
    {
        Key = FieldKeys.Secure,
        LabelKey = Keys.Fields.Secure,
        Kind = ProviderFieldKind.Boolean,
        Group = ProviderFieldGroup.Connection,
        DefaultValue = defaultOn ? True : False,
        IsReadOnly = locked,
    };

    public static ProviderField Host(string? suffix = null) => new()
    {
        Key = FieldKeys.Host,
        LabelKey = Keys.Fields.Host,
        PlaceholderKey = Keys.Fields.HostPlaceholder,
        Example = suffix is null ? "server.example.com" : "name" + suffix,
        SuggestedSuffix = suffix,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.Connection,
        Required = true,
        MaxLength = 253,
        Pattern = HostPattern,
        JoinsPreviousRow = true,
    };

    /// <summary>A port whose default follows the secure-connection switch.</summary>
    public static ProviderField Port(bool secureByDefault, int securePort, int plainPort) => Port(
        secureByDefault ? securePort : plainPort,
        new ConditionalDefault(SecureOn, Text(securePort)),
        new ConditionalDefault(SecureOff, Text(plainPort)));

    /// <summary>A port with a fixed default and optional conditional defaults.</summary>
    public static ProviderField Port(int defaultPort, params ConditionalDefault[] conditionalDefaults) => new()
    {
        Key = FieldKeys.Port,
        LabelKey = Keys.Fields.Port,
        Kind = ProviderFieldKind.Number,
        Group = ProviderFieldGroup.Connection,
        Required = true,
        DefaultValue = Text(defaultPort),
        ConditionalDefaults = conditionalDefaults,
        Minimum = 1,
        Maximum = 65535,
        JoinsPreviousRow = true,
    };

    public static ProviderField Path(string? defaultPath, bool startsAtHome = false) => new()
    {
        Key = FieldKeys.Path,
        LabelKey = Keys.Fields.Path,
        PlaceholderKey = startsAtHome ? Keys.Fields.PathHomePlaceholder : Keys.Fields.PathPlaceholder,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.Connection,
        DefaultValue = string.IsNullOrEmpty(defaultPath) ? null : defaultPath,
        MaxLength = 2048,
    };

    // ------------------------------------------------------------------------------------ account block

    public static ProviderField UserName(bool email = false, bool withAnonymous = false, string? labelKey = null) => new()
    {
        Key = FieldKeys.UserName,
        LabelKey = labelKey ?? Keys.Fields.UserName,
        PlaceholderKey = email ? Keys.Fields.UserNameEmailPlaceholder : null,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.SignIn,
        Required = !withAnonymous,
        RequiredWhen = withAnonymous ? NotAnonymous : null,
        EnabledWhen = withAnonymous ? NotAnonymous : null,
        MaxLength = 256,
    };

    public static ProviderField Password(
        bool withAnonymous = false,
        string? requiredWhen = null,
        bool required = true,
        string? helpKey = null,
        string? descriptionKey = null) => new()
    {
        Key = FieldKeys.Password,
        LabelKey = Keys.Fields.Password,
        HelpKey = helpKey,
        DescriptionKey = descriptionKey,
        Kind = ProviderFieldKind.Password,
        Group = ProviderFieldGroup.SignIn,
        IsSecret = true,
        Required = required && !withAnonymous && requiredWhen is null,
        RequiredWhen = withAnonymous ? NotAnonymous : requiredWhen,
        EnabledWhen = withAnonymous ? NotAnonymous : null,
    };

    public static ProviderField Anonymous() => new()
    {
        Key = FieldKeys.Anonymous,
        LabelKey = Keys.Fields.Anonymous,
        Kind = ProviderFieldKind.Boolean,
        Group = ProviderFieldGroup.SignIn,
        DefaultValue = False,
    };

    public static ProviderField AppToken() => new()
    {
        Key = FieldKeys.AppToken,
        LabelKey = Keys.Fields.AppToken,
        HelpKey = Keys.Fields.AppTokenHelp,
        Kind = ProviderFieldKind.Password,
        Group = ProviderFieldGroup.SignIn,
        IsSecret = true,
        Required = true,
    };

    // ------------------------------------------------------------------------------------ transport options

    public static ProviderField TlsVersion(bool followsSecureSwitch = true) => new()
    {
        Key = FieldKeys.TlsVersion,
        LabelKey = Keys.Fields.TlsVersion,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Options,
        DefaultValue = ChoiceValues.TlsAuto,
        EnabledWhen = followsSecureSwitch ? SecureOn : null,

        // The value is the lowest protocol version to accept. The older choices are explicit
        // per-drive compatibility options; Windows still decides whether they are available.
        Choices =
        [
            ProviderFieldChoice.Keyed(ChoiceValues.TlsAuto, Keys.Choices.TlsAuto),
            ProviderFieldChoice.Literal(ChoiceValues.Tls13, "TLS 1.3"),
            ProviderFieldChoice.Literal(ChoiceValues.Tls12, "TLS 1.2"),
            ProviderFieldChoice.Literal(ChoiceValues.Tls11, "TLS 1.1"),
            ProviderFieldChoice.Literal(ChoiceValues.Tls10, "TLS 1.0"),
            ProviderFieldChoice.Literal(ChoiceValues.Ssl30, "SSL 3.0"),
        ],
    };

    public static ProviderField Timeout() => new()
    {
        Key = FieldKeys.TimeoutSeconds,
        LabelKey = Keys.Fields.Timeout,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Options,
        Unit = FieldUnit.Seconds,
        DefaultValue = "100",
        Choices = Numbers(30, 60, 100, 200, 300),
    };

    public static ProviderField CertificateThumbprint() => new()
    {
        Key = FieldKeys.CertificateThumbprint,
        LabelKey = Keys.Fields.CertificateThumbprint,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.Advanced,
        IsAdvanced = true,
        IsReadOnly = true,
        VisibleWhen = FieldKeys.CertificateThumbprint + "!=",
    };

    public static ProviderField Charset() => new()
    {
        Key = FieldKeys.Charset,
        LabelKey = Keys.Fields.Charset,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Options,
        DefaultValue = "utf-8",
        Choices = Charsets,
    };

    public static ProviderField FtpPassive() => Flag(FieldKeys.FtpPassive, Keys.Fields.FtpPassive, true, ProviderFieldGroup.Options);

    public static ProviderField FtpExplicit() =>
        Flag(FieldKeys.FtpExplicit, Keys.Fields.FtpExplicit, true, ProviderFieldGroup.Options) with
        {
            EnabledWhen = SecureOn,
            JoinsPreviousRow = true,
        };

    public static ProviderField FtpModeZ() =>
        Flag(FieldKeys.FtpModeZ, Keys.Fields.FtpModeZ, false, ProviderFieldGroup.Options) with { JoinsPreviousRow = true };

    public static IEnumerable<ProviderField> ChunkedUpload(bool enabledByDefault, int chunkMegabytes, int parallel)
    {
        const string ChunkedOn = FieldKeys.Chunked + "=true";
        yield return Flag(FieldKeys.Chunked, Keys.Fields.Chunked, enabledByDefault, ProviderFieldGroup.Options);
        yield return new ProviderField
        {
            Key = FieldKeys.ChunkSizeMb,
            LabelKey = Keys.Fields.ChunkSize,
            Kind = ProviderFieldKind.Choice,
            Group = ProviderFieldGroup.Options,
            Unit = FieldUnit.Megabytes,
            DefaultValue = Text(chunkMegabytes),
            EnabledWhen = ChunkedOn,
            JoinsPreviousRow = true,
            Choices = Numbers(5, 10, 25, 50, 75, 100, 200, 300, 400, 500, 600, 700, 800, 900, 1000, 2000, 3000, 4000, 5000),
        };
        yield return new ProviderField
        {
            Key = FieldKeys.ParallelTransfers,
            LabelKey = Keys.Fields.ParallelTransfers,
            Kind = ProviderFieldKind.Choice,
            Group = ProviderFieldGroup.Options,
            Unit = FieldUnit.Count,
            DefaultValue = Text(parallel),
            EnabledWhen = ChunkedOn,
            JoinsPreviousRow = true,
            Choices = Numbers(1, 2, 3, 4, 5, 6, 7, 8),
        };
    }

    // ------------------------------------------------------------------------------------ SFTP

    public static ProviderField KeyFile() => new()
    {
        Key = FieldKeys.KeyFile,
        LabelKey = Keys.Fields.KeyFile,
        PlaceholderKey = Keys.Fields.KeyFilePlaceholder,
        Kind = ProviderFieldKind.KeyFile,
        Group = ProviderFieldGroup.SignIn,
        ContentSecretKey = ProviderSecretKeys.PrivateKey,
        FileExtensions = [".ppk", ".pem", ".key"],
    };

    public static ProviderField KeyPassphrase() => new()
    {
        Key = FieldKeys.KeyPassphrase,
        LabelKey = Keys.Fields.KeyPassphrase,
        Kind = ProviderFieldKind.Password,
        Group = ProviderFieldGroup.SignIn,
        IsSecret = true,
        VisibleWhen = FieldKeys.KeyFile + "!=",
    };

    public static ProviderField HostKey() => new()
    {
        Key = FieldKeys.HostKey,
        LabelKey = Keys.Fields.HostKey,

        // One accepted fingerprint per address and line.
        Kind = ProviderFieldKind.Multiline,
        Group = ProviderFieldGroup.Advanced,
        IsAdvanced = true,
        IsReadOnly = true,
        VisibleWhen = FieldKeys.HostKey + "!=",
    };

    // ------------------------------------------------------------------------------------ object storage

    public static ProviderField Endpoint(string? example) => new()
    {
        Key = FieldKeys.Endpoint,
        LabelKey = Keys.Fields.Endpoint,
        HelpKey = Keys.Fields.EndpointHelp,
        Example = example ?? "https://s3.example.com",
        Kind = ProviderFieldKind.Url,
        Group = ProviderFieldGroup.Connection,
        Required = true,
        MaxLength = 2048,
        Pattern = NoQueryPattern,
    };

    public static ProviderField SignatureVersion() => new()
    {
        Key = FieldKeys.SignatureVersion,
        LabelKey = Keys.Fields.SignatureVersion,
        HelpKey = Keys.Fields.SignatureVersionHelp,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Connection,
        DefaultValue = ChoiceValues.SignatureV4,
        Choices =
        [
            ProviderFieldChoice.Literal(ChoiceValues.SignatureV4, "Signature V4"),
            ProviderFieldChoice.Literal(ChoiceValues.SignatureV2, "Signature V2"),
        ],
    };

    public static ProviderField EndpointChoice(ProviderPreset preset) => new()
    {
        Key = FieldKeys.EndpointChoice,
        LabelKey = Keys.Fields.Endpoint,
        HelpKey = Keys.Fields.EndpointHelp,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Connection,
        Required = true,
        DefaultValue = preset.DefaultRegion,
        Choices =
        [
            // The stored value is the entry's code; the catalogue rejects a list in which two entries share one.
            .. preset.Regions.Select(region => new ProviderFieldChoice
            {
                Value = region.Code,
                Label = region.Endpoint is null ? region.Code : new Uri(region.Endpoint).Host,
                Detail = region.Location,
            }),
        ],
    };

    public static ProviderField Region() => new()
    {
        Key = FieldKeys.Region,
        LabelKey = Keys.Fields.Region,
        PlaceholderKey = Keys.Fields.RegionPlaceholder,
        Example = "<region>",
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.Options,
        MaxLength = 64,
        Pattern = RegionPattern,
    };

    public static ProviderField AccessKeyId(string? labelKey = null, string? helpKey = null) => new()
    {
        Key = FieldKeys.AccessKeyId,
        LabelKey = labelKey ?? Keys.Fields.AccessKeyId,
        HelpKey = helpKey ?? Keys.Fields.AccessKeyIdHelp,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.SignIn,
        Required = true,
        MaxLength = 256,
        Pattern = NoWhiteSpacePattern,
    };

    public static ProviderField SecretKey(string? labelKey = null) => new()
    {
        Key = FieldKeys.SecretKey,
        LabelKey = labelKey ?? Keys.Fields.SecretKey,
        Kind = ProviderFieldKind.Password,
        Group = ProviderFieldGroup.SignIn,
        IsSecret = true,
        Required = true,
    };

    public static ProviderField BucketManual() =>
        Flag(FieldKeys.BucketManual, Keys.Fields.BucketManual, false, ProviderFieldGroup.Location);

    public static ProviderField Bucket(bool manualEntry, bool requiresSignIn, params string[] dependsOn) => new()
    {
        Key = FieldKeys.Bucket,
        LabelKey = Keys.Fields.Bucket,
        Kind = ProviderFieldKind.RemoteChoice,
        Group = ProviderFieldGroup.Location,
        Required = true,
        DependsOn = dependsOn,
        RequiresSignIn = requiresSignIn,
        ManualEntryWhen = manualEntry ? BucketIsManual : null,
        JoinsPreviousRow = manualEntry,
        MaxLength = 255,
        Pattern = BucketPattern,
    };

    public static ProviderField BucketType() => new()
    {
        Key = FieldKeys.BucketType,
        LabelKey = Keys.Fields.BucketType,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Location,
        DefaultValue = ChoiceValues.BucketGeneral,
        Choices =
        [
            ProviderFieldChoice.Keyed(ChoiceValues.BucketGeneral, Keys.Choices.BucketGeneral),
            ProviderFieldChoice.Keyed(ChoiceValues.BucketDirectory, Keys.Choices.BucketDirectory),
        ],
    };

    public static ProviderField AccountId() => RequiredText(
        FieldKeys.AccountId, Keys.Fields.AccountId, ProviderFieldGroup.Connection, Keys.Fields.AccountIdHelp, NoWhiteSpacePattern);

    public static ProviderField Namespace() => RequiredText(
        FieldKeys.Namespace, Keys.Fields.Namespace, ProviderFieldGroup.Connection, Keys.Fields.NamespaceHelp, NoWhiteSpacePattern);

    public static ProviderField TenantId() => RequiredText(
        FieldKeys.TenantId, Keys.Fields.TenantId, ProviderFieldGroup.SignIn, Keys.Fields.TenantIdHelp, NoWhiteSpacePattern);

    public static ProviderField SecretText(string key, string labelKey, string? helpKey = null, string? pattern = null) => new()
    {
        Key = key,
        LabelKey = labelKey,
        HelpKey = helpKey,
        Kind = ProviderFieldKind.Password,
        Group = ProviderFieldGroup.SignIn,
        IsSecret = true,
        Required = true,
        Pattern = pattern,
    };

    public static ProviderField RequiredText(string key, string labelKey, ProviderFieldGroup group, string? helpKey = null, string? pattern = null) => new()
    {
        Key = key,
        LabelKey = labelKey,
        HelpKey = helpKey,
        Kind = ProviderFieldKind.Text,
        Group = group,
        Required = true,
        MaxLength = 256,
        Pattern = pattern,
    };

    public static ProviderField RemoteList(
        string key,
        string labelKey,
        bool required,
        bool requiresSignIn,
        string? descriptionKey = null,
        params string[] dependsOn) => new()
    {
        Key = key,
        LabelKey = labelKey,
        DescriptionKey = descriptionKey,
        Kind = ProviderFieldKind.RemoteChoice,
        Group = ProviderFieldGroup.Location,
        Required = required,
        RequiresSignIn = requiresSignIn,
        DependsOn = dependsOn,
    };

    public static ProviderField AzureKind() => new()
    {
        Key = FieldKeys.AzureKind,
        LabelKey = Keys.Fields.AzureKind,
        Kind = ProviderFieldKind.Choice,
        Group = ProviderFieldGroup.Location,
        Required = true,
        DefaultValue = ChoiceValues.AzureBlob,
        Choices =
        [
            ProviderFieldChoice.Keyed(ChoiceValues.AzureBlob, Keys.Choices.AzureBlob),
            ProviderFieldChoice.Keyed(ChoiceValues.AzureFile, Keys.Choices.AzureFile),
        ],
    };

    // ------------------------------------------------------------------------------------ cloud accounts

    /// <summary>The location selector, a radio group: the selectable sub-kinds plus, optionally, "folder".</summary>
    public static ProviderField Location(IReadOnlyList<ProviderSubKind> subKinds, bool withFolder, string? labelKey = null, string? key = null)
    {
        var choices = new List<ProviderFieldChoice>();
        foreach (ProviderSubKind subKind in subKinds)
        {
            if (subKind.IsSelectable)
            {
                choices.Add(ProviderFieldChoice.Keyed(subKind.Key, subKind.LabelKey));
            }
        }

        if (withFolder)
        {
            choices.Add(ProviderFieldChoice.Keyed(ChoiceValues.LocationFolder, Keys.Choices.LocationFolder));
        }

        return new ProviderField
        {
            Key = key ?? FieldKeys.Location,
            LabelKey = labelKey ?? Keys.Fields.Location,
            Kind = ProviderFieldKind.Choice,
            ChoicePresentation = ChoicePresentation.RadioGroup,
            Group = ProviderFieldGroup.Location,
            Required = true,
            DefaultValue = (subKinds.FirstOrDefault(subKind => subKind.IsDefault) ?? subKinds[0]).Key,
            Choices = choices.AsReadOnly(),
        };
    }

    /// <summary>The folder picked in the folder browser; its tabs are the sub-kinds that are folder sources.</summary>
    public static ProviderField Folder(IReadOnlyList<ProviderSubKind> subKinds) => new()
    {
        Key = FieldKeys.Folder,
        LabelKey = Keys.Fields.Folder,
        PlaceholderKey = Keys.Fields.FolderPlaceholder,
        Kind = ProviderFieldKind.RemoteFolder,
        Group = ProviderFieldGroup.Location,
        RequiredWhen = LocationIsFolder,
        EnabledWhen = LocationIsFolder,
        RequiresSignIn = true,
        FolderSources =
        [
            .. subKinds.Where(subKind => subKind.IsFolderSource)
                .Select(subKind => new RemoteFolderSource(subKind.Key, subKind.LabelKey, subKind.IsLinkOnly)),
        ],
    };

    public static IEnumerable<ProviderField> SharePointSite()
    {
        yield return RemoteList(FieldKeys.Site, Keys.Fields.Site, required: true, requiresSignIn: true, null, FieldKeys.SiteScope, FieldKeys.SiteUrl);
        yield return new ProviderField
        {
            Key = FieldKeys.SiteScope,
            LabelKey = Keys.Fields.SiteScope,
            Kind = ProviderFieldKind.Choice,
            Group = ProviderFieldGroup.Location,
            Required = true,
            DefaultValue = ChoiceValues.SiteScopeRoot,
            JoinsPreviousRow = true,
            Choices =
            [
                ProviderFieldChoice.Keyed(ChoiceValues.SiteScopeRoot, Keys.Choices.SiteScopeRoot),
                ProviderFieldChoice.Keyed(ChoiceValues.SiteScopeAll, Keys.Choices.SiteScopeAll),
                ProviderFieldChoice.Keyed(ChoiceValues.SiteScopeUrl, Keys.Choices.SiteScopeUrl),
            ],
        };
        yield return new ProviderField
        {
            Key = FieldKeys.SiteUrl,
            LabelKey = Keys.Fields.SiteUrl,
            Example = "https://contoso.sharepoint.com/sites/team",
            Kind = ProviderFieldKind.Url,
            Group = ProviderFieldGroup.Location,
            VisibleWhen = SiteScopeIsUrl,
            RequiredWhen = SiteScopeIsUrl,
            MaxLength = 2048,
            Pattern = HttpsPattern,
        };
    }

    // ------------------------------------------------------------------------------------ application registrations

    public static ProviderField ClientId() => new()
    {
        Key = ApplicationFieldKeys.ClientId,
        LabelKey = Keys.Fields.ClientId,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.SignIn,
        Required = true,
        MaxLength = 512,
        Pattern = NoWhiteSpacePattern,
    };

    public static ProviderField ClientSecret(bool required) => new()
    {
        Key = ApplicationFieldKeys.ClientSecret,
        LabelKey = Keys.Fields.ClientSecret,
        Kind = ProviderFieldKind.Password,
        Group = ProviderFieldGroup.SignIn,
        IsSecret = true,
        Required = required,
    };

    public static ProviderField Tenant() => new()
    {
        Key = ApplicationFieldKeys.Tenant,
        LabelKey = Keys.Fields.Tenant,
        DescriptionKey = Keys.Fields.TenantDescription,
        Kind = ProviderFieldKind.Text,
        Group = ProviderFieldGroup.SignIn,
        DefaultValue = "common",
        MaxLength = 256,
        Pattern = NoWhiteSpacePattern,
    };

    public static ProviderField RedirectPort() => new()
    {
        Key = ApplicationFieldKeys.RedirectPort,
        LabelKey = Keys.Fields.RedirectPort,
        DescriptionKey = Keys.Fields.RedirectPortDescription,
        Kind = ProviderFieldKind.Number,
        Group = ProviderFieldGroup.Options,
        Minimum = 1024,
        Maximum = 65535,
    };

    // ------------------------------------------------------------------------------------ helpers

    public static ProviderField Flag(string key, string labelKey, bool defaultOn, ProviderFieldGroup group) => new()
    {
        Key = key,
        LabelKey = labelKey,
        Kind = ProviderFieldKind.Boolean,
        Group = group,
        DefaultValue = defaultOn ? True : False,
    };

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static IReadOnlyList<ProviderFieldChoice> Numbers(params int[] values) =>
        [.. values.Select(value => ProviderFieldChoice.Literal(Text(value)))];

    /// <summary>
    /// The 35 file-name encodings offered for FTP and SFTP: encoding name (the stored value), a translated
    /// description of the script or region, and the Windows code-page number.
    /// </summary>
    private static IReadOnlyList<ProviderFieldChoice> Charsets { get; } =
    [
        Encoding("big5", 950),
        Encoding("csISO2022JP", 50221),
        Encoding("euc-jp", 51932),
        Encoding("euc-kr", 51949),
        Encoding("GB18030", 54936),
        Encoding("gb2312", 936),
        Encoding("hz-gb-2312", 52936),
        Encoding("iso-2022-jp", 50220),
        Encoding("iso-8859-1", 28591),
        Encoding("iso-8859-13", 28603),
        Encoding("iso-8859-15", 28605),
        Encoding("iso-8859-2", 28592),
        Encoding("iso-8859-3", 28593),
        Encoding("iso-8859-4", 28594),
        Encoding("iso-8859-5", 28595),
        Encoding("iso-8859-6", 28596),
        Encoding("iso-8859-7", 28597),
        Encoding("iso-8859-8-i", 38598),
        Encoding("iso-8859-9", 28599),
        Encoding("koi8-r", 20866),
        Encoding("koi8-u", 21866),
        Encoding("ks_c_5601-1987", 949),
        Encoding("shift_jis", 932),
        Encoding("us-ascii", 20127),
        Encoding("utf-8", 65001),
        Encoding("windows-1250", 1250),
        Encoding("windows-1251", 1251),
        Encoding("windows-1252", 1252),
        Encoding("windows-1253", 1253),
        Encoding("windows-1254", 1254),
        Encoding("windows-1255", 1255),
        Encoding("windows-1256", 1256),
        Encoding("windows-1257", 1257),
        Encoding("windows-1258", 1258),
        Encoding("windows-874", 874),
    ];

    private static ProviderFieldChoice Encoding(string name, int codePage) => new()
    {
        Value = name,
        Label = name,
        DescriptionKey = Keys.Choices.CharsetPrefix + Keys.Slug(name),
        Detail = Text(codePage),
    };
}
