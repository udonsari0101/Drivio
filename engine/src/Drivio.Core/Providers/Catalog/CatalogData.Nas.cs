using Drivio.Core.Storage;
using Keys = Drivio.Core.Providers.ProviderStringKeys;

namespace Drivio.Core.Providers;

/// <summary>The catalogue entries of the NAS tab (standard protocols and vendor presets) and the application registrations.</summary>
internal static partial class CatalogData
{
    /// <summary>
    /// The WebDAV form: alternate address, secure switch, host, port, path, account with "anonymous", TLS
    /// version, time-out, optionally chunked upload, and the read-only pinned certificate.
    /// </summary>
    private static IEnumerable<ProviderField> WebDavFields(
        ProviderPreset preset,
        (bool Enabled, int Megabytes, int Parallel)? chunked,
        string? passwordHelpKey)
    {
        bool secure = preset.Secure ?? true;
        yield return CatalogFields.AlternateAddress();
        yield return CatalogFields.Secure(secure);
        yield return CatalogFields.Host(preset.HostSuffix);
        yield return CatalogFields.Port(secure, preset.SecurePort ?? 443, preset.PlainPort ?? 80);
        yield return CatalogFields.Path(preset.Path);
        yield return CatalogFields.UserName(withAnonymous: true);
        yield return CatalogFields.Password(withAnonymous: true, helpKey: passwordHelpKey);
        yield return CatalogFields.Anonymous();
        yield return CatalogFields.TlsVersion();
        yield return CatalogFields.Timeout();
        if (chunked is { } chunk)
        {
            foreach (ProviderField field in CatalogFields.ChunkedUpload(chunk.Enabled, chunk.Megabytes, chunk.Parallel))
            {
                yield return field;
            }
        }

        yield return CatalogFields.CertificateThumbprint();
    }

    private static ProviderDescriptor WebDav(
        string key,
        string name,
        int? order,
        ProviderPreset preset,
        ProviderCapabilities capabilities = CatalogCapabilities.WebDav,
        (bool Enabled, int Megabytes, int Parallel)? chunked = null,
        string? passwordHelpKey = null) => new()
    {
        Key = key,
        Family = ProviderFamilies.WebDav,
        DisplayName = name,
        Category = ProviderCategory.Nas,
        GalleryOrder = order,
        Auth = ProviderAuthStyles.Password | ProviderAuthStyles.Anonymous,
        Preset = preset,
        Fields = [.. WebDavFields(preset, chunked, passwordHelpKey)],
        TypicalCapabilities = capabilities,
        ShowsAddressPreview = true,
        OffersRefreshInterval = true,
    };

    private static ProviderPreset WebDavPreset(
        string? brand,
        bool secure,
        int? securePort,
        int? plainPort,
        string? path = null,
        string? hostSuffix = null) => new()
    {
        ServerBrand = brand,
        Secure = secure,
        SecurePort = securePort,
        PlainPort = plainPort,
        Path = path,
        HostSuffix = hostSuffix,
    };

    internal static IEnumerable<ProviderDescriptor> Nas()
    {
        const ProviderCategory Tab = ProviderCategory.Nas;

        yield return WebDav(StorageKeys.WebDav, "WebDAV", 1, WebDavPreset(null, secure: true, 443, 80));

        yield return new ProviderDescriptor
        {
            Key = StorageKeys.Sftp,
            Family = ProviderFamilies.Sftp,
            DisplayName = "SFTP",
            Category = Tab,
            GalleryOrder = 2,
            Auth = ProviderAuthStyles.Password | ProviderAuthStyles.Anonymous | ProviderAuthStyles.KeyFile | ProviderAuthStyles.OneTimeCode,
            Preset = new ProviderPreset { Secure = true, SecureLocked = true, SecurePort = 22 },
            Fields =
            [
                CatalogFields.AlternateAddress(),
                CatalogFields.Secure(defaultOn: true, locked: true),
                CatalogFields.Host(),
                CatalogFields.Port(22),
                CatalogFields.Path(null, startsAtHome: true),
                new ProviderField
                {
                    Key = FieldKeys.SftpPathFromHome,
                    LabelKey = Keys.Fields.SftpPathFromHome,
                    Kind = ProviderFieldKind.Boolean,
                    Group = ProviderFieldGroup.Connection,
                    DefaultValue = "false",
                },
                CatalogFields.UserName(withAnonymous: true),
                CatalogFields.Password(
                    withAnonymous: true,
                    descriptionKey: Keys.Fields.SftpPasswordDescription) with
                {
                    RequiredWhen = FieldKeys.Anonymous + "!=true&" + FieldKeys.KeyFile + "=",
                },
                CatalogFields.Anonymous(),
                CatalogFields.KeyFile() with { EnabledWhen = FieldKeys.Anonymous + "!=true" },
                CatalogFields.KeyPassphrase() with { EnabledWhen = FieldKeys.Anonymous + "!=true" },
                CatalogFields.Charset(),
                CatalogFields.HostKey(),
            ],
            TypicalCapabilities = CatalogCapabilities.Sftp,
            ShowsAddressPreview = true,
            OffersRefreshInterval = true,
        };

        yield return new ProviderDescriptor
        {
            Key = StorageKeys.Ftp,
            Family = ProviderFamilies.Ftp,
            DisplayName = "FTP",
            Category = Tab,
            GalleryOrder = 3,
            Auth = ProviderAuthStyles.Password | ProviderAuthStyles.Anonymous,
            // Port 990 applies to implicit FTP over TLS only; explicit TLS stays on 21.
            Preset = new ProviderPreset { Secure = false, SecurePort = 990, PlainPort = 21 },
            Fields =
            [
                CatalogFields.AlternateAddress(),
                CatalogFields.Secure(defaultOn: false),
                CatalogFields.Host(),
                CatalogFields.Port(21, new ConditionalDefault(CatalogFields.SecureOn + "&" + FieldKeys.FtpExplicit + "=false", "990")),
                CatalogFields.Path(null),
                CatalogFields.UserName(withAnonymous: true),
                CatalogFields.Password(withAnonymous: true),
                CatalogFields.Anonymous(),
                CatalogFields.Charset(),
                CatalogFields.FtpPassive(),
                CatalogFields.FtpExplicit(),
                CatalogFields.FtpModeZ(),
                CatalogFields.TlsVersion(),
                CatalogFields.CertificateThumbprint(),
            ],
            TypicalCapabilities = CatalogCapabilities.Ftp,
            ShowsAddressPreview = true,
            OffersRefreshInterval = true,
        };

        yield return WebDav(
            StorageKeys.Nextcloud,
            "Nextcloud",
            4,
            WebDavPreset("nextcloud", secure: true, 443, 80, "/remote.php/dav", ".nextcloud.com"),
            CatalogCapabilities.Nextcloud,
            chunked: (Enabled: true, Megabytes: 100, Parallel: 4),
            passwordHelpKey: Keys.Fields.PasswordAppPasswordHelp);

        // Vendor presets of the WebDAV entry: same provider, different defaults.
        yield return WebDav(
            StorageKeys.SynologyWebDav,
            "Synology",
            5,
            WebDavPreset("synology", secure: true, 5006, 5005, hostSuffix: ".synology.me"));
        yield return WebDav(
            StorageKeys.QnapWebDav,
            "QNAP",
            6,
            WebDavPreset("qnap", secure: true, 8081, null, hostSuffix: ".myQNAPcloud.com"));
        yield return WebDav(
            StorageKeys.IpTimeWebDav,
            "ipTIME",
            7,
            WebDavPreset("iptime", secure: false, null, 80, "/dav", ".ipdisk.co.kr"));
        yield return WebDav(
            StorageKeys.AsustorWebDav,
            "ASUSTOR",
            8,
            WebDavPreset("asustor", secure: true, 8006, null, hostSuffix: ".myasustor.com"));

        // Not offered by the gallery.
        yield return WebDav(StorageKeys.WdWebDav, "WD", null, WebDavPreset("wd", secure: true, null, null)) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Dormant,
        };
        yield return WebDav(
            StorageKeys.OwnCloudWebDav,
            "ownCloud",
            null,
            WebDavPreset("owncloud", secure: true, 443, 80, "/remote.php/webdav")) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Dormant,
        };
        yield return new ProviderDescriptor
        {
            Key = StorageKeys.LocalFolder,
            Family = ProviderFamilies.LocalFolder,
            DisplayName = "Local folder",
            Category = Tab,
            Visibility = ProviderVisibility.Hidden,
            IsImplementable = false,
            NoteKey = Keys.Notes.Unimplemented,
            Auth = ProviderAuthStyles.None,
        };
    }

    // ------------------------------------------------------------------------------------ application registrations

    internal static IEnumerable<ProviderApplicationDescriptor> Applications()
    {
        yield return OAuthApplication(ApplicationKeys.Google, "Google", Keys.Applications.Google, secretRequired: false);
        yield return OAuthApplication(ApplicationKeys.Microsoft, "Microsoft", Keys.Applications.Microsoft, secretRequired: false, tenant: true);
        yield return OAuthApplication(
            ApplicationKeys.MicrosoftChina, "Microsoft (21Vianet)", Keys.Applications.MicrosoftChina, secretRequired: false, tenant: true);
        yield return OAuthApplication(ApplicationKeys.Dropbox, "Dropbox", Keys.Applications.Dropbox, secretRequired: false);
        yield return OAuthApplication(ApplicationKeys.Box, "Box", Keys.Applications.Box, secretRequired: true);
        yield return OAuthApplication(ApplicationKeys.PCloud, "pCloud", Keys.Applications.PCloud, secretRequired: true);
        yield return OAuthApplication(ApplicationKeys.Yandex, "Yandex", Keys.Applications.Yandex, secretRequired: true);
        yield return OAuthApplication(ApplicationKeys.Koofr, "Koofr", Keys.Applications.Koofr, secretRequired: true);
        // The service documents the authorization-code flow with PKCE for public clients, without a secret.
        yield return OAuthApplication(ApplicationKeys.Premiumize, "Premiumize.me", Keys.Applications.Premiumize, secretRequired: false);
        yield return new ProviderApplicationDescriptor
        {
            Key = ApplicationKeys.SugarSync,
            DisplayName = "SugarSync",
            Kind = ProviderApplicationKind.ApiKey,
            HelpKey = Keys.Applications.SugarSync,
            Fields =
            [
                CatalogFields.RequiredText(ApplicationFieldKeys.ApplicationId, Keys.Fields.ApplicationId, ProviderFieldGroup.SignIn),
                CatalogFields.RequiredText(ApplicationFieldKeys.AccessKeyId, Keys.Fields.ApplicationAccessKeyId, ProviderFieldGroup.SignIn),
                CatalogFields.SecretText(ApplicationFieldKeys.PrivateAccessKey, Keys.Fields.ApplicationPrivateAccessKey),
            ],
        };
        yield return new ProviderApplicationDescriptor
        {
            Key = ApplicationKeys.UlozTo,
            DisplayName = "Uloz.to",
            Kind = ProviderApplicationKind.ApiKey,
            HelpKey = Keys.Applications.UlozTo,
            Fields = [CatalogFields.SecretText(ApplicationFieldKeys.ApiKey, Keys.Fields.ApplicationApiKey)],
        };
        yield return OAuthApplication(ApplicationKeys.MailRu, "Mail.ru", Keys.Applications.MailRu, secretRequired: false) with
        {
            IsOptional = true,
        };
    }

    private static ProviderApplicationDescriptor OAuthApplication(string key, string name, string helpKey, bool secretRequired, bool tenant = false)
    {
        var fields = new List<ProviderField> { CatalogFields.ClientId(), CatalogFields.ClientSecret(secretRequired) };
        if (tenant)
        {
            fields.Add(CatalogFields.Tenant());
        }

        fields.Add(CatalogFields.RedirectPort());
        return new ProviderApplicationDescriptor
        {
            Key = key,
            DisplayName = name,
            Kind = ProviderApplicationKind.OAuth2,
            HelpKey = helpKey,
            Fields = fields.AsReadOnly(),
        };
    }
}
