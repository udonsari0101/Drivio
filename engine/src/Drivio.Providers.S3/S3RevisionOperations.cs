using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// Object versions as revisions, offered when versioning is (or was) enabled on the bucket: list, download,
/// roll back (the old version is copied over the current one, which becomes a version itself), delete one
/// version, and delete every earlier version.
/// </summary>
internal sealed class S3RevisionOperations : IRevisionOperations
{
    private const string TokenPrefix = "s3v:";
    private readonly S3StorageProvider _provider;

    public S3RevisionOperations(S3StorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Delete | RevisionActions.DeleteAll | RevisionActions.Restore | RevisionActions.Download,
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        S3Session session = RequireFile(item);
        string key = session.Keys.ToKey(item);
        (string? keyMarker, string? versionMarker) = DecodeToken(continuationToken, item);
        bool any = continuationToken is not null;

        while (true)
        {
            (string? currentKey, string? currentVersion) = (keyMarker, versionMarker);
            ListVersionsResponse response = await _provider.CallAsync(
                session,
                "Listing versions",
                (client, watch) => client.ListVersionsAsync(
                    new ListVersionsRequest
                    {
                        BucketName = session.Bucket,
                        Prefix = key,
                        KeyMarker = currentKey,
                        VersionIdMarker = currentVersion,
                        MaxKeys = S3Constants.MaxKeysPerRequest,
                    },
                    watch.Token),
                cancellationToken,
                item).ConfigureAwait(false);

            var revisions = new List<Revision>();
            bool otherKeyReached = false;
            foreach (S3ObjectVersion version in response.Versions ?? [])
            {
                if (!string.Equals(version.Key, key, StringComparison.Ordinal))
                {
                    // Versions come key by key; once another key shows up, this key's history is complete.
                    otherKeyReached = string.CompareOrdinal(version.Key, key) > 0;
                    if (otherKeyReached)
                    {
                        break;
                    }

                    continue;
                }

                revisions.Add(ToRevision(version));
            }

            any |= revisions.Count > 0;
            bool more = !otherKeyReached && response.IsTruncated == true && !string.IsNullOrEmpty(response.NextKeyMarker);
            if (!any && !more)
            {
                throw StorageException.NotFound(item);
            }

            string? next = more ? EncodeToken(response.NextKeyMarker!, response.NextVersionIdMarker) : null;
            yield return new RevisionPage(revisions, next);
            if (next is null)
            {
                yield break;
            }

            (keyMarker, versionMarker) = (response.NextKeyMarker, response.NextVersionIdMarker);
        }
    }

    /// <inheritdoc />
    public Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        S3Session session = RequireFile(item);
        return _provider.OpenObjectAsync(session, item, revisionId, offset, length, ifVersion: null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        S3Session session = RequireFile(item);
        GetObjectMetadataResponse version = await HeadVersionAsync(session, item, revisionId, cancellationToken).ConfigureAwait(false);
        string? etag = await _provider.CopyObjectAsync(session, item, version, item, replace: null, revisionId, cancellationToken).ConfigureAwait(false);
        StorageItem restored = _provider.FileItem(session, version, item);
        return restored with { Version = etag ?? restored.Version, ContentVersion = etag ?? restored.ContentVersion };
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        S3Session session = RequireFile(item);
        string key = session.Keys.ToKey(item);
        Revision? target = await FindAsync(session, item, revisionId, cancellationToken).ConfigureAwait(false) ?? throw new StorageException(
            StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        if (target.IsCurrent)
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await _provider.CallAsync(
            session,
            "Deleting a version",
            (client, watch) => client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = session.Bucket, Key = key, VersionId = revisionId }, watch.Token),
            cancellationToken,
            item).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        S3Session session = RequireFile(item);
        string key = session.Keys.ToKey(item);
        var earlier = new List<string>();
        await foreach (RevisionPage page in ListRevisionsAsync(item, null, cancellationToken).ConfigureAwait(false))
        {
            earlier.AddRange(page.Revisions.Where(revision => !revision.IsCurrent).Select(revision => revision.Id));
        }

        foreach (string[] batch in earlier.Chunk(S3Constants.MaxKeysPerRequest))
        {
            if (!session.BatchDeleteUnsupported && batch.Length > 1)
            {
                try
                {
                    DeleteObjectsResponse response = await _provider.CallAsync(
                        session,
                        "Deleting versions",
                        (client, watch) => client.DeleteObjectsAsync(
                            new DeleteObjectsRequest
                            {
                                BucketName = session.Bucket,
                                Quiet = true,
                                Objects = [.. batch.Select(id => new KeyVersion { Key = key, VersionId = id })],
                            },
                            watch.Token),
                        cancellationToken,
                        item).ConfigureAwait(false);
                    if (response.DeleteErrors is { Count: > 0 } errors && errors.FirstOrDefault(error => error.Code is not "NoSuchVersion" and not "NoSuchKey") is { } failure)
                    {
                        throw new StorageException(StorageErrorKind.Unknown, "Deleting versions failed.") { ItemId = item, ProviderCode = failure.Code, ProviderMessage = failure.Message };
                    }

                    continue;
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotSupported || exception.ProviderCode is "MissingContentMD5" or "InvalidRequest")
                {
                    session.BatchDeleteUnsupported = true;
                    S3Log.BatchDeleteUnsupported(_provider.Logger, exception.ProviderCode ?? exception.Kind.ToString());
                }
            }

            foreach (string id in batch)
            {
                await _provider.CallAsync(
                    session,
                    "Deleting a version",
                    (client, watch) => client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = session.Bucket, Key = key, VersionId = id }, watch.Token),
                    cancellationToken,
                    item).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported(actionKey));

    private S3Session RequireFile(ItemId item)
    {
        S3Keys.Validate(item, nameof(item));
        S3Session session = _provider.RequireSession();
        if (S3Keys.IsFolder(item))
        {
            throw StorageException.NotSupported("versions of folders");
        }

        return session;
    }

    private async Task<GetObjectMetadataResponse> HeadVersionAsync(S3Session session, ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        try
        {
            return await _provider.HeadAsync(session, item, cancellationToken, revisionId).ConfigureAwait(false)
                ?? throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotSupported)
        {
            // A delete marker has no content to restore.
            throw new StorageException(StorageErrorKind.NotSupported, "A deletion marker cannot be restored or downloaded.", exception) { ItemId = item };
        }
    }

    private async Task<Revision?> FindAsync(S3Session session, ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        await foreach (RevisionPage page in ListRevisionsAsync(item, null, cancellationToken).ConfigureAwait(false))
        {
            foreach (Revision revision in page.Revisions)
            {
                if (string.Equals(revision.Id, revisionId, StringComparison.Ordinal))
                {
                    return revision;
                }
            }
        }

        return null;
    }

    private static Revision ToRevision(S3ObjectVersion version)
    {
        bool deleted = version.IsDeleteMarker == true;
        bool current = version.IsLatest == true && !deleted;
        RevisionActions actions = deleted
            ? RevisionActions.Delete
            : current
                ? RevisionActions.Download
                : RevisionActions.Delete | RevisionActions.Restore | RevisionActions.Download;
        return new Revision
        {
            Id = version.VersionId ?? "null",
            ModifiedUtc = S3StorageProvider.ToUtc(version.LastModified),
            Size = deleted ? null : version.Size,
            Version = S3Keys.NormalizeETag(version.ETag),
            Author = version.Owner?.DisplayName,
            State = deleted ? RevisionState.Deleted : current ? RevisionState.Current : RevisionState.None,
            Actions = actions,
        };
    }

    private static string EncodeToken(string keyMarker, string? versionMarker) =>
        TokenPrefix + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(keyMarker + "\n" + versionMarker));

    private static (string? KeyMarker, string? VersionMarker) DecodeToken(string? token, ItemId item)
    {
        if (token is null)
        {
            return (null, null);
        }

        try
        {
            if (token.StartsWith(TokenPrefix, StringComparison.Ordinal))
            {
                string text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token.AsSpan(TokenPrefix.Length)));
                int separator = text.IndexOf('\n', StringComparison.Ordinal);
                if (separator > 0)
                {
                    string version = text[(separator + 1)..];
                    return (text[..separator], version.Length == 0 ? null : version);
                }
            }
        }
        catch (FormatException)
        {
            // Falls through to the conflict below.
        }

        throw new StorageException(StorageErrorKind.Conflict, "The version listing token is not usable; start again from the newest version.") { ItemId = item };
    }
}
