using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>Where new content goes and under which preconditions the service may store it.</summary>
/// <param name="Id">The handle of the file.</param>
/// <param name="FailIfExists">The service must refuse when a live object of the name exists (<c>ifGenerationMatch=0</c>).</param>
/// <param name="IfVersion">The service must refuse unless the object still has this version.</param>
internal readonly record struct GcsUploadTarget(ItemId Id, bool FailIfExists, GcsVersion? IfVersion)
{
    /// <summary>The precondition parameters.</summary>
    public GcsQuery AddPreconditions(GcsQuery query)
    {
        if (IfVersion is { } version)
        {
            version.AddPreconditions(query);
        }
        else if (FailIfExists)
        {
            query.Add("ifGenerationMatch", 0L);
        }

        return query;
    }

    /// <summary>Whether the request carries a precondition (and may therefore be repeated safely).</summary>
    public bool Conditional => FailIfExists || IfVersion is not null;
}

internal sealed partial class GcsStorageProvider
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

        GcsSession session = RequireWritableSession();
        options ??= UploadOptions.Default;
        if (length > GcsConstants.MaxObjectSize)
        {
            throw StorageException.TooLarge(length, GcsConstants.MaxObjectSize);
        }

        GcsUploadTarget resolved = await ResolveUploadTargetAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        var throttle = new ProgressThrottle(progress, _clock);
        long limit = session.SimpleUploadLimit;

        // Small content goes in one request; content of unknown length is looked at first.
        byte[] first = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, Math.Min(limit, length ?? limit) + (length is null ? 1 : 0)));
        try
        {
            int wanted = (int)(length is { } known ? Math.Min(known, limit + 1) : limit + 1);
            wanted = Math.Min(wanted, first.Length);
            int read = await GcsUploadSession.ReadFullAsync(content, first, wanted, cancellationToken).ConfigureAwait(false);
            if (length is { } total && read < Math.Min(total, wanted))
            {
                throw new IOException($"The content ended after {read} of {total} bytes.");
            }

            if (read <= limit && (length is null || length == read))
            {
                StorageItem small = await PutSimpleAsync(session, resolved, first.AsMemory(0, read), options, throttle, cancellationToken).ConfigureAwait(false);
                throttle.Flush();
                return small;
            }

            StorageItem large = await PutChunkedAsync(session, resolved, first.AsMemory(0, read), content, length, options, throttle, cancellationToken).ConfigureAwait(false);
            throttle.Flush();
            return large;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(first);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(parent, nameof(parent));
        ArgumentException.ThrowIfNullOrEmpty(name);
        GcsSession session = RequireWritableSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (!GcsKeys.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        GcsKeys.CheckNewName(parent, name, isFolder: true);
        ItemId id = GcsKeys.Child(parent, name, isFolder: true);

        Task<bool> parentExists = FolderExistsAsync(session, parent, cancellationToken);
        Task<StorageItem?> folder = ProbeFolderAsync(session, id, cancellationToken);
        Task<GcsObject?> file = GetObjectAsync(session, GcsKeys.Child(parent, name, isFolder: false), cancellationToken);
        await Task.WhenAll(parentExists, folder, file).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        if (await folder.ConfigureAwait(false) is not null || await file.ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        if (session.Hierarchical)
        {
            return await InsertFolderAsync(session, id, cancellationToken).ConfigureAwait(false);
        }

        GcsObject marker;
        try
        {
            marker = await PutMarkerAsync(session, id, modifiedUtc: null, failIfExists: true, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw StorageException.AlreadyExists(parent, name, exception);
        }

        return new StorageItem
        {
            Id = id,
            ParentId = parent,
            Name = name,
            Kind = ItemKind.Folder,
            ModifiedUtc = ModifiedTimeOf(marker) ?? Now(),
        };
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(item, nameof(item));
        GcsSession session = RequireWritableSession();
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is null)
        {
            if (createdUtc is not null)
            {
                throw StorageException.NotSupported("setting the creation time");
            }

            return await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        DateTimeOffset modified = TruncateToSeconds(modifiedUtc.Value.ToUniversalTime());
        if (!GcsKeys.IsFolder(item))
        {
            GcsObject patched = await PatchModifiedTimeAsync(session, GcsKeys.ToName(item), item, modified, cancellationToken).ConfigureAwait(false);
            return FileItem(session, patched, item);
        }

        if (GcsKeys.IsRoot(item))
        {
            throw StorageException.NotSupported("setting the time of the root folder");
        }

        if (session.Hierarchical)
        {
            throw StorageException.NotSupported("setting the time of a folder of a bucket with hierarchical namespace");
        }

        StorageItem folder = await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (folder.Has(ItemFlags.Implicit))
        {
            try
            {
                await PutMarkerAsync(session, item, modified, failIfExists: true, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
            {
                // A marker appeared meanwhile: give it the time instead.
                await PatchModifiedTimeAsync(session, GcsKeys.ToName(item), item, modified, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await PatchModifiedTimeAsync(session, GcsKeys.ToName(item), item, modified, cancellationToken).ConfigureAwait(false);
        }

        return folder with { ModifiedUtc = modified, Flags = folder.Flags & ~ItemFlags.Implicit };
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

        GcsSession session = RequireWritableSession();
        options ??= UploadOptions.Default;
        if (totalLength > GcsConstants.MaxObjectSize)
        {
            throw StorageException.TooLarge(totalLength, GcsConstants.MaxObjectSize);
        }

        GcsUploadTarget resolved = await ResolveUploadTargetAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        return await StartSessionAsync(session, resolved, totalLength, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        GcsSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        GcsUploadState? state = GcsUploadState.TryParse(resumeToken);
        if (state is null
            || !session.Writable
            || !string.Equals(state.Bucket, session.Bucket, StringComparison.Ordinal)
            || !IsStorageAddress(session, new Uri(state.SessionUri))
            || _clock.GetUtcNow() >= state.Started + GcsConstants.SessionLifetime)
        {
            return null;
        }

        var upload = new GcsUploadSession(this, session, state, fresh: false, expectedMd5: null);
        return await upload.TryAttachAsync(cancellationToken).ConfigureAwait(false) ? upload : null;
    }

    // ------------------------------------------------------------------------------------------------------
    // Targets

    /// <summary>
    /// Resolves where an upload goes and applies the conflict rule and the version precondition as far as they
    /// can be checked before any data is sent; the service checks them again when it stores the object.
    /// </summary>
    internal async Task<GcsUploadTarget> ResolveUploadTargetAsync(GcsSession session, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        GcsVersion? ifVersion = null;
        if (options.IfVersion is { } expected)
        {
            ifVersion = GcsVersion.Parse(expected);
        }

        if (target.Existing is { } existing)
        {
            GcsKeys.Validate(existing, nameof(target));
            if (GcsKeys.IsFolder(existing))
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            GcsObject current = await GetObjectAsync(session, existing, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(existing);
            CheckVersion(existing, current, options.IfVersion);
            return new GcsUploadTarget(existing, FailIfExists: false, ifVersion);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        GcsKeys.Validate(parent, nameof(target));
        if (!GcsKeys.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        GcsKeys.CheckNewName(parent, name, isFolder: false);
        ItemId fileId = GcsKeys.Child(parent, name, isFolder: false);
        bool needFile = options.Conflict != ConflictPolicy.Replace || options.IfVersion is not null;
        Task<bool> parentExists = FolderExistsAsync(session, parent, cancellationToken);
        Task<StorageItem?> sameNameFolder = ProbeFolderAsync(session, GcsKeys.Child(parent, name, isFolder: true), cancellationToken);
        Task<GcsObject?> sameNameFile = needFile ? GetObjectAsync(session, fileId, cancellationToken) : Task.FromResult<GcsObject?>(null);
        await Task.WhenAll(parentExists, sameNameFolder, sameNameFile).ConfigureAwait(false);

        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        bool folderTaken = await sameNameFolder.ConfigureAwait(false) is not null;
        GcsObject? file = await sameNameFile.ConfigureAwait(false);
        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                if (folderTaken || file is not null)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                return new GcsUploadTarget(fileId, FailIfExists: true, null);

            case ConflictPolicy.Rename:
                if (!folderTaken && file is null)
                {
                    return new GcsUploadTarget(fileId, FailIfExists: true, null);
                }

                string free = await FindFreeNameAsync(session, parent, name, isFolder: false, cancellationToken).ConfigureAwait(false);
                return new GcsUploadTarget(GcsKeys.Child(parent, free, isFolder: false), FailIfExists: true, null);

            default:
                if (folderTaken)
                {
                    throw StorageException.WrongItemType(GcsKeys.Child(parent, name, isFolder: true), ItemKind.File);
                }

                if (file is not null)
                {
                    CheckVersion(fileId, file, options.IfVersion);
                }

                return new GcsUploadTarget(fileId, FailIfExists: false, file is null ? null : ifVersion);
        }
    }

    /// <summary>The first "name (n)" that is taken neither by a file nor by a folder.</summary>
    internal async Task<string> FindFreeNameAsync(GcsSession session, ItemId parent, string name, bool isFolder, CancellationToken cancellationToken)
    {
        foreach (string candidate in GcsKeys.AlternativeNames(name, isFolder))
        {
            GcsKeys.CheckNewName(parent, candidate, isFolder);
            Task<StorageItem?> folder = ProbeFolderAsync(session, GcsKeys.Child(parent, candidate, isFolder: true), cancellationToken);
            Task<GcsObject?> file = GetObjectAsync(session, GcsKeys.Child(parent, candidate, isFolder: false), cancellationToken);
            await Task.WhenAll(folder, file).ConfigureAwait(false);
            if (await folder.ConfigureAwait(false) is null && await file.ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when the object no longer has the expected version.</summary>
    internal static void CheckVersion(ItemId id, GcsObject current, string? expected)
    {
        if (expected is null)
        {
            return;
        }

        if (GcsVersion.Parse(expected) is not { } version || !version.Matches(current))
        {
            throw StorageException.Conflict(id, "the version no longer matches");
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Content

    /// <summary>Stores small content in one multipart request: metadata (with the CRC-32C and MD5 of the content) and bytes.</summary>
    private async Task<StorageItem> PutSimpleAsync(
        GcsSession session,
        GcsUploadTarget target,
        ReadOnlyMemory<byte> data,
        UploadOptions options,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        string name = GcsKeys.ToName(target.Id);
        string md5 = Convert.ToBase64String(MD5.HashData(data.Span));
        if (options.ExpectedHash is { Algorithm: HashAlgorithms.Md5 } expected
            && !string.Equals(Convert.ToHexStringLower(Convert.FromBase64String(md5)), expected.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.Integrity("the content does not have the expected MD5 digest", target.Id);
        }

        var metadata = new GcsObjectWrite
        {
            Name = name,
            ContentType = options.ContentType,
            Metadata = MetadataFor(options.ModifiedUtc),
            Crc32C = Crc32C.ToBase64(Crc32C.Compute(data.Span)),
            Md5Hash = md5,
        };

        GcsObject stored = await SendMultipartAsync(session, target, metadata, data, options.ContentType, progress, cancellationToken).ConfigureAwait(false);
        return FileItem(session, stored, target.Id);
    }

    /// <summary>Sends one multipart upload request and maps a failed precondition to the conflict rule.</summary>
    private async Task<GcsObject> SendMultipartAsync(
        GcsSession session,
        GcsUploadTarget target,
        GcsObjectWrite metadata,
        ReadOnlyMemory<byte> data,
        string? contentType,
        ProgressThrottle? progress,
        CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(metadata, GcsJsonContext.Default.GcsObjectWrite);
        Uri address = session.Client.Upload(session.ObjectsPath, target.AddPreconditions(new GcsQuery().Add("uploadType", "multipart")));
        GcsLog.Request(_logger, "Put", metadata.Name ?? string.Empty);
        try
        {
            return await session.Client.SendJsonAsync(
                () =>
                {
                    var multipart = new MultipartContent("related", "drivio-" + Guid.NewGuid().ToString("N"));
                    var head = new ByteArrayContent(json);
                    head.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "UTF-8" };
                    multipart.Add(head);
                    var body = new BufferContent(data, written => progress?.Reach(written));
                    body.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType);
                    multipart.Add(body);
                    var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = multipart };
                    request.Options.Set(ProviderHttpRequestOptions.Resendable, true);
                    return request;
                },
                GcsJsonContext.Default.GcsObject,
                new GcsRequest
                {
                    Operation = "Uploading an object",
                    Context = GcsErrorContext.UploadWithChecksum,
                    Item = target.Id,
                    Idempotent = target.Conditional,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw PreconditionFailure(target, exception);
        }
    }

    /// <summary>Stores large content or content of unknown length through a resumable upload, chunk by chunk.</summary>
    private async Task<StorageItem> PutChunkedAsync(
        GcsSession session,
        GcsUploadTarget target,
        ReadOnlyMemory<byte> head,
        Stream content,
        long? length,
        UploadOptions options,
        ProgressThrottle progress,
        CancellationToken cancellationToken)
    {
        GcsUploadSession upload = await StartSessionAsync(session, target, length, options, cancellationToken).ConfigureAwait(false);
        int chunk = (int)session.ChunkSize;
        var source = new HeadThenRest(head, content);
        byte[] current = ArrayPool<byte>.Shared.Rent(chunk);
        byte[] next = ArrayPool<byte>.Shared.Rent(chunk);
        bool completed = false;
        try
        {
            long offset = 0;
            int chunks = 0;
            int currentCount = await source.ReadAsync(current, Want(length, offset, chunk), cancellationToken).ConfigureAwait(false);
            while (true)
            {
                bool isLast;
                int nextCount = 0;
                if (length is { } total)
                {
                    if (currentCount < Want(length, offset, chunk))
                    {
                        throw new IOException($"The content ended after {offset + currentCount} of {total} bytes.");
                    }

                    isLast = offset + currentCount >= total;
                }
                else if (currentCount < chunk)
                {
                    isLast = true;
                }
                else
                {
                    // Look ahead: the next chunk decides whether this one is the last.
                    nextCount = await source.ReadAsync(next, chunk, cancellationToken).ConfigureAwait(false);
                    isLast = nextCount == 0;
                }

                long chunkOffset = offset;
                await upload.WriteBufferAsync(offset, current.AsMemory(0, currentCount), isLast, sent => progress.Reach(chunkOffset + sent), cancellationToken).ConfigureAwait(false);
                chunks++;
                offset += currentCount;
                if (isLast)
                {
                    break;
                }

                if (length is null)
                {
                    (current, next) = (next, current);
                    currentCount = nextCount;
                }
                else
                {
                    currentCount = await source.ReadAsync(current, Want(length, offset, chunk), cancellationToken).ConfigureAwait(false);
                }
            }

            StorageItem item = await upload.CompleteAsync(cancellationToken).ConfigureAwait(false);
            completed = true;
            GcsLog.ChunkedUpload(_logger, GcsKeys.ToName(target.Id), offset, chunks);
            return item;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(current);
            ArrayPool<byte>.Shared.Return(next);
            if (!completed)
            {
                await CancelQuietlyAsync(upload).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The size of the chunk at <paramref name="offset"/>: a whole chunk, or what is left of a known length.</summary>
    private static int Want(long? length, long offset, int chunk) =>
        length is { } total ? (int)Math.Min(chunk, Math.Max(0, total - offset)) : chunk;

    /// <summary>Reads the bytes that were already taken from the caller's stream first, then the rest of the stream.</summary>
    private sealed class HeadThenRest(ReadOnlyMemory<byte> head, Stream rest)
    {
        private ReadOnlyMemory<byte> _head = head;

        /// <summary>Fills <paramref name="buffer"/> with up to <paramref name="count"/> bytes; fewer only at the end of the content.</summary>
        public async Task<int> ReadAsync(byte[] buffer, int count, CancellationToken cancellationToken)
        {
            int total = 0;
            if (!_head.IsEmpty)
            {
                int take = Math.Min(count, _head.Length);
                _head.Span[..take].CopyTo(buffer);
                _head = _head[take..];
                total = take;
            }

            while (total < count)
            {
                int read = await rest.ReadAsync(buffer.AsMemory(total, count - total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }
    }

    /// <summary>Cancels an upload session that will not be finished, best effort, without the caller's token.</summary>
    private async Task CancelQuietlyAsync(GcsUploadSession upload)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await upload.AbortAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException or InvalidOperationException)
        {
            GcsLog.CancelFailed(_logger, exception);
        }
    }

    /// <summary>Starts a resumable upload session for a resolved target.</summary>
    internal async Task<GcsUploadSession> StartSessionAsync(GcsSession session, GcsUploadTarget target, long? totalLength, UploadOptions options, CancellationToken cancellationToken)
    {
        string name = GcsKeys.ToName(target.Id);
        string contentType = string.IsNullOrEmpty(options.ContentType) ? "application/octet-stream" : options.ContentType;
        var metadata = new GcsObjectWrite { ContentType = options.ContentType, Metadata = MetadataFor(options.ModifiedUtc) };
        Uri address = session.Client.Upload(session.ObjectsPath, target.AddPreconditions(new GcsQuery().Add("uploadType", "resumable").Add("name", name)));
        GcsLog.Request(_logger, "Start upload", name);

        Uri location;
        try
        {
            using HttpResponseMessage response = await session.Client.SendAsync(
                () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = GcsClient.Json(metadata, GcsJsonContext.Default.GcsObjectWrite) };
                    request.Headers.TryAddWithoutValidation("X-Upload-Content-Type", contentType);
                    if (totalLength is { } total)
                    {
                        request.Headers.TryAddWithoutValidation("X-Upload-Content-Length", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    return request;
                },
                new GcsRequest { Operation = "Starting an upload session", Item = target.Id, Idempotent = true },
                cancellationToken).ConfigureAwait(false);

            location = response.Headers.Location is { IsAbsoluteUri: true } given
                ? given
                : throw new StorageException(StorageErrorKind.Transient, "The service started an upload session without naming its address.") { ItemId = target.Id };
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw PreconditionFailure(target, exception);
        }

        if (!IsStorageAddress(session, location))
        {
            throw new StorageException(StorageErrorKind.Unknown, "The service named an upload address on another host; the session was not used.") { ItemId = target.Id };
        }

        var state = new GcsUploadState
        {
            Bucket = session.Bucket,
            SessionUri = location.AbsoluteUri,
            Id = target.Id.Value,
            TotalLength = totalLength,
            FailIfExists = target.FailIfExists && target.IfVersion is null,
            IfVersion = target.IfVersion?.ToString(),
            ContentType = options.ContentType,
            ModifiedUtc = options.ModifiedUtc,
            Started = _clock.GetUtcNow(),
        };

        string? expectedMd5 = options.ExpectedHash is { Algorithm: HashAlgorithms.Md5, Value.Length: 32 } md5 ? md5.Value : null;
        return new GcsUploadSession(this, session, state, fresh: true, expectedMd5);
    }

    /// <summary>Whether an upload session address belongs to the storage endpoint (scheme, host and port), so that no token is ever sent elsewhere.</summary>
    private bool IsStorageAddress(GcsSession session, Uri address) =>
        address.IsAbsoluteUri
        && string.Equals(address.Scheme, _endpoints.Storage.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(address.Host, _endpoints.Storage.Host, StringComparison.OrdinalIgnoreCase)
        && address.Port == _endpoints.Storage.Port
        && address.AbsolutePath.StartsWith("/upload/storage/v1/" + session.BucketPath + "/o", StringComparison.Ordinal);

    /// <summary>A failed precondition of a store: "already exists" under the fail rule, a conflict under a version precondition.</summary>
    private static StorageException PreconditionFailure(GcsUploadTarget target, StorageException exception) =>
        target.IfVersion is null && target.FailIfExists
            ? new StorageException(StorageErrorKind.AlreadyExists, "An object of this name exists already.", exception)
            {
                ItemId = target.Id,
                ProviderCode = exception.ProviderCode,
            }
            : StorageException.Conflict(target.Id, "the version no longer matches", exception);

    /// <summary>The custom metadata of new content: the kept modification time, when one was given.</summary>
    private static Dictionary<string, string?>? MetadataFor(DateTimeOffset? modifiedUtc) =>
        modifiedUtc is { } modified
            ? new Dictionary<string, string?>(StringComparer.Ordinal) { [GcsConstants.ModifiedTimeMetadata] = FormatModifiedTime(modified) }
            : null;

    /// <summary>Writes the modification time into the custom metadata of an object without touching its content.</summary>
    private async Task<GcsObject> PatchModifiedTimeAsync(GcsSession session, string name, ItemId item, DateTimeOffset modified, CancellationToken cancellationToken)
    {
        var patch = new GcsObjectPatch { Metadata = MetadataFor(modified) };
        GcsLog.Request(_logger, "Patch", name);
        try
        {
            return await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Patch, session.Client.Api(session.ObjectPath(name))) { Content = GcsClient.Json(patch, GcsJsonContext.Default.GcsObjectPatch) },
                GcsJsonContext.Default.GcsObject,
                new GcsRequest { Operation = "Setting the modification time", Item = item, Idempotent = true },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw StorageException.NotFound(item, exception);
        }
    }

    /// <summary>Writes the zero-byte marker object of a folder in a flat bucket, optionally with a kept modification time.</summary>
    internal Task<GcsObject> PutMarkerAsync(GcsSession session, ItemId folder, DateTimeOffset? modifiedUtc, bool failIfExists, CancellationToken cancellationToken)
    {
        var metadata = new GcsObjectWrite
        {
            Name = GcsKeys.ToName(folder),
            Metadata = MetadataFor(modifiedUtc),
            Crc32C = Crc32C.ToBase64(Crc32C.Compute([])),
        };

        return SendMultipartAsync(session, new GcsUploadTarget(folder, failIfExists, null), metadata, ReadOnlyMemory<byte>.Empty, null, null, cancellationToken);
    }

    /// <summary>Creates a folder resource in a bucket with hierarchical namespace.</summary>
    private async Task<StorageItem> InsertFolderAsync(GcsSession session, ItemId id, CancellationToken cancellationToken)
    {
        string name = GcsKeys.ToName(id);
        GcsLog.Request(_logger, "Create folder", name);
        try
        {
            GcsFolder created = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Post, session.Client.Api(session.FoldersPath))
                {
                    Content = GcsClient.Json(new GcsFolderInsert { Name = name }, GcsJsonContext.Default.GcsFolderInsert),
                },
                GcsJsonContext.Default.GcsFolder,
                new GcsRequest { Operation = "Creating a folder", Item = id },
                cancellationToken).ConfigureAwait(false);
            return new StorageItem
            {
                Id = id,
                ParentId = GcsKeys.ParentOf(id),
                Name = GcsKeys.NameOf(id),
                Kind = ItemKind.Folder,
                ModifiedUtc = created.UpdateTime is { } updated ? TruncateToSeconds(updated) : Now(),
                CreatedUtc = created.CreateTime is { } time ? TruncateToSeconds(time) : null,
            };
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw StorageException.AlreadyExists(GcsKeys.ParentOf(id) ?? GcsKeys.RootId, GcsKeys.NameOf(id), exception);
        }
    }

    /// <summary>
    /// Keeps a folder of a flat bucket alive after its last child left it: a folder without a marker exists
    /// only as long as something lives below it. Best effort; a failure is logged and does not fail the
    /// operation that ran.
    /// </summary>
    internal async Task KeepFolderAsync(GcsSession session, ItemId? folder, CancellationToken cancellationToken)
    {
        if (session.Hierarchical || folder is not { } parent || GcsKeys.IsRoot(parent))
        {
            return;
        }

        try
        {
            if (await ProbeFolderAsync(session, parent, cancellationToken).ConfigureAwait(false) is null)
            {
                await PutMarkerAsync(session, parent, modifiedUtc: null, failIfExists: true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            GcsLog.KeepFolderFailed(_logger, exception);
        }
    }
}
