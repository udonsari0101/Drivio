using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>What is stored with new content besides the bytes.</summary>
/// <param name="ContentType">The MIME type, or <c>null</c> to let the store derive it from the name.</param>
/// <param name="ModifiedUtc">The modification time to keep in the object's metadata, or <c>null</c>.</param>
internal sealed record SwiftWrite(string? ContentType, DateTimeOffset? ModifiedUtc)
{
    public static SwiftWrite From(UploadOptions options) => new(options.ContentType, options.ModifiedUtc);

    /// <summary>Puts the content type (on the content headers) and the kept time on a request.</summary>
    public void Apply(HttpRequestMessage message)
    {
        if (ModifiedUtc is { } modified)
        {
            message.Headers.TryAddWithoutValidation(SwiftMetadata.ModifiedTimeHeader, SwiftMetadata.FormatModifiedTime(modified));
        }

        if (ContentType is { Length: > 0 } type && message.Content is { } content)
        {
            content.Headers.Remove("Content-Type");
            content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
    }
}

/// <summary>Where an upload goes and what it replaces.</summary>
/// <param name="Id">The file handle the content is stored under.</param>
/// <param name="FailIfExists">The upload must not replace an object that appears meanwhile.</param>
/// <param name="Replaced">The object the upload replaces, as it was when checked; <c>null</c> for a new name.</param>
internal sealed record UploadTargetPlan(ItemId Id, bool FailIfExists, ObjectHead? Replaced);

/// <summary>One segment of a static large object.</summary>
/// <param name="Container">The container that holds the segment.</param>
/// <param name="Name">The segment's object name.</param>
/// <param name="ETag">The segment's MD5 entity tag.</param>
/// <param name="Size">The segment's length.</param>
internal sealed record SegmentRef(string Container, string Name, string ETag, long Size);

internal sealed partial class SwiftStorageProvider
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

        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (Info.Limits.MaxFileSize is { } maximum && length > maximum)
        {
            throw StorageException.TooLarge(length, maximum);
        }

        UploadTargetPlan plan = await ResolveUploadTargetAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ObjectRef>? replacedSegments = await CaptureSegmentsAsync(session, plan.Replaced, cancellationToken).ConfigureAwait(false);
        var transfer = new TransferProgress(progress, _clock);
        StorageItem item = await UploadContentAsync(session, plan, content, length, SwiftWrite.From(options), options.ExpectedHash, transfer, cancellationToken)
            .ConfigureAwait(false);
        transfer.Flush();
        await ReleaseSegmentsAsync(session, replacedSegments, keep: null).ConfigureAwait(false);
        return item;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        SwiftPaths.Validate(parent, nameof(parent));
        ArgumentException.ThrowIfNullOrEmpty(name);
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (!SwiftPaths.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        session.CheckNewName(parent, name, isFolder: true);
        ItemId id = SwiftPaths.Child(parent, name, isFolder: true);
        ItemId fileId = SwiftPaths.Child(parent, name, isFolder: false);

        Task<bool> parentExists = FolderExistsAsync(session, parent, cancellationToken);
        Task<StorageItem?> folder = ProbePrefixAsync(session, id, cancellationToken);
        Task<ObjectHead?> file = HeadAsync(session, SwiftPaths.ToName(fileId), fileId, cancellationToken);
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
        SwiftPaths.Validate(item, nameof(item));
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is null)
        {
            if (createdUtc is not null)
            {
                throw StorageException.NotSupported("setting the creation time");
            }

            return await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        DateTimeOffset modified = SwiftMetadata.TruncateToSeconds(modifiedUtc.Value.ToUniversalTime());
        if (SwiftPaths.IsFolder(item))
        {
            if (SwiftPaths.IsRoot(item))
            {
                throw StorageException.NotSupported("setting the time of the root folder");
            }

            StorageItem folder = await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            await PutMarkerAsync(session, item, modified, cancellationToken).ConfigureAwait(false);
            return folder with { ModifiedUtc = modified, Flags = folder.Flags & ~ItemFlags.Implicit };
        }

        string name = SwiftPaths.ToName(item);
        ObjectHead head = await HeadAsync(session, name, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (head.IsDirectoryMarker)
        {
            throw StorageException.NotFound(item);
        }

        // A metadata POST replaces all user metadata and the headers listed in PostReplacedHeaders: every one
        // of them is sent again, with the new time.
        SwiftLog.Request(_logger, "Set time", name);
        await session.SendAndCloseAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Post,
                Path = session.ObjectPath(name),
                Operation = "Changing object metadata",
                Item = item,
                Content = () => new ByteArrayContent([]),
                Configure = message =>
                {
                    foreach ((string key, string value) in head.UserMetadata)
                    {
                        if (!string.Equals(key, SwiftMetadata.ModifiedTimeHeader, StringComparison.OrdinalIgnoreCase))
                        {
                            message.Headers.TryAddWithoutValidation(key, value);
                        }
                    }

                    foreach ((string key, string value) in head.PostHeaders)
                    {
                        if (!message.Headers.TryAddWithoutValidation(key, value))
                        {
                            message.Content!.Headers.TryAddWithoutValidation(key, value);
                        }
                    }

                    message.Headers.TryAddWithoutValidation(SwiftMetadata.ModifiedTimeHeader, SwiftMetadata.FormatModifiedTime(modified));
                },
            },
            cancellationToken).ConfigureAwait(false);

        return head.ToItem(item) with { ModifiedUtc = modified };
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

        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (!session.Info.StaticLargeObjects)
        {
            throw StorageException.NotSupported("upload sessions on a cluster without static large objects");
        }

        options ??= UploadOptions.Default;
        if (Info.Limits.MaxFileSize is { } maximum && totalLength > maximum)
        {
            throw StorageException.TooLarge(totalLength, maximum);
        }

        UploadTargetPlan plan = await ResolveUploadTargetAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        long partSize = ChoosePartSize(session, totalLength);
        await EnsureSegmentContainerAsync(session, cancellationToken).ConfigureAwait(false);
        string name = SwiftPaths.ToName(plan.Id);
        var state = new SwiftUploadState
        {
            Container = session.Container,
            SegmentContainer = session.SegmentContainer,
            SegmentPrefix = SegmentPrefix(session, name, NewSessionId()),
            Id = plan.Id.Value,
            PartSize = partSize,
            TotalLength = totalLength,
            FailIfExists = plan.FailIfExists,
            ContentType = options.ContentType,
            ModifiedUtc = options.ModifiedUtc,
        };

        // The marker tells a resumed session that it is still open; completing or aborting removes it.
        await PutSegmentAsync(session, state.SegmentPrefix + SwiftConstants.SessionMarkerName, [], 0, null, plan.Id, cancellationToken).ConfigureAwait(false);
        return new SwiftUploadSession(this, session, state);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        SwiftUploadState? state = SwiftUploadState.TryParse(resumeToken);
        if (state is null
            || !session.Info.StaticLargeObjects
            || !string.Equals(state.Container, session.Container, StringComparison.Ordinal)
            || !string.Equals(state.SegmentContainer, session.SegmentContainer, StringComparison.Ordinal))
        {
            return null;
        }

        ObjectHead? marker = await HeadAsync(session, state.SegmentContainer, state.SegmentPrefix + SwiftConstants.SessionMarkerName, null, cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            // Completed, aborted, or never opened in this account.
            return null;
        }

        var upload = new SwiftUploadSession(this, session, state);
        try
        {
            await upload.QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
            return upload;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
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
    internal async Task<UploadTargetPlan> ResolveUploadTargetAsync(SwiftSession session, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            SwiftPaths.Validate(existing, nameof(target));
            if (SwiftPaths.IsFolder(existing))
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            ObjectHead head = await HeadAsync(session, SwiftPaths.ToName(existing), existing, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existing);
            if (head.IsDirectoryMarker)
            {
                throw StorageException.NotFound(existing);
            }

            CheckVersion(existing, head, options.IfVersion);
            return new UploadTargetPlan(existing, false, head);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        SwiftPaths.Validate(parent, nameof(target));
        if (!SwiftPaths.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        session.CheckNewName(parent, name, isFolder: false);
        ItemId fileId = SwiftPaths.Child(parent, name, isFolder: false);
        Task<bool> parentExists = FolderExistsAsync(session, parent, cancellationToken);
        Task<StorageItem?> sameNameFolder = ProbePrefixAsync(session, SwiftPaths.Child(parent, name, isFolder: true), cancellationToken);
        Task<ObjectHead?> sameNameFile = HeadAsync(session, SwiftPaths.ToName(fileId), fileId, cancellationToken);
        await Task.WhenAll(parentExists, sameNameFolder, sameNameFile).ConfigureAwait(false);

        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        ObjectHead? file = await sameNameFile.ConfigureAwait(false);
        bool folderTaken = await sameNameFolder.ConfigureAwait(false) is not null || file is { IsDirectoryMarker: true };
        if (file is { IsDirectoryMarker: true })
        {
            file = null;
        }

        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                if (folderTaken || file is not null)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                return new UploadTargetPlan(fileId, true, null);

            case ConflictPolicy.Rename:
                if (!folderTaken && file is null)
                {
                    return new UploadTargetPlan(fileId, true, null);
                }

                string free = await FindFreeNameAsync(session, parent, name, isFolder: false, cancellationToken).ConfigureAwait(false);
                return new UploadTargetPlan(SwiftPaths.Child(parent, free, isFolder: false), true, null);

            default:
                if (folderTaken)
                {
                    throw StorageException.WrongItemType(SwiftPaths.Child(parent, name, isFolder: true), ItemKind.File);
                }

                if (file is not null)
                {
                    CheckVersion(fileId, file, options.IfVersion);
                }

                return new UploadTargetPlan(fileId, false, file);
        }
    }

    /// <summary>The first "name (n)" that is taken neither by a file nor by a folder.</summary>
    internal async Task<string> FindFreeNameAsync(SwiftSession session, ItemId parent, string name, bool isFolder, CancellationToken cancellationToken)
    {
        foreach (string candidate in SwiftPaths.AlternativeNames(name, isFolder))
        {
            session.CheckNewName(parent, candidate, isFolder);
            Task<StorageItem?> folder = ProbePrefixAsync(session, SwiftPaths.Child(parent, candidate, isFolder: true), cancellationToken);
            Task<ObjectHead?> file = HeadAsync(session, SwiftPaths.ToName(SwiftPaths.Child(parent, candidate, isFolder: false)), null, cancellationToken);
            await Task.WhenAll(folder, file).ConfigureAwait(false);
            if (await folder.ConfigureAwait(false) is null && await file.ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    // ------------------------------------------------------------------------------------------------------
    // Content

    /// <summary>The segment size for an upload of the given length: the drive's size, raised so that the segments fit the manifest limit.</summary>
    internal long ChoosePartSize(SwiftSession session, long? totalLength)
    {
        ProviderLimits limits = Info.Limits;
        long wanted = limits.PreferredPartSize ?? SwiftConstants.DefaultSegmentSize;
        int maxSegments = Math.Max(1, session.Info.MaxManifestSegments);
        if (totalLength is { } total && total > 0)
        {
            long needed = ((total - 1) / maxSegments) + 1;
            if (needed > wanted)
            {
                const long MiB = 1L << 20;
                wanted = ((needed + MiB - 1) / MiB) * MiB;
            }
        }

        return Math.Clamp(wanted, Math.Max(1, session.Info.MinSegmentSize), session.Info.MaxFileSize);
    }

    /// <summary>
    /// Stores content under a file handle: one request for small, empty or (on clusters without large
    /// objects) unknown-length content, a static large object with segments sent in parallel otherwise.
    /// </summary>
    private async Task<StorageItem> UploadContentAsync(
        SwiftSession session,
        UploadTargetPlan plan,
        Stream content,
        long? length,
        SwiftWrite write,
        ContentHash? expectedHash,
        TransferProgress progress,
        CancellationToken cancellationToken)
    {
        bool segments = session.Info.StaticLargeObjects;
        long partSize = ChoosePartSize(session, length);
        long singleLimit = segments ? Math.Min(session.Info.MaxFileSize, Math.Max(partSize * 2, partSize)) : session.Info.MaxFileSize;
        if (length is { } known && known <= singleLimit)
        {
            return await PutObjectAsync(session, plan, new UploadBody(content, known, progress), write, expectedHash, cancellationToken).ConfigureAwait(false);
        }

        if (!segments)
        {
            if (length is not null)
            {
                throw StorageException.TooLarge(length, session.Info.MaxFileSize);
            }

            // Sent in chunks; the store refuses it once it exceeds its object limit.
            return await PutObjectAsync(session, plan, new UploadBody(content, null, progress), write, expectedHash, cancellationToken).ConfigureAwait(false);
        }

        // Unknown or large: read the content segment by segment into memory; a short first segment is a
        // small object after all.
        partSize = PartBuffers.Bound(partSize, length, session.Info.MaxManifestSegments);
        byte[] first = PartBuffers.Rent(partSize);
        bool handedOver = false;
        try
        {
            int firstCount = await ReadFullAsync(content, first, (int)Math.Min(partSize, length ?? partSize), cancellationToken).ConfigureAwait(false);
            if (length is null && firstCount < partSize)
            {
                using var buffered = new MemoryStream(first, 0, firstCount, writable: false);
                return await PutObjectAsync(session, plan, new UploadBody(buffered, firstCount, progress), write, expectedHash, cancellationToken).ConfigureAwait(false);
            }

            if (length is { } total && firstCount < Math.Min(partSize, total))
            {
                throw StorageException.Integrity("the content ended before the announced length");
            }

            handedOver = true;
            return await SegmentedFromStreamAsync(session, plan, content, length, partSize, first, firstCount, write, expectedHash, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (!handedOver)
            {
                PartBuffers.Return(first);
            }
        }
    }

    /// <summary>Stores an object in one request and checks the store's entity tag against what was sent.</summary>
    private async Task<StorageItem> PutObjectAsync(
        SwiftSession session,
        UploadTargetPlan plan,
        UploadBody body,
        SwiftWrite write,
        ContentHash? expectedHash,
        CancellationToken cancellationToken)
    {
        ItemId id = plan.Id;
        string name = SwiftPaths.ToName(id);
        SwiftLog.Request(_logger, "Put", name);
        using HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Put,
                Path = session.ObjectPath(name),
                Operation = "Uploading an object",
                Item = id,
                ErrorContext = SwiftErrorContext.NewName,
                Body = body,
                Accept = plan.FailIfExists ? [412] : [],
                Configure = message =>
                {
                    write.Apply(message);
                    if (expectedHash is { Algorithm: HashAlgorithms.Md5 } md5)
                    {
                        message.Headers.TryAddWithoutValidation("ETag", md5.Value);
                    }

                    if (plan.FailIfExists)
                    {
                        message.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    }
                },
            },
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw StorageException.AlreadyExists(SwiftPaths.ParentOf(id)!.Value, SwiftPaths.NameOf(id));
        }

        string? etag = SwiftPaths.NormalizeETag(ObjectHead.Get(response, "ETag"));
        UploadDigest.Verify(body.Md5, etag, id);
        return NewFileItem(id, body.BytesSent, etag, write, large: false);
    }

    private async Task<StorageItem> SegmentedFromStreamAsync(
        SwiftSession session,
        UploadTargetPlan plan,
        Stream content,
        long? length,
        long partSize,
        byte[] firstBuffer,
        int firstCount,
        SwiftWrite write,
        ContentHash? expectedHash,
        TransferProgress progress,
        CancellationToken cancellationToken)
    {
        ItemId id = plan.Id;
        string name = SwiftPaths.ToName(id);
        string prefix;
        try
        {
            await EnsureSegmentContainerAsync(session, cancellationToken).ConfigureAwait(false);
            prefix = SegmentPrefix(session, name, NewSessionId());
        }
        catch
        {
            PartBuffers.Return(firstBuffer);
            throw;
        }

        int parallel = PartBuffers.Parallelism(partSize, Info.Limits.MaxParallelParts);
        int maxSegments = session.Info.MaxManifestSegments;
        var segments = new ConcurrentDictionary<int, SegmentRef>();
        using var whole = expectedHash is { Algorithm: HashAlgorithms.Md5 } ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(parallel, parallel);
        var running = new List<Task>();
        Exception? firstFailure = null;
        long total = 0;
        int count = 0;
        byte[]? pending = firstBuffer;
        int pendingCount = firstCount;

        try
        {
            while (true)
            {
                await slots.WaitAsync(failed.Token).ConfigureAwait(false);
                byte[] buffer;
                int read;
                if (pending is not null)
                {
                    buffer = pending;
                    read = pendingCount;
                    pending = null;
                }
                else
                {
                    long want = length is { } known ? Math.Min(partSize, known - total) : partSize;
                    if (want <= 0)
                    {
                        slots.Release();
                        break;
                    }

                    buffer = PartBuffers.Rent(partSize);
                    try
                    {
                        read = await ReadFullAsync(content, buffer, (int)want, failed.Token).ConfigureAwait(false);
                        if (length is not null && read < want)
                        {
                            throw StorageException.Integrity("the content ended before the announced length");
                        }
                    }
                    catch
                    {
                        PartBuffers.Return(buffer);
                        slots.Release();
                        throw;
                    }

                    if (read == 0)
                    {
                        PartBuffers.Return(buffer);
                        slots.Release();
                        break;
                    }
                }

                int index = count++;
                if (count > maxSegments)
                {
                    PartBuffers.Return(buffer);
                    slots.Release();
                    throw StorageException.TooLarge(null, partSize * maxSegments);
                }

                whole?.AppendData(buffer, 0, read);
                total += read;
                byte[] segmentBuffer = buffer;
                int segmentLength = read;
                string segmentName = prefix + SegmentNumber(index);
                running.Add(Task.Run(
                    async () =>
                    {
                        try
                        {
                            SegmentRef segment = await PutSegmentAsync(session, segmentName, segmentBuffer, segmentLength, progress, id, failed.Token).ConfigureAwait(false);
                            segments[index] = segment;
                        }
                        catch (Exception exception)
                        {
                            Interlocked.CompareExchange(ref firstFailure, exception, null);
                            await failed.CancelAsync().ConfigureAwait(false);
                            throw;
                        }
                        finally
                        {
                            PartBuffers.Return(segmentBuffer);
                            slots.Release();
                        }
                    },
                    CancellationToken.None));

                bool last = length is { } size ? total >= size : read < partSize;
                if (last)
                {
                    break;
                }
            }

            await Task.WhenAll(running).ConfigureAwait(false);
            if (whole is not null && !string.Equals(Convert.ToHexStringLower(whole.GetHashAndReset()), expectedHash!.Value, StringComparison.OrdinalIgnoreCase))
            {
                throw StorageException.Integrity("the content does not have the expected MD5 digest", id);
            }

            SwiftLog.LargeUpload(_logger, name, total, count);
            List<SegmentRef> ordered = [.. segments.OrderBy(pair => pair.Key).Select(pair => pair.Value)];
            string? etag = await PutManifestAsync(session, id, ordered, write, plan.FailIfExists, cancellationToken).ConfigureAwait(false);
            return NewFileItem(id, total, etag, write, large: true);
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
            catch (Exception segmentFailure) when (segmentFailure is StorageException or OperationCanceledException or IOException)
            {
                // Collected below: the first failure of a segment is what the caller sees.
            }

            await DiscardSegmentsAsync(session, prefix).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            // Network failures arrive as storage failures already; a bare I/O failure is the caller's stream.
            Exception reported = Volatile.Read(ref firstFailure) ?? exception;
            if (reported is StorageException or IOException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(reported);
            }

            throw SwiftErrors.FromTransport(reported, "Uploading an object", id);
        }
    }

    /// <summary>Stores an empty object; returns its entity tag.</summary>
    internal async Task<string?> PutEmptyAsync(SwiftSession session, ItemId id, SwiftWrite write, bool failIfExists, CancellationToken cancellationToken)
    {
        using var empty = new MemoryStream([], writable: false);
        StorageItem item = await PutObjectAsync(
            session,
            new UploadTargetPlan(id, failIfExists, null),
            new UploadBody(empty, 0, new TransferProgress(null, _clock)),
            write,
            expectedHash: null,
            cancellationToken).ConfigureAwait(false);
        return item.Version;
    }

    /// <summary>Stores one segment with its MD5 digest, which the store verifies.</summary>
    internal async Task<SegmentRef> PutSegmentAsync(
        SwiftSession session,
        string segmentName,
        byte[] buffer,
        int count,
        TransferProgress? progress,
        ItemId item,
        CancellationToken cancellationToken)
    {
        string md5 = Convert.ToHexStringLower(MD5.HashData(buffer.AsSpan(0, count)));
        using var source = new MemoryStream(buffer, 0, count, writable: false);
        var body = new UploadBody(source, count, progress ?? new TransferProgress(null, _clock));
        using HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Put,
                Path = session.SegmentPath(segmentName),
                Operation = "Uploading a segment",
                Item = item,
                ErrorContext = SwiftErrorContext.NewName,
                Body = body,
                Configure = message => message.Headers.TryAddWithoutValidation("ETag", md5),
            },
            cancellationToken).ConfigureAwait(false);
        string etag = SwiftPaths.NormalizeETag(ObjectHead.Get(response, "ETag")) ?? md5;
        UploadDigest.Verify(md5, etag, item);
        return new SegmentRef(session.SegmentContainer, segmentName, etag, count);
    }

    /// <summary>Writes the manifest of a static large object; returns the object's entity tag.</summary>
    internal async Task<string?> PutManifestAsync(
        SwiftSession session,
        ItemId id,
        IReadOnlyList<SegmentRef> segments,
        SwiftWrite write,
        bool failIfExists,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        string name = SwiftPaths.ToName(id);
        List<SloManifestEntry> manifest =
        [
            .. segments.Select(segment => new SloManifestEntry
            {
                Path = "/" + segment.Container + "/" + segment.Name,
                Etag = segment.ETag,
                SizeBytes = segment.Size,
            }),
        ];
        byte[] json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest, SwiftJsonContext.Default.ListSloManifestEntry);
        SwiftLog.Request(_logger, "Put manifest", name);
        using HttpResponseMessage response = await session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Put,
                Path = session.ObjectPath(name),
                Query = "multipart-manifest=put",
                Operation = "Writing the manifest of a large object",
                Item = id,
                ErrorContext = SwiftErrorContext.Manifest,
                Content = () => new ByteArrayContent(json),
                Accept = failIfExists ? [412] : [],
                Configure = message =>
                {
                    if (metadata is not null)
                    {
                        foreach ((string key, string value) in metadata)
                        {
                            message.Headers.TryAddWithoutValidation(key, value);
                        }
                    }

                    write.Apply(message);
                    if (failIfExists)
                    {
                        message.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    }
                },
            },
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw StorageException.AlreadyExists(SwiftPaths.ParentOf(id)!.Value, SwiftPaths.NameOf(id));
        }

        return SwiftPaths.NormalizeETag(ObjectHead.Get(response, "ETag"));
    }

    /// <summary>Writes the zero-byte marker object of a folder, optionally with a kept modification time.</summary>
    internal async Task PutMarkerAsync(SwiftSession session, ItemId folder, DateTimeOffset? modifiedUtc, CancellationToken cancellationToken)
    {
        string name = SwiftPaths.ToName(folder);
        SwiftLog.Request(_logger, "Put marker", name);
        await session.SendAndCloseAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Put,
                Path = session.ObjectPath(name),
                Operation = "Creating a folder",
                Item = folder,
                ErrorContext = SwiftErrorContext.NewName,
                Content = () => new ByteArrayContent([]),
                Configure = message => new SwiftWrite(SwiftConstants.DirectoryContentType, modifiedUtc).Apply(message),
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps a folder alive after its last child left it: a folder without a marker exists only as long as
    /// something lives below it. Best effort; a failure is logged and does not fail the operation that ran.
    /// </summary>
    internal async Task KeepFolderAsync(SwiftSession session, ItemId? folder, CancellationToken cancellationToken)
    {
        if (folder is not { } parent || SwiftPaths.IsRoot(parent))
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
            SwiftLog.KeepFolderFailed(_logger, exception);
        }
    }

    internal StorageItem NewFileItem(ItemId id, long length, string? etag, SwiftWrite write, bool large) => new()
    {
        Id = id,
        ParentId = SwiftPaths.ParentOf(id),
        Name = SwiftPaths.NameOf(id),
        Kind = ItemKind.File,
        Size = length,
        ModifiedUtc = write.ModifiedUtc is { } kept ? SwiftMetadata.TruncateToSeconds(kept.ToUniversalTime()) : Now(),
        Version = etag,
        ContentVersion = etag,
        Hashes = !large && SwiftPaths.Md5FromETag(etag) is { } md5 ? [md5] : [],
        MimeType = write.ContentType,
    };

    /// <summary>The eight-digit number of a segment, so that segment names sort in file order.</summary>
    internal static string SegmentNumber(long index) => index.ToString("D8", System.Globalization.CultureInfo.InvariantCulture);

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

    /// <summary>
    /// The in-memory segment buffers of uploads whose content cannot be read in parallel: at most 64 MiB per
    /// segment unless the segment count limit needs larger ones, at most 256 MiB in flight per upload (fewer
    /// segments in parallel when segments are large), pooled up to 64 MiB.
    /// </summary>
    internal static class PartBuffers
    {
        private const long PreferredMaximum = 64L << 20;
        private const long MaxBytesInFlight = 256L << 20;
        private const int MaxPooledSize = 64 << 20;

        /// <summary>The segment size for buffered segments: the wanted size, bounded for memory, never below what the segment limit needs.</summary>
        public static long Bound(long wanted, long? length, int maxSegments)
        {
            long needed = length is { } total && total > 0 ? ((total - 1) / Math.Max(1, maxSegments)) + 1 : 0;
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
}
