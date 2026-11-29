using System.Buffers;
using System.Collections.Concurrent;
using Amazon.S3;
using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>What is stored with new content besides the bytes.</summary>
/// <param name="ContentType">The MIME type, or <c>null</c> to let the client library derive it from the name.</param>
/// <param name="ModifiedUtc">The modification time to keep in the object's metadata, or <c>null</c>.</param>
internal sealed record S3ObjectWrite(string? ContentType, DateTimeOffset? ModifiedUtc)
{
    public static S3ObjectWrite From(UploadOptions options) => new(options.ContentType, options.ModifiedUtc);

    public void Apply(MetadataCollection metadata, bool isBackblazeB2)
    {
        if (ModifiedUtc is { } modified)
        {
            if (isBackblazeB2)
            {
                metadata.Add(S3Constants.B2ModifiedTimeMetadata,
                    modified.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                metadata.Add(S3Constants.ModifiedTimeMetadata, S3StorageProvider.FormatModifiedTime(modified));
            }
        }
    }
}

internal sealed partial class S3StorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        ArgumentNullException.ThrowIfNull(content);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        S3Session session = RequireSession();
        options ??= UploadOptions.Default;
        if (length > S3Constants.MaxObjectSize)
        {
            throw StorageException.TooLarge(length, S3Constants.MaxObjectSize);
        }

        ItemId id = await ResolveUploadTargetAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        var throttle = new ProgressThrottle(progress, _clock);
        StorageItem item = await UploadContentAsync(session, id, content, length, S3ObjectWrite.From(options), options.ExpectedHash, throttle, cancellationToken)
            .ConfigureAwait(false);
        throttle.Flush();
        return item;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        S3Keys.Validate(parent, nameof(parent));
        ArgumentException.ThrowIfNullOrEmpty(name);
        S3Session session = RequireSession();
        if (!S3Keys.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        session.Keys.CheckNewName(parent, name, isFolder: true);
        ItemId id = S3Keys.Child(parent, name, isFolder: true);

        Task<bool> parentExists = FolderExistsAsync(session, parent, cancellationToken);
        Task<StorageItem?> folder = ProbeFolderAsync(session, id, cancellationToken);
        Task<GetObjectMetadataResponse?> file = HeadAsync(session, S3Keys.Child(parent, name, isFolder: false), cancellationToken);
        await Task.WhenAll(parentExists, folder, file).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        if (await folder.ConfigureAwait(false) is not null || await file.ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        await PutMarkerAsync(session, id, modifiedUtc: null, cancellationToken).ConfigureAwait(false);
        return StorageItem.Folder(id, name, parent, Now());
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        S3Keys.Validate(item, nameof(item));
        S3Session session = RequireSession();
        if (modifiedUtc is null)
        {
            if (createdUtc is not null)
            {
                throw StorageException.NotSupported("setting the creation time");
            }

            return await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        DateTimeOffset modified = session.IsBackblazeB2
            ? DateTimeOffset.FromUnixTimeMilliseconds(modifiedUtc.Value.ToUnixTimeMilliseconds())
            : TruncateToSeconds(modifiedUtc.Value.ToUniversalTime());
        if (S3Keys.IsFolder(item))
        {
            if (S3Keys.IsRoot(item))
            {
                throw StorageException.NotSupported("setting the time of the root folder");
            }

            StorageItem folder = await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            await PutMarkerAsync(session, item, modified, cancellationToken).ConfigureAwait(false);
            return folder with { ModifiedUtc = modified, Flags = folder.Flags & ~ItemFlags.Implicit };
        }

        GetObjectMetadataResponse head = await HeadAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        var write = new S3ObjectWrite(head.Headers.ContentType, modified);
        string? etag = await CopyObjectAsync(session, item, head, item, write, sourceVersionId: null, cancellationToken).ConfigureAwait(false);
        StorageItem current = FileItem(session, head, item);
        return current with
        {
            ModifiedUtc = modified,
            Version = etag ?? current.Version,
            ContentVersion = etag ?? current.ContentVersion,
            Hashes = S3Keys.Md5FromETag(etag) is { } md5 ? [md5] : current.Hashes,
        };
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "The length must not be negative.");
        }

        S3Session session = RequireSession();
        options ??= UploadOptions.Default;
        if (totalLength > S3Constants.MaxObjectSize)
        {
            throw StorageException.TooLarge(totalLength, S3Constants.MaxObjectSize);
        }

        ItemId id = await ResolveUploadTargetAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        long partSize = ChoosePartSize(session, totalLength);
        var write = S3ObjectWrite.From(options);
        string uploadId = await InitiateMultipartAsync(session, id, write, cancellationToken).ConfigureAwait(false);
        var state = new S3UploadState
        {
            Bucket = session.Bucket,
            RootPrefix = session.Keys.RootPrefix,
            Id = id.Value,
            UploadId = uploadId,
            PartSize = partSize,
            TotalLength = totalLength,
            FailIfExists = !target.IsReplace && options.Conflict == ConflictPolicy.Fail,
            IfVersion = options.IfVersion,
            ContentType = options.ContentType,
            ModifiedUtc = options.ModifiedUtc,
        };
        return new S3UploadSession(this, session, state, parts: null);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        S3Session session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        S3UploadState? state = S3UploadState.TryParse(resumeToken);
        if (state is null
            || !string.Equals(state.Bucket, session.Bucket, StringComparison.Ordinal)
            || !string.Equals(state.RootPrefix, session.Keys.RootPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var upload = new S3UploadSession(this, session, state, parts: null);
        try
        {
            await upload.QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
            OpenMultipart(session, new ItemId(state.Id), state.UploadId);
            return upload;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound or StorageErrorKind.NotSupported)
        {
            await upload.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Targets

    /// <summary>
    /// Resolves where an upload goes and applies the conflict rule and the version precondition as far as
    /// they can be checked before any data is sent.
    /// </summary>
    internal async Task<ItemId> ResolveUploadTargetAsync(S3Session session, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            S3Keys.Validate(existing, nameof(target));
            if (S3Keys.IsFolder(existing))
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            GetObjectMetadataResponse head = await HeadAsync(session, existing, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(existing);
            CheckVersion(existing, head, options.IfVersion);
            return existing;
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        S3Keys.Validate(parent, nameof(target));
        if (!S3Keys.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        session.Keys.CheckNewName(parent, name, isFolder: false);
        ItemId fileId = S3Keys.Child(parent, name, isFolder: false);
        bool needFile = options.Conflict != ConflictPolicy.Replace || options.IfVersion is not null;
        Task<bool> parentExists = FolderExistsAsync(session, parent, cancellationToken);
        Task<StorageItem?> sameNameFolder = ProbeFolderAsync(session, S3Keys.Child(parent, name, isFolder: true), cancellationToken);
        Task<GetObjectMetadataResponse?> sameNameFile = needFile
            ? HeadAsync(session, fileId, cancellationToken)
            : Task.FromResult<GetObjectMetadataResponse?>(null);
        await Task.WhenAll(parentExists, sameNameFolder, sameNameFile).ConfigureAwait(false);

        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        bool folderTaken = await sameNameFolder.ConfigureAwait(false) is not null;
        GetObjectMetadataResponse? file = await sameNameFile.ConfigureAwait(false);
        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                if (folderTaken || file is not null)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                return fileId;

            case ConflictPolicy.Rename:
                if (!folderTaken && file is null)
                {
                    return fileId;
                }

                string free = await FindFreeNameAsync(session, parent, name, isFolder: false, cancellationToken).ConfigureAwait(false);
                return S3Keys.Child(parent, free, isFolder: false);

            default:
                if (folderTaken)
                {
                    throw StorageException.WrongItemType(S3Keys.Child(parent, name, isFolder: true), ItemKind.File);
                }

                if (file is not null)
                {
                    CheckVersion(fileId, file, options.IfVersion);
                }

                return fileId;
        }
    }

    /// <summary>The first "name (n)" that is taken neither by a file nor by a folder.</summary>
    internal async Task<string> FindFreeNameAsync(S3Session session, ItemId parent, string name, bool isFolder, CancellationToken cancellationToken)
    {
        foreach (string candidate in S3Keys.AlternativeNames(name, isFolder))
        {
            session.Keys.CheckNewName(parent, candidate, isFolder);
            Task<StorageItem?> folder = ProbeFolderAsync(session, S3Keys.Child(parent, candidate, isFolder: true), cancellationToken);
            Task<GetObjectMetadataResponse?> file = HeadAsync(session, S3Keys.Child(parent, candidate, isFolder: false), cancellationToken);
            await Task.WhenAll(folder, file).ConfigureAwait(false);
            if (await folder.ConfigureAwait(false) is null && await file.ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when the object no longer has the expected version.</summary>
    internal static void CheckVersion(ItemId id, GetObjectMetadataResponse head, string? expected)
    {
        if (expected is not null && !string.Equals(S3Keys.NormalizeETag(head.ETag), S3Keys.NormalizeETag(expected), StringComparison.Ordinal))
        {
            throw StorageException.Conflict(id, "the version no longer matches");
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Content

    /// <summary>The part size for an upload of the given length: the drive's size, raised so that the parts fit the part limit.</summary>
    internal long ChoosePartSize(S3Session session, long? totalLength)
    {
        ProviderLimits limits = Info.Limits;
        long wanted = limits.PreferredPartSize ?? S3Constants.DefaultPartSize;
        if (totalLength is { } total && total > 0)
        {
            long needed = ((total - 1) / S3Constants.MaxParts) + 1;
            if (needed > wanted)
            {
                const long MiB = 1L << 20;
                wanted = ((needed + MiB - 1) / MiB) * MiB;
            }
        }

        return Math.Clamp(wanted, session.MinPartSize, S3Constants.MaxPartSize);
    }

    /// <summary>
    /// Stores content under a file handle: one request for small or empty content, a multipart upload with
    /// parts in parallel for large or unknown-length content. A failed multipart upload is aborted.
    /// </summary>
    internal async Task<StorageItem> UploadContentAsync(
        S3Session session,
        ItemId id,
        Stream content,
        long? length,
        S3ObjectWrite write,
        ContentHash? expectedHash,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        long partSize = ChoosePartSize(session, length);
        long singleLimit = Math.Max(partSize * 2, session.MinPartSize * 2);
        if (length is { } known && known <= singleLimit)
        {
            return await PutObjectAsync(session, id, content, known, write, expectedHash, progress, cancellationToken).ConfigureAwait(false);
        }

        // Unknown or large: read the content part by part into memory; a short first part is a small object
        // after all. Parts held in memory are bounded (see PartBuffers), the part count limit still holds.
        partSize = PartBuffers.Bound(partSize, length);
        byte[] first = PartBuffers.Rent(partSize);
        bool handedOver = false;
        try
        {
            int firstCount = await ReadFullAsync(content, first, (int)Math.Min(partSize, length ?? partSize), cancellationToken).ConfigureAwait(false);
            if (length is null && firstCount < partSize)
            {
                using var buffered = new MemoryStream(first, 0, firstCount, writable: false);
                return await PutObjectAsync(session, id, buffered, firstCount, write, expectedHash, progress, cancellationToken).ConfigureAwait(false);
            }

            if (length is { } total && firstCount < Math.Min(partSize, total))
            {
                throw new IOException($"The content ended after {firstCount} of {total} bytes.");
            }

            handedOver = true;
            return await MultipartFromStreamAsync(session, id, content, length, partSize, first, firstCount, write, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!handedOver)
            {
                PartBuffers.Return(first);
            }
        }
    }

    /// <summary>
    /// The in-memory part buffers of uploads whose content cannot be read in parallel: at most 64 MiB per
    /// part unless the part count limit needs larger parts (up to about 525 MiB for the largest object), at
    /// most 256 MiB in flight per upload (fewer parts in parallel when parts are large), pooled up to 64 MiB.
    /// </summary>
    internal static class PartBuffers
    {
        private const long PreferredMaximum = 64L << 20;
        private const long MaxBytesInFlight = 256L << 20;
        private const int MaxPooledSize = 64 << 20;

        /// <summary>The part size for buffered parts: the wanted size, bounded for memory, never below what the part count limit needs.</summary>
        public static long Bound(long wanted, long? length)
        {
            long needed = length is { } total && total > 0 ? ((total - 1) / S3Constants.MaxParts) + 1 : 0;
            const long MiB = 1L << 20;
            needed = ((needed + MiB - 1) / MiB) * MiB;
            return Math.Min(wanted, Math.Max(PreferredMaximum, needed));
        }

        public static int Parallelism(long partSize, int wanted) =>
            (int)Math.Clamp(MaxBytesInFlight / Math.Max(1, partSize), 1, Math.Max(1, wanted));

        public static byte[] Rent(long size) =>
            size <= MaxPooledSize ? ArrayPool<byte>.Shared.Rent((int)size) : new byte[size];

        public static void Return(byte[] buffer)
        {
            if (buffer.Length <= MaxPooledSize)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private async Task<StorageItem> PutObjectAsync(
        S3Session session,
        ItemId id,
        Stream content,
        long length,
        S3ObjectWrite write,
        ContentHash? expectedHash,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        string key = session.Keys.ToKey(id);
        long start = content.CanSeek ? content.Position : -1;
        UploadBodyStream? body = null;
        S3Log.Request(_logger, "Put", key);
        PutObjectResponse response = await CallAsync(
            session,
            "Uploading an object",
            async (client, watch) =>
            {
                if (body is { BytesRead: > 0 } previous)
                {
                    // A repeat: start the body again from where the caller's stream was.
                    progress.Subtract(previous.BytesRead);
                    content.Position = start;
                }

                var request = new PutObjectRequest
                {
                    BucketName = session.Bucket,
                    Key = key,
                    AutoCloseStream = false,
                    AutoResetStreamPosition = false,
                    ContentType = write.ContentType,
                };

                if (length == 0)
                {
                    request.ContentBody = string.Empty;
                }
                else
                {
                    body = new UploadBodyStream(content, length, progress);
                    body.Attach(watch);
                    request.InputStream = body;
                    request.Headers.ContentLength = length;
                }

                ApplyPayloadMode(session, request);
                write.Apply(request.Metadata, session.IsBackblazeB2);
                if (expectedHash is { Algorithm: HashAlgorithms.Md5 } md5)
                {
                    request.MD5Digest = Convert.ToBase64String(Convert.FromHexString(md5.Value));
                }

                return await client.PutObjectAsync(request, watch.Token).ConfigureAwait(false);
            },
            cancellationToken,
            id,
            repeatable: length == 0 || content.CanSeek).ConfigureAwait(false);

        string? etag = S3Keys.NormalizeETag(response.ETag);
        if (expectedHash is { Algorithm: HashAlgorithms.Md5 } expected && S3Keys.Md5FromETag(etag) is { } reported && !reported.Matches(expected))
        {
            throw StorageException.Integrity("the stored content does not have the expected MD5 digest", id);
        }

        return NewFileItem(session, id, length, etag, write);
    }

    private async Task<StorageItem> MultipartFromStreamAsync(
        S3Session session,
        ItemId id,
        Stream content,
        long? length,
        long partSize,
        byte[] firstBuffer,
        int firstCount,
        S3ObjectWrite write,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        string key = session.Keys.ToKey(id);
        string uploadId;
        try
        {
            uploadId = await InitiateMultipartAsync(session, id, write, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            PartBuffers.Return(firstBuffer);
            throw;
        }

        int parallel = PartBuffers.Parallelism(partSize, Info.Limits.MaxParallelParts);
        var etags = new ConcurrentDictionary<int, string>();
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(parallel, parallel);
        var running = new List<Task>();
        Exception? firstFailure = null;
        long total = 0;
        int partNumber = 0;
        byte[]? pending = firstBuffer;
        int pendingCount = firstCount;

        try
        {
            while (true)
            {
                byte[] buffer;
                int count;
                if (pending is not null)
                {
                    await slots.WaitAsync(failed.Token).ConfigureAwait(false);
                    buffer = pending;
                    count = pendingCount;
                    pending = null;
                }
                else
                {
                    await slots.WaitAsync(failed.Token).ConfigureAwait(false);
                    long want = length is { } known ? Math.Min(partSize, known - total) : partSize;
                    if (want <= 0)
                    {
                        slots.Release();
                        break;
                    }

                    buffer = PartBuffers.Rent(partSize);
                    try
                    {
                        count = await ReadFullAsync(content, buffer, (int)want, failed.Token).ConfigureAwait(false);
                        if (length is { } expected && count < want)
                        {
                            throw new IOException($"The content ended after {total + count} of {expected} bytes.");
                        }
                    }
                    catch
                    {
                        PartBuffers.Return(buffer);
                        slots.Release();
                        throw;
                    }

                    if (count == 0)
                    {
                        PartBuffers.Return(buffer);
                        slots.Release();
                        break;
                    }
                }

                int number = ++partNumber;
                if (number > S3Constants.MaxParts)
                {
                    PartBuffers.Return(buffer);
                    slots.Release();
                    throw StorageException.TooLarge(null, partSize * S3Constants.MaxParts);
                }

                total += count;
                byte[] partBuffer = buffer;
                int partCount = count;
                running.Add(Task.Run(
                    async () =>
                    {
                        try
                        {
                            string etag = await UploadPartFromBufferAsync(session, id, key, uploadId, number, partBuffer, partCount, progress, failed.Token)
                                .ConfigureAwait(false);
                            etags[number] = etag;
                        }
                        catch (Exception exception)
                        {
                            Interlocked.CompareExchange(ref firstFailure, exception, null);
                            await failed.CancelAsync().ConfigureAwait(false);
                            throw;
                        }
                        finally
                        {
                            PartBuffers.Return(partBuffer);
                            slots.Release();
                        }
                    },
                    CancellationToken.None));

                bool lastPart = length is { } size ? total >= size : count < partSize;
                if (lastPart)
                {
                    break;
                }
            }

            await Task.WhenAll(running).ConfigureAwait(false);
            S3Log.MultipartUpload(_logger, key, total, partNumber);
            string? finalTag = await CompleteMultipartAsync(session, id, uploadId, etags, cancellationToken).ConfigureAwait(false);
            return NewFileItem(session, id, total, finalTag, write);
        }
        catch (Exception exception)
        {
            if (pending is not null)
            {
                PartBuffers.Return(pending);
            }

            await failed.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (Exception partFailure) when (partFailure is StorageException or OperationCanceledException or IOException)
            {
                // Collected below: the first failure of a part is what the caller sees.
            }

            await AbortMultipartAsync(session, id, uploadId).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            Exception reported = Volatile.Read(ref firstFailure) ?? exception;
            if (reported is StorageException or IOException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(reported);
            }

            throw S3Errors.Map(reported, "Uploading an object", id);
        }
    }

    private async Task<string> UploadPartFromBufferAsync(
        S3Session session,
        ItemId id,
        string key,
        string uploadId,
        int partNumber,
        byte[] buffer,
        int count,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        UploadBodyStream? body = null;
        UploadPartResponse response = await CallAsync(
            session,
            "Uploading a part",
            async (client, watch) =>
            {
                if (body is { BytesRead: > 0 } previous)
                {
                    progress.Subtract(previous.BytesRead);
                }

                body = new UploadBodyStream(new MemoryStream(buffer, 0, count, writable: false), count, progress);
                body.Attach(watch);
                var request = new UploadPartRequest
                {
                    BucketName = session.Bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    PartSize = count,
                    InputStream = body,
                };
                ApplyPayloadMode(session, request);
                return await client.UploadPartAsync(request, watch.Token).ConfigureAwait(false);
            },
            cancellationToken,
            id,
            S3ErrorContext.UploadSession).ConfigureAwait(false);
        return response.ETag;
    }

    /// <summary>Starts a multipart upload and returns its id.</summary>
    internal async Task<string> InitiateMultipartAsync(S3Session session, ItemId id, S3ObjectWrite write, CancellationToken cancellationToken)
    {
        string key = session.Keys.ToKey(id);
        InitiateMultipartUploadResponse response = await CallAsync(
            session,
            "Starting a multipart upload",
            (client, watch) =>
            {
                var request = new InitiateMultipartUploadRequest { BucketName = session.Bucket, Key = key, ContentType = write.ContentType };
                write.Apply(request.Metadata, session.IsBackblazeB2);
                return client.InitiateMultipartUploadAsync(request, watch.Token);
            },
            cancellationToken,
            id).ConfigureAwait(false);
        try
        {
            TrackMultipart(session, id, response.UploadId);
            return response.UploadId;
        }
        catch
        {
            await AbortMultipartAsync(session, id, response.UploadId).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Completes a multipart upload with the parts in ascending order; returns the new entity tag.</summary>
    internal async Task<string?> CompleteMultipartAsync(S3Session session, ItemId id, string uploadId, IReadOnlyDictionary<int, string> etags, CancellationToken cancellationToken)
    {
        string key = session.Keys.ToKey(id);
        List<PartETag> parts = [.. etags.OrderBy(pair => pair.Key).Select(pair => new PartETag(pair.Key, pair.Value))];
        CompleteMultipartUploadResponse response = await CallAsync(
            session,
            "Completing a multipart upload",
            (client, watch) => client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest { BucketName = session.Bucket, Key = key, UploadId = uploadId, PartETags = parts },
                watch.Token),
            cancellationToken,
            id,
            S3ErrorContext.UploadSession).ConfigureAwait(false);
        ForgetMultipart(session, id, uploadId);
        return S3Keys.NormalizeETag(response.ETag);
    }

    /// <summary>Aborts a multipart upload, best effort: a failure is logged, the service's lifecycle rules remove what is left.</summary>
    internal async Task AbortMultipartAsync(S3Session session, ItemId id, string uploadId)
    {
        string key = session.Keys.ToKey(id);
        using var limit = new CancellationTokenSource(session.Settings.RequestTimeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMinutes(2) : session.Settings.RequestTimeout);
        try
        {
            await CallAsync(
                session,
                "Aborting a multipart upload",
                (client, watch) => client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest { BucketName = session.Bucket, Key = key, UploadId = uploadId },
                    watch.Token),
                limit.Token,
                id,
                S3ErrorContext.UploadSession).ConfigureAwait(false);
            ForgetMultipart(session, id, uploadId);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            // Already gone.
            ForgetMultipart(session, id, uploadId);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            S3Log.AbortFailed(_logger, exception);
        }
    }

    /// <summary>Writes the zero-byte marker object of a folder, optionally with a kept modification time.</summary>
    internal async Task PutMarkerAsync(S3Session session, ItemId folder, DateTimeOffset? modifiedUtc, CancellationToken cancellationToken)
    {
        string key = session.Keys.ToKey(folder);
        S3Log.Request(_logger, "Put marker", key);
        await CallAsync(
            session,
            "Creating a folder",
            (client, watch) =>
            {
                var request = new PutObjectRequest { BucketName = session.Bucket, Key = key, ContentBody = string.Empty };
                ApplyPayloadMode(session, request);
                new S3ObjectWrite(null, modifiedUtc).Apply(request.Metadata, session.IsBackblazeB2);
                return client.PutObjectAsync(request, watch.Token);
            },
            cancellationToken,
            folder).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps a folder alive after its last child left it: a folder without a marker exists only as long as
    /// something lives below it. Best effort; a failure is logged and does not fail the operation that ran.
    /// </summary>
    internal async Task KeepFolderAsync(S3Session session, ItemId? folder, CancellationToken cancellationToken)
    {
        if (folder is not { } parent || S3Keys.IsRoot(parent))
        {
            return;
        }

        try
        {
            if (await ProbeFolderAsync(session, parent, cancellationToken).ConfigureAwait(false) is null)
            {
                await PutMarkerAsync(session, parent, modifiedUtc: null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            S3Log.KeepFolderFailed(_logger, exception);
        }
    }

    /// <summary>
    /// The body mode of uploads: over TLS the payload is sent unsigned in one piece, which every
    /// S3-compatible server accepts; over plain HTTP the payload is signed chunk by chunk, without checksum
    /// trailers (strict servers reject those).
    /// </summary>
    internal static void ApplyPayloadMode(S3Session session, PutObjectRequest request)
    {
        if (session.Settings.LegacySignature)
        {
            request.UseChunkEncoding = false;
            request.DisablePayloadSigning = IsSecure(session);
        }
        else if (IsSecure(session))
        {
            request.DisablePayloadSigning = true;
            request.UseChunkEncoding = false;
        }
        else
        {
            request.UseChunkEncoding = true;
        }
    }

    /// <inheritdoc cref="ApplyPayloadMode(S3Session, PutObjectRequest)" />
    internal static void ApplyPayloadMode(S3Session session, UploadPartRequest request)
    {
        if (session.Settings.LegacySignature)
        {
            request.UseChunkEncoding = false;
            request.DisablePayloadSigning = IsSecure(session);
        }
        else if (IsSecure(session))
        {
            request.DisablePayloadSigning = true;
            request.UseChunkEncoding = false;
        }
        else
        {
            request.UseChunkEncoding = true;
        }
    }

    private static bool IsSecure(S3Session session) => session.Target.ServiceUrl is not { } url || url.Scheme == Uri.UriSchemeHttps;

    private StorageItem NewFileItem(S3Session session, ItemId id, long length, string? etag, S3ObjectWrite write) => new()
    {
        Id = id,
        ParentId = S3Keys.ParentOf(id),
        Name = S3Keys.NameOf(id),
        Kind = ItemKind.File,
        Size = length,
        ModifiedUtc = write.ModifiedUtc is { } kept
            ? session.IsBackblazeB2
                ? DateTimeOffset.FromUnixTimeMilliseconds(kept.ToUnixTimeMilliseconds())
                : TruncateToSeconds(kept.ToUniversalTime())
            : Now(),
        Version = etag,
        ContentVersion = etag,
        Hashes = S3Keys.Md5FromETag(etag) is { } md5 ? [md5] : [],
        MimeType = write.ContentType,
        Flags = session.VersioningEnabled ? ItemFlags.Versioned : ItemFlags.None,
    };

    /// <summary>Reads until <paramref name="count"/> bytes are in the buffer or the stream ends.</summary>
    internal static async Task<int> ReadFullAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, count - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
