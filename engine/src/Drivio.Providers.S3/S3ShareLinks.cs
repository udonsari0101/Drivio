using Amazon.S3;
using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Time-limited, read-only presigned GET links. S3 cannot list or individually revoke signatures after creation;
/// deleting the object or deactivating the signing credentials invalidates a link.
/// </summary>
internal sealed class S3ShareLinks(S3StorageProvider provider) : IShareLinkOperations
{
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);

    public ShareLinkSupport Support { get; } = new()
    {
        CreateLinks = true,
        Audiences = [ShareLinkAudience.Anyone],
        Roles = [ShareLinkRole.View],
        Expiration = true,
    };

    public async Task<ItemLinks> GetLinksAsync(ItemId item, CancellationToken cancellationToken)
    {
        S3Session session = provider.RequireSession();
        RequireFile(session, item);
        _ = await provider.HeadFileAsync(session, item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        return new ItemLinks();
    }

    public async Task<ShareLink> CreateShareLinkAsync(ItemId item, ShareLinkRequest? request, CancellationToken cancellationToken)
    {
        S3Session session = provider.RequireSession();
        RequireFile(session, item);
        request ??= new ShareLinkRequest();
        if (request.Audience is not (ShareLinkAudience.Default or ShareLinkAudience.Anyone)
            || request.Role is not (ShareLinkRole.Default or ShareLinkRole.View)
            || request.Password is not null)
        {
            throw StorageException.NotSupported("the requested S3 link options");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expires = request.ExpiresUtc ?? now.Add(DefaultLifetime);
        if (expires <= now || expires - now > MaxLifetime)
        {
            throw StorageException.NotSupported("an S3 link expiry outside the next seven days");
        }

        _ = await provider.HeadFileAsync(session, item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        cancellationToken.ThrowIfCancellationRequested();
        string signed = await session.Client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = session.Bucket,
            Key = session.Keys.ToKey(item),
            Verb = HttpVerb.GET,
            Expires = expires.UtcDateTime,
            Protocol = session.Target.ServiceUrl?.Scheme == Uri.UriSchemeHttp ? Protocol.HTTP : Protocol.HTTPS,
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(signed, UriKind.Absolute, out Uri? url))
        {
            throw StorageException.NotSupported("an S3 presigned link");
        }

        if (session.Settings.LegacySignature)
        {
            url = new S3LegacySignature(session.Settings.AccessKeyId, session.Settings.SecretKey, session.Bucket).PresignRead(url, expires);
        }
        else if (!url.Query.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("a Signature Version 4 presigned S3 link");
        }

        if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback)
        {
            throw StorageException.NotSupported("a presigned link over an unencrypted network");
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
        Task.FromException(StorageException.NotSupported("revoking a stateless presigned S3 link"));

    private static void RequireFile(S3Session session, ItemId item)
    {
        S3Keys.Validate(item, nameof(item));
        if (S3Keys.IsFolder(item))
        {
            throw StorageException.WrongItemType(item, ItemKind.File);
        }

        _ = session.Keys.ToKey(item);
    }
}
