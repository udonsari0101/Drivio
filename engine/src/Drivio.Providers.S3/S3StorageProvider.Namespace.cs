using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Amazon.S3;
using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>The metadata a copy writes instead of the source's (<c>REPLACE</c> directive).</summary>
/// <param name="Write">Content type and kept modification time.</param>
/// <param name="Source">The source's metadata, whose other user entries and headers are carried over.</param>
internal sealed record S3CopyMetadata(S3ObjectWrite Write, GetObjectMetadataResponse Source);

internal sealed partial class S3StorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        S3Keys.Validate(item, nameof(item));
        S3Keys.Validate(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        S3Session session = RequireSession();
        options ??= MoveOptions.Default;
        TransferPlan plan = await PlanTransferAsync(session, item, newParent, newName, options.Conflict, options.IfVersion, sourceVersionId: null, cancellationToken)
            .ConfigureAwait(false);
        if (plan.Unchanged)
        {
            return plan.Source;
        }

        StorageItem moved = await MoveResolvedAsync(session, plan, progress: null, cancellationToken).ConfigureAwait(false);
        return moved;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        S3Keys.Validate(item, nameof(item));
        S3Keys.Validate(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        S3Session session = RequireSession();
        options ??= CopyOptions.Default;
        string? versionId = session.Versioned ? options.SourceRevisionId : null;
        if (versionId is not null && S3Keys.IsFolder(item))
        {
            throw StorageException.NotSupported("copying an earlier version of a folder");
        }

        TransferPlan plan = await PlanTransferAsync(session, item, newParent, newName, options.Conflict, ifVersion: null, versionId, cancellationToken)
            .ConfigureAwait(false);
        if (plan.Unchanged)
        {
            // A copy onto the item itself: the name is taken by the source.
            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                    return plan.Source;
                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(session, newParent, newName, S3Keys.IsFolder(item), cancellationToken).ConfigureAwait(false);
                    plan = plan with { Destination = S3Keys.Child(newParent, free, S3Keys.IsFolder(item)), Unchanged = false };
                    break;
                default:
                    throw StorageException.AlreadyExists(newParent, newName);
            }
        }

        return await CopyResolvedAsync(session, plan, progress: null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        S3Keys.Validate(item, nameof(item));
        S3Session session = RequireSession();
        options ??= DeleteOptions.Default;
        if (S3Keys.IsRoot(item))
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("moving items to a trash");
        }

        if (!S3Keys.IsFolder(item))
        {
            if (options.IfVersion is not null)
            {
                GetObjectMetadataResponse? head = await HeadAsync(session, item, cancellationToken).ConfigureAwait(false);
                if (head is null)
                {
                    return;
                }

                CheckVersion(item, head, options.IfVersion);
            }

            await DeleteKeyAsync(session, session.Keys.ToKey(item), item, cancellationToken).ConfigureAwait(false);
            await KeepFolderAsync(session, S3Keys.ParentOf(item), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!options.Recursive)
        {
            if (await HasChildrenAsync(session, item, cancellationToken).ConfigureAwait(false))
            {
                throw StorageException.NotEmpty(item);
            }

            await DeleteKeyAsync(session, session.Keys.ToKey(item), item, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            List<string> keys = [];
            await foreach (S3Object entry in EnumerateTreeAsync(session, item, cancellationToken).ConfigureAwait(false))
            {
                keys.Add(entry.Key);
            }

            await DeleteKeysAsync(session, keys, null, cancellationToken).ConfigureAwait(false);
        }

        await KeepFolderAsync(session, S3Keys.ParentOf(item), cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Planning

    /// <summary>A checked copy or move: source, destination and what the destination replaces.</summary>
    internal sealed record TransferPlan(StorageItem Source, ItemId Destination, GetObjectMetadataResponse? SourceHead, string? SourceVersionId, bool Unchanged);

    /// <summary>
    /// Checks a copy or move and resolves its destination: source and destination folder exist, the
    /// destination is not inside the source, the name is valid, and the conflict rule is applied.
    /// </summary>
    internal async Task<TransferPlan> PlanTransferAsync(
        S3Session session,
        ItemId item,
        ItemId newParent,
        string newName,
        ConflictPolicy conflict,
        string? ifVersion,
        string? sourceVersionId,
        CancellationToken cancellationToken)
    {
        if (S3Keys.IsRoot(item))
        {
            throw StorageException.AccessDenied("moving or copying the root folder", item);
        }

        if (!S3Keys.IsFolder(newParent))
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        bool isFolder = S3Keys.IsFolder(item);
        session.Keys.CheckNewName(newParent, newName, isFolder);
        ItemId destination = S3Keys.Child(newParent, newName, isFolder);
        if (isFolder && S3Keys.IsSelfOrBelow(item, newParent))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
        }

        // The source.
        GetObjectMetadataResponse? head = null;
        StorageItem source;
        if (isFolder)
        {
            source = await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }
        else
        {
            head = await HeadAsync(session, item, cancellationToken, sourceVersionId).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            CheckVersion(item, head, ifVersion);
            source = FileItem(session, head, item);
        }

        if (destination == item && sourceVersionId is null)
        {
            return new TransferPlan(source, destination, head, sourceVersionId, Unchanged: true);
        }

        // The destination folder and what already carries the new name.
        Task<bool> parentExists = FolderExistsAsync(session, newParent, cancellationToken);
        Task<StorageItem?> folderThere = ProbeFolderAsync(session, S3Keys.Child(newParent, newName, isFolder: true), cancellationToken);
        Task<GetObjectMetadataResponse?> fileThere = HeadAsync(session, S3Keys.Child(newParent, newName, isFolder: false), cancellationToken);
        await Task.WhenAll(parentExists, folderThere, fileThere).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(newParent);
        }

        bool folderTaken = await folderThere.ConfigureAwait(false) is not null && S3Keys.Child(newParent, newName, isFolder: true) != item;
        bool fileTaken = await fileThere.ConfigureAwait(false) is not null && S3Keys.Child(newParent, newName, isFolder: false) != item;
        if (folderTaken || fileTaken)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);

                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(session, newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                    destination = S3Keys.Child(newParent, free, isFolder);
                    break;

                default:
                    if (isFolder || folderTaken)
                    {
                        // Replacing a folder, or replacing something with a folder, is not a replace.
                        throw StorageException.WrongItemType(folderTaken ? S3Keys.Child(newParent, newName, isFolder: true) : item, isFolder ? ItemKind.File : ItemKind.Folder);
                    }

                    break;
            }
        }

        return new TransferPlan(source, destination, head, sourceVersionId, Unchanged: false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Execution

    /// <summary>Counts what a tree operation did, for bulk progress.</summary>
    internal sealed class TreeProgress
    {
        private long _items;
        private long _bytes;

        public TreeProgress(Action<long, long>? onChange) => OnChange = onChange;

        public Action<long, long>? OnChange { get; }

        public void Add(long items, long bytes)
        {
            long totalItems = Interlocked.Add(ref _items, items);
            long totalBytes = Interlocked.Add(ref _bytes, bytes);
            OnChange?.Invoke(totalItems, totalBytes);
        }
    }

    internal async Task<StorageItem> MoveResolvedAsync(S3Session session, TransferPlan plan, TreeProgress? progress, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        if (!S3Keys.IsFolder(item))
        {
            string? etag = null;
            bool renamed = false;
            if (session.Settings.DirectoryBucket)
            {
                renamed = await TryRenameObjectAsync(session, item, destination, cancellationToken).ConfigureAwait(false);
            }

            if (!renamed)
            {
                etag = await CopyObjectAsync(session, item, plan.SourceHead, destination, replace: null, sourceVersionId: null, cancellationToken)
                    .ConfigureAwait(false);
                await DeleteKeyAsync(session, session.Keys.ToKey(item), item, cancellationToken).ConfigureAwait(false);
            }

            progress?.Add(1, plan.Source.Size ?? 0);
            await KeepFolderAsync(session, S3Keys.ParentOf(item), cancellationToken).ConfigureAwait(false);
            return Relocated(plan.Source, destination, etag);
        }

        List<S3Object> objects = await CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        string sourcePrefix = session.Keys.ToKey(item);
        string destinationPrefix = session.Keys.ToKey(destination);
        var copied = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = S3Constants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                string target = destinationPrefix + entry.Key[sourcePrefix.Length..];
                await CopyKeyAsync(session, entry.Key, entry.Size ?? 0, target, item, token).ConfigureAwait(false);
                copied.Add(entry.Key);
                progress?.Add(1, entry.Size ?? 0);
            }).ConfigureAwait(false);

        await DeleteKeysAsync(session, [.. copied], null, cancellationToken).ConfigureAwait(false);
        await KeepFolderAsync(session, S3Keys.ParentOf(item), cancellationToken).ConfigureAwait(false);
        return plan.Source with
        {
            Id = destination,
            ParentId = S3Keys.ParentOf(destination),
            Name = S3Keys.NameOf(destination),
        };
    }

    internal async Task<StorageItem> CopyResolvedAsync(S3Session session, TransferPlan plan, TreeProgress? progress, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        if (!S3Keys.IsFolder(item))
        {
            string? etag = await CopyObjectAsync(session, item, plan.SourceHead, destination, replace: null, plan.SourceVersionId, cancellationToken)
                .ConfigureAwait(false);
            progress?.Add(1, plan.Source.Size ?? 0);
            return Relocated(plan.Source, destination, etag) with { ModifiedUtc = plan.Source.ModifiedUtc };
        }

        List<S3Object> objects = await CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        string sourcePrefix = session.Keys.ToKey(item);
        string destinationPrefix = session.Keys.ToKey(destination);
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = S3Constants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                await CopyKeyAsync(session, entry.Key, entry.Size ?? 0, destinationPrefix + entry.Key[sourcePrefix.Length..], item, token).ConfigureAwait(false);
                progress?.Add(1, entry.Size ?? 0);
            }).ConfigureAwait(false);

        return StorageItem.Folder(destination, S3Keys.NameOf(destination), S3Keys.ParentOf(destination), Now());
    }

    private StorageItem Relocated(StorageItem source, ItemId destination, string? etag) => source with
    {
        Id = destination,
        ParentId = S3Keys.ParentOf(destination),
        Name = S3Keys.NameOf(destination),
        Version = etag ?? source.Version,
        ContentVersion = etag ?? source.ContentVersion,
        Hashes = S3Keys.Md5FromETag(etag) is { } md5 ? [md5] : source.Hashes,
    };

    /// <summary>Renames an object of a directory bucket in one request; <c>false</c> when the server does not offer it.</summary>
    private async Task<bool> TryRenameObjectAsync(S3Session session, ItemId item, ItemId destination, CancellationToken cancellationToken)
    {
        string sourceKey = session.Keys.ToKey(item);
        string destinationKey = session.Keys.ToKey(destination);
        try
        {
            await CallAsync(
                session,
                "Renaming an object",
                (client, watch) => client.RenameObjectAsync(
                    new RenameObjectRequest { BucketName = session.Bucket, Key = destinationKey, RenameSource = sourceKey },
                    watch.Token),
                cancellationToken,
                item).ConfigureAwait(false);
            return true;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotSupported)
        {
            return false;
        }
    }

    /// <summary>Copies one object of a tree, keeping its metadata.</summary>
    private Task<string?> CopyKeyAsync(S3Session session, string sourceKey, long size, string destinationKey, ItemId item, CancellationToken cancellationToken) =>
        CopyObjectCoreAsync(session, sourceKey, sourceVersionId: null, size, destinationKey, replace: null, ifMatch: null, item, cancellationToken);

    /// <summary>
    /// Copies an object on the server, in one request up to the single-copy limit and part by part above
    /// it. Returns the copy's entity tag.
    /// </summary>
    internal Task<string?> CopyObjectAsync(
        S3Session session,
        ItemId source,
        GetObjectMetadataResponse? sourceHead,
        ItemId destination,
        S3ObjectWrite? replace,
        string? sourceVersionId,
        CancellationToken cancellationToken)
    {
        if (sourceHead is null)
        {
            return CopyWithHeadAsync();
        }

        return CopyObjectCoreAsync(
            session,
            session.Keys.ToKey(source),
            sourceVersionId,
            sourceHead.ContentLength,
            session.Keys.ToKey(destination),
            replace is null ? null : new S3CopyMetadata(replace, sourceHead),
            ifMatch: replace is null ? null : sourceHead.ETag,
            source,
            cancellationToken);

        async Task<string?> CopyWithHeadAsync()
        {
            GetObjectMetadataResponse head = await HeadAsync(session, source, cancellationToken, sourceVersionId).ConfigureAwait(false)
                ?? throw StorageException.NotFound(source);
            return await CopyObjectAsync(session, source, head, destination, replace, sourceVersionId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> CopyObjectCoreAsync(
        S3Session session,
        string sourceKey,
        string? sourceVersionId,
        long size,
        string destinationKey,
        S3CopyMetadata? replace,
        string? ifMatch,
        ItemId item,
        CancellationToken cancellationToken)
    {
        S3Log.Request(_logger, "Copy", sourceKey + " -> " + destinationKey);
        if (size <= session.MaxSingleCopySize)
        {
            CopyObjectResponse response = await CallAsync(
                session,
                "Copying an object",
                (client, watch) =>
                {
                    var request = new CopyObjectRequest
                    {
                        SourceBucket = session.Bucket,
                        SourceKey = sourceKey,
                        SourceVersionId = sourceVersionId,
                        DestinationBucket = session.Bucket,
                        DestinationKey = destinationKey,
                        ETagToMatch = ifMatch,
                    };

                    if (replace is not null)
                    {
                        request.MetadataDirective = S3MetadataDirective.REPLACE;
                        request.ContentType = replace.Write.ContentType;
                        CarryOver(replace, request.Metadata, request.Headers, session.IsBackblazeB2);
                        if (replace.Source.StorageClass is { } storageClass && !string.Equals(storageClass.Value, "STANDARD", StringComparison.Ordinal))
                        {
                            request.StorageClass = storageClass;
                        }
                    }

                    return client.CopyObjectAsync(request, watch.Token);
                },
                cancellationToken,
                item).ConfigureAwait(false);
            return S3Keys.NormalizeETag(response.ETag);
        }

        return await MultipartCopyAsync(session, sourceKey, sourceVersionId, size, destinationKey, replace, ifMatch, item, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> MultipartCopyAsync(
        S3Session session,
        string sourceKey,
        string? sourceVersionId,
        long size,
        string destinationKey,
        S3CopyMetadata? replace,
        string? ifMatch,
        ItemId item,
        CancellationToken cancellationToken)
    {
        // A copy made part by part does not carry the source's metadata over by itself.
        GetObjectMetadataResponse source = replace?.Source
            ?? await CallAsync(
                session,
                "Reading object metadata",
                (client, watch) => client.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = session.Bucket, Key = sourceKey, VersionId = sourceVersionId },
                    watch.Token),
                cancellationToken,
                item).ConfigureAwait(false);
        S3CopyMetadata metadata = replace ?? new S3CopyMetadata(
            new S3ObjectWrite(source.Headers.ContentType, ReadModifiedTime(source.Metadata, session.IsBackblazeB2)), source);
        string etagToMatch = ifMatch ?? source.ETag;

        long partSize = Math.Min(S3Constants.CopyPartSize, session.MaxSingleCopySize);
        long needed = ((size - 1) / S3Constants.MaxParts) + 1;
        partSize = Math.Clamp(Math.Max(partSize, needed), session.MinPartSize, S3Constants.MaxPartSize);
        int count = (int)(((size - 1) / partSize) + 1);

        InitiateMultipartUploadResponse started = await CallAsync(
            session,
            "Starting a multipart copy",
            (client, watch) =>
            {
                var request = new InitiateMultipartUploadRequest { BucketName = session.Bucket, Key = destinationKey, ContentType = metadata.Write.ContentType };
                CarryOver(metadata, request.Metadata, request.Headers, session.IsBackblazeB2);
                if (metadata.Source.StorageClass is { } storageClass && !string.Equals(storageClass.Value, "STANDARD", StringComparison.Ordinal))
                {
                    request.StorageClass = storageClass;
                }

                return client.InitiateMultipartUploadAsync(request, watch.Token);
            },
            cancellationToken,
            item).ConfigureAwait(false);

        string uploadId = started.UploadId;
        ItemId destination = session.Keys.FromKey(destinationKey, isFolder: false) ?? item;
        try
        {
            TrackMultipart(session, destination, uploadId);
        }
        catch
        {
            await AbortMultipartAsync(session, destination, uploadId).ConfigureAwait(false);
            throw;
        }

        var etags = new ConcurrentDictionary<int, string>();
        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(1, count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Info.Limits.MaxParallelParts), CancellationToken = cancellationToken },
                async (number, token) =>
                {
                    long first = (number - 1) * partSize;
                    long last = Math.Min(size, first + partSize) - 1;
                    CopyPartResponse part = await CallAsync(
                        session,
                        "Copying a part",
                        (client, watch) => client.CopyPartAsync(
                            new CopyPartRequest
                            {
                                SourceBucket = session.Bucket,
                                SourceKey = sourceKey,
                                SourceVersionId = sourceVersionId,
                                DestinationBucket = session.Bucket,
                                DestinationKey = destinationKey,
                                UploadId = uploadId,
                                PartNumber = number,
                                FirstByte = first,
                                LastByte = last,
                                ETagToMatch = etagToMatch is null ? null : [etagToMatch],
                            },
                            watch.Token),
                        token,
                        item,
                        S3ErrorContext.UploadSession).ConfigureAwait(false);
                    etags[number] = part.ETag;
                }).ConfigureAwait(false);

            return await CompleteMultipartAsync(session, destination, uploadId, etags, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await AbortMultipartAsync(session, destination, uploadId).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Copies the user metadata and the content headers of the source, with the new content type and modification time.</summary>
    private static void CarryOver(S3CopyMetadata metadata, MetadataCollection target, HeadersCollection headers, bool isBackblazeB2)
    {
        GetObjectMetadataResponse source = metadata.Source;
        foreach (string key in source.Metadata.Keys)
        {
            string bare = key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase) ? key["x-amz-meta-".Length..] : key;
            if (!string.Equals(bare, S3Constants.ModifiedTimeMetadata, StringComparison.OrdinalIgnoreCase)
                && !(isBackblazeB2 && string.Equals(bare, S3Constants.B2ModifiedTimeMetadata, StringComparison.OrdinalIgnoreCase)))
            {
                target.Add(bare, source.Metadata[key]);
            }
        }

        metadata.Write.Apply(target, isBackblazeB2);
        if (!string.IsNullOrEmpty(source.Headers.CacheControl))
        {
            headers.CacheControl = source.Headers.CacheControl;
        }

        if (!string.IsNullOrEmpty(source.Headers.ContentDisposition))
        {
            headers.ContentDisposition = source.Headers.ContentDisposition;
        }

        if (!string.IsNullOrEmpty(source.Headers.ContentEncoding))
        {
            headers.ContentEncoding = source.Headers.ContentEncoding;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Trees and deletes

    /// <summary>Every object below a folder's prefix (its marker included), in key order.</summary>
    internal async IAsyncEnumerable<S3Object> EnumerateTreeAsync(S3Session session, ItemId folder, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string prefix = session.Keys.ToKey(folder);
        string? token = null;
        do
        {
            string? current = token;
            S3ListPage response = await S3Listing.ListAsync(
                _caller,
                session,
                "Listing a folder tree",
                prefix,
                null,
                S3Constants.MaxKeysPerRequest,
                current,
                cancellationToken,
                folder).ConfigureAwait(false);

            if (response.Objects is { } objects)
            {
                foreach (S3Object entry in objects)
                {
                    if (entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        yield return entry;
                    }
                }
            }

            token = response.IsTruncated && !string.IsNullOrEmpty(response.NextToken) ? response.NextToken : null;
        }
        while (token is not null);
    }

    internal async Task<List<S3Object>> CollectTreeAsync(S3Session session, ItemId folder, CancellationToken cancellationToken)
    {
        var objects = new List<S3Object>();
        await foreach (S3Object entry in EnumerateTreeAsync(session, folder, cancellationToken).ConfigureAwait(false))
        {
            objects.Add(entry);
        }

        return objects;
    }

    /// <summary>Deletes one object; an object that does not exist counts as deleted.</summary>
    internal async Task DeleteKeyAsync(S3Session session, string key, ItemId item, CancellationToken cancellationToken)
    {
        S3Log.Request(_logger, "Delete", key);
        try
        {
            await CallAsync(
                session,
                "Deleting an object",
                (client, watch) => client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = session.Bucket, Key = key }, watch.Token),
                cancellationToken,
                item).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && !S3Errors.IsNoSuchBucket(exception))
        {
            // Deleting something that no longer exists succeeds.
        }
    }

    /// <summary>
    /// Deletes many objects: in batches of up to 1,000 with the multi-object delete, or one by one (several
    /// at a time) on servers that turned out not to offer it. Reports the number of deleted objects.
    /// </summary>
    internal async Task DeleteKeysAsync(S3Session session, IReadOnlyList<string> keys, Action<int>? deleted, CancellationToken cancellationToken)
    {
        for (int start = 0; start < keys.Count; start += S3Constants.MaxKeysPerRequest)
        {
            List<string> batch = [.. keys.Skip(start).Take(S3Constants.MaxKeysPerRequest)];
            if (!session.BatchDeleteUnsupported && batch.Count > 1)
            {
                try
                {
                    await DeleteBatchAsync(session, batch, cancellationToken).ConfigureAwait(false);
                    deleted?.Invoke(batch.Count);
                    continue;
                }
                catch (StorageException exception) when (IsBatchDeleteRefused(exception))
                {
                    session.BatchDeleteUnsupported = true;
                    S3Log.BatchDeleteUnsupported(_logger, exception.ProviderCode ?? exception.Kind.ToString());
                }
            }

            await Parallel.ForEachAsync(
                batch,
                new ParallelOptions { MaxDegreeOfParallelism = S3Constants.TreeParallelism, CancellationToken = cancellationToken },
                async (key, token) =>
                {
                    await DeleteKeyAsync(session, key, session.Keys.FromKey(key, key.EndsWith('/')) ?? S3Keys.RootId, token).ConfigureAwait(false);
                    deleted?.Invoke(1);
                }).ConfigureAwait(false);
        }
    }

    private async Task DeleteBatchAsync(S3Session session, List<string> batch, CancellationToken cancellationToken)
    {
        DeleteObjectsResponse response;
        try
        {
            response = await CallAsync(
                session,
                "Deleting objects",
                async (client, watch) =>
                {
                    try
                    {
                        return await client.DeleteObjectsAsync(
                            new DeleteObjectsRequest
                            {
                                BucketName = session.Bucket,
                                Quiet = true,
                                Objects = [.. batch.Select(key => new KeyVersion { Key = key })],
                            },
                            watch.Token).ConfigureAwait(false);
                    }
                    catch (DeleteObjectsException partial)
                    {
                        return partial.Response;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && !S3Errors.IsNoSuchBucket(exception))
        {
            return;
        }

        if (response.DeleteErrors is { Count: > 0 } errors)
        {
            DeleteError? failure = errors.FirstOrDefault(error => !string.Equals(error.Code, "NoSuchKey", StringComparison.Ordinal));
            if (failure is not null)
            {
                ItemId item = session.Keys.FromKey(failure.Key, failure.Key.EndsWith('/')) ?? S3Keys.RootId;
                throw new StorageException(
                    failure.Code is "AccessDenied" ? StorageErrorKind.AccessDenied : failure.Code is "InternalError" or "SlowDown" ? StorageErrorKind.Transient : StorageErrorKind.Unknown,
                    $"Deleting objects failed for {errors.Count} of {batch.Count} objects.")
                {
                    ItemId = item,
                    ProviderCode = failure.Code,
                    ProviderMessage = failure.Message,
                };
            }
        }
    }

    internal static bool IsBatchDeleteRefused(StorageException exception) =>
        exception.Kind == StorageErrorKind.NotSupported
        || exception.ProviderCode is "MissingContentMD5" or "InvalidRequest" or "MalformedXML" or "InvalidDigest" or "BadDigest"
        || (exception.Kind == StorageErrorKind.Unknown && exception.ProviderCode is "400");
}
