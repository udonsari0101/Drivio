using System.Globalization;
using System.Net;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using Amazon;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>How the endpoint address of a drive follows from its region.</summary>
internal enum S3EndpointKind
{
    /// <summary>The regional endpoints of Amazon S3, resolved by the client library (virtual hosts, directory buckets).</summary>
    AwsRegional = 0,

    /// <summary>An address pattern with a <c>{region}</c> placeholder, or a table of addresses by region.</summary>
    Template = 1,

    /// <summary>One address, whatever the region; the region only signs the requests.</summary>
    Fixed = 2,
}

/// <summary>Where the requests for one region go.</summary>
/// <param name="ServiceUrl">The endpoint address; <c>null</c> for the regional endpoints of Amazon S3.</param>
/// <param name="SigningRegion">The region the requests are signed for.</param>
/// <param name="ForcePathStyle">Address the bucket as a path segment instead of a host-name prefix.</param>
internal sealed record S3Target(Uri? ServiceUrl, string SigningRegion, bool ForcePathStyle)
{
    /// <summary>The host (and port, when not the default one) requests go to, for display and logs.</summary>
    public string DisplayHost(string? bucket) =>
        ServiceUrl is { } url
            ? (url.IsDefaultPort ? url.Host : url.Host + ":" + url.Port.ToString(CultureInfo.InvariantCulture))
            : (bucket is { Length: > 0 } ? bucket + "." : string.Empty) + "s3." + SigningRegion + ".amazonaws.com";
}

/// <summary>
/// The connection settings of one drive, resolved from its catalogue entry and its form values: credentials,
/// endpoint and region, bucket and root prefix, transport and transfer options.
/// </summary>
internal sealed record S3Settings
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public required ProviderDescriptor Descriptor { get; init; }

    public string StorageKey => Descriptor.Key;

    public required string AccessKeyId { get; init; }

    public required string SecretKey { get; init; }

    /// <summary>Use the legacy S3-compatible request signature selected for a user-supplied endpoint.</summary>
    public bool LegacySignature { get; init; }

    /// <summary>The bucket; <c>null</c> in form requests made before one was picked.</summary>
    public string? Bucket { get; init; }

    /// <summary>The key prefix the drive is rooted at: empty, or ending with '/'.</summary>
    public string RootPrefix { get; init; } = string.Empty;

    /// <summary>The drive mounts a directory bucket of Amazon S3.</summary>
    public bool DirectoryBucket { get; init; }

    public required S3EndpointKind EndpointKind { get; init; }

    /// <summary>For <see cref="S3EndpointKind.Template"/>: the pattern with every placeholder but <c>{region}</c> filled in.</summary>
    public string? EndpointTemplate { get; init; }

    /// <summary>For <see cref="S3EndpointKind.Fixed"/>: the endpoint.</summary>
    public Uri? FixedEndpoint { get; init; }

    /// <summary>Regions whose endpoint does not follow the pattern, by region code: address and signing region.</summary>
    public IReadOnlyDictionary<string, (Uri Endpoint, string SigningRegion)> RegionEndpoints { get; init; } =
        new Dictionary<string, (Uri, string)>(StringComparer.Ordinal);

    /// <summary>The region to start with.</summary>
    public required string Region { get; init; }

    /// <summary>
    /// Whether <see cref="Region"/> is known to be the bucket's region (typed, chosen, learned from an earlier
    /// connect or implied by the entry) rather than a first guess that connect has to confirm.
    /// </summary>
    public bool RegionKnown { get; init; }

    /// <summary>The entry asks for path-style addressing (self-hosted servers without wildcard host names).</summary>
    public bool PathStylePreferred { get; init; }

    /// <summary>Self-signed and private-authority certificates are offered for acceptance instead of being rejected outright.</summary>
    public bool AcceptsPrivateCertificates { get; init; }

    /// <summary>The SHA-256 thumbprint of the certificate the user accepted and asked to remember.</summary>
    public string? PinnedThumbprint { get; init; }

    /// <summary>The lowest TLS versions to accept; <see cref="SslProtocols.None"/> leaves the choice to the system.</summary>
    public SslProtocols TlsProtocols { get; init; }

    public TimeSpan ConnectTimeout { get; init; }

    public TimeSpan RequestTimeout { get; init; }

    public IWebProxy? Proxy { get; init; }

    public long PartSize { get; init; } = S3Constants.DefaultPartSize;

    public int ParallelParts { get; init; } = S3Constants.DefaultParallelParts;

    /// <summary>For Backblaze B2: the authorisation address that reveals the account's S3 endpoint.</summary>
    public Uri? B2AuthorizationEndpoint { get; init; }

    /// <summary>The product the endpoint is expected to be, for entries that check it; <c>null</c> otherwise.</summary>
    public string? ExpectedProduct { get; init; }

    /// <summary>The user agent text for the requests.</summary>
    public string UserAgent { get; init; } = "Drivio";

    /// <summary>Whether a different region also means a different endpoint, so that regions can be probed one by one.</summary>
    public bool RegionSelectsEndpoint => EndpointKind != S3EndpointKind.Fixed;

    /// <summary>Whether the drive's endpoint was typed by the user (and so has an address of its own).</summary>
    public bool HasUserEndpoint => Descriptor.Preset.EndpointMode == EndpointMode.UserSupplied;

    /// <summary>Where requests for <paramref name="region"/> go.</summary>
    public S3Target GetTarget(string region)
    {
        switch (EndpointKind)
        {
            case S3EndpointKind.AwsRegional:
                return new S3Target(null, region, ForcePathStyle: false);

            case S3EndpointKind.Template:
                if (RegionEndpoints.TryGetValue(region, out (Uri Endpoint, string SigningRegion) explicitEndpoint))
                {
                    return new S3Target(explicitEndpoint.Endpoint, explicitEndpoint.SigningRegion, PathStyleFor(explicitEndpoint.Endpoint));
                }

                Uri built = ParseEndpoint(EndpointTemplate!.Replace("{region}", region, StringComparison.Ordinal), FieldKeys.Region);
                return new S3Target(built, region, PathStyleFor(built));

            default:
                return new S3Target(FixedEndpoint!, region, PathStyleFor(FixedEndpoint!));
        }
    }

    private bool PathStyleFor(Uri endpoint)
    {
        if (PathStylePreferred || endpoint.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return true;
        }

        if (!endpoint.Host.Contains('.', StringComparison.Ordinal) || endpoint.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A dotted bucket name cannot be a host-name prefix under a wildcard certificate.
        return Bucket is not null && Bucket.Contains('.', StringComparison.Ordinal) && endpoint.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>
    /// Resolves the settings of a drive or of a form request.
    /// </summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="requireBucket">Fail when no bucket is set (connect) instead of leaving it empty (bucket list).</param>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> naming the field at fault, or
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when the secret key is not stored.
    /// </exception>
    public static S3Settings Resolve(ProviderContext context, bool requireBucket)
    {
        ArgumentNullException.ThrowIfNull(context);
        ProviderDescriptor descriptor = context.Descriptor;
        ProviderPreset preset = descriptor.Preset;

        string? signatureVersion = context.GetString(FieldKeys.SignatureVersion);
        bool legacySignature = string.Equals(signatureVersion, ChoiceValues.SignatureV2, StringComparison.Ordinal);
        if (signatureVersion is not null && signatureVersion is not (ChoiceValues.SignatureV2 or ChoiceValues.SignatureV4))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.SignatureVersion, "an unknown S3 signature version");
        }

        if (legacySignature && preset.EndpointMode != EndpointMode.UserSupplied)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.SignatureVersion, "legacy signing requires a user-supplied endpoint");
        }

        string accessKeyId = context.GetRequired(FieldKeys.AccessKeyId);
        string secretKey = context.GetRequiredSecret(FieldKeys.SecretKey);
        string? bucket = context.GetString(FieldKeys.Bucket);
        if (requireBucket && bucket is null)
        {
            throw StorageException.MissingSetting(FieldKeys.Bucket);
        }

        bool directory = string.Equals(preset.GetValue(PresetKeys.DirectoryBuckets), "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(context.GetString(FieldKeys.BucketType), ChoiceValues.BucketDirectory, StringComparison.Ordinal);
        if (directory && requireBucket && S3RegionCatalog.GetZoneId(bucket!) is null)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Bucket, "a directory bucket name ends with the zone id and '--x-s3'");
        }

        if (directory && legacySignature)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.SignatureVersion, "directory buckets require Signature Version 4");
        }

        string? storedRegion = context.GetString(FieldKeys.Region);
        S3EndpointKind kind;
        string? template = null;
        Uri? fixedEndpoint = null;
        string region;
        bool regionKnown;
        var regionEndpoints = new Dictionary<string, (Uri, string)>(StringComparer.Ordinal);

        switch (preset.EndpointMode)
        {
            case EndpointMode.UserSupplied:
            {
                fixedEndpoint = ParseEndpoint(context.GetRequired(FieldKeys.Endpoint), FieldKeys.Endpoint);
                string? fromHost = preset.EndpointTemplate is { } pattern ? ExtractRegion(pattern, fixedEndpoint) : null;
                region = storedRegion ?? fromHost ?? preset.DefaultRegion ?? S3Constants.FallbackRegion;
                regionKnown = storedRegion is not null || fromHost is not null;
                kind = S3EndpointKind.Fixed;
                break;
            }

            case EndpointMode.Fixed:
                fixedEndpoint = ParseEndpoint(preset.EndpointTemplate ?? throw new InvalidOperationException($"Storage '{descriptor.Key}' has no endpoint."), FieldKeys.Endpoint);
                region = storedRegion ?? preset.DefaultRegion ?? S3Constants.FallbackRegion;
                regionKnown = true;
                kind = S3EndpointKind.Fixed;
                break;

            case EndpointMode.Template:
            {
                if (IsAmazon(descriptor.Key))
                {
                    string? fromName = directory && bucket is not null ? S3RegionCatalog.GetDirectoryBucketRegion(bucket) : null;
                    region = fromName ?? storedRegion ?? preset.DefaultRegion ?? S3Constants.FallbackRegion;
                    regionKnown = fromName is not null || storedRegion is not null;
                    kind = S3EndpointKind.AwsRegional;
                    break;
                }

                string pattern = preset.EndpointTemplate ?? throw new InvalidOperationException($"Storage '{descriptor.Key}' has no endpoint pattern.");
                if (pattern.Contains("{accountId}", StringComparison.Ordinal))
                {
                    pattern = pattern.Replace("{accountId}", HostLabel(context.GetRequired(FieldKeys.AccountId), FieldKeys.AccountId), StringComparison.Ordinal);
                }

                if (pattern.Contains("{namespace}", StringComparison.Ordinal))
                {
                    pattern = pattern.Replace("{namespace}", HostLabel(context.GetRequired(FieldKeys.Namespace), FieldKeys.Namespace), StringComparison.Ordinal);
                }

                foreach (EndpointRegion entry in preset.Regions)
                {
                    if (entry.Endpoint is { } address)
                    {
                        Uri uri = ParseEndpoint(address, FieldKeys.Region);
                        regionEndpoints[entry.Code] = (uri, ExtractRegion(preset.EndpointTemplate!, uri) ?? entry.Code);
                    }
                }

                string? chosen = context.GetString(FieldKeys.EndpointChoice);
                if (!pattern.Contains("{region}", StringComparison.Ordinal))
                {
                    fixedEndpoint = ParseEndpoint(pattern, FieldKeys.Endpoint);
                    region = storedRegion ?? preset.DefaultRegion ?? S3Constants.FallbackRegion;
                    regionKnown = true;
                    kind = S3EndpointKind.Fixed;
                    break;
                }

                template = pattern;
                region = chosen ?? storedRegion ?? preset.DefaultRegion ?? (preset.Regions.Count > 0 ? preset.Regions[0].Code : null)
                    ?? FirstSeed(descriptor) ?? S3Constants.FallbackRegion;
                regionKnown = chosen is not null || storedRegion is not null;
                kind = S3EndpointKind.Template;
                break;
            }

            default:
                throw new InvalidOperationException($"Storage '{descriptor.Key}' has no endpoint notion.");
        }

        if (directory && kind != S3EndpointKind.AwsRegional)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.BucketType, "directory buckets exist on Amazon S3 only");
        }

        return new S3Settings
        {
            Descriptor = descriptor,
            AccessKeyId = accessKeyId,
            SecretKey = secretKey,
            LegacySignature = legacySignature,
            Bucket = bucket,
            RootPrefix = NormalizeRootPrefix(context.GetString(FieldKeys.Path)),
            DirectoryBucket = directory,
            EndpointKind = kind,
            EndpointTemplate = template,
            FixedEndpoint = fixedEndpoint,
            RegionEndpoints = regionEndpoints,
            Region = region,
            RegionKnown = regionKnown,
            PathStylePreferred = preset.ForcePathStyle,
            AcceptsPrivateCertificates = preset.AcceptsPrivateCertificates,
            PinnedThumbprint = context.GetString(FieldKeys.CertificateThumbprint),
            TlsProtocols = ParseTls(context.GetString(FieldKeys.TlsVersion)),
            ConnectTimeout = context.Timeouts.Connect,
            RequestTimeout = context.GetInt32(FieldKeys.TimeoutSeconds, 0) is > 0 and var seconds
                ? TimeSpan.FromSeconds(seconds)
                : context.Timeouts.Request,
            Proxy = ResolveProxy(context.Proxy),
            PartSize = ResolvePartSize(context),
            ParallelParts = Math.Clamp(context.GetInt32(FieldKeys.ParallelTransfers, S3Constants.DefaultParallelParts), 1, S3Constants.MaxParallelParts),
            B2AuthorizationEndpoint = string.Equals(descriptor.Key, StorageKeys.BackblazeB2, StringComparison.Ordinal)
                && preset.GetValue(PresetKeys.ApiEndpoint) is { } api
                    ? new Uri(api, UriKind.Absolute)
                    : null,
            ExpectedProduct = preset.ValidatesServerProduct ? descriptor.DisplayName : null,
            UserAgent = context.UserAgent,
        };
    }

    /// <summary>Whether the entry is Amazon S3 itself (general or directory buckets).</summary>
    public static bool IsAmazon(string storageKey) =>
        storageKey is StorageKeys.AmazonS3 or StorageKeys.AmazonS3Directory;

    /// <summary>
    /// Parses an endpoint address: absolute http or https, no query or fragment; a bare host name is taken as https.
    /// </summary>
    public static Uri ParseEndpoint(string text, string settingKey)
    {
        string value = text.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Host.Length == 0)
        {
            throw StorageException.InvalidConfiguration(settingKey, "an endpoint is an http or https address without query");
        }

        return uri;
    }

    /// <summary>
    /// Reads the region out of an endpoint whose host follows <paramref name="pattern"/> (for example
    /// <c>us-east-1</c> from <c>https://us-east-1.linodeobjects.com</c>); <c>null</c> when it does not.
    /// </summary>
    public static string? ExtractRegion(string pattern, Uri endpoint)
    {
        int schemeEnd = pattern.IndexOf("://", StringComparison.Ordinal);
        string hostPattern = schemeEnd >= 0 ? pattern[(schemeEnd + 3)..] : pattern;
        int slash = hostPattern.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
        {
            hostPattern = hostPattern[..slash];
        }

        if (!hostPattern.Contains("{region}", StringComparison.Ordinal))
        {
            return null;
        }

        string expression = "^" + Regex.Escape(hostPattern).Replace(@"\{region}", "(?<region>[A-Za-z0-9-]+)", StringComparison.Ordinal) + "$";
        if (expression.Contains(@"\{", StringComparison.Ordinal))
        {
            // Other placeholders match any label.
            expression = Regex.Replace(expression, @"\\\{[A-Za-z]+}", "[A-Za-z0-9-]+", RegexOptions.None, RegexTimeout);
        }

        Match match = Regex.Match(endpoint.Host, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        return match.Success ? match.Groups["region"].Value.ToLowerInvariant() : null;
    }

    private static string? FirstSeed(ProviderDescriptor descriptor)
    {
        IReadOnlyList<string> regions = S3RegionCatalog.GetRegions(descriptor);
        return regions.Count > 0 ? regions[0] : null;
    }

    private static string HostLabel(string value, string settingKey)
    {
        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                throw StorageException.InvalidConfiguration(settingKey, "only letters, digits and hyphens are allowed");
            }
        }

        return value.ToLowerInvariant();
    }

    private static string NormalizeRootPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = StoragePath.Parse(path.Trim()).Value.Trim('/');
        return trimmed.Length == 0 ? string.Empty : trimmed + "/";
    }

    private static SslProtocols ParseTls(string? value) => value switch
    {
        ChoiceValues.Tls13 => SslProtocols.Tls13,
        ChoiceValues.Tls12 => SslProtocols.Tls12 | SslProtocols.Tls13,
#pragma warning disable SYSLIB0039 // Reserved values for legacy servers; no form offers them.
        ChoiceValues.Tls11 => SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
        ChoiceValues.Tls10 => SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
#pragma warning restore SYSLIB0039
        _ => SslProtocols.None,
    };

    private static IWebProxy? ResolveProxy(ProviderProxy? proxy)
    {
        if (proxy is null)
        {
            return null;
        }

        return proxy.ToWebProxy()
            ?? throw new StorageException(
                StorageErrorKind.InvalidConfiguration,
                string.Create(CultureInfo.InvariantCulture, $"A {proxy.Kind} proxy cannot carry the requests of an object store; use an HTTP or SOCKS proxy."));
    }

    private static long ResolvePartSize(ProviderContext context)
    {
        long megabytes = context.GetInt64(FieldKeys.ChunkSizeMb, 0);
        if (megabytes <= 0)
        {
            return S3Constants.DefaultPartSize;
        }

        return Math.Clamp(megabytes << 20, S3Constants.MinPartSize, S3Constants.MaxPartSize);
    }

    /// <summary>The client library's region object of an Amazon S3 region code.</summary>
    internal static RegionEndpoint AwsRegion(string region) => RegionEndpoint.GetBySystemName(region);
}
