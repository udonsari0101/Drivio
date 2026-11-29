using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Drivio.Providers.S3;

/// <summary>
/// Candidate AWS region codes from the public S3 price-list region index. The index is not a bucket
/// location service; the connector still verifies every new candidate against the bucket.
/// </summary>
internal static class S3RegionIndex
{
    private const int MaxResponseBytes = 128 * 1024;
    private const int MaxRegionCodes = 80;
    private static readonly Uri PublicEndpoint = new(
        "https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonS3/current/region_index.json");
    private static readonly ConcurrentDictionary<CacheKey, CacheEntry> Cache = new();

    public static async Task<IReadOnlyList<string>> GetAsync(
        ILogger logger, S3TestHooks? hooks, CancellationToken cancellationToken, IWebProxy? proxy = null)
    {
        Uri endpoint = hooks?.RegionIndexEndpoint ?? PublicEndpoint;
        if (hooks?.RegionIndexEndpoint is not null && !endpoint.IsLoopback)
            throw new InvalidOperationException("A region-index test endpoint must be on loopback.");

        Uri? proxyAddress = proxy is not null && !proxy.IsBypassed(endpoint) ? proxy.GetProxy(endpoint) : null;
        CacheEntry entry = Cache.GetOrAdd(new CacheKey(endpoint, proxyAddress), static _ => new CacheEntry());
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (entry.ExpiresAt > DateTimeOffset.UtcNow)
                return entry.Regions;

            try
            {
                entry.Regions = await FetchAsync(endpoint, hooks, proxy, cancellationToken).ConfigureAwait(false);
                entry.ExpiresAt = DateTimeOffset.UtcNow.Add(entry.Regions.Length == 0 ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(24));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && exception is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
            {
                logger.LogDebug(exception, "The public S3 region index could not be read; built-in candidates remain available.");
                entry.Regions = [];
                // A changed proxy credential must be able to recover immediately. Successful public
                // results may still be shared by sessions using the same proxy address.
                entry.ExpiresAt = proxy is null ? DateTimeOffset.UtcNow.AddMinutes(10) : DateTimeOffset.MinValue;
            }

            return entry.Regions;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static async Task<string[]> FetchAsync(
        Uri endpoint, S3TestHooks? hooks, IWebProxy? proxy, CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            Proxy = proxy,
        };
        if (hooks?.RegionIndexEndpoint is not null && hooks.TrustCertificate is { } trust)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                errors == SslPolicyErrors.None || certificate is not null && trust(certificate);
        }

        using var client = new HttpClient(handler);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw new InvalidDataException("The S3 region index exceeds the response limit.");

        await using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (read == 0)
                break;
            if (bytes.Length + read > MaxResponseBytes)
                throw new InvalidDataException("The S3 region index exceeds the response limit.");
            bytes.Write(buffer, 0, read);
        }

        using JsonDocument document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
        if (!document.RootElement.TryGetProperty("regions", out JsonElement regions) || regions.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The S3 region index has no regions object.");

        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty region in regions.EnumerateObject())
        {
            if (region.Value.ValueKind != JsonValueKind.Object
                || !region.Value.TryGetProperty("regionCode", out JsonElement codeElement)
                || codeElement.ValueKind != JsonValueKind.String)
                continue;

            string? code = codeElement.GetString();
            if (code is not null && IsRegionCode(code))
                codes.Add(code);
            if (codes.Count >= MaxRegionCodes)
                break;
        }

        return [.. codes];
    }

    private static bool IsRegionCode(string code)
    {
        if (code.Length is < 5 or > 32 || code[0] is < 'a' or > 'z' || !char.IsAsciiDigit(code[^1]))
            return false;

        int dashes = 0;
        foreach (char c in code)
        {
            if (c == '-')
                dashes++;
            else if ((c < 'a' || c > 'z') && !char.IsAsciiDigit(c))
                return false;
        }

        return dashes >= 2 && !code.Contains("--", StringComparison.Ordinal);
    }

    private sealed class CacheEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string[] Regions { get; set; } = [];

        public DateTimeOffset ExpiresAt { get; set; }
    }

    private readonly record struct CacheKey(Uri Endpoint, Uri? ProxyAddress);
}
