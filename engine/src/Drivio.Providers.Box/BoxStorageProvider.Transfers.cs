using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;
using Drivio.Providers.Box.Upload;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Box;

/// <summary>Where an upload goes once its conflict rule was applied: a new file in a folder, or a new version of a file.</summary>
/// <param name="FolderId">The folder of a new file; <c>null</c> for a new version.</param>
/// <param name="Name">The name of a new file; <c>null</c> for a new version.</param>
/// <param name="FileId">The file that gets a new version; <c>null</c> for a new file.</param>
internal sealed record ResolvedTarget(string? FolderId, string? Name, string? FileId)
{
    /// <summary>Whether the upload creates a new file.</summary>
    public bool IsNew => FileId is null;

    public static ResolvedTarget NewFile(string folderId, string name) => new(folderId, name, null);

    public static ResolvedTarget NewVersion(string fileId) => new(null, null, fileId);
}

internal sealed partial class BoxStorageProvider
{
    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is { } requested)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(requested, nameof(length));
        }

        options ??= ReadOptions.Default;
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        switch (reference.Type)
        {
            case BoxItemType.Folder:
                throw StorageException.WrongItemType(file, ItemKind.File);
            case BoxItemType.WebLink:
                throw StorageException.NotSupported("reading a web link (it has no content and no export format)");
        }

        if (!string.IsNullOrEmpty(options.IfVersion))
        {
            // The content endpoint has no precondition of its own: the version is compared first.
            BoxItem current = await GetBoxItemAsync(connection, reference, "etag", "Reading a file", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(current.Etag, options.IfVersion, StringComparison.Ordinal))
            {
                throw StorageException.Conflict(file, "the file changed since it was listed");
            }
        }

        if (length == 0)
        {
            return DownloadStream.Empty();
        }

        return await DownloadAsync(connection, reference, null, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the content of a file (or of one of its versions): asks the API for the download address and
    /// reads it from the content host without the token, with the range in the second request.
    /// </summary>
    internal async Task<Stream> DownloadAsync(Connection connection, BoxRef reference, string? versionId, long offset, long? length, CancellationToken cancellationToken)
    {
        string path = reference.Path + "/content";
        if (!string.IsNullOrEmpty(versionId))
        {
            path += "?version=" + Uri.EscapeDataString(versionId);
        }

        Uri address = _endpoints.ApiUri(path);
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            SetRange(request, offset, length);
            HttpResponseMessage response = await connection.Http.SendAsync(request, BoxChannel.Api, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                Uri target = location.IsAbsoluteUri ? location : new Uri(address, location);
                response.Dispose();
                using var content = new HttpRequestMessage(HttpMethod.Get, target);
                SetRange(content, offset, length);
                HttpResponseMessage download = await connection.Http.SendAsync(content, BoxChannel.Anonymous, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                return await OpenBodyAsync(download, reference, offset, length, cancellationToken).ConfigureAwait(false);
            }

            if (status == 202)
            {
                TimeSpan delay = BoxErrors.RetryAfterOf(response, _clock) ?? TimeSpan.FromSeconds(1);
                response.Dispose();
                if (attempt + 1 >= BoxConstants.MaxDownloadNotReadyAttempts || delay > BoxConstants.MaxInternalRetryDelay)
                {
                    throw new StorageException(StorageErrorKind.Transient, "The file is not ready for download yet.")
                    {
                        ItemId = reference.ToItemId(),
                        RetryAfter = delay,
                        ProviderCode = "202",
                    };
                }

                BoxLog.DownloadNotReady(_logger, delay.TotalSeconds);
                await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return await OpenBodyAsync(response, reference, offset, length, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Stream> OpenBodyAsync(HttpResponseMessage response, BoxRef reference, long offset, long? length, CancellationToken cancellationToken)
    {
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                {
                    long start = response.Content.Headers.ContentRange?.From ?? offset;
                    Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    if (start > offset)
                    {
                        body.Dispose();
                        throw new StorageException(StorageErrorKind.Transient, "The server returned a range that starts after the requested offset.") { ItemId = reference.ToItemId() };
                    }

                    return new DownloadStream(response, body, offset - start, length);
                }

                case HttpStatusCode.OK:
                {
                    // A server that ignores the range sends the whole file: the bytes before the offset are skipped.
                    Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    return new DownloadStream(response, body, offset, length);
                }

                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    response.Dispose();
                    return DownloadStream.Empty();
            }

            BoxError error = await BoxErrors.ReadAsync(response, _clock, cancellationToken).ConfigureAwait(false);
            response.Dispose();
            if (error.Is(BoxErrorCodes.RequestedPageOutOfRange))
            {
                return DownloadStream.Empty();
            }

            StorageErrorKind? kind = error.Is(BoxErrorCodes.ForbiddenByPolicy) || (error.Status == 403 && error.Code is null)
                ? StorageErrorKind.ContentUnavailable
                : null;
            throw BoxErrors.ToException(error, "Downloading a file", reference.ToItemId(), kind);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static void SetRange(HttpRequestMessage request, long offset, long? length)
    {
        if (offset == 0 && length is null)
        {
            return;
        }

        request.Headers.Range = length is { } count
            ? new RangeHeaderValue(offset, offset + count - 1)
            : new RangeHeaderValue(offset, null);
    }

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
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        options ??= UploadOptions.Default;
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (length is not { } total)
        {
            throw StorageException.NotSupported("uploading content of unknown length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(length));
        CheckFileSize(total);
        ResolvedTarget resolved = await ResolveAsync(connection, target, total, options, cancellationToken).ConfigureAwait(false);
        if (total > BoxConstants.MaxDirectUploadSize)
        {
            return await UploadInPartsAsync(connection, resolved, content, total, options, progress, cancellationToken).ConfigureAwait(false);
        }

        return await UploadDirectAsync(connection, target, resolved, content, total, options, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One direct upload to a resolved target. When another client took the name between the pre-check and
    /// the upload, the conflict rule is applied again and the upload repeated once, as far as the content
    /// can be read again.
    /// </summary>
    internal async Task<StorageItem> UploadDirectAsync(
        Connection connection,
        UploadTarget target,
        ResolvedTarget resolved,
        Stream content,
        long length,
        UploadOptions options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        long start = content.CanSeek ? content.Position : 0;
        for (int attempt = 0; ; attempt++)
        {
            (StorageItem? item, BoxError? error) = await SendDirectAsync(connection, resolved, content, length, options, progress, cancellationToken).ConfigureAwait(false);
            if (item is not null)
            {
                return item;
            }

            if (error!.IsNameConflict && resolved.IsNew && attempt == 0 && content.CanSeek)
            {
                content.Position = start;
                resolved = await ResolveAsync(connection, target, length, options, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (error.IsNameConflict && resolved.IsNew)
            {
                throw StorageException.AlreadyExists(BoxIds.ToItemId(BoxItemType.Folder, resolved.FolderId!), resolved.Name!);
            }

            throw BoxErrors.ToException(error, "Uploading a file", resolved.IsNew ? null : BoxIds.ToItemId(BoxItemType.File, resolved.FileId!));
        }
    }

    private async Task<(StorageItem? Item, BoxError? Error)> SendDirectAsync(
        Connection connection,
        ResolvedTarget resolved,
        Stream content,
        long length,
        UploadOptions options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var attributes = new JsonObject();
        Uri address;
        if (resolved.IsNew)
        {
            attributes["name"] = resolved.Name;
            attributes["parent"] = new JsonObject { ["id"] = resolved.FolderId };
            if (options.CreatedUtc is { } created)
            {
                attributes["content_created_at"] = BoxMapper.FormatTime(created);
            }

            address = _endpoints.UploadUri("files/content?fields=" + BoxConstants.ItemFields);
        }
        else
        {
            address = _endpoints.UploadUri("files/" + Uri.EscapeDataString(resolved.FileId!) + "/content?fields=" + BoxConstants.ItemFields);
        }

        if (options.ModifiedUtc is { } modified)
        {
            attributes["content_modified_at"] = BoxMapper.FormatTime(modified);
        }

        using var watchdog = new TransferWatchdog(connection.Http.RequestTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchdog.Token);
        var file = new UploadContent(content, length, computeSha1: true, progress, watchdog, _clock);
        using var form = new MultipartFormDataContent();

        // The service reads the attributes before the file; the order of the parts matters.
        var attributesPart = new ByteArrayContent(Encoding.UTF8.GetBytes(attributes.ToJsonString()));
        form.Add(attributesPart, "attributes");
        form.Add(file, "file", resolved.Name ?? "file");
        string? expectedSha1 = options.ExpectedHash is { Algorithm: HashAlgorithms.Sha1 } expected ? BoxMapper.NormalizeSha1(expected.Value) : null;
        if (expectedSha1 is not null)
        {
            // The service's "Content-MD5" header carries the SHA-1 of the content.
            form.Headers.TryAddWithoutValidation("Content-MD5", expectedSha1);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = form };
        if (!resolved.IsNew)
        {
            IfMatch(request, options.IfVersion);
        }

        if (file.CanResend)
        {
            request.Options.Set(ProviderHttpRequestOptions.Resendable, true);
        }

        HttpResponseMessage response;
        try
        {
            response = await connection.Http.SendAsync(request, BoxChannel.Transfer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && watchdog.Fired)
        {
            throw StorageException.Timeout("Uploading a file", exception);
        }

        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && !file.CanResend)
            {
                // The pipeline replaces a rejected token only for bodies it can send again. This one was read
                // once: the token is replaced here, and the caller repeats the upload with a fresh stream.
                await connection.Http.Session.RefreshSessionAsync(force: true, cancellationToken).ConfigureAwait(false);
                throw new StorageException(StorageErrorKind.Transient, "The access token was rejected during an upload that cannot be sent again; it was renewed and the upload can be repeated.")
                {
                    ProviderCode = "401",
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, await BoxErrors.ReadAsync(response, _clock, cancellationToken).ConfigureAwait(false));
            }

            BoxFiles files = await BoxHttp.ReadAsync(response, BoxJsonContext.Default.BoxFiles, cancellationToken).ConfigureAwait(false);
            BoxItem item = files.Entries is { Count: > 0 } entries ? entries[0] : throw new StorageException(StorageErrorKind.Unknown, "The service answered an upload without the file.");
            VerifyUpload(item, length, file.Sha1Hex, "Uploading a file");
            return (connection.Mapper.Map(item), null);
        }
    }

    /// <summary>Checks the size and digest the service reports against what was sent.</summary>
    internal void VerifyUpload(BoxItem item, long length, string? sentSha1, string operation)
    {
        string? reported = BoxMapper.NormalizeSha1(item.Sha1);
        bool digestDiffers = sentSha1 is not null && reported is not null && !string.Equals(sentSha1, reported, StringComparison.Ordinal);
        if (digestDiffers || (item.Size is { } size && size != length))
        {
            BoxLog.DigestMismatch(_logger, operation);
            throw StorageException.Integrity(
                string.Create(CultureInfo.InvariantCulture, $"the service stored {item.Size} bytes with another digest than the {length} bytes sent"),
                item.Id is { } id && BoxMapper.TypeOf(item) is { } type ? BoxIds.ToItemId(type, id) : null);
        }
    }

    /// <summary>Sends a large file through an upload session, part after part, from a stream read once.</summary>
    private async Task<StorageItem> UploadInPartsAsync(
        Connection connection,
        ResolvedTarget resolved,
        Stream content,
        long length,
        UploadOptions options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        BoxChunkedUploadSession session = await StartChunkedAsync(connection, resolved, length, options, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.TooLarge, "The service refused an upload session for this file and it is too large for a direct upload.");
        bool completed = false;
        try
        {
            long sentBefore = 0;
            IReadOnlyList<UploadPart> parts = UploadPlan.Create(length, session.PartSize ?? BoxConstants.TypicalPartSize, Info.Limits, session.PartSize);
            foreach (UploadPart part in parts)
            {
                long offset = sentBefore;
                IProgress<long>? partProgress = progress is null ? null : new OffsetProgress(value => progress.Report(offset + value));
                await session.WritePartAsync(part.Offset, content, part.Length, part.IsLast, partProgress, cancellationToken).ConfigureAwait(false);
                sentBefore += part.Length;
            }

            StorageItem item = await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            completed = true;
            return item;
        }
        finally
        {
            if (!completed)
            {
                await AbortQuietlyAsync(session).ConfigureAwait(false);
            }

            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task AbortQuietlyAsync(IUploadSession session)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30), _clock);
        try
        {
            await session.AbortAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException or ObjectDisposedException)
        {
            // The upload already failed; the session expires on the service by itself.
            BoxLog.SpoolCleanupFailed(_logger, exception);
        }
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        options ??= UploadOptions.Default;
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (totalLength is not { } total)
        {
            throw StorageException.NotSupported("an upload session of unknown length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(totalLength));
        CheckFileSize(total);
        ResolvedTarget resolved = await ResolveAsync(connection, target, total, options, cancellationToken).ConfigureAwait(false);
        if (total >= BoxConstants.MinChunkedUploadSize)
        {
            BoxChunkedUploadSession? session = await StartChunkedAsync(connection, resolved, total, options, cancellationToken).ConfigureAwait(false);
            if (session is not null)
            {
                return session;
            }
        }

        if (total > BoxConstants.MaxDirectUploadSize)
        {
            throw new StorageException(StorageErrorKind.TooLarge, "The service refused an upload session for this file and it is too large for a direct upload.");
        }

        BoxLog.BufferedSession(_logger, total);
        return new BoxBufferedUploadSession(this, connection, target, resolved, total, options);
    }

    /// <summary>Opens a chunked upload session; <c>null</c> when the service says the file is too small for one.</summary>
    internal async Task<BoxChunkedUploadSession?> StartChunkedAsync(Connection connection, ResolvedTarget resolved, long total, UploadOptions options, CancellationToken cancellationToken)
    {
        JsonObject body;
        Uri address;
        if (resolved.IsNew)
        {
            body = new JsonObject { ["folder_id"] = resolved.FolderId, ["file_size"] = total, ["file_name"] = resolved.Name };
            address = _endpoints.UploadUri("files/upload_sessions");
        }
        else
        {
            body = new JsonObject { ["file_size"] = total };
            address = _endpoints.UploadUri("files/" + Uri.EscapeDataString(resolved.FileId!) + "/upload_sessions");
        }

        BoxResult<BoxUploadSessionInfo> result = await connection.Http.TrySendAsync(
            HttpMethod.Post,
            address,
            body,
            BoxJsonContext.Default.BoxUploadSessionInfo,
            cancellationToken,
            request =>
            {
                if (!resolved.IsNew)
                {
                    IfMatch(request, options.IfVersion);
                }
            }).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            if (error.Is(BoxErrorCodes.FileSizeTooSmall))
            {
                return null;
            }

            if (error.IsNameConflict && resolved.IsNew)
            {
                throw StorageException.AlreadyExists(BoxIds.ToItemId(BoxItemType.Folder, resolved.FolderId!), resolved.Name!);
            }

            throw BoxErrors.ToException(error, "Starting an upload session", resolved.IsNew ? BoxIds.ToItemId(BoxItemType.Folder, resolved.FolderId!) : BoxIds.ToItemId(BoxItemType.File, resolved.FileId!));
        }

        BoxUploadSessionInfo info = result.Value!;
        var session = BoxChunkedUploadSession.Create(this, connection, info, resolved, total, options);
        BoxLog.SessionStarted(_logger, info.Id ?? "?", info.TotalParts, info.PartSize, total);
        return session;
    }

    /// <summary>
    /// Applies the conflict rule of a new child before any byte is sent: the upload pre-check tells whether the
    /// name is free (and whether size and quota allow the upload) and names the item that holds it.
    /// </summary>
    internal async Task<ResolvedTarget> ResolveAsync(Connection connection, UploadTarget target, long size, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            BoxRef file = BoxIds.Parse(existing, nameof(target));
            if (file.Type != BoxItemType.File)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            return ResolvedTarget.NewVersion(file.Id);
        }

        BoxRef folder = BoxIds.Parse(target.Parent!.Value, nameof(target));
        if (folder.Type != BoxItemType.Folder)
        {
            throw StorageException.WrongItemType(target.Parent.Value, ItemKind.Folder);
        }

        string wanted = target.Name!;
        CheckName(wanted);
        string name = wanted;
        for (int attempt = 0; ; attempt++)
        {
            BoxResult<BoxItem> check = await PreflightAsync(connection, folder.Id, name, size, cancellationToken).ConfigureAwait(false);
            if (check.Error is not { } error)
            {
                return ResolvedTarget.NewFile(folder.Id, name);
            }

            if (!error.IsNameConflict)
            {
                throw BoxErrors.ToException(error, "Checking an upload", target.Parent.Value);
            }

            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                {
                    BoxConflict? holder = error.Conflicts.Count > 0 ? error.Conflicts[0] : null;
                    if (holder is null)
                    {
                        StorageItem? found = await TryGetChildAsync(target.Parent.Value, name, cancellationToken).ConfigureAwait(false);
                        holder = found is not null && BoxIds.TryParse(found.Id, out BoxRef parsed) ? new BoxConflict(parsed.Type, parsed.Id, found.Name, found.Version) : null;
                    }

                    if (holder is null)
                    {
                        throw StorageException.AlreadyExists(target.Parent.Value, name);
                    }

                    if (holder.Type != BoxItemType.File)
                    {
                        throw StorageException.WrongItemType(holder.ItemId, ItemKind.File);
                    }

                    return ResolvedTarget.NewVersion(holder.Id);
                }

                case ConflictPolicy.Rename when attempt < BoxConstants.MaxRenameAttempts:
                    name = Candidate(wanted, attempt + 1);
                    continue;
                default:
                    throw StorageException.AlreadyExists(target.Parent.Value, name);
            }
        }
    }

    private void CheckFileSize(long length)
    {
        if (Info.Limits.MaxFileSize is { } max && length > max)
        {
            throw StorageException.TooLarge(length, max);
        }
    }

    /// <summary>Reports progress synchronously (the upload's own progress object decides about threads).</summary>
    private sealed class OffsetProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
