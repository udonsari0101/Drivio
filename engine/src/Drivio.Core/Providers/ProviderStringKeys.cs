using Drivio.Core.Storage;

namespace Drivio.Core.Providers;

/// <summary>
/// Every string key the storage and provider contracts refer to. Contracts never carry user-interface text:
/// they carry these keys, and the application's resources supply the text for each language.
/// </summary>
/// <remarks>
/// Keys are dot-separated lower-case words (letters and digits only). <see cref="All"/> is the complete list,
/// including the keys that are computed from the catalogue (choice captions of generated lists) and from
/// <see cref="StorageErrorKind"/>; it is what a resource author works through and what a test compares the
/// resource files against.
/// </remarks>
public static class ProviderStringKeys
{
    /// <summary>
    /// Every key introduced by the storage and provider contracts, distinct, in ordinal order: the constants
    /// of the nested classes, the message keys of all <see cref="StorageErrorKind"/> values, and every key
    /// referenced by a descriptor, field, choice, sub-kind or application registration of the catalogue.
    /// </summary>
    public static IReadOnlyList<string> All => AllKeys.Value;

    private static readonly Lazy<IReadOnlyList<string>> AllKeys = new(BuildAll);

    /// <summary>The message key of a failure kind; same as <see cref="StorageErrorKindExtensions.GetMessageKey"/>.</summary>
    public static string Error(StorageErrorKind kind) => kind.GetMessageKey();

    /// <summary>The caption key of a gallery tab.</summary>
    public static string Category(ProviderCategory category) => category switch
    {
        ProviderCategory.Personal => Categories.Personal,
        ProviderCategory.Business => Categories.Business,
        ProviderCategory.Enterprise => Categories.Enterprise,
        _ => Categories.Nas,
    };

    /// <summary>
    /// Turns free text (an encoding name, a region code) into the tail of a key: lower-case, every run of
    /// characters other than ASCII letters and digits replaced by one dot, no leading or trailing dot.
    /// </summary>
    public static string Slug(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new System.Text.StringBuilder(text.Length);
        bool pendingDot = false;
        foreach (char c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                if (pendingDot && builder.Length > 0)
                {
                    builder.Append('.');
                }

                pendingDot = false;
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                pendingDot = true;
            }
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> BuildAll()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        void Add(string? key)
        {
            if (!string.IsNullOrEmpty(key))
            {
                keys.Add(key);
            }
        }

        foreach (string key in Categories.All.Concat(Groups.All).Concat(Units.All).Concat(Validation.All)
                     .Concat(Fields.All).Concat(Choices.All).Concat(SubKinds.All).Concat(Notes.All)
                     .Concat(Prompts.All).Concat(Applications.All).Concat(Commands.All).Concat(RevisionLabels.All))
        {
            Add(key);
        }

        foreach (StorageErrorKind kind in Enum.GetValues<StorageErrorKind>())
        {
            Add(kind.GetMessageKey());
        }

        void AddFields(IEnumerable<ProviderField> fields)
        {
            foreach (ProviderField field in fields)
            {
                Add(field.LabelKey);
                Add(field.PlaceholderKey);
                Add(field.DescriptionKey);
                Add(field.HelpKey);
                Add(field.Unit.GetLabelKey());
                Add(field.Group.GetLabelKey());
                foreach (ProviderFieldChoice choice in field.Choices)
                {
                    Add(choice.LabelKey);
                    Add(choice.DescriptionKey);
                }

                foreach (RemoteFolderSource source in field.FolderSources)
                {
                    Add(source.LabelKey);
                }
            }
        }

        foreach (ProviderDescriptor descriptor in StorageCatalog.All)
        {
            Add(descriptor.NoteKey);
            Add(Category(descriptor.Category));
            AddFields(descriptor.Fields);
            foreach (ProviderSubKind subKind in descriptor.SubKinds)
            {
                Add(subKind.LabelKey);
            }
        }

        foreach (ProviderApplicationDescriptor application in StorageCatalog.Applications)
        {
            Add(application.HelpKey);
            AddFields(application.Fields);
        }

        return [.. keys];
    }

    /// <summary>Captions of the gallery tabs.</summary>
    public static class Categories
    {
        /// <summary>Tab of personal cloud accounts.</summary>
        public const string Personal = "category.personal";

        /// <summary>Tab of business cloud accounts.</summary>
        public const string Business = "category.business";

        /// <summary>Tab of object storage and enterprise back ends.</summary>
        public const string Enterprise = "category.enterprise";

        /// <summary>Tab of protocols and NAS presets.</summary>
        public const string Nas = "category.nas";

        internal static IReadOnlyList<string> All { get; } = [Personal, Business, Enterprise, Nas];
    }

    /// <summary>Headings of the form groups (<see cref="ProviderFieldGroup"/>).</summary>
    public static class Groups
    {
        /// <summary>Heading of the mount group.</summary>
        public const string Mount = "group.mount";

        /// <summary>Heading of the connection group.</summary>
        public const string Connection = "group.connection";

        /// <summary>Heading of the sign-in group.</summary>
        public const string SignIn = "group.signin";

        /// <summary>Heading of the location group.</summary>
        public const string Location = "group.location";

        /// <summary>Heading of the options group.</summary>
        public const string Options = "group.options";

        /// <summary>Heading of the advanced group.</summary>
        public const string Advanced = "group.advanced";

        internal static IReadOnlyList<string> All { get; } = [Mount, Connection, SignIn, Location, Options, Advanced];
    }

    /// <summary>Captions of the units (<see cref="FieldUnit"/>).</summary>
    public static class Units
    {
        /// <summary>Seconds.</summary>
        public const string Seconds = "unit.seconds";

        /// <summary>Minutes.</summary>
        public const string Minutes = "unit.minutes";

        /// <summary>Megabytes.</summary>
        public const string Megabytes = "unit.megabytes";

        /// <summary>Gigabytes.</summary>
        public const string Gigabytes = "unit.gigabytes";

        /// <summary>Megabytes per second.</summary>
        public const string MegabytesPerSecond = "unit.megabytes.per.second";

        /// <summary>A count.</summary>
        public const string Count = "unit.count";

        internal static IReadOnlyList<string> All { get; } = [Seconds, Minutes, Megabytes, Gigabytes, MegabytesPerSecond, Count];
    }

    /// <summary>Messages of the built-in validation rules (<see cref="FieldValidationCode"/>).</summary>
    public static class Validation
    {
        /// <summary>A required field is empty.</summary>
        public const string Required = "validation.required";

        /// <summary>The value is not a number.</summary>
        public const string InvalidNumber = "validation.invalid.number";

        /// <summary>The number is outside the allowed range. Arguments: minimum, maximum.</summary>
        public const string OutOfRange = "validation.out.of.range";

        /// <summary>The value is too long. Argument: the limit.</summary>
        public const string TooLong = "validation.too.long";

        /// <summary>The value does not have the required form.</summary>
        public const string PatternMismatch = "validation.pattern.mismatch";

        /// <summary>The value is not one of the offered choices.</summary>
        public const string NotAChoice = "validation.not.a.choice";

        /// <summary>The value is not an http or https address.</summary>
        public const string InvalidUrl = "validation.invalid.url";

        /// <summary>The value is neither true nor false.</summary>
        public const string InvalidBoolean = "validation.invalid.boolean";

        /// <summary>The alternate address is not a valid host and port.</summary>
        public const string InvalidAddress = "validation.invalid.address";

        /// <summary>The chosen folder cannot be understood.</summary>
        public const string InvalidFolder = "validation.invalid.folder";

        internal static IReadOnlyList<string> All { get; } =
        [
            Required, InvalidNumber, OutOfRange, TooLong, PatternMismatch, NotAChoice, InvalidUrl, InvalidBoolean,
            InvalidAddress, InvalidFolder,
        ];
    }

    /// <summary>Captions, placeholders, explanations and help texts of the connection fields.</summary>
    public static class Fields
    {
        // ---- address

        /// <summary>Caption: alternate address.</summary>
        public const string AlternateAddress = "field.address.alternate";

        /// <summary>Explanation: the alternate address shares the path and is tried when the primary address fails.</summary>
        public const string AlternateAddressDescription = "field.address.alternate.description";

        /// <summary>Caption: secure connection.</summary>
        public const string Secure = "field.address.secure";

        /// <summary>Caption: server address (host).</summary>
        public const string Host = "field.address.host";

        /// <summary>Placeholder of the host box.</summary>
        public const string HostPlaceholder = "field.address.host.placeholder";

        /// <summary>Caption: port.</summary>
        public const string Port = "field.address.port";

        /// <summary>Caption: remote path.</summary>
        public const string Path = "field.address.path";

        /// <summary>Placeholder of the path box: empty means the server root.</summary>
        public const string PathPlaceholder = "field.address.path.placeholder";

        /// <summary>Placeholder of the path box for protocols that start in the account's home directory.</summary>
        public const string PathHomePlaceholder = "field.address.path.home.placeholder";

        /// <summary>Use the login folder as the base for the SFTP mount path.</summary>
        public const string SftpPathFromHome = "field.sftp.path.from.home";

        // ---- account

        /// <summary>Caption: user name.</summary>
        public const string UserName = "field.account.username";

        /// <summary>Placeholder of a user box that expects an e-mail address.</summary>
        public const string UserNameEmailPlaceholder = "field.account.username.email.placeholder";

        /// <summary>Caption: password.</summary>
        public const string Password = "field.account.password";

        /// <summary>Help: use an app password when two-step verification is on.</summary>
        public const string PasswordAppPasswordHelp = "field.account.password.app.help";

        /// <summary>Caption: sign in anonymously.</summary>
        public const string Anonymous = "field.account.anonymous";

        /// <summary>Caption: application token.</summary>
        public const string AppToken = "field.account.app.token";

        /// <summary>Help: where the service shows the application token.</summary>
        public const string AppTokenHelp = "field.account.app.token.help";

        // ---- transport options

        /// <summary>Caption: TLS/SSL version.</summary>
        public const string TlsVersion = "field.tls.version";

        /// <summary>Caption: request signature version for an S3-compatible endpoint.</summary>
        public const string SignatureVersion = "field.s3.signature.version";

        /// <summary>Help: legacy signing is only for servers that need it.</summary>
        public const string SignatureVersionHelp = "field.s3.signature.version.help";

        /// <summary>Caption: accepted server certificate (thumbprint).</summary>
        public const string CertificateThumbprint = "field.tls.certificate";

        /// <summary>Caption: time-out.</summary>
        public const string Timeout = "field.http.timeout";

        /// <summary>Caption: character set of file names.</summary>
        public const string Charset = "field.charset";

        /// <summary>Caption: passive mode.</summary>
        public const string FtpPassive = "field.ftp.passive";

        /// <summary>Caption: explicit FTP over TLS.</summary>
        public const string FtpExplicit = "field.ftp.explicit";

        /// <summary>Caption: compressed transfer (MODE Z).</summary>
        public const string FtpModeZ = "field.ftp.mode.z";

        /// <summary>Caption: chunked upload.</summary>
        public const string Chunked = "field.upload.chunked";

        /// <summary>Caption: chunk size.</summary>
        public const string ChunkSize = "field.upload.chunk.size";

        /// <summary>Caption: parallel transfers.</summary>
        public const string ParallelTransfers = "field.upload.parallel";

        // ---- SFTP

        /// <summary>Caption: private key file.</summary>
        public const string KeyFile = "field.sftp.key.file";

        /// <summary>Placeholder of the key-file box: a key file can be selected.</summary>
        public const string KeyFilePlaceholder = "field.sftp.key.file.placeholder";

        /// <summary>Caption: key passphrase.</summary>
        public const string KeyPassphrase = "field.sftp.key.passphrase";

        /// <summary>Caption: server key fingerprint.</summary>
        public const string HostKey = "field.sftp.host.key";

        /// <summary>Explanation of the SFTP password box: optional with a key file.</summary>
        public const string SftpPasswordDescription = "field.sftp.password.description";

        // ---- repository servers

        /// <summary>Caption: area.</summary>
        public const string Area = "field.lsaf.area";

        // ---- object storage

        /// <summary>Caption: access key id.</summary>
        public const string AccessKeyId = "field.s3.access.key";

        /// <summary>Help: where to create an access key.</summary>
        public const string AccessKeyIdHelp = "field.s3.access.key.help";

        /// <summary>Caption: secret access key.</summary>
        public const string SecretKey = "field.s3.secret.key";

        /// <summary>Caption: endpoint.</summary>
        public const string Endpoint = "field.s3.endpoint";

        /// <summary>Help: what the endpoint address looks like.</summary>
        public const string EndpointHelp = "field.s3.endpoint.help";

        /// <summary>Caption: region.</summary>
        public const string Region = "field.s3.region";

        /// <summary>Placeholder of the optional region box.</summary>
        public const string RegionPlaceholder = "field.s3.region.placeholder";

        /// <summary>Caption: bucket.</summary>
        public const string Bucket = "field.bucket";

        /// <summary>Caption: enter the bucket name manually.</summary>
        public const string BucketManual = "field.bucket.manual";

        /// <summary>Caption: bucket type.</summary>
        public const string BucketType = "field.bucket.type";

        /// <summary>Caption: account id.</summary>
        public const string AccountId = "field.r2.account.id";

        /// <summary>Help: where to find the account id.</summary>
        public const string AccountIdHelp = "field.r2.account.id.help";

        /// <summary>Caption: namespace.</summary>
        public const string Namespace = "field.oracle.namespace";

        /// <summary>Help: where to find the object-storage namespace and which key type to use.</summary>
        public const string NamespaceHelp = "field.oracle.namespace.help";

        /// <summary>Caption: key id (Backblaze B2).</summary>
        public const string B2KeyId = "field.b2.key.id";

        /// <summary>Help: an application key is required, not the master key.</summary>
        public const string B2KeyHelp = "field.b2.key.help";

        /// <summary>Caption: application key (Backblaze B2).</summary>
        public const string B2ApplicationKey = "field.b2.application.key";

        /// <summary>Caption: storage account name.</summary>
        public const string AzureAccount = "field.azure.account";

        /// <summary>Caption: account key.</summary>
        public const string AzureKey = "field.azure.key";

        /// <summary>Help: either of the two account keys works.</summary>
        public const string AzureKeyHelp = "field.azure.key.help";

        /// <summary>Caption: storage type.</summary>
        public const string AzureKind = "field.azure.kind";

        /// <summary>Caption: container or share.</summary>
        public const string AzureContainer = "field.azure.container";

        /// <summary>Explanation: leave empty to mount all containers or shares as folders.</summary>
        public const string AzureContainerDescription = "field.azure.container.description";

        /// <summary>Caption: project.</summary>
        public const string Project = "field.gcs.project";

        /// <summary>Caption: tenant id.</summary>
        public const string TenantId = "field.swift.tenant";

        /// <summary>Help: where to find the tenant id.</summary>
        public const string TenantIdHelp = "field.swift.tenant.help";

        /// <summary>Caption: API password.</summary>
        public const string ApiPassword = "field.swift.api.password";

        /// <summary>Caption: container.</summary>
        public const string Container = "field.swift.container";

        // ---- cloud accounts

        /// <summary>Caption: location (which part of the account).</summary>
        public const string Location = "field.location";

        /// <summary>Caption: folder.</summary>
        public const string Folder = "field.folder";

        /// <summary>Placeholder of the folder box: pick a folder or paste a link.</summary>
        public const string FolderPlaceholder = "field.folder.placeholder";

        /// <summary>Caption: site.</summary>
        public const string Site = "field.sharepoint.site";

        /// <summary>Caption: site search scope.</summary>
        public const string SiteScope = "field.sharepoint.site.scope";

        /// <summary>Caption: site address.</summary>
        public const string SiteUrl = "field.sharepoint.site.url";

        /// <summary>Caption: service (DirectCloud).</summary>
        public const string DirectCloudService = "field.directcloud.service";

        /// <summary>Caption: service key (DirectCloud).</summary>
        public const string DirectCloudServiceKey = "field.directcloud.service.key";

        /// <summary>Caption: company code (DirectCloud).</summary>
        public const string DirectCloudCompany = "field.directcloud.company";

        // ---- application registrations

        /// <summary>Caption: client id.</summary>
        public const string ClientId = "field.application.client.id";

        /// <summary>Caption: client secret.</summary>
        public const string ClientSecret = "field.application.client.secret";

        /// <summary>Caption: tenant.</summary>
        public const string Tenant = "field.application.tenant";

        /// <summary>Explanation of the tenant box.</summary>
        public const string TenantDescription = "field.application.tenant.description";

        /// <summary>Caption: redirect port.</summary>
        public const string RedirectPort = "field.application.redirect.port";

        /// <summary>Explanation of the redirect-port box: leave empty unless the registration fixes a port.</summary>
        public const string RedirectPortDescription = "field.application.redirect.port.description";

        /// <summary>Caption: application id.</summary>
        public const string ApplicationId = "field.application.id";

        /// <summary>Caption: access key id of a developer registration.</summary>
        public const string ApplicationAccessKeyId = "field.application.access.key";

        /// <summary>Caption: private access key of a developer registration.</summary>
        public const string ApplicationPrivateAccessKey = "field.application.private.key";

        /// <summary>Caption: API key of an application registration.</summary>
        public const string ApplicationApiKey = "field.application.api.key";

        internal static IReadOnlyList<string> All { get; } =
        [
            AlternateAddress, AlternateAddressDescription, Secure, Host, HostPlaceholder, Port, Path, PathPlaceholder,
            PathHomePlaceholder, SftpPathFromHome, UserName, UserNameEmailPlaceholder, Password, PasswordAppPasswordHelp, Anonymous,
            AppToken, AppTokenHelp, TlsVersion, SignatureVersion, SignatureVersionHelp, CertificateThumbprint, Timeout, Charset, FtpPassive, FtpExplicit,
            FtpModeZ, Chunked, ChunkSize, ParallelTransfers, KeyFile, KeyFilePlaceholder, KeyPassphrase, HostKey,
            SftpPasswordDescription, Area, AccessKeyId, AccessKeyIdHelp, SecretKey, Endpoint, EndpointHelp, Region,
            RegionPlaceholder, Bucket, BucketManual, BucketType, AccountId, AccountIdHelp, Namespace, NamespaceHelp,
            B2KeyId, B2KeyHelp, B2ApplicationKey, AzureAccount, AzureKey, AzureKeyHelp, AzureKind, AzureContainer,
            AzureContainerDescription, Project, TenantId, TenantIdHelp, ApiPassword, Container, Location, Folder,
            FolderPlaceholder, Site, SiteScope, SiteUrl, DirectCloudService, DirectCloudServiceKey, DirectCloudCompany,
            ClientId, ClientSecret, Tenant, TenantDescription, RedirectPort, RedirectPortDescription, ApplicationId,
            ApplicationAccessKeyId, ApplicationPrivateAccessKey, ApplicationApiKey,
        ];
    }

    /// <summary>Captions of translated choice entries. Captions of the character-set descriptions are computed: <c>choice.charset.</c> followed by <see cref="Slug"/> of the encoding name.</summary>
    public static class Choices
    {
        /// <summary>Location: a folder picked in the folder browser.</summary>
        public const string LocationFolder = "choice.location.folder";

        /// <summary>TLS version: chosen by the operating system.</summary>
        public const string TlsAuto = "choice.tls.auto";

        /// <summary>Bucket type: general purpose.</summary>
        public const string BucketGeneral = "choice.bucket.type.general";

        /// <summary>Bucket type: directory bucket.</summary>
        public const string BucketDirectory = "choice.bucket.type.directory";

        /// <summary>Azure storage type: blob containers.</summary>
        public const string AzureBlob = "choice.azure.kind.blob";

        /// <summary>Azure storage type: file shares.</summary>
        public const string AzureFile = "choice.azure.kind.file";

        /// <summary>Site scope: root site.</summary>
        public const string SiteScopeRoot = "choice.site.scope.root";

        /// <summary>Site scope: all sites.</summary>
        public const string SiteScopeAll = "choice.site.scope.all";

        /// <summary>Site scope: a site address typed by the user.</summary>
        public const string SiteScopeUrl = "choice.site.scope.url";

        /// <summary>Prefix of the description keys of character sets.</summary>
        public const string CharsetPrefix = "choice.charset.";

        internal static IReadOnlyList<string> All { get; } =
        [
            LocationFolder, TlsAuto, BucketGeneral, BucketDirectory, AzureBlob, AzureFile, SiteScopeRoot, SiteScopeAll,
            SiteScopeUrl,
        ];
    }

    /// <summary>Captions of the sub-kinds and folder-browser tabs.</summary>
    public static class SubKinds
    {
        /// <summary>Google: My Drive.</summary>
        public const string GoogleMyDrive = "subkind.google.my.drive";

        /// <summary>Google: Shared with me.</summary>
        public const string GoogleSharedWithMe = "subkind.google.shared.with.me";

        /// <summary>Google: Shared drives.</summary>
        public const string GoogleSharedDrives = "subkind.google.shared.drives";

        /// <summary>Google: Computers.</summary>
        public const string GoogleComputers = "subkind.google.computers";

        /// <summary>A folder given by a pasted link.</summary>
        public const string SharedLink = "subkind.shared.link";

        /// <summary>OneDrive: My files.</summary>
        public const string OneDriveMyFiles = "subkind.onedrive.my.files";

        /// <summary>OneDrive: Shared.</summary>
        public const string OneDriveShared = "subkind.onedrive.shared";

        /// <summary>SAS LSAF: Repository.</summary>
        public const string LsafRepository = "subkind.lsaf.repository";

        /// <summary>SAS LSAF: Workspace.</summary>
        public const string LsafWorkspace = "subkind.lsaf.workspace";

        internal static IReadOnlyList<string> All { get; } =
        [
            GoogleMyDrive, GoogleSharedWithMe, GoogleSharedDrives, GoogleComputers, SharedLink, OneDriveMyFiles,
            OneDriveShared, LsafRepository, LsafWorkspace,
        ];
    }

    /// <summary>Notes on catalogue entries that the gallery does not offer.</summary>
    public static class Notes
    {
        /// <summary>The entry exists but is not offered in the gallery.</summary>
        public const string Hidden = "storage.note.hidden";

        /// <summary>A vendor preset that is kept for existing drives but not offered.</summary>
        public const string Dormant = "storage.note.dormant";

        /// <summary>The entry was replaced by another entry or by a location choice of another entry.</summary>
        public const string Legacy = "storage.note.legacy";

        /// <summary>The service was discontinued or closed its interface.</summary>
        public const string Retired = "storage.note.retired";

        /// <summary>The entry is listed for completeness; no provider exists.</summary>
        public const string Unimplemented = "storage.note.unimplemented";

        /// <summary>A regional or national-cloud variant of another entry.</summary>
        public const string Regional = "storage.note.regional";

        /// <summary>Shown with browser sign-in kinds: the sign-in happens in the browser when connecting.</summary>
        public const string BrowserSignIn = "storage.note.browser.signin";

        /// <summary>Shown when a kind needs an application registration that has not been entered yet.</summary>
        public const string ApplicationRequired = "storage.note.application.required";

        /// <summary>The Google Drive API must be enabled for the project of the registered OAuth client.</summary>
        public const string GoogleDriveApiDisabled = "storage.note.google.drive.api.disabled";

        internal static IReadOnlyList<string> All { get; } =
        [
            Hidden, Dormant, Legacy, Retired, Unimplemented, Regional, BrowserSignIn, ApplicationRequired,
            GoogleDriveApiDisabled,
        ];
    }

    /// <summary>Default titles, texts and captions of sign-in prompts (<see cref="IUserPrompt"/>).</summary>
    public static class Prompts
    {
        /// <summary>Title of a one-time-code prompt.</summary>
        public const string OneTimeCodeTitle = "prompt.one.time.code.title";

        /// <summary>Text of a one-time-code prompt.</summary>
        public const string OneTimeCodeMessage = "prompt.one.time.code.message";

        /// <summary>Title of a passphrase prompt.</summary>
        public const string PassphraseTitle = "prompt.passphrase.title";

        /// <summary>Text of a passphrase prompt.</summary>
        public const string PassphraseMessage = "prompt.passphrase.message";

        /// <summary>Title of a credentials prompt.</summary>
        public const string CredentialsTitle = "prompt.credentials.title";

        /// <summary>Text of a credentials prompt.</summary>
        public const string CredentialsMessage = "prompt.credentials.message";

        /// <summary>Title of a prompt with the server's own questions.</summary>
        public const string ServerQuestionsTitle = "prompt.server.questions.title";

        /// <summary>Text shown when the previous answer was rejected.</summary>
        public const string Rejected = "prompt.rejected";

        /// <summary>Caption of the "remember" check box.</summary>
        public const string Remember = "prompt.remember";

        /// <summary>Caption of a code input.</summary>
        public const string FieldCode = "prompt.field.code";

        /// <summary>Caption of a passphrase input.</summary>
        public const string FieldPassphrase = "prompt.field.passphrase";

        /// <summary>Caption of a user-name input.</summary>
        public const string FieldUserName = "prompt.field.username";

        /// <summary>Caption of a password input.</summary>
        public const string FieldPassword = "prompt.field.password";

        /// <summary>Title of the host-key prompt.</summary>
        public const string HostKeyTitle = "prompt.host.key.title";

        /// <summary>Text of the host-key prompt for a server seen for the first time.</summary>
        public const string HostKeyUnknown = "prompt.host.key.unknown";

        /// <summary>Warning text of the host-key prompt when the key differs from the stored one.</summary>
        public const string HostKeyChanged = "prompt.host.key.changed";

        /// <summary>Title of the certificate prompt.</summary>
        public const string CertificateTitle = "prompt.certificate.title";

        /// <summary>Text of the certificate prompt.</summary>
        public const string CertificateMessage = "prompt.certificate.message";

        /// <summary>Certificate problem: not issued by a trusted authority.</summary>
        public const string CertificateUntrustedRoot = "prompt.certificate.untrusted.root";

        /// <summary>Certificate problem: issued for a different host name.</summary>
        public const string CertificateNameMismatch = "prompt.certificate.name.mismatch";

        /// <summary>Certificate problem: expired or not yet valid.</summary>
        public const string CertificateExpired = "prompt.certificate.expired";

        /// <summary>Certificate problem: revoked or revocation unknown.</summary>
        public const string CertificateRevoked = "prompt.certificate.revoked";

        /// <summary>Button: reject.</summary>
        public const string TrustReject = "prompt.trust.reject";

        /// <summary>Button: accept once.</summary>
        public const string TrustAcceptOnce = "prompt.trust.accept.once";

        /// <summary>Button: accept and remember.</summary>
        public const string TrustAcceptAndRemember = "prompt.trust.accept.remember";

        internal static IReadOnlyList<string> All { get; } =
        [
            OneTimeCodeTitle, OneTimeCodeMessage, PassphraseTitle, PassphraseMessage, CredentialsTitle,
            CredentialsMessage, ServerQuestionsTitle, Rejected, Remember, FieldCode, FieldPassphrase, FieldUserName,
            FieldPassword, HostKeyTitle, HostKeyUnknown, HostKeyChanged, CertificateTitle, CertificateMessage,
            CertificateUntrustedRoot, CertificateNameMismatch, CertificateExpired, CertificateRevoked, TrustReject,
            TrustAcceptOnce, TrustAcceptAndRemember,
        ];
    }

    /// <summary>Instructions shown with the application-registration forms.</summary>
    public static class Applications
    {
        /// <summary>Instructions for the Google registration.</summary>
        public const string Google = "application.google.help";

        /// <summary>Instructions for the Microsoft registration (global cloud).</summary>
        public const string Microsoft = "application.microsoft.help";

        /// <summary>Instructions for the Microsoft registration in the China national cloud.</summary>
        public const string MicrosoftChina = "application.microsoft.china.help";

        /// <summary>Instructions for the Dropbox registration.</summary>
        public const string Dropbox = "application.dropbox.help";

        /// <summary>Instructions for the Box registration.</summary>
        public const string Box = "application.box.help";

        /// <summary>Instructions for the pCloud registration.</summary>
        public const string PCloud = "application.pcloud.help";

        /// <summary>Instructions for the Yandex registration.</summary>
        public const string Yandex = "application.yandex.help";

        /// <summary>Instructions for the Koofr registration.</summary>
        public const string Koofr = "application.koofr.help";

        /// <summary>Instructions for the Premiumize registration.</summary>
        public const string Premiumize = "application.premiumize.help";

        /// <summary>Instructions for the SugarSync developer keys.</summary>
        public const string SugarSync = "application.sugarsync.help";

        /// <summary>Instructions for the Uloz.to API key.</summary>
        public const string UlozTo = "application.ulozto.help";

        /// <summary>Instructions for the optional Mail.ru OAuth client.</summary>
        public const string MailRu = "application.mailru.help";

        internal static IReadOnlyList<string> All { get; } =
        [
            Google, Microsoft, MicrosoftChina, Dropbox, Box, PCloud, Yandex, Koofr, Premiumize, SugarSync, UlozTo, MailRu,
        ];
    }

    /// <summary>Captions of the service-specific actions on earlier versions (<see cref="RevisionCustomAction"/>).</summary>
    public static class RevisionLabels
    {
        /// <summary>Koofr: restore an earlier version as a separate file next to the current one.</summary>
        public const string KoofrRestoreAsCopy = "revision.koofr.restore.as.copy";

        internal static IReadOnlyList<string> All { get; } = [KoofrRestoreAsCopy];
    }

    /// <summary>Captions of well-known provider commands (<see cref="ICustomCommands"/>) shared by several families.</summary>
    public static class Commands
    {
        /// <summary>Export a cloud-native document to the matching office format.</summary>
        public const string ExportOffice = "command.export.office";

        /// <summary>Export a cloud-native document to PDF.</summary>
        public const string ExportPdf = "command.export.pdf";

        /// <summary>Copy a link to the item.</summary>
        public const string CopyLink = "command.copy.link";

        /// <summary>Open the item in the service's web interface.</summary>
        public const string ViewOnWeb = "command.view.on.web";

        internal static IReadOnlyList<string> All { get; } = [ExportOffice, ExportPdf, CopyLink, ViewOnWeb];
    }
}
