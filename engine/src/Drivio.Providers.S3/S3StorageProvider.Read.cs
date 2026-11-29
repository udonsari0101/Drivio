using System.Globalization;
using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

internal sealed partial class S3StorageProvider
{
    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        S3Keys.Validate(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        S3Session session = RequireSession();
        if (S3Keys.IsFolder(file))
        {
            return Task.FromException<Stream>(StorageException.WrongItemType(file, ItemKind.File));
        }

        return OpenObjectAsync(session, file, versionId: null, offset, length, options?.IfVersion, cancellationToken);
    }

    /// <summary>Opens a byte range of an object (or of one of its versions) as a stream.</summary>
    internal async Task<Stream> OpenObjectAsync(
        S3Session session,
        ItemId file,
        string? versionId,
        long offset,
        long? length,
        string? ifVersion,
        CancellationToken cancellationToken)
    {
        string key = session.Keys.ToKey(file);
        if (length == 0)
        {
            // Nothing to transfer, but the item must still exist (and match the version).
            GetObjectMetadataResponse head = await HeadAsync(session, file, cancellationToken, versionId).ConfigureAwait(false)
                ?? throw StorageException.NotFound(file);
            if (ifVersion is not null && !string.Equals(S3Keys.NormalizeETag(head.ETag), S3Keys.NormalizeETag(ifVersion), StringComparison.Ordinal))
            {
                throw StorageException.Conflict(file, "the version no longer matches");
            }

            return Stream.Null;
        }

        var request = new GetObjectRequest { BucketName = session.Bucket, Key = key, VersionId = versionId };
        if (offset > 0 || length is not null)
        {
            request.ByteRange = length is { } count
                ? new ByteRange(offset, offset + count - 1)
                : new ByteRange(string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-"));
        }

        if (ifVersion is not null)
        {
            request.EtagToMatch = S3Keys.QuoteETag(S3Keys.NormalizeETag(ifVersion)!);
        }

        S3Log.Request(_logger, "Get", key);
        try
        {
            GetObjectResponse response = await CallAsync(
                session,
                "Reading an object",
                (client, watch) => client.GetObjectAsync(request, watch.Token),
                cancellationToken,
                file).ConfigureAwait(false);
            long? expected = response.ContentLength >= 0 ? response.ContentLength : null;
            return new DownloadStream(response, session.Settings.RequestTimeout, _clock, expected);
        }
        catch (StorageException exception) when (S3Errors.GetErrorCode(exception) == "InvalidRange" || S3Errors.GetStatus(exception) == 416)
        {
            // The range starts at or after the end of the object: an empty stream, as the contract asks.
            if (ifVersion is not null)
            {
                GetObjectMetadataResponse? head = await HeadAsync(session, file, cancellationToken, versionId).ConfigureAwait(false);
                if (head is not null && !string.Equals(S3Keys.NormalizeETag(head.ETag), S3Keys.NormalizeETag(ifVersion), StringComparison.Ordinal))
                {
                    throw StorageException.Conflict(file, "the version no longer matches");
                }
            }

            return Stream.Null;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw StorageException.Conflict(file, "the version no longer matches", exception);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.ContentUnavailable)
        {
            throw StorageException.ContentUnavailable(file, "the object sits in an archive storage class and must be restored first", exception);
        }
    }
}
