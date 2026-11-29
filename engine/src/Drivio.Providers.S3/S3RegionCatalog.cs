using Drivio.Core.Providers;

namespace Drivio.Providers.S3;

/// <summary>
/// The region catalogue of the entries whose region the provider discovers (<see cref="RegionSource.Discovered"/>):
/// the region codes the bucket picker sweeps when the service cannot name a bucket's region itself, and the
/// fallback order of the connect-time search.
/// </summary>
/// <remarks>
/// Codes are taken from each vendor's public endpoint documentation. They are seeds: a bucket in a region the
/// list lacks is still found through the service's own answer (bucket location, region header), and a
/// region a drive used once is remembered with the drive.
/// </remarks>
internal static class S3RegionCatalog
{
    private static readonly Dictionary<string, string[]> Seeds = new(StringComparer.Ordinal)
    {
        [StorageKeys.AmazonS3] =
        [
            "us-east-1", "us-east-2", "us-west-1", "us-west-2", "ca-central-1", "ca-west-1", "mx-central-1", "sa-east-1",
            "eu-west-1", "eu-west-2", "eu-west-3", "eu-central-1", "eu-central-2", "eu-north-1", "eu-south-1", "eu-south-2",
            "il-central-1", "me-south-1", "me-central-1", "af-south-1",
            "ap-east-1", "ap-east-2", "ap-south-1", "ap-south-2", "ap-northeast-1", "ap-northeast-2", "ap-northeast-3",
            "ap-southeast-1", "ap-southeast-2", "ap-southeast-3", "ap-southeast-4", "ap-southeast-5", "ap-southeast-7",
        ],
        [StorageKeys.AlibabaOss] =
        [
            "cn-hangzhou", "cn-shanghai", "cn-qingdao", "cn-beijing", "cn-zhangjiakou", "cn-huhehaote", "cn-wulanchabu",
            "cn-shenzhen", "cn-heyuan", "cn-guangzhou", "cn-chengdu", "cn-hongkong", "ap-northeast-1", "ap-northeast-2",
            "ap-southeast-1", "ap-southeast-3", "ap-southeast-5", "ap-southeast-6", "ap-southeast-7", "us-west-1",
            "us-east-1", "eu-central-1", "eu-west-1", "me-east-1",
        ],
        [StorageKeys.DigitalOceanSpaces] =
        [
            "nyc3", "sfo2", "sfo3", "ams3", "sgp1", "fra1", "syd1", "blr1", "tor1", "lon1", "atl1",
        ],
        [StorageKeys.IbmCloud] =
        [
            "us-south", "us-east", "eu-gb", "eu-de", "eu-es", "jp-tok", "jp-osa", "au-syd", "ca-tor", "br-sao", "us", "eu", "ap",
        ],
        [StorageKeys.TencentCos] =
        [
            "ap-beijing", "ap-nanjing", "ap-shanghai", "ap-guangzhou", "ap-chengdu", "ap-chongqing", "ap-hongkong",
            "ap-singapore", "ap-jakarta", "ap-seoul", "ap-bangkok", "ap-tokyo", "na-siliconvalley", "na-ashburn",
            "eu-frankfurt", "sa-saopaulo",
        ],
        [StorageKeys.OracleCloud] =
        [
            "us-ashburn-1", "us-phoenix-1", "us-sanjose-1", "us-chicago-1", "ca-toronto-1", "ca-montreal-1",
            "sa-saopaulo-1", "sa-vinhedo-1", "sa-santiago-1", "sa-bogota-1", "sa-valparaiso-1", "mx-queretaro-1",
            "mx-monterrey-1", "uk-london-1", "uk-cardiff-1", "eu-frankfurt-1", "eu-amsterdam-1", "eu-zurich-1",
            "eu-madrid-1", "eu-marseille-1", "eu-milan-1", "eu-paris-1", "eu-stockholm-1", "eu-jovanovac-1",
            "me-jeddah-1", "me-dubai-1", "me-abudhabi-1", "me-riyadh-1", "il-jerusalem-1", "af-johannesburg-1",
            "ap-tokyo-1", "ap-osaka-1", "ap-seoul-1", "ap-chuncheon-1", "ap-mumbai-1", "ap-hyderabad-1",
            "ap-singapore-1", "ap-singapore-2", "ap-sydney-1", "ap-melbourne-1", "ap-batam-1",
        ],
        [StorageKeys.BackblazeB2] =
        [
            "us-west-000", "us-west-001", "us-west-002", "us-west-004", "us-east-005", "eu-central-003", "ca-east-006",
        ],
    };

    /// <summary>
    /// The availability-zone id prefixes of the regions that offer directory buckets, as they appear in a
    /// directory bucket's name (<c>name--usw2-az1--x-s3</c>).
    /// </summary>
    private static readonly Dictionary<string, string> ZonePrefixes = new(StringComparer.Ordinal)
    {
        ["use1"] = "us-east-1",
        ["use2"] = "us-east-2",
        ["usw1"] = "us-west-1",
        ["usw2"] = "us-west-2",
        ["cac1"] = "ca-central-1",
        ["sae1"] = "sa-east-1",
        ["euw1"] = "eu-west-1",
        ["euw2"] = "eu-west-2",
        ["euw3"] = "eu-west-3",
        ["euc1"] = "eu-central-1",
        ["eun1"] = "eu-north-1",
        ["eus1"] = "eu-south-1",
        ["aps1"] = "ap-south-1",
        ["apne1"] = "ap-northeast-1",
        ["apne2"] = "ap-northeast-2",
        ["apne3"] = "ap-northeast-3",
        ["apse1"] = "ap-southeast-1",
        ["apse2"] = "ap-southeast-2",
        ["mec1"] = "me-central-1",
        ["afs1"] = "af-south-1",
    };

    /// <summary>The regions to sweep for a storage kind, in probing order: the preset's own table first, then the seeds.</summary>
    public static IReadOnlyList<string> GetRegions(ProviderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var regions = new List<string>();
        foreach (EndpointRegion region in descriptor.Preset.Regions)
        {
            if (!regions.Contains(region.Code, StringComparer.Ordinal))
            {
                regions.Add(region.Code);
            }
        }

        if (string.Equals(descriptor.Key, StorageKeys.AmazonS3Directory, StringComparison.Ordinal))
        {
            regions.AddRange(DirectoryBucketRegions.Where(region => !regions.Contains(region, StringComparer.Ordinal)));
        }
        else if (Seeds.TryGetValue(descriptor.Key, out string[]? seeds))
        {
            foreach (string seed in seeds)
            {
                if (!regions.Contains(seed, StringComparer.Ordinal))
                {
                    regions.Add(seed);
                }
            }
        }

        return regions;
    }

    /// <summary>The regions that offer directory buckets, for the directory-bucket picker's sweep.</summary>
    public static IReadOnlyList<string> DirectoryBucketRegions { get; } = [.. ZonePrefixes.Values.Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The zone id of a directory bucket name (<c>usw2-az1</c> in <c>name--usw2-az1--x-s3</c>), or <c>null</c>
    /// when the name is not one of a directory bucket.
    /// </summary>
    public static string? GetZoneId(string bucket)
    {
        if (!bucket.EndsWith(S3Constants.DirectoryBucketSuffix, StringComparison.Ordinal))
        {
            return null;
        }

        string withoutSuffix = bucket[..^S3Constants.DirectoryBucketSuffix.Length];
        int separator = withoutSuffix.LastIndexOf("--", StringComparison.Ordinal);
        return separator < 0 ? null : withoutSuffix[(separator + 2)..];
    }

    /// <summary>The region of a directory bucket, from the zone id in its name; <c>null</c> when unknown.</summary>
    public static string? GetDirectoryBucketRegion(string bucket)
    {
        string? zone = GetZoneId(bucket);
        if (zone is null)
        {
            return null;
        }

        int dash = zone.IndexOf('-', StringComparison.Ordinal);
        string prefix = dash < 0 ? zone : zone[..dash];
        return ZonePrefixes.TryGetValue(prefix, out string? region) ? region : null;
    }

    /// <summary>
    /// Turns a bucket location answer into a region code: an empty answer is the classic default region, "EU"
    /// its old alias, IBM appends the storage class, Alibaba prefixes the service name.
    /// </summary>
    public static string? NormalizeLocation(string storageKey, string? location)
    {
        if (location is null)
        {
            return null;
        }

        location = location.Trim();
        if (string.Equals(storageKey, StorageKeys.AmazonS3, StringComparison.Ordinal))
        {
            return location.Length == 0 ? "us-east-1" : string.Equals(location, "EU", StringComparison.Ordinal) ? "eu-west-1" : location;
        }

        if (location.Length == 0)
        {
            return null;
        }

        if (string.Equals(storageKey, StorageKeys.AlibabaOss, StringComparison.Ordinal) && location.StartsWith("oss-", StringComparison.Ordinal))
        {
            return location[4..];
        }

        if (string.Equals(storageKey, StorageKeys.IbmCloud, StringComparison.Ordinal))
        {
            foreach (string suffix in (string[])["-standard", "-vault", "-cold", "-flex", "-smart", "-onerate_active"])
            {
                if (location.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return location[..^suffix.Length];
                }
            }
        }

        return location;
    }
}
