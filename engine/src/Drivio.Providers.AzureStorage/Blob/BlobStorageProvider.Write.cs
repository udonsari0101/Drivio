using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Blob;

/// <summary>Where an upload of the Blob service goes and under which condition the service stores it.</summary>
/// <param name="Id">The handle of the blob.</param>
/// <param name="Container">The container.</param>
/// <param name="Path">The blob name.</param>
/// <param name="IfMatch">The <c>If-Match</c> condition: a quoted entity tag, <c>*</c> for "must exist", or <c>null</c>.</param>
/// <param name="IfNoneMatch">The <c>If-None-Match</c> condition: <c>*</c> for "must not exist", or <c>null</c>.</param>
/// <param name="IsReplace">Whether the target is an existing file (the condition then decides between not found and a stale version).</param>
internal sealed record BlobTarget(ItemId Id, string Container, string Path, string? IfMatch, string? IfNoneMatch, bool IsReplace);

/// <summary>What is stored with new content besides the bytes.</summary>
/// <param name="ContentType">The MIME type, or <c>null</c> to leave the service's default.</param>
/// <param name="ModifiedUtc">The modification time to keep in the metadata, or <c>null</c>.</param>
internal sealed record BlobWrite(string? ContentType, DateTimeOffset? ModifiedUtc)
{
    public static BlobWrite From(UploadOptions options) => new(options.ContentType, options.ModifiedUtc);

    /// <summary>The user metadata of new content.</summary>
    public IEnumerable<KeyValuePair<string, string>> Metadata()
    {
        if (ModifiedUtc is { } modified)
        {
            yield return new KeyValuePair<string, string>(AzureConstants.ModifiedTimeMetadata, AzureValues.FormatIsoTime(modified));
        }
    }
}

internal sealed partial class BlobStorageProvider
{
    /// <inheritdoc />
    public override async Task<StorageItem> UploadAsync(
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

        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length > AzureConstants.MaxBlobSize)
        {
            throw StorageException.TooLarge(length, AzureConstants.MaxBlobSize);
        }

        BlobTarget resolved = await ResolveUploadTargetAsync(client, target, options, cancellationToken).ConfigureAwait(false);
        var throttle = new ProgressThrottle(progress, Clock);
        StorageItem item = await UploadContentAsync(client, resolved, content, length, BlobWrite.From(options), options.ExpectedHash, throttle, cancellationToken)
            .ConfigureAwait(false);
        throttle.Flush();
        return item;
    }

    /// <inheritdoc />
    public override async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        CheckId(parent, nameof(parent));
        ArgumentException.ThrowIfNullOrEmpty(name);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        if (!AzurePaths.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        Paths.CheckNewName(parent, name, isFolder: true);
        ItemId id = AzurePaths.Child(parent, name, isFolder: true);
        AzureLocation location = Paths.Locate(id);
        if (location.IsContainerRoot)
        {
            return await CreateContainerAsync(client, id, name, cancellationToken).ConfigureAwait(false);
        }

        Task<bool> parentExists = FolderExistsAsync(client, parent, cancellationToken);
        Task<StorageItem?> taken = TryGetChildAsync(parent, name, cancellationToken).AsTask();
        await Task.WhenAll(parentExists, taken).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        if (await taken.ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        AzureHeaders headers = await PutMarkerAsync(client, location, modifiedUtc: null, onlyIfAbsent: true, id, cancellationToken).ConfigureAwait(false);
        return StorageItem.Folder(id, name, parent, headers.LastModified ?? Now());
    }

    /// <inheritdoc />
    public override async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        CheckId(item, nameof(item));
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is null)
        {
            if (createdUtc is not null)
            {
                throw StorageException.NotSupported("setting the creation time");
            }

            return await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        DateTimeOffset modified = modifiedUtc.Value.ToUniversalTime();
        AzureLocation location = Paths.Locate(item);
        if (location.IsFolder)
        {
            if (location.IsAccount || location.IsContainerRoot)
            {
                throw StorageException.NotSupported("setting the time of a container");
            }

            StorageItem folder = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            await PutMarkerAsync(client, location, modified, onlyIfAbsent: false, item, cancellationToken).ConfigureAwait(false);
            return folder with { ModifiedUtc = modified, Flags = folder.Flags & ~ItemFlags.Implicit };
        }

        for (int attempt = 0; ; attempt++)
        {
            AzureHeaders head = await HeadBlobAsync(client, location.Container!, location.Path, null, item, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            var metadata = new Dictionary<string, string>(head.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                [AzureConstants.ModifiedTimeMetadata] = AzureValues.FormatIsoTime(modified),
            };
            AzureRequest request = new AzureRequest(HttpMethod.Put, location.Container, location.Path)
                .WithQuery("comp", "metadata")
                .WithMetadata(metadata);
            request.IfMatch = head.ETag is { } etag ? AzureValues.QuoteETag(etag) : null;
            try
            {
                AzureHeaders written = await client.SendForHeadersAsync(request, AzureOperation.SetTimes, item, cancellationToken).ConfigureAwait(false);
                StorageItem current = FileItem(head, item);
                return current with { ModifiedUtc = modified, Version = written.ETag ?? current.Version, ContentVersion = written.ETag ?? current.ContentVersion };
            }
            catch (AzureRequestException exception) when (exception.IsConditionFailure && attempt == 0)
            {
                // Changed between the look and the write: look again once.
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Targets

    /// <summary>
    /// Resolves where an upload goes and applies the conflict rule as far as it can be checked before any
    /// data is sent; the rest is a condition the service enforces when the content is stored.
    /// </summary>
    internal async Task<BlobTarget> ResolveUploadTargetAsync(AzureClient client, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            CheckId(existing, nameof(target));
            AzureLocation location = Paths.Locate(existing);
            if (location.IsFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            if (location.Path.Length == 0)
            {
                throw StorageException.NotFound(existing);
            }

            return new BlobTarget(existing, location.Container!, location.Path, options.IfVersion is { } version ? AzureValues.QuoteETag(version) : "*", null, IsReplace: true);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        CheckId(parent, nameof(target));
        if (!AzurePaths.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        Paths.CheckNewName(parent, name, isFolder: false);
        ItemId fileId = AzurePaths.Child(parent, name, isFolder: false);
        Task<bool> parentExists = FolderExistsAsync(client, parent, cancellationToken);
        Task<StorageItem?> sameNameFolder = ProbeFolderAsync(client, AzurePaths.Child(parent, name, isFolder: true), Paths.Locate(AzurePaths.Child(parent, name, isFolder: true)), cancellationToken);
        Task<AzureHeaders?> sameNameFile = options.Conflict == ConflictPolicy.Rename
            ? HeadBlobAsync(client, Paths.Locate(fileId).Container!, Paths.Locate(fileId).Path, null, fileId, cancellationToken)
            : Task.FromResult<AzureHeaders?>(null);
        await Task.WhenAll(parentExists, sameNameFolder, sameNameFile).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        bool folderTaken = await sameNameFolder.ConfigureAwait(false) is not null;
        AzureHeaders? file = await sameNameFile.ConfigureAwait(false);
        if (file is not null && IsFolderMarker(file.Metadata))
        {
            folderTaken = true;
        }

        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                if (folderTaken)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                return Target(fileId, ifMatch: null, ifNoneMatch: "*");

            case ConflictPolicy.Rename:
                if (!folderTaken && file is null)
                {
                    return Target(fileId, ifMatch: null, ifNoneMatch: "*");
                }

                string free = await FindFreeNameAsync(parent, name, isFolder: false, cancellationToken).ConfigureAwait(false);
                return Target(AzurePaths.Child(parent, free, isFolder: false), ifMatch: null, ifNoneMatch: "*");

            default:
                if (folderTaken)
                {
                    throw StorageException.WrongItemType(AzurePaths.Child(parent, name, isFolder: true), ItemKind.File);
                }

                return Target(fileId, options.IfVersion is { } version ? AzureValues.QuoteETag(version) : null, ifNoneMatch: null);
        }

        BlobTarget Target(ItemId id, string? ifMatch, string? ifNoneMatch)
        {
            AzureLocation location = Paths.Locate(id);
            return new BlobTarget(id, location.Container!, location.Path, ifMatch, ifNoneMatch, IsReplace: false);
        }
    }

    /// <summary>The first "name (n)" that is taken neither by a file nor by a folder.</summary>
    internal async Task<string> FindFreeNameAsync(ItemId parent, string name, bool isFolder, CancellationToken cancellationToken)
    {
        foreach (string candidate in AzurePaths.AlternativeNames(name, isFolder))
        {
            Paths.CheckNewName(parent, candidate, isFolder);
            if (await TryGetChildAsync(parent, candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    // ------------------------------------------------------------------------------------------------------
    // Content

    /// <summary>
    /// Stores content under a blob: one request for small or empty content, blocks sent in parallel and
    /// committed with a block list for large or unknown-length content.
    /// </summary>
    internal async Task<StorageItem> UploadContentAsync(
        AzureClient client,
        BlobTarget target,
        Stream content,
        long? length,
        BlobWrite write,
        ContentHash? expectedHash,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        long threshold = Hooks?.SingleUploadThreshold ?? AzureConstants.SingleUploadThreshold;
        if (length is { } known && known <= threshold)
        {
            return await PutBlobAsync(client, target, new UploadBody(content, known, progress), write, expectedHash, cancellationToken).ConfigureAwait(false);
        }

        long blockSize = ChooseBlockSize(length);
        byte[] first = PartBuffers.Rent(blockSize);
        bool handedOver = false;
        try
        {
            int firstCount = await ReadFullAsync(content, first, (int)Math.Min(blockSize, length ?? blockSize), cancellationToken).ConfigureAwait(false);
            if (length is null && firstCount < blockSize)
            {
                using var buffered = new MemoryStream(first, 0, firstCount, writable: false);
                return await PutBlobAsync(client, target, new UploadBody(buffered, firstCount, progress), write, expectedHash, cancellationToken).ConfigureAwait(false);
            }

            if (length is { } total && firstCount < Math.Min(blockSize, total))
            {
                throw StorageException.Integrity($"the content ended after {firstCount} of {total} bytes");
            }

            handedOver = true;
            return await UploadBlocksAsync(client, target, content, length, blockSize, first, firstCount, write, expectedHash, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!handedOver)
            {
                PartBuffers.Return(first);
            }
        }
    }

    /// <summary>The block size for an upload of the given length: the drive's size, raised so that the blocks fit the block limit.</summary>
    internal long ChooseBlockSize(long? totalLength)
    {
        long wanted = BlockSize;
        if (totalLength is { } total && total > 0)
        {
            long needed = ((total - 1) / AzureConstants.MaxBlocks) + 1;
            if (needed > wanted)
            {
                const long MiB = 1L << 20;
                wanted = ((needed + MiB - 1) / MiB) * MiB;
            }
        }

        return Math.Clamp(wanted, 1, AzureConstants.MaxBlockSize);
    }

    /// <summary>One Put Blob request.</summary>
    private async Task<StorageItem> PutBlobAsync(AzureClient client, BlobTarget target, UploadBody body, BlobWrite write, ContentHash? expectedHash, CancellationToken cancellationToken)
    {
        AzureLog.Item(Logger, "Put blob", AzurePaths.Describe(target.Id));
        AzureRequest request = new AzureRequest(HttpMethod.Put, target.Container, target.Path)
            .WithHeader("x-ms-blob-type", "BlockBlob")
            .WithHeader("x-ms-blob-content-type", write.ContentType)
            .WithMetadata(write.Metadata());
        request.Stream = body;
        request.ContentMd5 = AzureValues.Md5ToBase64(expectedHash);
        request.IfMatch = target.IfMatch;
        request.IfNoneMatch = target.IfNoneMatch;
        AzureHeaders headers = await SendWriteAsync(client, request, target, AzureOperation.Upload, cancellationToken).ConfigureAwait(false);

        // The Content-MD5 of a Put Blob answer is the digest the service computed of the blob.
        return NewFileItem(target.Id, body.Length, headers, write, AzureValues.Md5FromBase64(headers["Content-MD5"]));
    }

    /// <summary>Sends a write that carries the target's conditions and maps their failures.</summary>
    internal async Task<AzureHeaders> SendWriteAsync(AzureClient client, AzureRequest request, BlobTarget target, AzureOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendForHeadersAsync(request, operation, target.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "BlobAlreadyExists" || (exception.IsConditionFailure && target.IfNoneMatch is not null))
        {
            throw StorageException.AlreadyExists(AzurePaths.ParentOf(target.Id) ?? AzurePaths.RootId, AzurePaths.NameOf(target.Id), exception);
        }
        catch (AzureRequestException exception) when (exception.IsConditionFailure && target.IsReplace)
        {
            bool exists = await HeadBlobAsync(client, target.Container, target.Path, null, target.Id, cancellationToken).ConfigureAwait(false) is not null;
            throw exists
                ? StorageException.Conflict(target.Id, "the version no longer matches", exception)
                : StorageException.NotFound(target.Id, exception);
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ContainerNotFound")
        {
            throw StorageException.NotFound(AzurePaths.ParentOf(target.Id) ?? AzurePaths.RootId, exception);
        }
    }

    /// <summary>
    /// Reads the content block by block (the first block is already read), sends the blocks in parallel and
    /// commits them. The MD5 of the content is computed while it is read and stored with the blob.
    /// </summary>
    private async Task<StorageItem> UploadBlocksAsync(
        AzureClient client,
        BlobTarget target,
        Stream content,
        long? length,
        long blockSize,
        byte[] firstBuffer,
        int firstCount,
        BlobWrite write,
        ContentHash? expectedHash,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        byte[] sessionId = BlockIds.NewSession();
        int parallel = PartBuffers.Parallelism(blockSize, Info.Limits.MaxParallelParts);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(parallel, parallel);
        var running = new List<Task>();
        var sizes = new ConcurrentDictionary<int, long>();
        Exception? firstFailure = null;
        long total = 0;
        int index = 0;
        byte[]? pending = firstBuffer;
        int pendingCount = firstCount;

        try
        {
            while (true)
            {
                byte[] buffer;
                int count;
                await slots.WaitAsync(failed.Token).ConfigureAwait(false);
                if (pending is not null)
                {
                    buffer = pending;
                    count = pendingCount;
                    pending = null;
                }
                else
                {
                    long want = length is { } known ? Math.Min(blockSize, known - total) : blockSize;
                    if (want <= 0)
                    {
                        slots.Release();
                        break;
                    }

                    buffer = PartBuffers.Rent(blockSize);
                    try
                    {
                        count = await ReadFullAsync(content, buffer, (int)want, failed.Token).ConfigureAwait(false);
                        if (length is { } expectedLength && count < want)
                        {
                            throw StorageException.Integrity($"the content ended after {total + count} of {expectedLength} bytes");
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

                if (index >= AzureConstants.MaxBlocks)
                {
                    PartBuffers.Return(buffer);
                    slots.Release();
                    throw StorageException.TooLarge(null, blockSize * AzureConstants.MaxBlocks);
                }

                md5.AppendData(buffer, 0, count);
                int number = index++;
                total += count;
                byte[] partBuffer = buffer;
                int partCount = count;
                running.Add(Task.Run(
                    async () =>
                    {
                        try
                        {
                            using var body = new MemoryStream(partBuffer, 0, partCount, writable: false);
                            await PutBlockAsync(client, target.Container, target.Path, target.Id, BlockIds.Create(sessionId, number), new UploadBody(body, partCount, progress), failed.Token)
                                .ConfigureAwait(false);
                            sizes[number] = partCount;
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

                bool lastPart = length is { } size ? total >= size : count < blockSize;
                if (lastPart)
                {
                    break;
                }
            }

            await Task.WhenAll(running).ConfigureAwait(false);
            byte[] digest = md5.GetHashAndReset();
            if (expectedHash is { Algorithm: HashAlgorithms.Md5 } expected && !new ContentHash(HashAlgorithms.Md5, Convert.ToHexStringLower(digest)).Matches(expected))
            {
                throw StorageException.Integrity("the content does not have the expected MD5 digest", target.Id);
            }

            AzureLog.BlockUpload(Logger, index, total);
            AzureHeaders headers = await CommitBlocksAsync(
                client,
                target,
                [.. Enumerable.Range(0, index).Select(number => BlockIds.Create(sessionId, number))],
                write,
                digest,
                AzureOperation.Upload,
                cancellationToken).ConfigureAwait(false);
            // The Content-MD5 of a Put Block List answer is the digest of the block list, not of the blob.
            return NewFileItem(target.Id, total, headers, write, new ContentHash(HashAlgorithms.Md5, Convert.ToHexStringLower(digest)));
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
                // Collected below: the first failure of a block is what the caller sees.
            }

            // Uncommitted blocks are discarded by the service; nothing is visible under the name.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            Exception reported = Volatile.Read(ref firstFailure) ?? exception;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(reported);
            throw;
        }
    }

    /// <summary>Sends one block.</summary>
    internal async Task PutBlockAsync(AzureClient client, string container, string path, ItemId item, string blockId, UploadBody body, CancellationToken cancellationToken)
    {
        AzureRequest request = new AzureRequest(HttpMethod.Put, container, path)
            .WithQuery("comp", "block")
            .WithQuery("blockid", blockId);
        request.Stream = body;
        try
        {
            await client.SendForHeadersAsync(request, AzureOperation.UploadPart, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ContainerNotFound")
        {
            throw StorageException.NotFound(AzurePaths.ParentOf(item) ?? AzurePaths.RootId, exception);
        }
    }

    /// <summary>Commits blocks as the blob's content, with the target's conditions.</summary>
    internal async Task<AzureHeaders> CommitBlocksAsync(
        AzureClient client,
        BlobTarget target,
        IReadOnlyList<string> blockIds,
        BlobWrite write,
        byte[]? md5,
        AzureOperation operation,
        CancellationToken cancellationToken)
    {
        AzureRequest request = new AzureRequest(HttpMethod.Put, target.Container, target.Path)
            .WithQuery("comp", "blocklist")
            .WithHeader("x-ms-blob-content-type", write.ContentType)
            .WithHeader("x-ms-blob-content-md5", md5 is null ? null : Convert.ToBase64String(md5))
            .WithMetadata(write.Metadata())
            .WithXml(AzureXml.BuildBlockList(blockIds));
        request.IfMatch = target.IfMatch;
        request.IfNoneMatch = target.IfNoneMatch;
        return await SendWriteAsync(client, request, target, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes the zero-byte marker blob of a folder, optionally with a kept modification time.</summary>
    internal async Task<AzureHeaders> PutMarkerAsync(AzureClient client, AzureLocation folder, DateTimeOffset? modifiedUtc, bool onlyIfAbsent, ItemId id, CancellationToken cancellationToken)
    {
        AzureRequest request = new AzureRequest(HttpMethod.Put, folder.Container, folder.Path)
            .WithHeader("x-ms-blob-type", "BlockBlob")
            .WithHeader("x-ms-meta-" + AzureConstants.FolderMetadata, "true")
            .WithMetadata(new BlobWrite(null, modifiedUtc).Metadata());
        request.IfNoneMatch = onlyIfAbsent ? "*" : null;
        var target = new BlobTarget(id, folder.Container!, folder.Path, null, request.IfNoneMatch, IsReplace: false);
        return await SendWriteAsync(client, request, target, AzureOperation.CreateFolder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a container (account level of a drive without a container).</summary>
    private async Task<StorageItem> CreateContainerAsync(AzureClient client, ItemId id, string name, CancellationToken cancellationToken)
    {
        try
        {
            AzureHeaders headers = await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Put, name).WithQuery("restype", "container"),
                AzureOperation.CreateFolder,
                id,
                cancellationToken).ConfigureAwait(false);
            return StorageItem.Folder(id, name, AzurePaths.RootId, headers.LastModified ?? Now()) with { Version = headers.ETag };
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ContainerAlreadyExists")
        {
            throw StorageException.AlreadyExists(AzurePaths.RootId, name, exception);
        }
    }

    /// <summary>
    /// Keeps a folder alive after its last child left it: a folder without a marker exists only as long as
    /// something lives below it. Best effort; a failure is logged and does not fail the operation that ran.
    /// </summary>
    internal async Task KeepFolderAsync(AzureClient client, ItemId? folder, CancellationToken cancellationToken)
    {
        if (folder is not { } parent || AzurePaths.IsRoot(parent))
        {
            return;
        }

        AzureLocation location = Paths.Locate(parent);
        if (location.IsContainerRoot)
        {
            return;
        }

        try
        {
            if (await ProbeFolderAsync(client, parent, location, cancellationToken).ConfigureAwait(false) is null)
            {
                await PutMarkerAsync(client, location, modifiedUtc: null, onlyIfAbsent: false, parent, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            AzureLog.KeepFolderFailed(Logger, exception);
        }
    }

    private StorageItem NewFileItem(ItemId id, long length, AzureHeaders headers, BlobWrite write, ContentHash? hash)
    {
        return new StorageItem
        {
            Id = id,
            ParentId = AzurePaths.ParentOf(id),
            Name = AzurePaths.NameOf(id),
            Kind = ItemKind.File,
            Size = length,
            ModifiedUtc = write.ModifiedUtc?.ToUniversalTime() ?? headers.LastModified ?? Now(),
            Version = headers.ETag,
            ContentVersion = headers.ETag,
            Hashes = hash is null ? [] : [hash],
            MimeType = write.ContentType,
            Flags = Versioning ? ItemFlags.Versioned : ItemFlags.None,
        };
    }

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

/// <summary>
/// The block ids of an upload: 16 random bytes that name the upload followed by the four-byte big-endian
/// block number, Base64-encoded. All ids of a blob have the same length, as the service requires, and an
/// id tells which upload and which block it belongs to.
/// </summary>
internal static class BlockIds
{
    private const int SessionLength = 16;

    public static byte[] NewSession() => RandomNumberGenerator.GetBytes(SessionLength);

    public static string Create(ReadOnlySpan<byte> session, int number)
    {
        Span<byte> raw = stackalloc byte[SessionLength + 4];
        session.CopyTo(raw);
        BinaryPrimitives.WriteInt32BigEndian(raw[SessionLength..], number);
        return Convert.ToBase64String(raw);
    }

    /// <summary>The block number of an id of the given upload; <c>null</c> for ids of other uploads.</summary>
    public static int? Parse(string id, ReadOnlySpan<byte> session)
    {
        Span<byte> raw = stackalloc byte[32];
        if (!Convert.TryFromBase64String(id, raw, out int written) || written != SessionLength + 4 || !raw[..SessionLength].SequenceEqual(session))
        {
            return null;
        }

        int number = BinaryPrimitives.ReadInt32BigEndian(raw[SessionLength..written]);
        return number >= 0 ? number : null;
    }
}

/// <summary>
/// The in-memory part buffers of uploads whose content cannot be read in parallel: bounded per part and in
/// flight (fewer parts in parallel when parts are large), pooled up to 64 MiB.
/// </summary>
internal static class PartBuffers
{
    private const long MaxBytesInFlight = 256L << 20;
    private const int MaxPooledSize = 64 << 20;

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
