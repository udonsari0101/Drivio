using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Drivio.Providers.S3;

/// <summary>
/// Signature Version 2 for explicitly configured S3-compatible endpoints. The SDK builds the REST request,
/// while this signer replaces its SigV4 authentication after the SDK has finished serializing the request.
/// SigV4 streaming payloads are rejected: callers must send ordinary, unchunked object and part bodies.
/// </summary>
internal sealed class S3LegacySignature(string accessKeyId, string secretKey, string? bucket)
{
    private static readonly HashSet<string> SignedQueryParameters = new(StringComparer.Ordinal)
    {
        "acl", "cors", "delete", "legal-hold", "lifecycle", "location", "logging", "notification",
        "object-lock", "partNumber", "policy", "replication", "requestPayment", "restore", "retention",
        "tagging", "torrent", "uploadId", "uploads", "versionId", "versioning", "versions", "website",
        "response-cache-control", "response-content-disposition", "response-content-encoding",
        "response-content-language", "response-content-type", "response-expires",
    };

    /// <summary>Signs an already serialized request before it reaches the socket.</summary>
    public void Sign(HttpRequestMessage request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri is not { IsAbsoluteUri: true } uri)
        {
            throw new InvalidOperationException("An S3 request must have an absolute URI before signing.");
        }

        if (request.Content?.Headers.ContentEncoding.Contains("aws-chunked", StringComparer.OrdinalIgnoreCase) == true
            || request.Headers.TryGetValues("x-amz-decoded-content-length", out _)
            || request.Headers.TransferEncodingChunked == true)
        {
            throw new NotSupportedException("Signature Version 2 requires an ordinary, unchunked request body.");
        }

        request.Headers.Authorization = null;
        // The SDK has already applied its endpoint clock correction to x-amz-date. Signature V2 requires
        // an RFC 2616 timestamp, so transfer that corrected instant to Date before removing the SigV4 header.
        if (request.Headers.TryGetValues("x-amz-date", out IEnumerable<string>? sdkDates))
        {
            string sdkDate = sdkDates.Single();
            if (!DateTimeOffset.TryParseExact(sdkDate, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset corrected))
            {
                throw new InvalidOperationException("The SDK request has an invalid signing timestamp.");
            }

            request.Headers.Date = corrected;
        }

        request.Headers.Remove("x-amz-date");
        request.Headers.Remove("x-amz-content-sha256");
        if (!request.Headers.Contains("Date"))
        {
            request.Headers.Date = now.UtcDateTime;
        }

        string date = request.Headers.NonValidated.TryGetValues("Date", out var dateValues)
            ? dateValues.Single()
            : throw new InvalidOperationException("An S3 request must have a Date header before signing.");
        string resource = CanonicalResource(uri);
        string headers = CanonicalAmzHeaders(request.Headers, request.Content?.Headers);
        string contentMd5 = request.Content?.Headers.ContentMD5 is { } md5 ? Convert.ToBase64String(md5) : string.Empty;
        string contentType = request.Content?.Headers.ContentType?.ToString() ?? string.Empty;
        string toSign = string.Concat(request.Method.Method, "\n", contentMd5, "\n", contentType, "\n", date, "\n", headers, resource);
        request.Headers.Authorization = new AuthenticationHeaderValue("AWS", accessKeyId + ":" + Signature(toSign));
    }

    /// <summary>Creates a time-limited read URL from the endpoint and object path produced by the SDK.</summary>
    public Uri PresignRead(Uri unsignedObjectUrl, DateTimeOffset expires)
    {
        ArgumentNullException.ThrowIfNull(unsignedObjectUrl);
        if (!unsignedObjectUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("An S3 object URL must be absolute.", nameof(unsignedObjectUrl));
        }

        long expiry = expires.ToUnixTimeSeconds();
        var endpoint = new UriBuilder(unsignedObjectUrl) { Query = string.Empty, Fragment = string.Empty };
        Uri objectUrl = endpoint.Uri;
        string toSign = string.Concat("GET\n\n\n", expiry.ToString(CultureInfo.InvariantCulture), "\n", CanonicalResource(objectUrl));
        endpoint.Query = string.Concat(
            "AWSAccessKeyId=", Uri.EscapeDataString(accessKeyId),
            "&Expires=", expiry.ToString(CultureInfo.InvariantCulture),
            "&Signature=", Uri.EscapeDataString(Signature(toSign)));
        return endpoint.Uri;
    }

    private string CanonicalResource(Uri uri)
    {
        string pathAndQuery = uri.PathAndQuery;
        int question = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        string path = question < 0 ? pathAndQuery : pathAndQuery[..question];
        if (path.Length == 0)
        {
            path = "/";
        }

        if (bucket is { Length: > 0 } && uri.Host.StartsWith(bucket + ".", StringComparison.OrdinalIgnoreCase))
        {
            path = "/" + bucket + path;
        }

        if (question < 0)
        {
            return path;
        }

        var signed = new List<(string Name, string Value, bool HasValue)>();
        foreach (string part in pathAndQuery[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=', StringComparison.Ordinal);
            string name = equals < 0 ? part : part[..equals];
            if (!SignedQueryParameters.Contains(name))
            {
                continue;
            }

            string value = equals < 0 ? string.Empty : part[(equals + 1)..];
            if (name.StartsWith("response-", StringComparison.Ordinal))
            {
                value = Uri.UnescapeDataString(value.Replace('+', ' '));
            }

            signed.Add((name, value, equals >= 0));
        }

        signed.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        return signed.Count == 0 ? path : path + "?" + string.Join('&', signed.Select(part =>
            part.HasValue ? part.Name + "=" + part.Value : part.Name));
    }

    private static string CanonicalAmzHeaders(HttpHeaders headers, HttpHeaders? contentHeaders)
    {
        var values = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        Add(headers);
        if (contentHeaders is not null)
        {
            Add(contentHeaders);
        }

        var result = new StringBuilder();
        foreach ((string name, List<string> parts) in values)
        {
            result.Append(name).Append(':').Append(string.Join(',', parts)).Append('\n');
        }

        return result.ToString();

        void Add(HttpHeaders source)
        {
            foreach ((string name, IEnumerable<string> sourceValues) in source)
            {
                if (!name.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string lower = name.ToLowerInvariant();
                if (!values.TryGetValue(lower, out List<string>? list))
                {
                    list = [];
                    values.Add(lower, list);
                }

                foreach (string value in sourceValues)
                {
                    list.Add(CollapseWhitespace(value));
                }
            }
        }
    }

    private static string CollapseWhitespace(string value)
    {
        var result = new StringBuilder(value.Length);
        bool pendingSpace = false;
        foreach (char c in value.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = true;
            }
            else
            {
                if (pendingSpace && result.Length > 0)
                {
                    result.Append(' ');
                }

                result.Append(c);
                pendingSpace = false;
            }
        }

        return result.ToString();
    }

    private string Signature(string toSign) => Convert.ToBase64String(
        HMACSHA1.HashData(Encoding.UTF8.GetBytes(secretKey), Encoding.UTF8.GetBytes(toSign)));
}

/// <summary>Re-signs SDK requests to a user-selected legacy endpoint without changing the SDK's response parser.</summary>
internal sealed class S3LegacySigningHandler(S3LegacySignature signer, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.RequestUri?.Query.Contains("delete", StringComparison.Ordinal) == true
            && request.Content is { } content && content.Headers.ContentMD5 is null)
        {
            if (content.Headers.ContentLength is > 4 * 1024 * 1024)
            {
                throw new NotSupportedException("A legacy multi-object delete body cannot exceed 4 MiB.");
            }

            byte[] body = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (body.Length > 4 * 1024 * 1024)
            {
                throw new NotSupportedException("A legacy multi-object delete body cannot exceed 4 MiB.");
            }

            content.Headers.ContentMD5 = MD5.HashData(body);
            request.Headers.Remove("x-amz-sdk-checksum-algorithm");
            request.Headers.Remove("x-amz-checksum-crc32");
            request.Headers.Remove("x-amz-checksum-crc32c");
            request.Headers.Remove("x-amz-checksum-crc64nvme");
            request.Headers.Remove("x-amz-checksum-sha1");
            request.Headers.Remove("x-amz-checksum-sha256");
        }

        signer.Sign(request, DateTimeOffset.UtcNow);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
