using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>A listing page independent of the S3 ListObjects protocol version.</summary>
internal sealed record S3ListPage(
    IReadOnlyList<S3Object> Objects,
    IReadOnlyList<string> Prefixes,
    bool IsTruncated,
    string? NextToken)
{
    /// <summary>How many objects or common prefixes the server returned.</summary>
    public int KeyCount => Objects.Count + Prefixes.Count;
}

/// <summary>
/// Uses ListObjectsV2 on current servers and falls back to ListObjects on endpoints that explicitly reject V2.
/// The V1 marker is the last key when a server omits NextMarker without a delimiter, per the S3 protocol.
/// </summary>
internal static class S3Listing
{
    public static async Task<S3ListPage> ListAsync(
        S3Caller caller,
        S3Session session,
        string operation,
        string prefix,
        string? delimiter,
        int maxKeys,
        string? token,
        CancellationToken cancellationToken,
        ItemId? item = null,
        S3ErrorContext errorContext = S3ErrorContext.Item)
    {
        if (!session.ListV2Unsupported)
        {
            try
            {
                ListObjectsV2Response response = await caller.CallAsync(
                    session,
                    operation,
                    (client, watch) => client.ListObjectsV2Async(new ListObjectsV2Request
                    {
                        BucketName = session.Bucket,
                        Prefix = prefix,
                        Delimiter = delimiter,
                        MaxKeys = maxKeys,
                        ContinuationToken = token,
                    }, watch.Token),
                    cancellationToken,
                    item,
                    errorContext).ConfigureAwait(false);
                return new S3ListPage(
                    response.S3Objects ?? [],
                    response.CommonPrefixes ?? [],
                    response.IsTruncated == true,
                    response.NextContinuationToken);
            }
            catch (StorageException exception) when (!session.Settings.DirectoryBucket
                && exception.Kind == StorageErrorKind.NotSupported && token is null)
            {
                session.ListV2Unsupported = true;
            }
        }

        ListObjectsResponse old = await caller.CallAsync(
            session,
            operation,
            (client, watch) => client.ListObjectsAsync(new ListObjectsRequest
            {
                BucketName = session.Bucket,
                Prefix = prefix,
                Delimiter = delimiter,
                MaxKeys = maxKeys,
                Marker = token,
            }, watch.Token),
            cancellationToken,
            item,
            errorContext).ConfigureAwait(false);
        IReadOnlyList<S3Object> objects = old.S3Objects ?? [];
        IReadOnlyList<string> prefixes = old.CommonPrefixes ?? [];
        string? next = old.IsTruncated == true ? old.NextMarker : null;
        if (old.IsTruncated == true && string.IsNullOrEmpty(next))
        {
            // NextMarker is optional without a delimiter. A prefix may be the last returned entry with one.
            next = objects.Select(entry => entry.Key).Concat(prefixes).Max(StringComparer.Ordinal);
        }

        if (old.IsTruncated == true && (string.IsNullOrEmpty(next) || string.Equals(next, token, StringComparison.Ordinal)))
        {
            throw new StorageException(StorageErrorKind.Transient, "The S3 listing did not provide a usable next marker.")
            {
                ItemId = item,
            };
        }

        return new S3ListPage(objects, prefixes, old.IsTruncated == true, next);
    }
}
