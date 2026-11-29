using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>What the authorisation call of Backblaze B2 revealed about an application key.</summary>
/// <param name="S3Endpoint">The S3-compatible endpoint of the account's cluster.</param>
/// <param name="Region">The region of that endpoint, for request signing.</param>
/// <param name="AllowedBuckets">The buckets a restricted key may use; <c>null</c> for a key of the whole account.</param>
/// <param name="NamePrefix">The key-name prefix a restricted key is limited to; <c>null</c> for none.</param>
internal sealed record B2Account(Uri S3Endpoint, string Region, IReadOnlyList<string>? AllowedBuckets, string? NamePrefix)
{
    /// <summary>The drive's settings pointed at the account's endpoint (and root prefix, for a key limited to one folder).</summary>
    public S3Settings Apply(S3Settings settings) => settings with
    {
        EndpointKind = S3EndpointKind.Fixed,
        FixedEndpoint = S3Endpoint,
        Region = Region,
        RegionKnown = true,
        RootPrefix = settings.RootPrefix.Length == 0 && NamePrefix is { Length: > 0 } prefix && prefix.EndsWith('/') ? prefix : settings.RootPrefix,
    };
}

/// <summary>
/// The authorisation call of Backblaze B2, used only to find the S3 endpoint of the account (the S3
/// interface itself does not tell which cluster an account lives in) and the limits of a restricted key.
/// </summary>
internal static class B2Authorization
{
    private const string AuthorizePath = "b2api/v3/b2_authorize_account";

    public static async Task<B2Account> AuthorizeAsync(S3Settings settings, S3TestHooks? hooks, CancellationToken cancellationToken)
    {
        Uri endpoint = settings.B2AuthorizationEndpoint ?? throw new InvalidOperationException("The storage kind has no authorisation address.");
        using var transport = new S3Transport(settings, hooks);
        var address = new Uri(new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/"), AuthorizePath);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.AccessKeyId + ":" + settings.SecretKey)));
        request.Headers.UserAgent.TryParseAdd(settings.UserAgent);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(settings.RequestTimeout);
        try
        {
            using HttpResponseMessage response = await transport.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw Failure(response.StatusCode, body);
            }

            return Parse(settings, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (limit.IsCancellationRequested)
        {
            throw StorageException.Timeout("Authorising the application key", exception);
        }
        catch (Exception exception) when (exception is not StorageException)
        {
            throw S3Errors.Map(exception, "Authorising the application key");
        }
    }

    private static StorageException Failure(HttpStatusCode status, string body)
    {
        string? code = null;
        string? message = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            code = document.RootElement.TryGetProperty("code", out JsonElement c) ? c.GetString() : null;
            message = document.RootElement.TryGetProperty("message", out JsonElement m) ? m.GetString() : null;
        }
        catch (JsonException)
        {
            // Not the documented error document; the status alone decides.
        }

        int numeric = (int)status;
        StorageException mapped = StorageException.FromHttpStatus(numeric, "Authorising the application key", providerMessage: message);
        if (numeric is 400 or 401 && code is "bad_auth_token" or "unauthorized" or "expired_auth_token" or "bad_request" or null)
        {
            return new StorageException(StorageErrorKind.AuthenticationRequired, "The application key was not accepted.", mapped)
            {
                ProviderCode = code ?? numeric.ToString(CultureInfo.InvariantCulture),
                ProviderMessage = message,
            };
        }

        return mapped;
    }

    private static B2Account Parse(S3Settings settings, string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;

            // Version 3 nests the storage facts under apiInfo.storageApi; version 2 kept them at the top.
            JsonElement storage = root.TryGetProperty("apiInfo", out JsonElement apiInfo) && apiInfo.TryGetProperty("storageApi", out JsonElement storageApi)
                ? storageApi
                : root;

            string s3Url = storage.TryGetProperty("s3ApiUrl", out JsonElement url) && url.GetString() is { Length: > 0 } text
                ? text
                : throw new StorageException(StorageErrorKind.NotSupported, "The authorisation answer names no S3 endpoint.");
            Uri endpoint = S3Settings.ParseEndpoint(s3Url, FieldKeys.Endpoint);
            string region = S3Settings.ExtractRegion(settings.Descriptor.Preset.EndpointTemplate ?? "https://s3.{region}.backblazeb2.com", endpoint)
                ?? ExtractSecondLabel(endpoint.Host)
                ?? S3Constants.FallbackRegion;

            List<string>? buckets = null;
            string? prefix = null;
            if (storage.TryGetProperty("allowed", out JsonElement allowed) && allowed.ValueKind == JsonValueKind.Object)
            {
                if (allowed.TryGetProperty("buckets", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
                {
                    buckets = [];
                    foreach (JsonElement entry in list.EnumerateArray())
                    {
                        if (entry.TryGetProperty("name", out JsonElement name) && name.GetString() is { Length: > 0 } bucketName)
                        {
                            buckets.Add(bucketName);
                        }
                    }
                }
                else if (allowed.TryGetProperty("bucketName", out JsonElement single) && single.GetString() is { Length: > 0 } singleName)
                {
                    buckets = [singleName];
                }

                if (allowed.TryGetProperty("namePrefix", out JsonElement namePrefix) && namePrefix.ValueKind == JsonValueKind.String)
                {
                    prefix = namePrefix.GetString();
                }
            }

            return new B2Account(endpoint, region, buckets, string.IsNullOrEmpty(prefix) ? null : prefix);
        }
        catch (JsonException exception)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The authorisation answer could not be read.", exception);
        }
    }

    private static string? ExtractSecondLabel(string host)
    {
        string[] labels = host.Split('.');
        return labels.Length >= 3 ? labels[1] : null;
    }
}
