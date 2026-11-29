using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// The used space of an Amazon S3 bucket, from the daily bucket-size metric of the metrics service: the
/// latest value of every storage type of the bucket, added up. S3 itself has no quota, so total and free
/// space stay unknown; S3-compatible services have no such metric.
/// </summary>
internal static class S3SpaceReader
{
    private const string Service = "monitoring";
    private const string ApiVersion = "2010-08-01";
    private static readonly XNamespace Namespace = "http://monitoring.amazonaws.com/doc/2010-08-01/";

    /// <summary>Whether the drive's store reports used space this way.</summary>
    public static bool IsAvailable(S3Settings settings) =>
        string.Equals(settings.StorageKey, StorageKeys.AmazonS3, StringComparison.Ordinal) && !settings.DirectoryBucket;

    public static async Task<SpaceInfo?> ReadAsync(S3Session session, S3TestHooks? hooks, ILogger logger, TimeProvider clock, CancellationToken cancellationToken)
    {
        string region = session.Region;
        Uri endpoint = hooks?.MetricsEndpoint?.Invoke(region) ?? new Uri($"https://monitoring.{region}.amazonaws.com/");
        try
        {
            var storageTypes = new List<string>();
            string? next = null;
            do
            {
                var form = new List<KeyValuePair<string, string>>
                {
                    new("Action", "ListMetrics"),
                    new("Namespace", "AWS/S3"),
                    new("MetricName", "BucketSizeBytes"),
                    new("Dimensions.member.1.Name", "BucketName"),
                    new("Dimensions.member.1.Value", session.Bucket),
                };
                if (next is not null)
                {
                    form.Add(new("NextToken", next));
                }

                XDocument listed = await SendAsync(session, endpoint, region, form, clock, cancellationToken).ConfigureAwait(false);
                foreach (XElement metric in listed.Descendants(Namespace + "Metrics").Elements(Namespace + "member"))
                {
                    foreach (XElement dimension in metric.Descendants(Namespace + "member"))
                    {
                        if ((string?)dimension.Element(Namespace + "Name") == "StorageType" && (string?)dimension.Element(Namespace + "Value") is { Length: > 0 } type
                            && !storageTypes.Contains(type, StringComparer.Ordinal))
                        {
                            storageTypes.Add(type);
                        }
                    }
                }

                next = (string?)listed.Descendants(Namespace + "NextToken").FirstOrDefault();
            }
            while (!string.IsNullOrEmpty(next));

            if (storageTypes.Count == 0)
            {
                return null;
            }

            DateTimeOffset end = clock.GetUtcNow();
            DateTimeOffset start = end.AddDays(-3);
            long used = 0;
            bool any = false;
            foreach (string type in storageTypes)
            {
                XDocument statistics = await SendAsync(
                    session,
                    endpoint,
                    region,
                    [
                        new("Action", "GetMetricStatistics"),
                        new("Namespace", "AWS/S3"),
                        new("MetricName", "BucketSizeBytes"),
                        new("Dimensions.member.1.Name", "BucketName"),
                        new("Dimensions.member.1.Value", session.Bucket),
                        new("Dimensions.member.2.Name", "StorageType"),
                        new("Dimensions.member.2.Value", type),
                        new("StartTime", start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                        new("EndTime", end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                        new("Period", "86400"),
                        new("Statistics.member.1", "Average"),
                        new("Unit", "Bytes"),
                    ],
                    clock,
                    cancellationToken).ConfigureAwait(false);

                XElement? latest = statistics.Descendants(Namespace + "Datapoints").Elements(Namespace + "member")
                    .OrderByDescending(point => (string?)point.Element(Namespace + "Timestamp"), StringComparer.Ordinal)
                    .FirstOrDefault();
                if (latest is not null && double.TryParse((string?)latest.Element(Namespace + "Average"), NumberStyles.Float, CultureInfo.InvariantCulture, out double average))
                {
                    used += (long)average;
                    any = true;
                }
            }

            return any ? new SpaceInfo(null, used, null) : null;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.AccessDenied or StorageErrorKind.AuthenticationRequired
            or StorageErrorKind.NotSupported or StorageErrorKind.Unknown or StorageErrorKind.NotFound)
        {
            // A key without permission for the metrics service: the space is simply unknown.
            S3Log.SpaceUnavailable(logger, exception);
            return null;
        }
    }

    private static async Task<XDocument> SendAsync(
        S3Session session,
        Uri endpoint,
        string region,
        IReadOnlyList<KeyValuePair<string, string>> parameters,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var all = new List<KeyValuePair<string, string>>(parameters) { new("Version", ApiVersion) };
        string body = string.Join('&', all.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        Sign(request, endpoint, body, region, session.Settings.AccessKeyId, session.Settings.SecretKey, clock.GetUtcNow());

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (session.Settings.RequestTimeout != Timeout.InfiniteTimeSpan)
        {
            limit.CancelAfter(session.Settings.RequestTimeout);
        }

        try
        {
            using HttpResponseMessage response = await session.Transport.HttpClient.SendAsync(request, limit.Token).ConfigureAwait(false);
            string text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string? code = null;
                try
                {
                    code = XDocument.Parse(text).Descendants().FirstOrDefault(element => element.Name.LocalName == "Code")?.Value;
                }
                catch (System.Xml.XmlException)
                {
                    // Not an error document; the status decides.
                }

                StorageException failure = StorageException.FromHttpStatus((int)response.StatusCode, "Reading the bucket size");
                throw new StorageException(failure.Kind, failure.Message) { ProviderCode = code ?? failure.ProviderCode };
            }

            return XDocument.Parse(text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw StorageException.Timeout("Reading the bucket size", exception);
        }
        catch (System.Xml.XmlException exception)
        {
            throw new StorageException(StorageErrorKind.Unknown, "The metrics answer could not be read.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw S3Errors.Map(exception, "Reading the bucket size");
        }
    }

    /// <summary>Signs a request with signature version 4 (headers: content-type, host, x-amz-date).</summary>
    internal static void Sign(HttpRequestMessage request, Uri endpoint, string body, string region, string accessKeyId, string secretKey, DateTimeOffset now)
    {
        string amzDate = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string date = amzDate[..8];
        string host = endpoint.IsDefaultPort ? endpoint.Host : endpoint.Host + ":" + endpoint.Port.ToString(CultureInfo.InvariantCulture);
        const string ContentType = "application/x-www-form-urlencoded; charset=utf-8";
        string payloadHash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        string canonicalRequest = string.Join(
            '\n',
            "POST",
            string.IsNullOrEmpty(endpoint.AbsolutePath) ? "/" : endpoint.AbsolutePath,
            string.Empty,
            "content-type:" + ContentType,
            "host:" + host,
            "x-amz-date:" + amzDate,
            string.Empty,
            "content-type;host;x-amz-date",
            payloadHash);
        string scope = $"{date}/{region}/{Service}/aws4_request";
        string stringToSign = string.Join('\n', "AWS4-HMAC-SHA256", amzDate, scope, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))));
        byte[] key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("AWS4" + secretKey), Encoding.UTF8.GetBytes(date));
        key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(region));
        key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Service));
        key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("aws4_request"));
        string signature = Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(stringToSign)));

        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Content!.Headers.Remove("Content-Type");
        request.Content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{scope}, SignedHeaders=content-type;host;x-amz-date, Signature={signature}");
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
