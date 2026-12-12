using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Http;
using Drivio.Providers.WebDav.Protocol;
using Drivio.Providers.WebDav.Upload;

namespace Drivio.Providers.WebDav;

internal sealed partial class WebDavStorageProvider
{
    private const string DefaultContentType = "application/octet-stream";

    /// <summary>How a PUT treats an existing item at the target.</summary>
    private enum PutMode
    {
        /// <summary>Create or replace (new child with <see cref="ConflictPolicy.Replace"/>).</summary>
        CreateOrReplace,

        /// <summary>Create only (<see cref="ConflictPolicy.Fail"/>, or a numbered name of <see cref="ConflictPolicy.Rename"/>).</summary>
        CreateOnly,

        /// <summary>Replace a file that must exist (<see cref="UploadTarget.Replace"/>).</summary>
        ReplaceExisting,
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        options ??= ReadOptions.Default;
        if (DavPath.IsFolder(handle))
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (length == 0)
        {
            return Stream.Null;
        }

        SessionLease lease = AcquireSession();
        try
        {
            WebDavSession session = lease.Session;
            bool ranged = offset > 0 || length is not null;
            using HttpRequestMessage request = NewRequest(HttpMethod.Get, session.Url(handle));
            if (ranged)
            {
                request.Headers.Range = new RangeHeaderValue(offset, length is null ? null : offset + length.Value - 1);
            }

            if (options.IfVersion is { } version && IsStrongTag(version))
            {
                request.Headers.TryAddWithoutValidation("If-Match", version);
            }

            HttpResponseMessage response;
            using (var watchdog = new InactivityWatchdog(RequestTimeout, cancellationToken))
            {
                response = await SendAsync(session.Transport, request, HttpCompletionOption.ResponseHeadersRead, watchdog, connecting: false, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                int status = (int)response.StatusCode;
                switch (status)
                {
                    case 416:
                        // The read starts at or after the end of the file.
                        response.Dispose();
                        lease.Dispose();
                        return Stream.Null;
                    case 412:
                        throw StorageException.Conflict(file, "its version no longer matches");
                    case 404 or 410:
                        throw StorageException.NotFound(file);
                    case 301 or 302 or 307 or 308 or 405:
                        throw StorageException.WrongItemType(file, ItemKind.File);
                    case < 200 or >= 300:
                        throw await FailureAsync(response, request, DavOperation.Read, file, cancellationToken).ConfigureAwait(false);
                }

                if (options.IfVersion is { } expected && response.Headers.ETag is { } tag && !SameEntity(expected, tag.ToString()))
                {
                    throw StorageException.Conflict(file, "its version no longer matches");
                }

                long skip = 0;
                long? limit = length;
                if (status == 206)
                {
                    // Without an unambiguous byte range a partial response could be cached at
                    // the wrong offset. A server may return a wider range that covers ours.
                    if (response.Content.Headers.ContentRange is not { From: long from, To: long to } range
                        || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                        || from > offset || to < offset || to == long.MaxValue
                        || (response.Content.Headers.ContentLength is long size && size != to - from + 1))
                    {
                        throw StorageException.Transient("The server returned an invalid or unrelated byte range.");
                    }

                    skip = offset - from;
                    limit = Math.Min(length ?? long.MaxValue, to - offset + 1);
                    if (Interlocked.Exchange(ref _rangeIgnored, 0) == 1)
                    {
                        // Stored as a quirk earlier, but the server honours Range now: forget it.
                        StoreQuirks();
                    }
                }
                else if (ranged)
                {
                    // The server ignored Range and sends the whole file: skip to the offset while reading.
                    if (Interlocked.Exchange(ref _rangeIgnored, 1) == 0)
                    {
                        WebDavLog.RangeIgnored(_logger);
                        StoreQuirks();
                    }

                    skip = offset;
                }

                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new TimedReadStream(response, body, lease, RequestTimeout, skip, limit);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Entity-tag comparison that ignores weakness (W/), as If-None-Match does.</summary>
    private static bool SameEntity(string a, string b) =>
        string.Equals(StripWeak(a), StripWeak(b), StringComparison.Ordinal);

    private static string StripWeak(string tag) => tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? tag[2..] : tag;

    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        options ??= UploadOptions.Default;
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        if (target.IsReplace)
        {
            string handle = DavPath.FromId(target.Existing!.Value, nameof(target));
            if (DavPath.IsFolder(handle))
            {
                throw StorageException.WrongItemType(target.Existing.Value, ItemKind.File);
            }

            return await PutAsync(session, handle, content, length, options, PutMode.ReplaceExisting, progress, cancellationToken).ConfigureAwait(false);
        }

        string parent = DavPath.AsFolder(DavPath.FromId(target.Parent!.Value, nameof(target)));
        string name = target.Name!;
        CheckName(name);
        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                return await PutAsync(session, DavPath.Child(parent, name, false), content, length, options, PutMode.CreateOnly, progress, cancellationToken).ConfigureAwait(false);
            case ConflictPolicy.Rename:
                long start = content.CanSeek ? content.Position : -1;
                for (int attempt = 1; ; attempt++)
                {
                    string candidate = attempt == 1 ? name : DavPath.NumberedName(name, attempt, isFolder: false);
                    string handle = DavPath.Child(parent, candidate, false);
                    if (await StatAsync(session, handle, [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is not null)
                    {
                        if (attempt >= MaxRenameAttempts)
                        {
                            throw StorageException.AlreadyExists(target.Parent.Value, name);
                        }

                        continue;
                    }

                    try
                    {
                        return await PutAsync(session, handle, content, length, options, PutMode.CreateOnly, progress, cancellationToken).ConfigureAwait(false);
                    }
                    catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && attempt < MaxRenameAttempts && start >= 0)
                    {
                        // Taken between the check and the upload: the next number, from the same bytes.
                        content.Position = start;
                    }
                }

            default:
                return await PutAsync(session, DavPath.Child(parent, name, false), content, length, options, PutMode.CreateOrReplace, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<StorageItem> PutAsync(
        WebDavSession session,
        string handle,
        Stream content,
        long? length,
        UploadOptions options,
        PutMode mode,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var id = new ItemId(handle);
        if (mode == PutMode.ReplaceExisting && options.IfVersion is { } weak && !IsStrongTag(weak))
        {
            await CheckVersionAsync(session, handle, weak, cancellationToken).ConfigureAwait(false);
        }

        FileStream? spool = null;
        try
        {
            if (length is null && Volatile.Read(ref _lengthRequired) == 1)
            {
                (spool, length) = await SpoolAsync(content, cancellationToken).ConfigureAwait(false);
                content = spool;
            }

            long startPosition = content.CanSeek ? content.Position : -1;
            bool previousStarted = false;
            bool sendLockTokens = true;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (previousStarted)
                {
                    if (startPosition < 0)
                    {
                        throw StorageException.Transient("The upload has to be repeated, and its content cannot be read a second time.");
                    }

                    content.Position = startPosition;
                }

                if (length is null && spool is null && !content.CanSeek
                    && Volatile.Read(ref _expectRejected) == 1 && Volatile.Read(ref _chunkedAccepted) == 0)
                {
                    // Without "Expect" a refusal of chunked bodies would arrive after the body went out, and
                    // this body could not be sent again: learn the length first.
                    (spool, length) = await SpoolAsync(content, cancellationToken).ConfigureAwait(false);
                    content = spool;
                    startPosition = 0;
                    previousStarted = false;
                }

                // Only small, known-length saves qualify for a bounded read-back on disconnect.
                var body = new UploadContent(content, length, progress, verifyOnDisconnect: length is > 0 and <= 4 * 1024 * 1024);
                body.Headers.ContentType = MediaTypeHeaderValue.TryParse(options.ContentType, out MediaTypeHeaderValue? type)
                    ? type
                    : new MediaTypeHeaderValue(DefaultContentType);
                using HttpRequestMessage request = NewRequest(HttpMethod.Put, session.Url(handle));
                request.Content = body;
                if (length is null)
                {
                    request.Headers.TransferEncodingChunked = true;
                }

                if (length is not 0 && Volatile.Read(ref _expectRejected) == 0)
                {
                    // The server answers authentication, preconditions and locks before the body goes out.
                    request.Headers.ExpectContinue = true;
                }

                switch (mode)
                {
                    case PutMode.CreateOnly:
                        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
                        break;
                    case PutMode.ReplaceExisting:
                        request.Headers.TryAddWithoutValidation("If-Match", options.IfVersion is { } strong && IsStrongTag(strong) ? strong : "*");
                        break;
                }

                if (session.Profile.Times == TimeConvention.UnixLastModified && options.ModifiedUtc is { } modified)
                {
                    request.Headers.TryAddWithoutValidation("X-OC-Mtime", modified.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                }

                if (session.Profile.IsNextcloud && options.ExpectedHash is { } expected && ChecksumHeader(expected) is { } checksum)
                {
                    request.Headers.TryAddWithoutValidation("OC-Checksum", checksum);
                }

                int tokens = sendLockTokens ? ApplyLockTokens(session, request, handle, includeBelow: false) : 0;
                HttpResponseMessage response;
                using (var watchdog = new InactivityWatchdog(RequestTimeout, cancellationToken))
                {
                    body.Attach(watchdog);
                    try
                    {
                        response = await SendAsync(session.Transport, request, HttpCompletionOption.ResponseContentRead, watchdog, connecting: false, cancellationToken).ConfigureAwait(false);
                    }
                    catch (StorageException error) when (!cancellationToken.IsCancellationRequested
                        && error.Kind is StorageErrorKind.Offline or StorageErrorKind.Transient or StorageErrorKind.Timeout
                        && body.CompletedDigest is { } digest && body.BytesSent == length)
                    {
                        // The server may have accepted the entire PUT before the connection closed.
                        // Never turn an explicit rejection (e.g. 412) into a successful write.
                        StorageItem? saved = await VerifyLostPutAsync(session, handle, body.BytesSent, digest,
                            mode, options.IfVersion, cancellationToken).ConfigureAwait(false);
                        if (saved is null)
                            throw;
                        return saved;
                    }
                }

                previousStarted = body.Started;
                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (response.IsSuccessStatusCode)
                    {
                        if (length is null)
                        {
                            Volatile.Write(ref _chunkedAccepted, 1);
                        }

                        string? etag = response.Headers.ETag?.ToString()
                            ?? (response.Headers.TryGetValues("OC-ETag", out IEnumerable<string>? ocTags) ? ocTags.FirstOrDefault() : null);
                        return await TryGetCommittedItemAsync(session, handle, cancellationToken).ConfigureAwait(false)
                            ?? new StorageItem
                            {
                                Id = id,
                                ParentId = new ItemId(DavPath.Parent(handle)),
                                Name = DavPath.Name(handle),
                                Kind = ItemKind.File,
                                Size = length ?? body.BytesSent,
                                Version = etag,
                                ModifiedUtc = options.ModifiedUtc,
                            };
                    }

                    switch (status)
                    {
                        case 417:
                            if (Interlocked.Exchange(ref _expectRejected, 1) == 0)
                            {
                                WebDavLog.ExpectRejected(_logger);
                                StoreQuirks();
                            }

                            continue;
                        case 411:
                            if (Interlocked.Exchange(ref _lengthRequired, 1) == 0)
                            {
                                WebDavLog.LengthRequired(_logger);
                                StoreQuirks();
                            }

                            if (length is null && spool is null && (!body.Started || startPosition >= 0))
                            {
                                if (body.Started)
                                {
                                    content.Position = startPosition;
                                }

                                (spool, length) = await SpoolAsync(content, cancellationToken).ConfigureAwait(false);
                                content = spool;
                                startPosition = 0;
                                previousStarted = false;
                                continue;
                            }

                            throw new StorageException(StorageErrorKind.Transient, "The server requires a length; the upload has to be repeated.") { ProviderCode = "411", ItemId = id };
                        case 412:
                            if (tokens > 0 && options.IfVersion is null && mode != PutMode.CreateOnly)
                            {
                                NoteLockTokensRejected(tokens);
                                sendLockTokens = false;
                                continue;
                            }

                            if (mode == PutMode.CreateOnly)
                            {
                                throw StorageException.AlreadyExists(new ItemId(DavPath.Parent(handle)), DavPath.Name(handle));
                            }

                            bool exists = await StatAsync(session, handle, [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is not null;
                            throw exists && options.IfVersion is not null
                                ? StorageException.Conflict(id, "its version no longer matches")
                                : exists
                                    ? StorageException.Conflict(id, "the server refused the precondition")
                                    : StorageException.NotFound(id);
                        case 405 or 409:
                            if (await StatAsync(session, DavPath.AsFolder(handle), [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is { IsCollection: true })
                            {
                                throw StorageException.WrongItemType(id, ItemKind.File);
                            }

                            break;
                    }

                    throw await FailureAsync(response, request, DavOperation.Upload, id, cancellationToken).ConfigureAwait(false);
                }
            }

            throw StorageException.Transient("PUT could not be completed.");
        }
        finally
        {
            if (spool is not null)
            {
                await spool.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Only for optional metadata after a confirmed change. Replaying the change can overwrite a newer edit.</summary>
    private async Task<StorageItem?> TryGetCommittedItemAsync(WebDavSession session, string handle, CancellationToken cancellationToken)
    {
        try
        {
            return await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.Transient or StorageErrorKind.Offline
            or StorageErrorKind.Timeout or StorageErrorKind.Throttled
            or StorageErrorKind.AuthenticationRequired or StorageErrorKind.InteractionRequired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // If the session expired between the change and PROPFIND, the next operation will require sign-in.
            WebDavLog.CommittedMetadataUnavailable(_logger, exception.Kind);
            return null;
        }
    }

    private async Task<StorageItem?> VerifyLostPutAsync(WebDavSession session, string handle, long size, byte[] sentDigest,
        PutMode mode, string? ifVersion, CancellationToken token)
    {
        try
        {
            StorageItem? item = await StatItemAsync(session, handle, token).ConfigureAwait(false);
            if (item is not { Kind: ItemKind.File, Version: { } version } || item.Size != size
                || !EntityTagHeaderValue.TryParse(version, out var tag) || tag.IsWeak || tag.Tag == "*")
                return null;

            using var watchdog = new InactivityWatchdog(RequestTimeout, token);
            using HttpRequestMessage request = NewRequest(HttpMethod.Get, session.Url(handle));
            request.Headers.IfMatch.Add(tag);
            using HttpResponseMessage response = await SendAsync(session.Transport, request, HttpCompletionOption.ResponseHeadersRead,
                watchdog, connecting: false, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || !tag.Equals(response.Headers.ETag)
                || (response.Content.Headers.ContentLength is { } length && length != size))
                return null;

            await using Stream stream = await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long remaining = size;
                while (remaining > 0)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), watchdog.Token).ConfigureAwait(false);
                    if (n == 0)
                        return null;
                    hash.AppendData(buffer, 0, n);
                    remaining -= n;
                    watchdog.Kick();
                }
                if (await stream.ReadAsync(buffer.AsMemory(0, 1), watchdog.Token).ConfigureAwait(false) != 0)
                    return null;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            bool matches = hash.GetHashAndReset().AsSpan().SequenceEqual(sentDigest);
            // Different bytes alone prove nothing. Only a failed creation or a concrete, superseded
            // If-Match can be resolved without repeating the conditional PUT.
            if (!matches && mode != PutMode.CreateOnly
                && (mode != PutMode.ReplaceExisting || !EntityTagHeaderValue.TryParse(ifVersion, out var original)
                    || original.IsWeak || original.Tag == "*" || original.Equals(tag)))
                return null;

            StorageItem? current = await StatItemAsync(session, handle, token).ConfigureAwait(false);
            if (current is not { Kind: ItemKind.File } || current.Version != version || current.Size != size)
                return null;
            if (matches)
                return current;
        }
        catch (StorageException error) when (error.Kind is StorageErrorKind.InteractionRequired or StorageErrorKind.AuthenticationRequired)
        {
            // An unacknowledged PUT still needs verification. A login challenge is not an offline retry.
            token.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (ex is StorageException or IOException or HttpRequestException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }

        // The read-back and final stat agree, so another PUT would only elicit a 412.
        token.ThrowIfCancellationRequested();
        throw mode == PutMode.CreateOnly
            ? StorageException.AlreadyExists(new ItemId(DavPath.Parent(handle)), DavPath.Name(handle))
            : StorageException.Conflict(new ItemId(handle), "its version no longer matches");
    }

    private static string? ChecksumHeader(ContentHash hash) => hash.Algorithm switch
    {
        HashAlgorithms.Sha1 => "SHA1:" + hash.Value.ToLowerInvariant(),
        HashAlgorithms.Md5 => "MD5:" + hash.Value.ToLowerInvariant(),
        _ => null,
    };

    /// <summary>
    /// Copies a body of unknown length to a temporary file that deletes itself when closed, for servers that
    /// require a length.
    /// </summary>
    private static async Task<(FileStream Spool, long Length)> SpoolAsync(Stream content, CancellationToken cancellationToken)
    {
        string path = Path.Combine(Path.GetTempPath(), "drivio-webdav-" + Guid.NewGuid().ToString("N") + ".tmp");
        var spool = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            await content.CopyToAsync(spool, 81920, cancellationToken).ConfigureAwait(false);
            long length = spool.Length;
            spool.Position = 0;
            return (spool, length);
        }
        catch
        {
            await spool.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // ------------------------------------------------------------------------------------------ chunked uploads

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "The length must not be negative.");
        }

        options ??= UploadOptions.Default;
        if (!Info.Can(ProviderCapabilities.UploadSessions))
        {
            throw StorageException.NotSupported(nameof(BeginUploadAsync));
        }

        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        string handle;
        ChunkedUploadConflict conflict;
        if (target.IsReplace)
        {
            handle = DavPath.FromId(target.Existing!.Value, nameof(target));
            StorageItem existing = await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(target.Existing.Value);
            if (existing.IsFolder)
            {
                throw StorageException.WrongItemType(target.Existing.Value, ItemKind.File);
            }

            if (options.IfVersion is { } version && !string.Equals(existing.Version, version, StringComparison.Ordinal))
            {
                throw StorageException.Conflict(target.Existing.Value, "its version no longer matches");
            }

            conflict = ChunkedUploadConflict.ReplaceExisting;
        }
        else
        {
            string parent = DavPath.AsFolder(DavPath.FromId(target.Parent!.Value, nameof(target)));
            CheckName(target.Name!);
            if (await StatAsync(session, parent, [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is not { IsCollection: true })
            {
                throw StorageException.NotFound(target.Parent.Value);
            }

            handle = DavPath.Child(parent, target.Name!, false);
            StorageItem? existing = await StatItemAsync(session, handle, cancellationToken).ConfigureAwait(false);
            conflict = options.Conflict switch
            {
                ConflictPolicy.Fail => ChunkedUploadConflict.Fail,
                ConflictPolicy.Rename => ChunkedUploadConflict.Rename,
                _ => ChunkedUploadConflict.Replace,
            };
            if (existing is not null)
            {
                if (conflict == ChunkedUploadConflict.Fail)
                {
                    throw StorageException.AlreadyExists(target.Parent.Value, target.Name!);
                }

                if (existing.IsFolder && conflict == ChunkedUploadConflict.Replace)
                {
                    throw StorageException.WrongItemType(existing.Id, ItemKind.File);
                }
            }
        }

        long partSize = ChoosePartSize(totalLength);
        WebDavServerProfile profile = session.Profile;
        string uploadId = "drivio-" + Guid.NewGuid().ToString("N");
        string uploadPath = profile.DavRootPath + "uploads/" + profile.NextcloudUserId + "/" + uploadId + "/";
        var state = new ChunkedUploadState
        {
            UploadId = uploadId,
            UploadPath = uploadPath,
            TargetHandle = handle,
            TotalLength = totalLength,
            PartSize = partSize,
            Conflict = conflict,
            IfVersion = options.IfVersion,
            ModifiedUtc = options.ModifiedUtc,
            CreatedUtc = _clock.GetUtcNow(),
        };

        using HttpRequestMessage request = NewRequest(Mkcol, session.ServerUrl(uploadPath));
        request.Headers.TryAddWithoutValidation("Destination", session.Url(handle).AbsoluteUri);
        using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, request, DavOperation.UploadBegin, new ItemId(handle), cancellationToken).ConfigureAwait(false);
        }

        WebDavLog.ChunkedUploadStarted(_logger, uploadId, handle, partSize, totalLength);
        return new NextcloudUploadSession(this, state, _clock);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(resumeToken);
        if (!Info.Can(ProviderCapabilities.PersistentUploadSession) || ChunkedUploadState.TryParse(resumeToken) is not { } state)
        {
            return null;
        }

        WebDavServerProfile profile = Profile;
        if (profile.DavRootPath is null || !state.UploadPath.StartsWith(profile.DavRootPath + "uploads/", StringComparison.Ordinal))
        {
            return null;
        }

        IReadOnlyDictionary<int, long>? chunks = await ListChunksAsync(state, cancellationToken).ConfigureAwait(false);
        if (chunks is null)
        {
            return null;
        }

        var session = new NextcloudUploadSession(this, state, _clock);
        session.ApplyServerParts(chunks);
        return session;
    }

    private long ChoosePartSize(long? totalLength)
    {
        ProviderLimits limits = Info.Limits;
        long partSize = limits.ClampPartSize(limits.PreferredPartSize ?? Drivio.Core.FileSystem.EngineLimits.DefaultChunkSizeBytes);
        if (totalLength is > 0 && limits.MaxParts is { } maxParts && ((totalLength.Value - 1) / partSize) + 1 > maxParts)
        {
            // Too many chunks at the chosen size: the smallest whole number of mebibytes that fits.
            long needed = ((totalLength.Value - 1) / maxParts) + 1;
            partSize = ((needed + (1L << 20) - 1) >> 20) << 20;
            if (limits.MaxPartSize is { } maxPartSize && partSize > maxPartSize)
            {
                throw StorageException.TooLarge(totalLength, maxPartSize * maxParts);
            }
        }

        return partSize;
    }

    /// <summary>Sends one chunk of a chunked upload.</summary>
    internal async Task PutChunkAsync(ChunkedUploadState state, int partNumber, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        long startPosition = content.CanSeek ? content.Position : -1;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var body = new UploadContent(content, length, progress);
            body.Headers.ContentType = new MediaTypeHeaderValue(DefaultContentType);
            using HttpRequestMessage request = NewRequest(HttpMethod.Put, session.ServerUrl(state.UploadPath + partNumber.ToString(CultureInfo.InvariantCulture)));
            request.Content = body;
            request.Headers.TryAddWithoutValidation("Destination", session.Url(state.TargetHandle).AbsoluteUri);
            if (state.TotalLength is { } total)
            {
                request.Headers.TryAddWithoutValidation("OC-Total-Length", total.ToString(CultureInfo.InvariantCulture));
            }

            if (length > 0 && Volatile.Read(ref _expectRejected) == 0)
            {
                request.Headers.ExpectContinue = true;
            }

            HttpResponseMessage response;
            using (var watchdog = new InactivityWatchdog(RequestTimeout, cancellationToken))
            {
                body.Attach(watchdog);
                response = await SendAsync(session.Transport, request, HttpCompletionOption.ResponseContentRead, watchdog, connecting: false, cancellationToken).ConfigureAwait(false);
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                if (response.StatusCode == HttpStatusCode.ExpectationFailed && attempt == 0 && (!body.Started || startPosition >= 0))
                {
                    if (Interlocked.Exchange(ref _expectRejected, 1) == 0)
                    {
                        WebDavLog.ExpectRejected(_logger);
                        StoreQuirks();
                    }

                    if (body.Started)
                    {
                        content.Position = startPosition;
                    }

                    continue;
                }

                throw await FailureAsync(response, request, DavOperation.UploadPart, new ItemId(state.TargetHandle), cancellationToken).ConfigureAwait(false);
            }
        }

        throw StorageException.Transient("The chunk could not be sent.");
    }

    /// <summary>The chunks the server holds (number → size), or <c>null</c> when the upload no longer exists.</summary>
    internal async Task<IReadOnlyDictionary<int, long>?> ListChunksAsync(ChunkedUploadState state, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        using HttpRequestMessage request = NewRequest(Propfind, session.ServerUrl(state.UploadPath));
        request.Headers.TryAddWithoutValidation("Depth", "1");
        request.Content = XmlBody(DavXml.Propfind([DavNames.ResourceType, DavNames.GetContentLength]));
        using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 404 or 410)
        {
            return null;
        }

        if (status != 207)
        {
            throw await FailureAsync(response, request, DavOperation.UploadQuery, new ItemId(state.TargetHandle), cancellationToken).ConfigureAwait(false);
        }

        var chunks = new Dictionary<int, long>();
        string folder = HrefDecoder.TrimTrailingSlash(state.UploadPath);
        Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var reader = new MultiStatusReader(stream);
            while (await ReadResponseAsync(reader).ConfigureAwait(false) is { } element)
            {
                DavResponse parsed = ParseResponse(element, state.UploadPath);
                if (parsed.IsCollection || !string.Equals(HrefDecoder.ParentOf(parsed.Path), folder, StringComparison.Ordinal))
                {
                    continue;
                }

                if (int.TryParse(HrefDecoder.LastSegment(parsed.Path), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                    && DavProperties.ParseLong(parsed.GetText(DavNames.GetContentLength)) is { } size)
                {
                    chunks[number] = size;
                }
            }
        }

        return chunks;
    }

    /// <summary>Assembles the chunks into the target (MOVE of the virtual <c>.file</c>).</summary>
    internal async Task<StorageItem> AssembleAsync(ChunkedUploadState state, long totalLength, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        string handle = state.TargetHandle;
        var id = new ItemId(handle);
        bool overwrite;
        switch (state.Conflict)
        {
            case ChunkedUploadConflict.Fail:
                overwrite = false;
                break;
            case ChunkedUploadConflict.Rename:
                overwrite = false;
                string parent = DavPath.Parent(handle);
                string name = DavPath.Name(handle);
                for (int attempt = 1; ; attempt++)
                {
                    string candidate = attempt == 1 ? handle : DavPath.Child(parent, DavPath.NumberedName(name, attempt, isFolder: false), false);
                    if (await StatAsync(session, candidate, [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is null)
                    {
                        handle = candidate;
                        break;
                    }

                    if (attempt >= MaxRenameAttempts)
                    {
                        throw StorageException.AlreadyExists(new ItemId(parent), name);
                    }
                }

                break;
            case ChunkedUploadConflict.ReplaceExisting:
                overwrite = true;
                if (state.IfVersion is { } version)
                {
                    await CheckVersionAsync(session, handle, version, cancellationToken).ConfigureAwait(false);
                }
                else if (await StatAsync(session, handle, [DavNames.ResourceType], cancellationToken).ConfigureAwait(false) is null)
                {
                    throw StorageException.NotFound(id);
                }

                break;
            default:
                overwrite = true;
                break;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using HttpRequestMessage request = NewRequest(MoveMethod, session.ServerUrl(state.UploadPath + ".file"));
            request.Headers.TryAddWithoutValidation("Destination", session.Url(handle).AbsoluteUri);
            request.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
            request.Headers.TryAddWithoutValidation("OC-Total-Length", totalLength.ToString(CultureInfo.InvariantCulture));
            if (state.ModifiedUtc is { } modified)
            {
                request.Headers.TryAddWithoutValidation("X-OC-Mtime", modified.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            }

            int tokens = attempt == 0 ? ApplyLockTokens(session, request, handle, includeBelow: false) : 0;
            using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return await TryGetCommittedItemAsync(session, handle, cancellationToken).ConfigureAwait(false)
                    ?? StorageItem.File(new ItemId(handle), DavPath.Name(handle), totalLength, new ItemId(DavPath.Parent(handle)), state.ModifiedUtc);
            }

            if (response.StatusCode == HttpStatusCode.PreconditionFailed && tokens > 0 && overwrite)
            {
                NoteLockTokensRejected(tokens);
                continue;
            }

            throw await FailureAsync(response, request, DavOperation.UploadComplete, new ItemId(handle), cancellationToken).ConfigureAwait(false);
        }

        throw StorageException.Transient("The upload could not be assembled.");
    }

    /// <summary>Deletes the upload folder and every chunk in it; an upload that is already gone is fine.</summary>
    internal async Task AbortChunksAsync(ChunkedUploadState state, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        using HttpRequestMessage request = NewRequest(HttpMethod.Delete, session.ServerUrl(state.UploadPath));
        using HttpResponseMessage response = await ExchangeAsync(session.Transport, request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        throw await FailureAsync(response, request, DavOperation.UploadAbort, new ItemId(state.TargetHandle), cancellationToken).ConfigureAwait(false);
    }
}
