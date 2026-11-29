using Drivio.Core.Storage;
using Keys = Drivio.Core.Providers.ProviderStringKeys;

namespace Drivio.Core.Providers;

/// <summary>The catalogue entries of the Enterprise tab: object storage and repository servers.</summary>
/// <remarks>
/// Endpoint patterns and region lists are taken from the vendors' public documentation. They are seeds: a
/// provider package re-checks them and may bring a fuller region catalogue of its own.
/// </remarks>
internal static partial class CatalogData
{
    /// <summary>Which optional inputs the key-and-bucket form of an S3-style entry has.</summary>
    [Flags]
    private enum S3Form
    {
        /// <summary>Access key, secret key and a bucket list; the endpoint is known.</summary>
        KeysAndBucket = 0,

        /// <summary>The user types the endpoint address.</summary>
        Endpoint = 1 << 0,

        /// <summary>An optional region box.</summary>
        Region = 1 << 1,

        /// <summary>A check box that lets the bucket name be typed.</summary>
        ManualBucket = 1 << 2,

        /// <summary>A bucket-type selector.</summary>
        BucketType = 1 << 3,

        /// <summary>An account id that is part of the endpoint.</summary>
        AccountId = 1 << 4,

        /// <summary>A namespace that is part of the endpoint.</summary>
        Namespace = 1 << 5,

        /// <summary>A list of the vendor's fixed endpoints.</summary>
        EndpointChoice = 1 << 6,

        /// <summary>The form of entries whose endpoint is typed by the user.</summary>
        FreeEndpoint = Endpoint | ManualBucket,
    }

    private static ProviderDescriptor S3(
        string key,
        string name,
        int? order,
        S3Form form,
        ProviderPreset preset,
        string? endpointExample = null,
        ProviderCapabilities capabilities = CatalogCapabilities.S3)
    {
        var fields = new List<ProviderField>();
        var bucketNeeds = new List<string>();

        if (form.HasFlag(S3Form.Endpoint))
        {
            fields.Add(CatalogFields.Endpoint(endpointExample));
            bucketNeeds.Add(FieldKeys.Endpoint);
            if (preset.AcceptsPrivateCertificates)
            {
                fields.Add(CatalogFields.SignatureVersion());
            }
        }

        if (form.HasFlag(S3Form.EndpointChoice))
        {
            fields.Add(CatalogFields.EndpointChoice(preset));
            bucketNeeds.Add(FieldKeys.EndpointChoice);
        }

        if (form.HasFlag(S3Form.AccountId))
        {
            fields.Add(CatalogFields.AccountId());
            bucketNeeds.Add(FieldKeys.AccountId);
        }

        if (form.HasFlag(S3Form.Namespace))
        {
            fields.Add(CatalogFields.Namespace());
            bucketNeeds.Add(FieldKeys.Namespace);
        }

        fields.Add(CatalogFields.AccessKeyId());
        fields.Add(CatalogFields.SecretKey());
        bucketNeeds.Add(FieldKeys.AccessKeyId);
        bucketNeeds.Add(FieldKeys.SecretKey);

        if (form.HasFlag(S3Form.BucketType))
        {
            fields.Add(CatalogFields.BucketType());
            bucketNeeds.Add(FieldKeys.BucketType);
        }

        bool manual = form.HasFlag(S3Form.ManualBucket);
        if (manual)
        {
            fields.Add(CatalogFields.BucketManual());
        }

        fields.Add(CatalogFields.Bucket(manual, requiresSignIn: false, [.. bucketNeeds]));

        if (form.HasFlag(S3Form.Region))
        {
            fields.Add(CatalogFields.Region());
        }

        return new ProviderDescriptor
        {
            Key = key,
            Family = ProviderFamilies.S3,
            DisplayName = name,
            Category = ProviderCategory.Enterprise,
            GalleryOrder = order,
            Auth = ProviderAuthStyles.AccessKey,
            Preset = preset,
            Fields = fields.AsReadOnly(),
            TypicalCapabilities = capabilities,
            OffersRefreshInterval = true,
        };
    }

    /// <summary>A preset whose endpoint the user types: self-hosted products and account-specific endpoints.</summary>
    private static ProviderPreset UserEndpoint(bool selfHosted, string? pattern = null, string? defaultRegion = null, bool regionField = false) => new()
    {
        EndpointMode = EndpointMode.UserSupplied,
        EndpointTemplate = pattern,
        RegionSource = regionField ? RegionSource.UserSupplied : RegionSource.Discovered,
        DefaultRegion = defaultRegion,
        ForcePathStyle = selfHosted,
        AcceptsPrivateCertificates = selfHosted,
    };

    /// <summary>A preset whose endpoint follows a pattern and whose region the provider finds by asking the service.</summary>
    private static ProviderPreset TemplateEndpoint(string template, string? defaultRegion = null) => new()
    {
        EndpointMode = EndpointMode.Template,
        EndpointTemplate = template,
        RegionSource = RegionSource.Discovered,
        DefaultRegion = defaultRegion,
    };

    /// <summary>A preset with a built-in region table.</summary>
    private static ProviderPreset RegionTable(string template, string defaultRegion, params EndpointRegion[] regions) => new()
    {
        EndpointMode = EndpointMode.Template,
        EndpointTemplate = template,
        RegionSource = RegionSource.Preset,
        Regions = regions,
        DefaultRegion = defaultRegion,
    };

    private static ProviderPreset FixedEndpoint(string endpoint, string? signingRegion = null) => new()
    {
        EndpointMode = EndpointMode.Fixed,
        EndpointTemplate = endpoint,
        DefaultRegion = signingRegion,
    };

    private static ProviderDescriptor Azure(string key, string name, int? order, string cloud, string endpointSuffix) => new()
    {
        Key = key,
        Family = ProviderFamilies.AzureStorage,
        DisplayName = name,
        Category = ProviderCategory.Enterprise,
        GalleryOrder = order,
        Auth = ProviderAuthStyles.AccessKey,
        IconKey = StorageKeys.AzureStorage,
        Preset = new ProviderPreset
        {
            EndpointMode = EndpointMode.Template,
            // "{service}" is "blob" or "file", following the storage-type field.
            EndpointTemplate = "https://{account}.{service}." + endpointSuffix,
            Values = Values((PresetKeys.Cloud, cloud), (PresetKeys.EndpointSuffix, endpointSuffix)).Values,
        },
        Fields =
        [
            CatalogFields.RequiredText(
                FieldKeys.AzureAccount, Keys.Fields.AzureAccount, ProviderFieldGroup.SignIn, pattern: "[a-z0-9]{3,24}"),
            CatalogFields.SecretText(FieldKeys.AzureKey, Keys.Fields.AzureKey, Keys.Fields.AzureKeyHelp, CatalogFields.Base64Pattern),
            CatalogFields.AzureKind(),
            CatalogFields.RemoteList(
                FieldKeys.AzureContainer,
                Keys.Fields.AzureContainer,
                required: false,
                requiresSignIn: false,
                Keys.Fields.AzureContainerDescription,
                FieldKeys.AzureAccount,
                FieldKeys.AzureKey,
                FieldKeys.AzureKind),
        ],
        TypicalCapabilities = CatalogCapabilities.AzureStorage,
        OffersRefreshInterval = true,
    };

    internal static IEnumerable<ProviderDescriptor> Enterprise()
    {
        const ProviderCategory Tab = ProviderCategory.Enterprise;

        // Gallery order: the three hyperscalers and the generic entry first, then alphabetical.
        yield return S3(
            StorageKeys.AmazonS3,
            "Amazon S3",
            1,
            S3Form.BucketType | S3Form.ManualBucket,
            TemplateEndpoint("https://s3.{region}.amazonaws.com", "us-east-1") with
            {
                DirectoryEndpointTemplate = "https://s3express-{zone}.{region}.amazonaws.com",
            },
            capabilities: CatalogCapabilities.AmazonS3);

        yield return Azure(StorageKeys.AzureStorage, "Azure", 2, "global", "core.windows.net");

        yield return new ProviderDescriptor
        {
            Key = StorageKeys.GoogleCloudStorage,
            Family = ProviderFamilies.GoogleCloudStorage,
            DisplayName = "Google Cloud",
            Category = Tab,
            GalleryOrder = 3,
            Auth = ProviderAuthStyles.Browser,
            Application = ApplicationKeys.Google,
            Fields =
            [
                CatalogFields.RemoteList(FieldKeys.Project, Keys.Fields.Project, required: true, requiresSignIn: true),
                CatalogFields.Bucket(manualEntry: false, requiresSignIn: true, FieldKeys.Project),
            ],
            TypicalCapabilities = CatalogCapabilities.GoogleCloudStorage,
            OffersRefreshInterval = true,
        };

        yield return S3(
            StorageKeys.S3Compatible,
            "S3 Compatible",
            4,
            S3Form.FreeEndpoint | S3Form.Region,
            UserEndpoint(selfHosted: true, regionField: true));

        yield return S3(
            StorageKeys.AkamaiLinode,
            "Akamai Linode",
            5,
            S3Form.FreeEndpoint,
            UserEndpoint(selfHosted: false, "https://{region}.linodeobjects.com"),
            "https://<region>.linodeobjects.com");

        yield return S3(
            StorageKeys.AlibabaOss, "Alibaba Cloud", 6, S3Form.KeysAndBucket, TemplateEndpoint("https://oss-{region}.aliyuncs.com"));

        // Served through the service's S3-compatible endpoint. The key pair is an application key (key id
        // + application key), which is why the two captions differ from the other S3 entries. The
        // authorisation address lets the provider find the S3 endpoint of the account.
        yield return S3(
            StorageKeys.BackblazeB2,
            "Backblaze B2",
            7,
            S3Form.KeysAndBucket,
            TemplateEndpoint("https://s3.{region}.backblazeb2.com") with
            {
                Values = Values((PresetKeys.ApiEndpoint, "https://api.backblazeb2.com")).Values,
            }) with
        {
            Visibility = ProviderVisibility.Legacy,
            GalleryOrder = null,
            SupersededBy = StorageKeys.BackblazeB2Native,
            NoteKey = Keys.Notes.Legacy,
            Fields =
            [
                CatalogFields.AccessKeyId(Keys.Fields.B2KeyId, Keys.Fields.B2KeyHelp),
                CatalogFields.SecretKey(Keys.Fields.B2ApplicationKey),
                CatalogFields.Bucket(manualEntry: false, requiresSignIn: false, FieldKeys.AccessKeyId, FieldKeys.SecretKey),
            ],
        };

        yield return new ProviderDescriptor
        {
            Key = StorageKeys.BackblazeB2Native,
            Family = ProviderFamilies.BackblazeB2,
            DisplayName = "Backblaze B2",
            Category = ProviderCategory.Enterprise,
            GalleryOrder = 7,
            Auth = ProviderAuthStyles.AccessKey,
            Preset = new ProviderPreset { EndpointMode = EndpointMode.Fixed, EndpointTemplate = "https://api.backblazeb2.com" },
            Fields =
            [
                CatalogFields.AccessKeyId(Keys.Fields.B2KeyId, Keys.Fields.B2KeyHelp),
                CatalogFields.SecretKey(Keys.Fields.B2ApplicationKey),
                CatalogFields.Bucket(manualEntry: false, requiresSignIn: false, FieldKeys.AccessKeyId, FieldKeys.SecretKey),
            ],
            TypicalCapabilities = CatalogCapabilities.BackblazeB2Native,
            OffersRefreshInterval = true,
        };

        yield return S3(
            StorageKeys.Ceph,
            "Ceph",
            8,
            S3Form.FreeEndpoint,
            UserEndpoint(selfHosted: true) with { ValidatesServerProduct = true },
            "https://rgw.example.com");

        yield return S3(
            StorageKeys.Cloudian,
            "Cloudian",
            9,
            S3Form.FreeEndpoint,
            UserEndpoint(selfHosted: true) with { ValidatesServerProduct = true },
            "https://s3-<region>.example.com");

        yield return S3(
            StorageKeys.CloudflareR2,
            "Cloudflare R2",
            10,
            S3Form.AccountId,
            new ProviderPreset
            {
                EndpointMode = EndpointMode.Template,
                EndpointTemplate = "https://{accountId}.r2.cloudflarestorage.com",
                DefaultRegion = "auto",
            });

        yield return S3(
            StorageKeys.DigitalOceanSpaces,
            "DigitalOcean Spaces",
            11,
            S3Form.KeysAndBucket,
            TemplateEndpoint("https://{region}.digitaloceanspaces.com"));

        yield return S3(
            StorageKeys.DreamHost,
            "DreamHost",
            12,
            S3Form.KeysAndBucket,
            RegionTable("https://objects-{region}.dream.io", "us-east-1", new EndpointRegion("us-east-1")));

        yield return S3(
            StorageKeys.Garage,
            "Garage",
            13,
            S3Form.FreeEndpoint | S3Form.Region,
            UserEndpoint(selfHosted: true, defaultRegion: "garage", regionField: true) with { ValidatesServerProduct = true },
            "https://garage.example.com:3900");

        yield return S3(
            StorageKeys.IbmCloud,
            "IBM Cloud",
            14,
            S3Form.KeysAndBucket,
            TemplateEndpoint("https://s3.{region}.cloud-object-storage.appdomain.cloud"));

        yield return S3(
            StorageKeys.IDriveE2, "IDrive e2", 15, S3Form.FreeEndpoint, UserEndpoint(selfHosted: false), "https://<endpoint-of-your-region>");

        yield return S3(
            StorageKeys.Ionos,
            "IONOS",
            16,
            S3Form.KeysAndBucket,
            RegionTable(
                "https://s3-{region}.ionoscloud.com",
                "de",
                new EndpointRegion("de", "https://s3-eu-central-1.ionoscloud.com", "Frankfurt"),
                new EndpointRegion("eu-central-2", "https://s3-eu-central-2.ionoscloud.com", "Berlin"),
                new EndpointRegion("eu-south-2", "https://s3-eu-south-2.ionoscloud.com", "Logrono")));

        yield return S3(StorageKeys.Leviia, "Leviia", 17, S3Form.KeysAndBucket, FixedEndpoint("https://s3.leviia.com"));

        yield return S3(
            StorageKeys.MegaS4,
            "MEGA S4",
            18,
            S3Form.EndpointChoice | S3Form.ManualBucket,
            // Fourteen fixed endpoints, two per location, in the order the form lists them; the first
            // Amsterdam entry is the default. The code of an entry is the first label of its endpoint domain
            // and is what the endpoint field stores. Host names follow the service's published pattern
            // "s3.<endpoint domain>" with the domain megas4.com (checked 2026-11 against the service's own
            // connection profiles and DNS: every s3.<code>.megas4.com of the table resolves). The older names
            // s3.<region>.s4.mega.io exist only for the four first regions and the global alias s3.g.s4.mega.io;
            // they are kept as the alias map, so that a stored or imported older code still connects.
            RegionTable(
                "https://s3.{region}.megas4.com",
                "eu-amsterdam-1",
                new EndpointRegion("eu-luxembourg-1", "https://s3.eu-luxembourg-1.megas4.com", "Luxembourg"),
                new EndpointRegion("eu-luxembourg-2", "https://s3.eu-luxembourg-2.megas4.com", "Luxembourg"),
                new EndpointRegion("eu-amsterdam-1", "https://s3.eu-amsterdam-1.megas4.com", "Amsterdam"),
                new EndpointRegion("eu-amsterdam-2", "https://s3.eu-amsterdam-2.megas4.com", "Amsterdam"),
                new EndpointRegion("eu-paris-1", "https://s3.eu-paris-1.megas4.com", "Paris"),
                new EndpointRegion("eu-paris-2", "https://s3.eu-paris-2.megas4.com", "Paris"),
                new EndpointRegion("eu-barcelona-1", "https://s3.eu-barcelona-1.megas4.com", "Barcelona"),
                new EndpointRegion("eu-barcelona-2", "https://s3.eu-barcelona-2.megas4.com", "Barcelona"),
                new EndpointRegion("ca-montreal-1", "https://s3.ca-montreal-1.megas4.com", "Montreal"),
                new EndpointRegion("ca-montreal-2", "https://s3.ca-montreal-2.megas4.com", "Montreal"),
                new EndpointRegion("ca-vancouver-1", "https://s3.ca-vancouver-1.megas4.com", "Vancouver"),
                new EndpointRegion("ca-vancouver-2", "https://s3.ca-vancouver-2.megas4.com", "Vancouver"),
                new EndpointRegion("ap-tokyo-1", "https://s3.ap-tokyo-1.megas4.com", "Tokyo"),
                new EndpointRegion("ap-tokyo-2", "https://s3.ap-tokyo-2.megas4.com", "Tokyo")) with
            {
                // The service's global alias, which redirects to the bucket's region.
                Values = Values((PresetKeys.ApiEndpoint, "https://s3.g.s4.mega.io")).Values,
                AliasEndpointTemplate = "https://s3.{region}.s4.mega.io",
                RegionAliases = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["eu-central-1"] = "eu-amsterdam-2",
                    ["eu-central-2"] = "eu-luxembourg-2",
                    ["ca-central-1"] = "ca-montreal-2",
                    ["ca-west-1"] = "ca-vancouver-2",
                }.AsReadOnly(),
            });

        yield return S3(
            StorageKeys.MinIO,
            "MinIO",
            19,
            S3Form.FreeEndpoint,
            UserEndpoint(selfHosted: true, defaultRegion: "us-east-1") with { ValidatesServerProduct = true },
            "https://minio.example.com:9000");

        yield return S3(
            StorageKeys.NaverCloud,
            "Naver Cloud Platform",
            20,
            S3Form.KeysAndBucket,
            FixedEndpoint("https://kr.object.ncloudstorage.com", "kr-standard"));

        yield return new ProviderDescriptor
        {
            Key = StorageKeys.NhnCloud,
            Family = ProviderFamilies.Swift,
            DisplayName = "NHN Cloud",
            Category = Tab,
            GalleryOrder = 21,
            Auth = ProviderAuthStyles.Password | ProviderAuthStyles.ServiceKey,
            Preset = new ProviderPreset
            {
                // The object-store address comes from the service catalogue returned at sign-in.
                RegionSource = RegionSource.Discovered,
                Values = Values((PresetKeys.IdentityEndpoint, "https://api-identity-infrastructure.nhncloudservice.com/v2.0")).Values,
            },
            Fields =
            [
                CatalogFields.TenantId(),
                CatalogFields.UserName(email: true),
                CatalogFields.SecretText(FieldKeys.ApiPassword, Keys.Fields.ApiPassword),
                CatalogFields.RemoteList(
                    FieldKeys.Container,
                    Keys.Fields.Container,
                    required: true,
                    requiresSignIn: false,
                    null,
                    FieldKeys.TenantId,
                    FieldKeys.UserName,
                    FieldKeys.ApiPassword),
            ],
            TypicalCapabilities = CatalogCapabilities.Swift,
            OffersRefreshInterval = true,
        };

        yield return S3(
            StorageKeys.OracleCloud,
            "Oracle Cloud",
            22,
            // The optional region spares the sweep over every region when the bucket list is loaded first.
            S3Form.Namespace | S3Form.Region,
            TemplateEndpoint("https://{namespace}.compat.objectstorage.{region}.oraclecloud.com"));

        yield return SasLsaf();

        yield return S3(StorageKeys.Storj, "Storj", 24, S3Form.KeysAndBucket, FixedEndpoint("https://gateway.storjshare.io"));

        yield return S3(
            StorageKeys.SynologyC2,
            "Synology C2",
            25,
            S3Form.FreeEndpoint,
            UserEndpoint(selfHosted: false, "https://{region}.s3.synologyc2.net"),
            "https://<region>.s3.synologyc2.net");

        yield return S3(
            StorageKeys.TencentCos, "Tencent Cloud", 26, S3Form.KeysAndBucket, TemplateEndpoint("https://cos.{region}.myqcloud.com"));

        yield return S3(
            StorageKeys.Wasabi,
            "Wasabi",
            27,
            S3Form.KeysAndBucket,
            RegionTable(
                "https://s3.{region}.wasabisys.com",
                "us-east-1",
                new EndpointRegion("us-east-1", Location: "N. Virginia"),
                new EndpointRegion("us-east-2", Location: "N. Virginia"),
                new EndpointRegion("us-central-1", Location: "Texas"),
                new EndpointRegion("us-west-1", Location: "Oregon"),
                new EndpointRegion("ca-central-1", Location: "Toronto"),
                new EndpointRegion("eu-central-1", Location: "Amsterdam"),
                new EndpointRegion("eu-central-2", Location: "Frankfurt"),
                new EndpointRegion("eu-west-1", Location: "London"),
                new EndpointRegion("eu-west-2", Location: "Paris"),
                new EndpointRegion("ap-northeast-1", Location: "Tokyo"),
                new EndpointRegion("ap-northeast-2", Location: "Osaka"),
                new EndpointRegion("ap-southeast-1", Location: "Singapore"),
                new EndpointRegion("ap-southeast-2", Location: "Sydney")));

        // Not offered by the gallery.
        yield return S3(
            StorageKeys.AmazonS3Directory,
            "Amazon S3 (directory buckets)",
            null,
            S3Form.ManualBucket,
            TemplateEndpoint("https://s3express-{zone}.{region}.amazonaws.com", "us-east-1") with
            {
                Values = Values((PresetKeys.DirectoryBuckets, CatalogFields.True)).Values,
            }) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Hidden,
            IconKey = StorageKeys.AmazonS3,
        };

        yield return S3(StorageKeys.NhnCloudS3, "NHN Cloud (S3)", null, S3Form.FreeEndpoint, UserEndpoint(selfHosted: false)) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Hidden,
            IconKey = StorageKeys.NhnCloud,
        };

        yield return S3(StorageKeys.Filebase, "Filebase", null, S3Form.KeysAndBucket, FixedEndpoint("https://s3.filebase.com", "us-east-1")) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Hidden,
        };

        yield return S3(
            StorageKeys.NaverCloudGov, "Naver Cloud Platform (public sector)", null, S3Form.FreeEndpoint, UserEndpoint(selfHosted: false)) with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Regional,
            IconKey = StorageKeys.NaverCloud,
        };

        yield return Azure(StorageKeys.AzureStorageChina, "Azure China", null, "china", "core.chinacloudapi.cn") with
        {
            Visibility = ProviderVisibility.Hidden,
            NoteKey = Keys.Notes.Regional,
        };

        yield return Azure(StorageKeys.AzureStorageGermany, "Azure Germany", null, "germany", "core.cloudapi.de") with
        {
            Visibility = ProviderVisibility.Retired,
            IsImplementable = false,
            NoteKey = Keys.Notes.Retired,
        };
    }

    /// <summary>The repository server that speaks WebDAV plus its own interface; its form is the WebDAV form with an area selector.</summary>
    private static ProviderDescriptor SasLsaf()
    {
        IReadOnlyList<ProviderSubKind> areas =
        [
            new() { Key = SubKindKeys.Repository, LabelKey = Keys.SubKinds.LsafRepository, IsDefault = true, DriveName = "LSAF Repository" },
            new() { Key = SubKindKeys.Workspace, LabelKey = Keys.SubKinds.LsafWorkspace, DriveName = "LSAF Workspace" },
        ];

        var preset = new ProviderPreset { Secure = true, SecurePort = 443, PlainPort = 80 };

        // The area selector sits with the visible options, before the read-only pinned certificate.
        List<ProviderField> fields = [.. WebDavFields(preset, chunked: null, passwordHelpKey: null)];
        fields.Insert(
            fields.Count - 1,
            CatalogFields.Location(areas, withFolder: false, Keys.Fields.Area, FieldKeys.Area) with { Group = ProviderFieldGroup.Options });

        return new ProviderDescriptor
        {
            Key = StorageKeys.SasLsaf,
            Family = ProviderFamilies.SasLsaf,
            DisplayName = "SAS LSAF",
            Category = ProviderCategory.Enterprise,
            GalleryOrder = 23,
            Auth = ProviderAuthStyles.Password | ProviderAuthStyles.Anonymous,
            DefaultDriveName = "LSAF Repository",
            SubKinds = areas,
            Preset = preset,
            Fields = fields.AsReadOnly(),
            TypicalCapabilities = CatalogCapabilities.SasLsaf,
            ShowsAddressPreview = true,
            OffersRefreshInterval = true,
        };
    }
}
