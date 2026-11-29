using System.Globalization;
using System.Net;
using System.Text;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.Swift;

/// <summary>
/// The settings of one drive (or of the form) as the provider uses them: the sign-in values of the form,
/// the identity endpoint of the catalogue entry, the container, the region learned earlier, and the
/// transfer and network settings.
/// </summary>
internal sealed record SwiftSettings
{
    public required string StorageKey { get; init; }

    /// <summary>The token address of the identity service: the entry's identity endpoint followed by <c>/tokens</c>.</summary>
    public required Uri TokensUri { get; init; }

    public required string TenantId { get; init; }

    public required string UserName { get; init; }

    /// <summary>The API password. Confidential: never logged, never part of a message.</summary>
    public required string Password { get; init; }

    /// <summary>The container the drive mounts; <c>null</c> for the form, which lists containers.</summary>
    public string? Container { get; init; }

    /// <summary>The region stored with the drive (picked with the container or learned at connect); <c>null</c> when unknown.</summary>
    public string? Region { get; init; }

    /// <summary>The segment size of large objects the drive asks for.</summary>
    public required long SegmentSize { get; init; }

    /// <summary>Segments of one upload in flight at once.</summary>
    public required int ParallelParts { get; init; }

    public required TimeSpan ConnectTimeout { get; init; }

    /// <summary>Longest time one request may stay without progress.</summary>
    public required TimeSpan RequestTimeout { get; init; }

    public IWebProxy? Proxy { get; init; }

    public required string UserAgent { get; init; }

    /// <summary>The container of the segments of large objects: the drive's container with the conventional suffix.</summary>
    public string? SegmentContainer => Container is null ? null : Container + SwiftConstants.SegmentContainerSuffix;

    /// <summary>Hides the password.</summary>
    public override string ToString() =>
        $"SwiftSettings {{ StorageKey = {StorageKey}, Container = {Container}, Region = {Region} }}";

    /// <summary>
    /// Reads the settings of a context. Pure: no I/O.
    /// </summary>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.InvalidConfiguration"/> naming the field at fault, or
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when the API password is not stored.
    /// </exception>
    public static SwiftSettings Resolve(ProviderContext context, bool requireContainer)
    {
        ArgumentNullException.ThrowIfNull(context);
        string tenant = context.GetRequired(FieldKeys.TenantId);
        if (tenant.Any(char.IsWhiteSpace))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.TenantId, "the tenant id contains white space");
        }

        string user = context.GetRequired(FieldKeys.UserName);
        string password = context.GetRequiredSecret(FieldKeys.ApiPassword);

        string? container = context.GetString(FieldKeys.Container);
        if (container is null)
        {
            if (requireContainer)
            {
                throw StorageException.MissingSetting(FieldKeys.Container);
            }
        }
        else
        {
            CheckContainerName(container);
        }

        return new SwiftSettings
        {
            StorageKey = context.StorageKey,
            TokensUri = ResolveTokensUri(context),
            TenantId = tenant,
            UserName = user,
            Password = password,
            Container = container,
            Region = context.GetString(FieldKeys.Region),
            SegmentSize = ResolveSegmentSize(context),
            ParallelParts = Math.Clamp(context.GetInt32(FieldKeys.ParallelTransfers, SwiftConstants.DefaultParallelParts), 1, SwiftConstants.MaxParallelParts),
            ConnectTimeout = Positive(context.Timeouts.Connect, TimeSpan.FromSeconds(30)),
            RequestTimeout = Positive(context.Timeouts.Request, TimeSpan.FromSeconds(100)),
            Proxy = ResolveProxy(context.Proxy),
            UserAgent = string.IsNullOrWhiteSpace(context.UserAgent) ? "Drivio" : context.UserAgent,
        };
    }

    /// <summary>Checks a container name: not empty, no '/', at most 256 UTF-8 bytes, no control characters.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidConfiguration"/> on <see cref="FieldKeys.Container"/>.</exception>
    public static void CheckContainerName(string container)
    {
        if (container.Length == 0 || container.Contains('/', StringComparison.Ordinal) || container.Any(char.IsControl)
            || Encoding.UTF8.GetByteCount(container) > SwiftConstants.MaxContainerNameBytes)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Container, "a container name is 1 to 256 bytes long and contains no '/'");
        }
    }

    private static Uri ResolveTokensUri(ProviderContext context)
    {
        string? endpoint = context.Preset.GetValue(PresetKeys.IdentityEndpoint);
        if (string.IsNullOrWhiteSpace(endpoint)
            || !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw StorageException.InvalidConfiguration(PresetKeys.IdentityEndpoint, "the storage kind names no usable identity endpoint");
        }

        string text = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (!text.EndsWith("/tokens", StringComparison.OrdinalIgnoreCase))
        {
            text += "/tokens";
        }

        return new Uri(text, UriKind.Absolute);
    }

    private static long ResolveSegmentSize(ProviderContext context)
    {
        long megabytes = context.GetInt64(FieldKeys.ChunkSizeMb, 0);
        if (megabytes <= 0)
        {
            return SwiftConstants.DefaultSegmentSize;
        }

        return Math.Clamp(megabytes << 20, SwiftConstants.MinSegmentSetting, SwiftConstants.DefaultMaxFileSize);
    }

    private static TimeSpan Positive(TimeSpan value, TimeSpan fallback) =>
        value > TimeSpan.Zero || value == Timeout.InfiniteTimeSpan ? value : fallback;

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
}
