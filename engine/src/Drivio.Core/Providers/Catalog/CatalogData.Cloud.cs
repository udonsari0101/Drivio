using Drivio.Core.Storage;
using Keys = Drivio.Core.Providers.ProviderStringKeys;

namespace Drivio.Core.Providers;

/// <summary>The catalogue entries of the Personal and Business tabs.</summary>
internal static partial class CatalogData
{
    private const string GraphGlobalApi = "https://graph.microsoft.com/v1.0";
    private const string GraphGlobalLogin = "https://login.microsoftonline.com";
    private const string GraphChinaApi = "https://microsoftgraph.chinacloudapi.cn/v1.0";
    private const string GraphChinaLogin = "https://login.chinacloudapi.cn";

    // ------------------------------------------------------------------------------------ sub-kinds

    private static IReadOnlyList<ProviderSubKind> GoogleSubKinds(bool workspace) =>
    [
        new()
        {
            Key = SubKindKeys.MyDrive,
            LabelKey = Keys.SubKinds.GoogleMyDrive,
            IsDefault = true,
            IsFolderSource = true,
            DriveName = workspace ? "Workspace My Drive" : null,
        },
        new() { Key = SubKindKeys.SharedWithMe, LabelKey = Keys.SubKinds.GoogleSharedWithMe, IsFolderSource = true },
        new()
        {
            Key = SubKindKeys.SharedDrives,
            LabelKey = Keys.SubKinds.GoogleSharedDrives,
            IsSelectable = workspace,
            IsFolderSource = true,
        },
        new() { Key = SubKindKeys.Computers, LabelKey = Keys.SubKinds.GoogleComputers, IsSelectable = false, IsLinkOnly = true },
        new()
        {
            Key = SubKindKeys.SharedLink,
            LabelKey = Keys.SubKinds.SharedLink,
            IsSelectable = false,
            IsFolderSource = true,
            IsLinkOnly = true,
        },
    ];

    private static IReadOnlyList<ProviderSubKind> OneDriveSubKinds { get; } =
    [
        new() { Key = SubKindKeys.MyFiles, LabelKey = Keys.SubKinds.OneDriveMyFiles, IsDefault = true, IsFolderSource = true },
        new() { Key = SubKindKeys.Shared, LabelKey = Keys.SubKinds.OneDriveShared, IsFolderSource = true },
        new()
        {
            Key = SubKindKeys.SharedLink,
            LabelKey = Keys.SubKinds.SharedLink,
            IsSelectable = false,
            IsFolderSource = true,
            IsLinkOnly = true,
        },
    ];

    // ------------------------------------------------------------------------------------ shared shapes

    private static ProviderDescriptor GoogleDrive(string key, string name, ProviderCategory category, int? order, bool workspace)
    {
        IReadOnlyList<ProviderSubKind> subKinds = GoogleSubKinds(workspace);
        return new ProviderDescriptor
        {
            Key = key,
            Family = ProviderFamilies.GoogleDrive,
            DisplayName = name,
            Category = category,
            GalleryOrder = order,
            Auth = ProviderAuthStyles.Browser,
            Application = ApplicationKeys.Google,
            DefaultDriveName = workspace ? "Workspace My Drive" : null,
            SubKinds = subKinds,
            Preset = Values((PresetKeys.AccountType, workspace ? "business" : "personal")),
            Fields = [CatalogFields.Location(subKinds, withFolder: true), CatalogFields.Folder(subKinds)],
            TypicalCapabilities = CatalogCapabilities.GoogleDrive,
        };
    }

    private static ProviderDescriptor OneDrive(
        string key,
        string name,
        ProviderCategory category,
        int? order,
        bool business,
        bool china,
        string? driveName) => new()
    {
        Key = key,
        Family = ProviderFamilies.MicrosoftGraph,
        DisplayName = name,
        Category = category,
        GalleryOrder = order,
        Auth = ProviderAuthStyles.Browser,
        Application = china ? ApplicationKeys.MicrosoftChina : ApplicationKeys.Microsoft,
        IconKey = StorageKeys.OneDrive,
        DefaultDriveName = driveName,
        SubKinds = OneDriveSubKinds,
        Preset = GraphPreset(china, business ? "business" : "personal", "drive"),
        Fields = [CatalogFields.Location(OneDriveSubKinds, withFolder: true), CatalogFields.Folder(OneDriveSubKinds)],
        TypicalCapabilities = CatalogCapabilities.MicrosoftGraph,
    };

    private static ProviderDescriptor SharePoint(string key, string name, int? order, bool china) => new()
    {
        Key = key,
        Family = ProviderFamilies.MicrosoftGraph,
        DisplayName = name,
        Category = ProviderCategory.Business,
        GalleryOrder = order,
        Auth = ProviderAuthStyles.Browser,
        Application = china ? ApplicationKeys.MicrosoftChina : ApplicationKeys.Microsoft,
        IconKey = StorageKeys.SharePoint,
        Preset = GraphPreset(china, "business", "site"),
        Fields = [.. CatalogFields.SharePointSite()],
        TypicalCapabilities = CatalogCapabilities.SharePoint,
    };

    private static ProviderPreset GraphPreset(bool china, string accountType, string resource) => Values(
        (PresetKeys.Cloud, china ? "china" : "global"),
        (PresetKeys.ApiEndpoint, china ? GraphChinaApi : GraphGlobalApi),
        (PresetKeys.LoginEndpoint, china ? GraphChinaLogin : GraphGlobalLogin),
        (PresetKeys.AccountType, accountType),
        (PresetKeys.Resource, resource));

    /// <summary>A cloud account that is mounted as a whole after browser consent: no connection field at all.</summary>
    private static ProviderDescriptor BrowserAccount(
        string key,
        string family,
        string name,
        ProviderCategory category,
        int? order,
        string application,
        ProviderCapabilities capabilities) => new()
    {
        Key = key,
        Family = family,
        DisplayName = name,
        Category = category,
        GalleryOrder = order,
        Auth = ProviderAuthStyles.Browser,
        Application = application,
        TypicalCapabilities = capabilities,
    };

    /// <summary>A cloud account that signs in with an e-mail address or user name and a password typed into the form.</summary>
    private static ProviderDescriptor PasswordAccount(
        string key,
        string family,
        string name,
        ProviderCategory category,
        int? order,
        ProviderAuthStyles auth,
        ProviderCapabilities capabilities,
        string? passwordHelpKey = null) => new()
    {
        Key = key,
        Family = family,
        DisplayName = name,
        Category = category,
        GalleryOrder = order,
        Auth = auth,
        Fields = [CatalogFields.UserName(email: true), CatalogFields.Password(helpKey: passwordHelpKey)],
        TypicalCapabilities = capabilities,
    };

    private static ProviderPreset Values(params (string Key, string Value)[] values) => new()
    {
        Values = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal).AsReadOnly(),
    };

    // ------------------------------------------------------------------------------------ personal

    internal static IEnumerable<ProviderDescriptor> Personal()
    {
        const ProviderCategory Tab = ProviderCategory.Personal;
        const ProviderAuthStyles PasswordWithCode = ProviderAuthStyles.Password | ProviderAuthStyles.OneTimeCode;

        // Gallery order: the three large consumer clouds first, then alphabetical.
        yield return GoogleDrive(StorageKeys.GoogleDrive, "Google Drive", Tab, 1, workspace: false);
        yield return OneDrive(StorageKeys.OneDrive, "OneDrive", Tab, 2, business: false, china: false, null);
        yield return BrowserAccount(
            StorageKeys.Dropbox, ProviderFamilies.Dropbox, "Dropbox", Tab, 3, ApplicationKeys.Dropbox, CatalogCapabilities.Dropbox);
        yield return PasswordAccount(
            StorageKeys.Filen, ProviderFamilies.Filen, "Filen", Tab, 4, PasswordWithCode, CatalogCapabilities.Filen);
        yield return BrowserAccount(
            StorageKeys.Koofr, ProviderFamilies.Koofr, "Koofr", Tab, 5, ApplicationKeys.Koofr, CatalogCapabilities.Koofr) with
        {
            // The service's host, from its public API documentation; the provider reads it from here.
            Preset = Values((PresetKeys.ApiEndpoint, "https://app.koofr.net")),
        };
        yield return PasswordAccount(
            StorageKeys.MailRuCloud,
            ProviderFamilies.MailRuCloud,
            "Mail.ru Cloud",
            Tab,
            6,
            PasswordWithCode,
            CatalogCapabilities.MailRuCloud,
            Keys.Fields.PasswordAppPasswordHelp) with
        {
            // Optional: with an OAuth client entered, the provider signs in with a token, the one sign-in of
            // the service that accepts application passwords.
            Application = ApplicationKeys.MailRu,
        };
        yield return PasswordAccount(
            StorageKeys.Mega, ProviderFamilies.Mega, "MEGA", Tab, 7, PasswordWithCode, CatalogCapabilities.Mega);
        yield return BrowserAccount(
            StorageKeys.PCloud, ProviderFamilies.PCloud, "pCloud", Tab, 8, ApplicationKeys.PCloud, CatalogCapabilities.PCloud) with
        {
            // The account's region decides the API host; it is detected at sign-in and stored as FieldKeys.ApiHost.
            Preset = new ProviderPreset
            {
                RegionSource = RegionSource.Discovered,
                Regions =
                [
                    new EndpointRegion("us", "https://api.pcloud.com", "United States"),
                    new EndpointRegion("eu", "https://eapi.pcloud.com", "Europe"),
                ],
            },
        };
        yield return new ProviderDescriptor
        {
            Key = StorageKeys.UlozTo,
            Family = ProviderFamilies.UlozTo,
            DisplayName = "Uloz.to",
            Category = Tab,
            GalleryOrder = 9,
            Auth = ProviderAuthStyles.Password | ProviderAuthStyles.ServiceKey,
            // The secret of this service is an application token, not the account password. Every request
            // also carries the API key the service issues to an application, entered once in the settings.
            Application = ApplicationKeys.UlozTo,
            Fields = [CatalogFields.UserName(email: true), CatalogFields.AppToken()],
            TypicalCapabilities = CatalogCapabilities.UlozTo,
        };
        yield return BrowserAccount(
            StorageKeys.YandexDisk,
            ProviderFamilies.YandexDisk,
            "Yandex Disk",
            Tab,
            10,
            ApplicationKeys.Yandex,
            CatalogCapabilities.YandexDisk);

        // Not offered by the gallery.
        yield return BrowserAccount(
            StorageKeys.Premiumize,
            ProviderFamilies.Premiumize,
            "Premiumize.me",
            Tab,
            null,
            ApplicationKeys.Premiumize,
            CatalogCapabilities.Premiumize) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Hidden,
        };
        yield return new ProviderDescriptor
        {
            Key = StorageKeys.GooglePhotos,
            Family = ProviderFamilies.GooglePhotos,
            DisplayName = "Google Photos",
            Category = Tab,
            Visibility = ProviderVisibility.Retired,
            IsImplementable = false,
            NoteKey = Keys.Notes.Retired,
            Auth = ProviderAuthStyles.Browser,
            Application = ApplicationKeys.Google,
        };
        yield return new ProviderDescriptor
        {
            Key = StorageKeys.NaverMyBox,
            Family = ProviderFamilies.NaverMyBox,
            DisplayName = "Naver MYBOX",
            Category = Tab,
            Visibility = ProviderVisibility.Retired,
            IsImplementable = false,
            NoteKey = Keys.Notes.Retired,
            Auth = ProviderAuthStyles.EmbeddedBrowser,
        };
        yield return GoogleDrive(StorageKeys.GoogleDriveSharedWithMe, "Google Drive (Shared with me)", Tab, null, workspace: false) with
        {
            Visibility = ProviderVisibility.Legacy,
            SupersededBy = StorageKeys.GoogleDrive,
            SupersededBySubKind = SubKindKeys.SharedWithMe,
            NoteKey = Keys.Notes.Legacy,
            IconKey = StorageKeys.GoogleDrive,
            Fields = [],
            Preset = Values((PresetKeys.AccountType, "personal"), (PresetKeys.FixedSubKind, SubKindKeys.SharedWithMe)),
        };
        yield return OneDrive(
            StorageKeys.OneDriveShared, "OneDrive (Shared)", Tab, null, business: false, china: false, null) with
        {
            Visibility = ProviderVisibility.Legacy,
            SupersededBy = StorageKeys.OneDrive,
            SupersededBySubKind = SubKindKeys.Shared,
            NoteKey = Keys.Notes.Legacy,
            Fields = [],
            Preset = LegacyGraphPreset("personal", SubKindKeys.Shared),
        };
    }

    // ------------------------------------------------------------------------------------ business

    internal static IEnumerable<ProviderDescriptor> Business()
    {
        const ProviderCategory Tab = ProviderCategory.Business;
        const ProviderAuthStyles PasswordWithCode = ProviderAuthStyles.Password | ProviderAuthStyles.OneTimeCode;

        yield return GoogleDrive(StorageKeys.GoogleWorkspace, "Google Workspace", Tab, 1, workspace: true);
        yield return OneDrive(
            StorageKeys.OneDriveBusiness, "OneDrive", Tab, 2, business: true, china: false, "OneDrive Business");
        yield return SharePoint(StorageKeys.SharePoint, "SharePoint", 3, china: false);
        yield return BrowserAccount(
            StorageKeys.DropboxBusiness,
            ProviderFamilies.Dropbox,
            "Dropbox",
            Tab,
            4,
            ApplicationKeys.Dropbox,
            CatalogCapabilities.Dropbox) with
        {
            IconKey = StorageKeys.Dropbox,
            DefaultDriveName = "Dropbox Business",
            Preset = Values((PresetKeys.AccountType, "business"), (PresetKeys.TeamSpace, CatalogFields.True)),
        };
        yield return OneDrive(
            StorageKeys.OneDriveChina, "OneDrive China", Tab, 5, business: true, china: true, null);
        yield return SharePoint(StorageKeys.SharePointChina, "SharePoint China", 6, china: true);
        yield return BrowserAccount(
            StorageKeys.Box, ProviderFamilies.Box, "Box", Tab, 7, ApplicationKeys.Box, CatalogCapabilities.Box);
        yield return new ProviderDescriptor
        {
            Key = StorageKeys.DirectCloud,
            Family = ProviderFamilies.DirectCloud,
            DisplayName = "DirectCloud",
            Category = Tab,
            GalleryOrder = 8,
            Auth = ProviderAuthStyles.Password | ProviderAuthStyles.ServiceKey,
            Fields =
            [
                CatalogFields.RequiredText(FieldKeys.DirectCloudService, Keys.Fields.DirectCloudService, ProviderFieldGroup.SignIn),
                CatalogFields.SecretText(FieldKeys.DirectCloudServiceKey, Keys.Fields.DirectCloudServiceKey),
                CatalogFields.RequiredText(FieldKeys.DirectCloudCompany, Keys.Fields.DirectCloudCompany, ProviderFieldGroup.SignIn),
                CatalogFields.UserName(),
                CatalogFields.Password(),
            ],
            // The host from the service's public API documentation; the provider reads it from here.
            Preset = Values((PresetKeys.ApiEndpoint, "https://api.directcloud.jp")),
            TypicalCapabilities = CatalogCapabilities.DirectCloud,
        };
        yield return PasswordAccount(
            StorageKeys.OpenDrive, ProviderFamilies.OpenDrive, "OpenDrive", Tab, 9, PasswordWithCode, CatalogCapabilities.OpenDrive);
        yield return PasswordAccount(
            StorageKeys.SugarSync,
            ProviderFamilies.SugarSync,
            "SugarSync",
            Tab,
            10,
            ProviderAuthStyles.Password,
            CatalogCapabilities.SugarSync) with
        {
            Application = ApplicationKeys.SugarSync,
        };

        // Not offered by the gallery.
        yield return new ProviderDescriptor
        {
            Key = StorageKeys.NaverWorks,
            Family = ProviderFamilies.NaverWorks,
            DisplayName = "NAVER WORKS Drive",
            Category = Tab,
            Visibility = ProviderVisibility.Hidden,
            IsImplementable = false,
            NoteKey = Keys.Notes.Unimplemented,
            Auth = ProviderAuthStyles.Browser,
        };
        yield return OneDrive(
            StorageKeys.OneDriveBusinessShared, "OneDrive (Shared)", Tab, null, business: true, china: false, null) with
        {
            Visibility = ProviderVisibility.Legacy,
            SupersededBy = StorageKeys.OneDriveBusiness,
            SupersededBySubKind = SubKindKeys.Shared,
            NoteKey = Keys.Notes.Legacy,
            Fields = [],
            Preset = LegacyGraphPreset("business", SubKindKeys.Shared),
        };
        yield return GoogleDrive(StorageKeys.GoogleSharedDrive, "Google Shared Drive", Tab, null, workspace: true) with
        {
            Visibility = ProviderVisibility.Legacy,
            SupersededBy = StorageKeys.GoogleWorkspace,
            SupersededBySubKind = SubKindKeys.SharedDrives,
            NoteKey = Keys.Notes.Legacy,
            IconKey = StorageKeys.GoogleDrive,
            DefaultDriveName = null,
            Fields = [],
            Preset = Values((PresetKeys.AccountType, "business"), (PresetKeys.FixedSubKind, SubKindKeys.SharedDrives)),
        };
        yield return RetiredGermany(StorageKeys.OneDriveGermany, "OneDrive Germany", StorageKeys.OneDrive, "drive");
        yield return RetiredGermany(StorageKeys.SharePointGermany, "SharePoint Germany", StorageKeys.SharePoint, "site");
    }

    private static ProviderPreset LegacyGraphPreset(string accountType, string fixedSubKind) => Values(
        (PresetKeys.Cloud, "global"),
        (PresetKeys.ApiEndpoint, GraphGlobalApi),
        (PresetKeys.LoginEndpoint, GraphGlobalLogin),
        (PresetKeys.AccountType, accountType),
        (PresetKeys.Resource, "drive"),
        (PresetKeys.FixedSubKind, fixedSubKind));

    /// <summary>An entry of the former Germany national cloud, which the service operator shut down.</summary>
    private static ProviderDescriptor RetiredGermany(string key, string name, string iconKey, string resource) => new()
    {
        Key = key,
        Family = ProviderFamilies.MicrosoftGraph,
        DisplayName = name,
        Category = ProviderCategory.Business,
        Visibility = ProviderVisibility.Retired,
        IsImplementable = false,
        NoteKey = Keys.Notes.Retired,
        Auth = ProviderAuthStyles.Browser,
        IconKey = iconKey,
        Preset = Values((PresetKeys.Cloud, "germany"), (PresetKeys.AccountType, "business"), (PresetKeys.Resource, resource)),
    };
}
