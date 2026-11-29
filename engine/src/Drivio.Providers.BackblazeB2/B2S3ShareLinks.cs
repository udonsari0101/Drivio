using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>
/// Signs an exact-object GET on B2's S3 endpoint. Native download-authorisation tokens are prefix-scoped,
/// so they cannot safely stand in for a link to one file.
/// </summary>
internal sealed class B2S3ShareLinks(B2NativeStorageProvider provider, ProviderContext context) : IShareLinkOperations
{
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(7);

    public ShareLinkSupport Support { get; } = new()
    {
        CreateLinks = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
        Expiration = true,
    };

    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        _ = await RequireFileAsync(item, cancellationToken).ConfigureAwait(false);
        return new ItemLinks();
    }

    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request,
        CancellationToken cancellationToken)
    {
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone)
            || request.Role is not (ShareLinkRole.Default or ShareLinkRole.View)
            || request.Password is not null)
        {
            throw StorageException.NotSupported("the requested B2 link options");
        }

        DateTimeOffset now = context.Clock.GetUtcNow();
        DateTimeOffset expires = request.ExpiresUtc ?? now.Add(DefaultLifetime);
        if (expires <= now || expires - now > MaximumLifetime)
        {
            throw StorageException.NotSupported("a B2 link expiry outside the next seven days");
        }

        _ = await RequireFileAsync(item, cancellationToken).ConfigureAwait(false);
        B2Session session = provider.Client.Session;
        if (session.S3ApiUrl is not { } endpoint || !TryRegion(endpoint, out string region))
        {
            throw StorageException.NotSupported("an S3 signing endpoint for this B2 account");
        }

        string secret = context.Secrets.Get(FieldKeys.SecretKey)
            ?? throw StorageException.MissingSetting(FieldKeys.SecretKey);
        var configuration = new AmazonS3Config
        {
            ServiceURL = endpoint.AbsoluteUri,
            AuthenticationRegion = region,
            ForcePathStyle = true,
            DisableLogging = true,
            MaxErrorRetry = 0,
        };
        using var client = new AmazonS3Client(
            new BasicAWSCredentials(context.GetRequired(FieldKeys.AccessKeyId), secret), configuration);
        cancellationToken.ThrowIfCancellationRequested();
        string signed = await client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = provider.BucketName,
            Key = provider.Key(item),
            Verb = HttpVerb.GET,
            Expires = expires.UtcDateTime,
            Protocol = Protocol.HTTPS,
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(signed, UriKind.Absolute, out Uri? url)
            || url.Scheme != Uri.UriSchemeHttps
            || !string.Equals(url.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase)
            || !url.Query.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("a B2 exact-object S3 signature");
        }

        return new ShareLink
        {
            Url = url,
            Audience = ShareLinkAudience.Anyone,
            Role = ShareLinkRole.View,
            ExpiresUtc = expires,
        };
    }

    public Task RevokeShareLinkAsync(ItemId item, string? linkId, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("revoking a stateless S3 signature"));

    internal static bool TryRegion(Uri endpoint, out string region)
    {
        const string suffix = ".backblazeb2.com";
        string host = endpoint.Host;
        if (endpoint.Scheme == Uri.UriSchemeHttps && endpoint.IsDefaultPort
            && host.StartsWith("s3.", StringComparison.OrdinalIgnoreCase)
            && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && endpoint.AbsolutePath == "/" && string.IsNullOrEmpty(endpoint.Query))
        {
            region = host[3..^suffix.Length];
            return region.Length > 0 && region.All(character => char.IsLetterOrDigit(character) || character == '-');
        }

        region = string.Empty;
        return false;
    }

    private async Task<StorageItem> RequireFileAsync(ItemId item, CancellationToken cancellationToken)
    {
        StorageItem existing = await provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (existing.IsFolder)
        {
            throw StorageException.WrongItemType(item, ItemKind.File);
        }

        return existing;
    }
}
