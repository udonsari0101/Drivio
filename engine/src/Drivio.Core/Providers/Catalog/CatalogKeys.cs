namespace Drivio.Core.Providers;

/// <summary>
/// Keys of the provider families. A family is one protocol or service interface, implemented by one provider
/// package and one <see cref="IProviderFactory"/>; several catalogue entries can share a family.
/// </summary>
public static class ProviderFamilies
{
    /// <summary>Google Drive (consumer accounts and Google Workspace).</summary>
    public const string GoogleDrive = "google-drive";

    /// <summary>Microsoft Graph drive items: OneDrive, OneDrive for work or school, SharePoint, and their national clouds.</summary>
    public const string MicrosoftGraph = "microsoft-graph";

    /// <summary>Dropbox (personal accounts and team spaces).</summary>
    public const string Dropbox = "dropbox";

    /// <summary>Box.</summary>
    public const string Box = "box";

    /// <summary>pCloud.</summary>
    public const string PCloud = "pcloud";

    /// <summary>Yandex Disk.</summary>
    public const string YandexDisk = "yandex-disk";

    /// <summary>MEGA (client-side encrypted).</summary>
    public const string Mega = "mega";

    /// <summary>Mail.ru Cloud.</summary>
    public const string MailRuCloud = "mailru-cloud";

    /// <summary>Uloz.to.</summary>
    public const string UlozTo = "uloz-to";

    /// <summary>Koofr.</summary>
    public const string Koofr = "koofr";

    /// <summary>Filen (client-side encrypted).</summary>
    public const string Filen = "filen";

    /// <summary>Premiumize.me.</summary>
    public const string Premiumize = "premiumize";

    /// <summary>DirectCloud.</summary>
    public const string DirectCloud = "directcloud";

    /// <summary>OpenDrive.</summary>
    public const string OpenDrive = "opendrive";

    /// <summary>SugarSync.</summary>
    public const string SugarSync = "sugarsync";

    /// <summary>Amazon S3 and every S3-compatible object store.</summary>
    public const string S3 = "s3";

    /// <summary>
    /// Backblaze B2 through its native file API. Existing <see cref="StorageKeys.BackblazeB2"/> drives
    /// retain their S3-compatible provider; <see cref="StorageKeys.BackblazeB2Native"/> uses this family.
    /// </summary>
    public const string BackblazeB2 = "backblaze-b2";

    /// <summary>OpenStack Swift object storage with Keystone sign-in.</summary>
    public const string Swift = "swift";

    /// <summary>Azure Storage: blob containers and file shares.</summary>
    public const string AzureStorage = "azure-storage";

    /// <summary>Google Cloud Storage.</summary>
    public const string GoogleCloudStorage = "google-cloud-storage";

    /// <summary>SAS Life Science Analytics Framework: WebDAV plus its repository interface.</summary>
    public const string SasLsaf = "sas-lsaf";

    /// <summary>WebDAV, including Nextcloud, ownCloud and the NAS presets.</summary>
    public const string WebDav = "webdav";

    /// <summary>FTP and FTP over TLS.</summary>
    public const string Ftp = "ftp";

    /// <summary>SFTP over SSH.</summary>
    public const string Sftp = "sftp";

    /// <summary>Google Photos. Listed for completeness; the service closed its interface and no provider exists.</summary>
    public const string GooglePhotos = "google-photos";

    /// <summary>Naver MYBOX. Listed for completeness; the service was suspended and no provider will be written.</summary>
    public const string NaverMyBox = "naver-mybox";

    /// <summary>NAVER WORKS Drive. Listed for completeness; no provider exists.</summary>
    public const string NaverWorks = "naver-works";

    /// <summary>A folder of the local computer. Listed for completeness; not part of the product surface.</summary>
    public const string LocalFolder = "local-folder";
}

/// <summary>
/// Keys of the catalogue entries (storage kinds). These are this product's own stable identifiers and are
/// what a drive definition stores.
/// </summary>
public static class StorageKeys
{
    // ---- personal

    /// <summary>Google Drive.</summary>
    public const string GoogleDrive = "google-drive";

    /// <summary>OneDrive (personal account).</summary>
    public const string OneDrive = "onedrive";

    /// <summary>Dropbox (personal account).</summary>
    public const string Dropbox = "dropbox";

    /// <summary>Filen.</summary>
    public const string Filen = "filen";

    /// <summary>Koofr.</summary>
    public const string Koofr = "koofr";

    /// <summary>Mail.ru Cloud.</summary>
    public const string MailRuCloud = "mailru-cloud";

    /// <summary>MEGA.</summary>
    public const string Mega = "mega";

    /// <summary>pCloud.</summary>
    public const string PCloud = "pcloud";

    /// <summary>Uloz.to.</summary>
    public const string UlozTo = "uloz-to";

    /// <summary>Yandex Disk.</summary>
    public const string YandexDisk = "yandex-disk";

    /// <summary>Premiumize.me (hidden).</summary>
    public const string Premiumize = "premiumize";

    /// <summary>Google Photos (retired).</summary>
    public const string GooglePhotos = "google-photos";

    /// <summary>Naver MYBOX (retired).</summary>
    public const string NaverMyBox = "naver-mybox";

    /// <summary>Google Drive "shared with me" as a kind of its own (legacy; now a sub-kind of <see cref="GoogleDrive"/>).</summary>
    public const string GoogleDriveSharedWithMe = "google-drive-shared-with-me";

    /// <summary>OneDrive "shared" as a kind of its own (legacy; now a sub-kind of <see cref="OneDrive"/>).</summary>
    public const string OneDriveShared = "onedrive-shared";

    // ---- business

    /// <summary>Google Workspace.</summary>
    public const string GoogleWorkspace = "google-workspace";

    /// <summary>OneDrive for work or school.</summary>
    public const string OneDriveBusiness = "onedrive-business";

    /// <summary>SharePoint.</summary>
    public const string SharePoint = "sharepoint";

    /// <summary>Dropbox team space.</summary>
    public const string DropboxBusiness = "dropbox-business";

    /// <summary>OneDrive in the China national cloud.</summary>
    public const string OneDriveChina = "onedrive-china";

    /// <summary>SharePoint in the China national cloud.</summary>
    public const string SharePointChina = "sharepoint-china";

    /// <summary>Box.</summary>
    public const string Box = "box";

    /// <summary>DirectCloud.</summary>
    public const string DirectCloud = "directcloud";

    /// <summary>OpenDrive.</summary>
    public const string OpenDrive = "opendrive";

    /// <summary>SugarSync.</summary>
    public const string SugarSync = "sugarsync";

    /// <summary>NAVER WORKS Drive (hidden; no provider).</summary>
    public const string NaverWorks = "naver-works";

    /// <summary>OneDrive for work or school "shared" as a kind of its own (legacy; now a sub-kind of <see cref="OneDriveBusiness"/>).</summary>
    public const string OneDriveBusinessShared = "onedrive-business-shared";

    /// <summary>Google shared drive as a kind of its own (legacy; now a sub-kind of <see cref="GoogleWorkspace"/>).</summary>
    public const string GoogleSharedDrive = "google-shared-drive";

    /// <summary>OneDrive in the former Germany national cloud (retired).</summary>
    public const string OneDriveGermany = "onedrive-germany";

    /// <summary>SharePoint in the former Germany national cloud (retired).</summary>
    public const string SharePointGermany = "sharepoint-germany";

    // ---- enterprise

    /// <summary>Amazon S3.</summary>
    public const string AmazonS3 = "amazon-s3";

    /// <summary>Azure Storage.</summary>
    public const string AzureStorage = "azure-storage";

    /// <summary>Google Cloud Storage.</summary>
    public const string GoogleCloudStorage = "google-cloud-storage";

    /// <summary>Any S3-compatible endpoint typed by the user.</summary>
    public const string S3Compatible = "s3-compatible";

    /// <summary>Akamai Linode Object Storage.</summary>
    public const string AkamaiLinode = "akamai-linode";

    /// <summary>Alibaba Cloud OSS.</summary>
    public const string AlibabaOss = "alibaba-oss";

    /// <summary>Backblaze B2.</summary>
    public const string BackblazeB2 = "backblaze-b2";

    /// <summary>Backblaze B2 through its native file API.</summary>
    public const string BackblazeB2Native = "backblaze-b2-native";

    /// <summary>Ceph object gateway.</summary>
    public const string Ceph = "ceph";

    /// <summary>Cloudian HyperStore.</summary>
    public const string Cloudian = "cloudian";

    /// <summary>Cloudflare R2.</summary>
    public const string CloudflareR2 = "cloudflare-r2";

    /// <summary>DigitalOcean Spaces.</summary>
    public const string DigitalOceanSpaces = "digitalocean-spaces";

    /// <summary>DreamHost DreamObjects.</summary>
    public const string DreamHost = "dreamhost";

    /// <summary>Garage.</summary>
    public const string Garage = "garage";

    /// <summary>IBM Cloud Object Storage.</summary>
    public const string IbmCloud = "ibm-cloud";

    /// <summary>IDrive e2.</summary>
    public const string IDriveE2 = "idrive-e2";

    /// <summary>IONOS Object Storage.</summary>
    public const string Ionos = "ionos";

    /// <summary>Leviia.</summary>
    public const string Leviia = "leviia";

    /// <summary>MEGA S4.</summary>
    public const string MegaS4 = "mega-s4";

    /// <summary>MinIO.</summary>
    public const string MinIO = "minio";

    /// <summary>Naver Cloud Platform Object Storage.</summary>
    public const string NaverCloud = "naver-cloud";

    /// <summary>NHN Cloud Object Storage (Swift interface).</summary>
    public const string NhnCloud = "nhn-cloud";

    /// <summary>Oracle Cloud Object Storage (S3-compatible interface).</summary>
    public const string OracleCloud = "oracle-cloud";

    /// <summary>SAS LSAF.</summary>
    public const string SasLsaf = "sas-lsaf";

    /// <summary>Storj hosted gateway.</summary>
    public const string Storj = "storj";

    /// <summary>Synology C2 Object Storage.</summary>
    public const string SynologyC2 = "synology-c2";

    /// <summary>Tencent Cloud COS.</summary>
    public const string TencentCos = "tencent-cos";

    /// <summary>Wasabi.</summary>
    public const string Wasabi = "wasabi";

    /// <summary>Amazon S3 directory buckets as a kind of its own (hidden; chosen through the bucket-type field of <see cref="AmazonS3"/>).</summary>
    public const string AmazonS3Directory = "amazon-s3-directory";

    /// <summary>NHN Cloud Object Storage through its S3 interface (hidden; the gallery offers <see cref="NhnCloud"/>).</summary>
    public const string NhnCloudS3 = "nhn-cloud-s3";

    /// <summary>Filebase (hidden).</summary>
    public const string Filebase = "filebase";

    /// <summary>Naver Cloud Platform for the public sector (hidden).</summary>
    public const string NaverCloudGov = "naver-cloud-gov";

    /// <summary>Azure Storage in the China national cloud (hidden).</summary>
    public const string AzureStorageChina = "azure-storage-china";

    /// <summary>Azure Storage in the former Germany national cloud (retired).</summary>
    public const string AzureStorageGermany = "azure-storage-germany";

    // ---- NAS and protocols

    /// <summary>Generic WebDAV.</summary>
    public const string WebDav = "webdav";

    /// <summary>SFTP.</summary>
    public const string Sftp = "sftp";

    /// <summary>FTP.</summary>
    public const string Ftp = "ftp";

    /// <summary>Nextcloud.</summary>
    public const string Nextcloud = "nextcloud";

    /// <summary>Synology NAS through WebDAV.</summary>
    public const string SynologyWebDav = "synology-webdav";

    /// <summary>QNAP NAS through WebDAV.</summary>
    public const string QnapWebDav = "qnap-webdav";

    /// <summary>ipTIME NAS through WebDAV.</summary>
    public const string IpTimeWebDav = "iptime-webdav";

    /// <summary>ASUSTOR NAS through WebDAV.</summary>
    public const string AsustorWebDav = "asustor-webdav";

    /// <summary>WD NAS through WebDAV (hidden, dormant preset).</summary>
    public const string WdWebDav = "wd-webdav";

    /// <summary>ownCloud through WebDAV (hidden, dormant preset).</summary>
    public const string OwnCloudWebDav = "owncloud-webdav";

    /// <summary>A local folder (hidden; no provider).</summary>
    public const string LocalFolder = "local-folder";
}

/// <summary>
/// Keys of the connection fields used by the catalogue: the names under which form values are stored in a
/// drive's settings or, for secret fields, in its secret store. Also the keys of values providers learn and
/// store through <see cref="ProviderContext.Remember"/>.
/// </summary>
public static class FieldKeys
{
    // ---- address-based protocols

    /// <summary>Boolean: use the secure scheme (https, ftps).</summary>
    public const string Secure = "secure";

    /// <summary>Host name or address of the server.</summary>
    public const string Host = "host";

    /// <summary>TCP port.</summary>
    public const string Port = "port";

    /// <summary>Remote path that becomes the root of the drive.</summary>
    public const string Path = "path";

    /// <summary>Interpret the SFTP mount path relative to the login directory.</summary>
    public const string SftpPathFromHome = "sftpPathFromHome";

    /// <summary>Address list: alternate address tried when the primary fails.</summary>
    public const string AlternateAddress = "altAddress";

    /// <summary>User name, e-mail address or account name.</summary>
    public const string UserName = "username";

    /// <summary>Secret: password.</summary>
    public const string Password = "password";

    /// <summary>Boolean: connect without an account.</summary>
    public const string Anonymous = "anonymous";

    /// <summary>Choice: lowest TLS protocol version to accept; <see cref="ChoiceValues.TlsAuto"/> leaves it to the operating system.</summary>
    public const string TlsVersion = "tlsMin";

    /// <summary>Choice: S3 request signature version for a user-supplied compatible endpoint.</summary>
    public const string SignatureVersion = "signatureVersion";

    /// <summary>Choice: request time-out in seconds.</summary>
    public const string TimeoutSeconds = "timeoutSec";

    /// <summary>Learned: SHA-256 thumbprint of the server certificate the user accepted.</summary>
    public const string CertificateThumbprint = "certThumbprint";

    /// <summary>Key file: path of the private-key file.</summary>
    public const string KeyFile = "keyFile";

    /// <summary>Secret: passphrase of the private key.</summary>
    public const string KeyPassphrase = "keyPassphrase";

    /// <summary>
    /// Learned: the SSH host-key fingerprints the user accepted, one per line, each
    /// <c>host:port key-type SHA256:digest</c>; a line without an address applies to every address of the
    /// drive (primary and alternate).
    /// </summary>
    public const string HostKey = "hostKey";

    /// <summary>Choice: character set of file names (an encoding name).</summary>
    public const string Charset = "charset";

    /// <summary>Boolean: FTP passive mode.</summary>
    public const string FtpPassive = "ftpPassive";

    /// <summary>Boolean: explicit FTP over TLS (as opposed to implicit) when the connection is secure.</summary>
    public const string FtpExplicit = "ftpExplicit";

    /// <summary>Boolean: compressed FTP transfer mode (MODE Z).</summary>
    public const string FtpModeZ = "ftpModeZ";

    /// <summary>Boolean: upload large files in chunks.</summary>
    public const string Chunked = "chunked";

    /// <summary>Choice: chunk size in megabytes.</summary>
    public const string ChunkSizeMb = "chunkMb";

    /// <summary>Choice: number of chunks sent in parallel.</summary>
    public const string ParallelTransfers = "parallel";

    /// <summary>Choice: the area of a repository server to mount.</summary>
    public const string Area = "area";

    /// <summary>
    /// Learned: index of the address the last successful connect used - 0 for the primary address, n for the
    /// n-th alternate address (<see cref="AlternateAddress"/>). Stored by the provider through
    /// <see cref="ProviderContext.Remember"/> after each successful connect; read by the engine to order the
    /// addresses of the next attempt.
    /// </summary>
    public const string LastAddressIndex = "lastAddressIndex";

    /// <summary>Learned: the account's home directory as resolved by the server.</summary>
    public const string HomePath = "homePath";

    /// <summary>Learned: product and platform of the server as detected at connect.</summary>
    public const string ServerPlatform = "serverPlatform";

    /// <summary>Learned: the file-name encoding the server announced at connect.</summary>
    public const string ServerEncoding = "serverEncoding";

    /// <summary>Learned: the TLS mode the server was found to require (for example explicit or implicit).</summary>
    public const string ServerTlsMode = "serverTlsMode";

    /// <summary>Learned: whether the server supports locks, as detected at connect (<c>true</c> / <c>false</c>).</summary>
    public const string ServerSupportsLocks = "serverLocks";

    // ---- object storage

    /// <summary>Access key id (key id, application key id).</summary>
    public const string AccessKeyId = "accessKeyId";

    /// <summary>Secret: secret access key (application key).</summary>
    public const string SecretKey = "secretKey";

    /// <summary>URL: endpoint of the object store.</summary>
    public const string Endpoint = "endpoint";

    /// <summary>Choice: one of the vendor's fixed endpoints. The value is the <see cref="EndpointRegion.Code"/> of the chosen entry, which is unique within the list.</summary>
    public const string EndpointChoice = "endpointChoice";

    /// <summary>Region code. A form field where the user may type it; otherwise set from the picked bucket or learned at connect.</summary>
    public const string Region = "region";

    /// <summary>Boolean: type the bucket name instead of picking it.</summary>
    public const string BucketManual = "bucketManual";

    /// <summary>Remote choice: bucket.</summary>
    public const string Bucket = "bucket";

    /// <summary>Choice: general-purpose or directory bucket.</summary>
    public const string BucketType = "bucketType";

    /// <summary>Account id that is part of the endpoint host.</summary>
    public const string AccountId = "accountId";

    /// <summary>Object-storage namespace that is part of the endpoint host.</summary>
    public const string Namespace = "namespace";

    /// <summary>Azure storage account name.</summary>
    public const string AzureAccount = "azAccount";

    /// <summary>Secret: Azure storage account key.</summary>
    public const string AzureKey = "azKey";

    /// <summary>Choice: blob containers or file shares.</summary>
    public const string AzureKind = "azKind";

    /// <summary>Remote choice: container or share; empty mounts all of them as top-level folders.</summary>
    public const string AzureContainer = "azContainer";

    /// <summary>Remote choice: cloud project.</summary>
    public const string Project = "project";

    /// <summary>Tenant id of an OpenStack-style object store.</summary>
    public const string TenantId = "tenantId";

    /// <summary>Secret: API password of an OpenStack-style object store.</summary>
    public const string ApiPassword = "apiPassword";

    /// <summary>Remote choice: container of an OpenStack-style object store.</summary>
    public const string Container = "container";

    // ---- cloud accounts

    /// <summary>Choice: which part of the account to mount (a sub-kind key, or <see cref="ChoiceValues.LocationFolder"/>).</summary>
    public const string Location = "location";

    /// <summary>Remote folder: the folder to mount when the location is "folder".</summary>
    public const string Folder = "folderRef";

    /// <summary>Remote choice: SharePoint site.</summary>
    public const string Site = "site";

    /// <summary>Choice: where to look for SharePoint sites.</summary>
    public const string SiteScope = "siteScope";

    /// <summary>URL: address of a SharePoint site, when the scope is "url".</summary>
    public const string SiteUrl = "siteUrl";

    /// <summary>DirectCloud: service identifier.</summary>
    public const string DirectCloudService = "dcService";

    /// <summary>Secret: DirectCloud service key.</summary>
    public const string DirectCloudServiceKey = "dcServiceKey";

    /// <summary>DirectCloud: company code.</summary>
    public const string DirectCloudCompany = "dcCompany";

    /// <summary>Secret: application token issued by the service to the account.</summary>
    public const string AppToken = "appToken";

    /// <summary>Learned: the regional API host of the account.</summary>
    public const string ApiHost = "apiHost";

    /// <summary>Learned: display name of the signed-in account.</summary>
    public const string AccountName = "accountName";

    /// <summary>
    /// Learned: what the provider found out about the server's deviations from its protocol at connect, as
    /// comma-separated tokens the provider family defines (for example <c>no-range</c>,
    /// <c>needs-content-length</c>), so that it reports its capabilities truthfully from the next connection
    /// on instead of learning them again.
    /// </summary>
    public const string ServerQuirks = "serverQuirks";
}

/// <summary>Keys of the fields of application-registration forms (see <see cref="ProviderApplicationDescriptor"/>).</summary>
public static class ApplicationFieldKeys
{
    /// <summary>OAuth client id (application id).</summary>
    public const string ClientId = "clientId";

    /// <summary>Secret: OAuth client secret.</summary>
    public const string ClientSecret = "clientSecret";

    /// <summary>Directory (tenant) to sign in against.</summary>
    public const string Tenant = "tenant";

    /// <summary>Fixed loopback port registered as redirect address; empty for any free port.</summary>
    public const string RedirectPort = "redirectPort";

    /// <summary>Application id of a non-OAuth developer registration.</summary>
    public const string ApplicationId = "applicationId";

    /// <summary>Access key id of a non-OAuth developer registration.</summary>
    public const string AccessKeyId = "accessKeyId";

    /// <summary>Secret: private access key of a non-OAuth developer registration.</summary>
    public const string PrivateAccessKey = "privateAccessKey";

    /// <summary>Secret: API key a service issues to an application (sent with every request).</summary>
    public const string ApiKey = "apiKey";
}

/// <summary>Keys of the application registrations (<see cref="ProviderApplicationDescriptor.Key"/>).</summary>
public static class ApplicationKeys
{
    /// <summary>Google (Drive, Workspace, Cloud Storage).</summary>
    public const string Google = "google";

    /// <summary>Microsoft identity platform, global cloud (OneDrive, SharePoint).</summary>
    public const string Microsoft = "microsoft";

    /// <summary>Microsoft identity platform, China national cloud.</summary>
    public const string MicrosoftChina = "microsoft-china";

    /// <summary>Dropbox.</summary>
    public const string Dropbox = "dropbox";

    /// <summary>Box.</summary>
    public const string Box = "box";

    /// <summary>pCloud.</summary>
    public const string PCloud = "pcloud";

    /// <summary>Yandex.</summary>
    public const string Yandex = "yandex";

    /// <summary>Koofr.</summary>
    public const string Koofr = "koofr";

    /// <summary>Premiumize.me.</summary>
    public const string Premiumize = "premiumize";

    /// <summary>SugarSync developer keys.</summary>
    public const string SugarSync = "sugarsync";

    /// <summary>Uloz.to API key for applications.</summary>
    public const string UlozTo = "ulozto";

    /// <summary>Mail.ru OAuth client (optional; enables the token sign-in that accepts application passwords).</summary>
    public const string MailRu = "mailru";
}

/// <summary>Keys of <see cref="ProviderPreset.Values"/>.</summary>
public static class PresetKeys
{
    /// <summary>National cloud of a Microsoft or Azure entry: <c>global</c>, <c>china</c> or <c>germany</c>.</summary>
    public const string Cloud = "cloud";

    /// <summary>Base address of the service's main API for this entry.</summary>
    public const string ApiEndpoint = "apiEndpoint";

    /// <summary>Base address of the sign-in (authority) endpoint for this entry.</summary>
    public const string LoginEndpoint = "loginEndpoint";

    /// <summary>Base address of the identity (token) service of an OpenStack-style store.</summary>
    public const string IdentityEndpoint = "identityEndpoint";

    /// <summary>Host-name suffix that follows the account name in storage endpoints (Azure).</summary>
    public const string EndpointSuffix = "endpointSuffix";

    /// <summary>Kind of account an entry of a shared family signs in: <c>personal</c> or <c>business</c>.</summary>
    public const string AccountType = "accountType";

    /// <summary>What an entry of the Graph family mounts: <c>drive</c> or <c>site</c>.</summary>
    public const string Resource = "resource";

    /// <summary><c>true</c> when the entry mounts the team's root namespace rather than the member's home.</summary>
    public const string TeamSpace = "teamSpace";

    /// <summary>A fixed sub-kind for legacy entries that always mount one part of the account.</summary>
    public const string FixedSubKind = "fixedSubKind";

    /// <summary><c>true</c> when the entry addresses directory buckets.</summary>
    public const string DirectoryBuckets = "directoryBuckets";
}

/// <summary>Keys of the sub-kinds (<see cref="ProviderSubKind.Key"/>) and of the folder-browser sources.</summary>
public static class SubKindKeys
{
    /// <summary>Google: the account's own drive.</summary>
    public const string MyDrive = "my-drive";

    /// <summary>Google: items shared with the account.</summary>
    public const string SharedWithMe = "shared-with-me";

    /// <summary>Google: shared drives.</summary>
    public const string SharedDrives = "shared-drives";

    /// <summary>Google: backed-up computers (reachable through a pasted link only).</summary>
    public const string Computers = "computers";

    /// <summary>Google and OneDrive: a folder given by a pasted link.</summary>
    public const string SharedLink = "shared-link";

    /// <summary>OneDrive: the account's own files.</summary>
    public const string MyFiles = "my-files";

    /// <summary>OneDrive: items shared with the account.</summary>
    public const string Shared = "shared";

    /// <summary>SAS LSAF: the repository area.</summary>
    public const string Repository = "repository";

    /// <summary>SAS LSAF: the workspace area.</summary>
    public const string Workspace = "workspace";
}

/// <summary>Values of the fixed choice lists of the catalogue that code refers to.</summary>
public static class ChoiceValues
{
    /// <summary><see cref="FieldKeys.Location"/>: mount a folder picked in the folder browser.</summary>
    public const string LocationFolder = "folder";

    /// <summary>
    /// <see cref="FieldKeys.TlsVersion"/>: let the operating system choose. The provider may prefer a version
    /// it can operate reliably with the protocol (for example TLS 1.2 first on FTP data channels, falling back
    /// to TLS 1.3) as long as it never accepts a version the operating system has switched off.
    /// </summary>
    public const string TlsAuto = "auto";

    /// <summary><see cref="FieldKeys.TlsVersion"/>: TLS 1.3 or later.</summary>
    public const string Tls13 = "1.3";

    /// <summary><see cref="FieldKeys.TlsVersion"/>: TLS 1.2 or later.</summary>
    public const string Tls12 = "1.2";

    /// <summary><see cref="FieldKeys.TlsVersion"/>: TLS 1.1 or later, when enabled by the operating system.</summary>
    public const string Tls11 = "1.1";

    /// <summary><see cref="FieldKeys.TlsVersion"/>: TLS 1.0 or later, when enabled by the operating system.</summary>
    public const string Tls10 = "1.0";

    /// <summary><see cref="FieldKeys.TlsVersion"/>: SSL 3.0 or later, when enabled by the operating system.</summary>
    public const string Ssl30 = "3.0";

    /// <summary><see cref="FieldKeys.SignatureVersion"/>: current S3 request signing.</summary>
    public const string SignatureV4 = "sigv4";

    /// <summary><see cref="FieldKeys.SignatureVersion"/>: legacy S3-compatible request signing.</summary>
    public const string SignatureV2 = "sigv2";

    /// <summary><see cref="FieldKeys.BucketType"/>: general-purpose bucket.</summary>
    public const string BucketGeneral = "general";

    /// <summary><see cref="FieldKeys.BucketType"/>: directory bucket.</summary>
    public const string BucketDirectory = "directory";

    /// <summary><see cref="FieldKeys.AzureKind"/>: blob containers.</summary>
    public const string AzureBlob = "blob";

    /// <summary><see cref="FieldKeys.AzureKind"/>: file shares.</summary>
    public const string AzureFile = "file";

    /// <summary><see cref="FieldKeys.SiteScope"/>: the root site collection.</summary>
    public const string SiteScopeRoot = "root";

    /// <summary><see cref="FieldKeys.SiteScope"/>: every site the account can see.</summary>
    public const string SiteScopeAll = "all";

    /// <summary><see cref="FieldKeys.SiteScope"/>: the site at <see cref="FieldKeys.SiteUrl"/>.</summary>
    public const string SiteScopeUrl = "url";
}
