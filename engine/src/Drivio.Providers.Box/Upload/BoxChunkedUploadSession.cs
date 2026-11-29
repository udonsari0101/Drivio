using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.Box.Upload;

/// <summary>
/// A chunked upload session of the service: parts of the size the service dictates, each sent with its own
/// SHA-1 (<c>Digest</c> header) and a <c>Content-Range</c>, in any order and up to
/// <see cref="BoxConstants.ParallelParts"/> at once; the commit names every part and carries the SHA-1 of
/// the whole file.
/// </summary>
/// <remarks>
/// The whole-file digest is computed while the parts pass through (<see cref="OrderedSha1"/>); parts that
/// arrive ahead of the hashed prefix wait in a temporary file. When the caller supplies the SHA-1 of the
/// content (<see cref="UploadOptions.ExpectedHash"/>) nothing is hashed or kept and the service verifies that
/// value. The session cannot outlive the process (the service's session would, but the digest state would
/// not), so <see cref="ResumeToken"/> is <c>null</c>; within the process a broken part is simply sent again.
/// </remarks>
internal sealed class BoxChunkedUploadSession : IUploadSession
{
    private readonly BoxStorageProvider _provider;
    private readonly BoxStorageProvider.Connection _connection;
    private readonly ResolvedTarget _target;
    private readonly UploadOptions _options;
    private readonly long _total;
    private readonly long _partSize;
    private readonly string _sessionId;
    private readonly Uri _uploadPart;
    private readonly Uri _commit;
    private readonly Uri _abort;
    private readonly Uri _listParts;
    private readonly ConcurrentDictionary<long, BoxUploadPart> _parts = new();
    private readonly OrderedSha1? _hasher;
    private readonly byte[]? _expectedDigest;
    private readonly Lock _gate = new();
    private long _committed;
    private int _finished;
    private int _disposed;

    private BoxChunkedUploadSession(
        BoxStorageProvider provider,
        BoxStorageProvider.Connection connection,
        BoxUploadSessionInfo info,
        Uri uploadPart,
        Uri commit,
        Uri abort,
        Uri listParts,
        ResolvedTarget target,
        long total,
        UploadOptions options)
    {
        _provider = provider;
        _connection = connection;
        _target = target;
        _options = options;
        _total = total;
        _partSize = info.PartSize;
        _sessionId = info.Id ?? string.Empty;
        _uploadPart = uploadPart;
        _commit = commit;
        _abort = abort;
        _listParts = listParts;
        ExpiresUtc = info.SessionExpiresAt?.ToUniversalTime();
        string? expected = options.ExpectedHash is { Algorithm: HashAlgorithms.Sha1 } hash ? BoxMapper.NormalizeSha1(hash.Value) : null;
        if (expected is not null)
        {
            _expectedDigest = Convert.FromHexString(expected);
        }
        else
        {
            _hasher = new OrderedSha1(total);
        }
    }

    /// <summary>Creates the session object from the service's answer.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Unknown"/> when the answer lacks what a session needs.</exception>
    public static BoxChunkedUploadSession Create(
        BoxStorageProvider provider,
        BoxStorageProvider.Connection connection,
        BoxUploadSessionInfo info,
        ResolvedTarget target,
        long total,
        UploadOptions options)
    {
        BoxSessionEndpoints? endpoints = info.SessionEndpoints;
        if (info.PartSize <= 0 || string.IsNullOrEmpty(info.Id) || endpoints is null)
        {
            throw new StorageException(StorageErrorKind.Unknown, "The service answered the upload session request without part size, id or addresses.");
        }

        return new BoxChunkedUploadSession(
            provider,
            connection,
            info,
            Endpoint(endpoints.UploadPart),
            Endpoint(endpoints.Commit),
            Endpoint(endpoints.Abort),
            Endpoint(endpoints.ListParts),
            target,
            total,
            options);
    }

    /// <inheritdoc />
    public string? ResumeToken => null;

    /// <inheritdoc />
    public long? PartSize => _partSize;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc { get; }

    /// <summary>Bytes waiting for the digest in the temporary file (tests and diagnostics).</summary>
    internal long SpooledBytes => _hasher?.SpooledBytes ?? 0;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        long end = offset + length;
        if (offset < 0 || length <= 0 || offset % _partSize != 0 || end > _total || (isLast ? end != _total : length != _partSize))
        {
            throw new StorageException(
                StorageErrorKind.Conflict,
                string.Create(CultureInfo.InvariantCulture, $"A part of {length} bytes at {offset} does not fit the session's parts of {_partSize} bytes for {_total} bytes."));
        }

        byte[]? buffer = null;
        try
        {
            using var partHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            Stream body;
            if (content.CanSeek)
            {
                long start = content.Position;
                await HashAsync(content, offset, length, partHash, cancellationToken).ConfigureAwait(false);
                content.Position = start;
                body = content;
            }
            else
            {
                if (length > Array.MaxLength)
                {
                    throw new StorageException(StorageErrorKind.TooLarge, "A part of this size cannot be held in memory.");
                }

                buffer = ArrayPool<byte>.Shared.Rent((int)length);
                await content.ReadExactlyAsync(buffer.AsMemory(0, (int)length), cancellationToken).ConfigureAwait(false);
                partHash.AppendData(buffer, 0, (int)length);
                if (_hasher is not null)
                {
                    await _hasher.AppendAsync(offset, buffer.AsMemory(0, (int)length), cancellationToken).ConfigureAwait(false);
                }

                body = new MemoryStream(buffer, 0, (int)length, writable: false);
            }

            string digest = Convert.ToBase64String(partHash.GetHashAndReset());
            BoxUploadPart part = await SendPartAsync(offset, body, length, digest, progress, cancellationToken).ConfigureAwait(false);
            _parts[part.Offset] = part;
            AdvanceCommitted();
        }
        catch (EndOfStreamException exception)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The content of the part ended early; it changed while it was being uploaded.", exception);
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private async Task HashAsync(Stream content, long offset, long length, IncrementalHash partHash, CancellationToken cancellationToken)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(BoxConstants.CopyBufferSize);
        try
        {
            long done = 0;
            while (done < length)
            {
                int wanted = (int)Math.Min(chunk.Length, length - done);
                int read = await content.ReadAsync(chunk.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new StorageException(StorageErrorKind.Conflict, "The content of the part ended early; it changed while it was being uploaded.");
                }

                partHash.AppendData(chunk, 0, read);
                if (_hasher is not null)
                {
                    await _hasher.AppendAsync(offset + done, chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                done += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private async Task<BoxUploadPart> SendPartAsync(long offset, Stream body, long length, string digest, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        TimeProvider clock = _provider.Clock;
        using var watchdog = new TransferWatchdog(_connection.Http.RequestTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchdog.Token);
        var content = new UploadContent(body, length, computeSha1: false, progress, watchdog, clock);
        content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + length - 1, _total);
        using var request = new HttpRequestMessage(HttpMethod.Put, _uploadPart) { Content = content };
        request.Headers.TryAddWithoutValidation("Digest", "sha=" + digest);
        request.Options.Set(ProviderHttpRequestOptions.Resendable, true);

        HttpResponseMessage response;
        try
        {
            response = await _connection.Http.SendAsync(request, BoxChannel.Transfer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && watchdog.Fired)
        {
            throw StorageException.Timeout("Uploading a part", exception);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                BoxError error = await BoxErrors.ReadAsync(response, clock, cancellationToken).ConfigureAwait(false);
                StorageErrorKind kind = error.Status switch
                {
                    409 or 416 => StorageErrorKind.Conflict,
                    412 => StorageErrorKind.Integrity,
                    404 or 410 => StorageErrorKind.SessionExpired,
                    _ => BoxErrors.KindOf(error),
                };
                throw BoxErrors.ToException(error, "Uploading a part", null, kind);
            }

            BoxUploadedPart answer = await BoxHttp.ReadAsync(response, BoxJsonContext.Default.BoxUploadedPart, cancellationToken).ConfigureAwait(false);
            BoxUploadPart part = answer.Part ?? throw new StorageException(StorageErrorKind.Unknown, "The service answered a part upload without the part.");
            if (part.Offset != offset || part.Size != length || string.IsNullOrEmpty(part.PartId))
            {
                throw new StorageException(StorageErrorKind.Integrity, "The service recorded the part at another position or size than it was sent.");
            }

            return part;
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        long offset = 0;
        while (true)
        {
            Uri address = WithQuery(_listParts, string.Create(CultureInfo.InvariantCulture, $"offset={offset}&limit={BoxConstants.MaxPageSize}"));
            BoxResult<BoxUploadPartPage> result = await _connection.Http.TrySendAsync(
                HttpMethod.Get,
                address,
                null,
                BoxJsonContext.Default.BoxUploadPartPage,
                cancellationToken,
                channel: BoxChannel.Api).ConfigureAwait(false);
            if (result.Error is { } error)
            {
                StorageErrorKind? kind = error.Status is 404 or 410 ? StorageErrorKind.SessionExpired : null;
                throw BoxErrors.ToException(error, "Listing the parts of an upload session", null, kind);
            }

            List<BoxUploadPart> entries = result.Value!.Entries ?? [];
            foreach (BoxUploadPart part in entries)
            {
                if (!string.IsNullOrEmpty(part.PartId))
                {
                    _parts[part.Offset] = part;
                }
            }

            offset += entries.Count;
            if (entries.Count < BoxConstants.MaxPageSize || (result.Value.TotalCount is { } total && offset >= total))
            {
                break;
            }
        }

        AdvanceCommitted();
        return CommittedBytes;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfUnusable();
        cancellationToken.ThrowIfCancellationRequested();
        if (CommittedBytes < _total)
        {
            await QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
            if (CommittedBytes < _total)
            {
                throw new StorageException(
                    StorageErrorKind.Conflict,
                    string.Create(CultureInfo.InvariantCulture, $"Only {CommittedBytes} of {_total} bytes were uploaded; the missing parts have to be sent first."));
            }
        }

        byte[] digest = _expectedDigest ?? _hasher?.TryGetHash()
            ?? throw new StorageException(StorageErrorKind.Integrity, "The digest of the whole file is incomplete: a part did not pass through this session.");

        var parts = new JsonArray();
        long position = 0;
        while (position < _total && _parts.TryGetValue(position, out BoxUploadPart? part))
        {
            parts.Add(new JsonObject
            {
                ["part_id"] = part.PartId,
                ["offset"] = part.Offset,
                ["size"] = part.Size,
                ["sha1"] = part.Sha1,
            });
            position += part.Size;
        }

        var body = new JsonObject { ["parts"] = parts };
        var attributes = new JsonObject();
        if (_options.ModifiedUtc is { } modified)
        {
            attributes["content_modified_at"] = BoxMapper.FormatTime(modified);
        }

        if (_target.IsNew && _options.CreatedUtc is { } created)
        {
            attributes["content_created_at"] = BoxMapper.FormatTime(created);
        }

        if (attributes.Count > 0)
        {
            body["attributes"] = attributes;
        }

        string digestHeader = "sha=" + Convert.ToBase64String(digest);
        for (int attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _commit) { Content = BoxHttp.Json(body) };
            request.Headers.TryAddWithoutValidation("Digest", digestHeader);
            if (!_target.IsNew)
            {
                BoxStorageProvider.IfMatch(request, _options.IfVersion);
            }

            using HttpResponseMessage response = await _connection.Http.SendAsync(request, BoxChannel.Api, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                TimeSpan delay = BoxErrors.RetryAfterOf(response, _provider.Clock) ?? TimeSpan.FromSeconds(1);
                delay = TimeSpan.FromTicks(Math.Clamp(delay.Ticks, TimeSpan.FromMilliseconds(100).Ticks, BoxConstants.MaxInternalRetryDelay.Ticks));
                if (attempt >= BoxConstants.MaxCommitAttempts)
                {
                    throw new StorageException(StorageErrorKind.Transient, "The service is still assembling the uploaded parts.") { RetryAfter = delay, ProviderCode = "202" };
                }

                BoxLog.CommitPending(_provider.Logger, _sessionId, delay.TotalSeconds);
                await Task.Delay(delay, _provider.Clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                BoxError error = await BoxErrors.ReadAsync(response, _provider.Clock, cancellationToken).ConfigureAwait(false);
                StorageException failure = error switch
                {
                    { IsNameConflict: true } when _target.IsNew =>
                        StorageException.AlreadyExists(BoxIds.ToItemId(BoxItemType.Folder, _target.FolderId!), _target.Name!),
                    { Status: 404 or 410 } => BoxErrors.ToException(error, "Committing an upload session", null, StorageErrorKind.SessionExpired),
                    _ => BoxErrors.ToException(error, "Committing an upload session"),
                };

                if (!failure.IsTransient)
                {
                    await FinishAsync().ConfigureAwait(false);
                }

                throw failure;
            }

            BoxFiles files = await BoxHttp.ReadAsync(response, BoxJsonContext.Default.BoxFiles, cancellationToken).ConfigureAwait(false);
            BoxItem item = files.Entries is { Count: > 0 } entries
                ? entries[0]
                : throw new StorageException(StorageErrorKind.Unknown, "The service answered the commit without the file.");
            await FinishAsync().ConfigureAwait(false);
            _provider.VerifyUpload(item, _total, Convert.ToHexStringLower(digest), "Committing an upload session");
            return _connection.Mapper.Map(item);
        }
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await FinishAsync().ConfigureAwait(false);
        BoxResult<BoxItem> result = await _connection.Http.TrySendAsync<BoxItem>(HttpMethod.Delete, _abort, null, null, cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error && error.Status is not (404 or 410) && BoxErrors.KindOf(error) is not (StorageErrorKind.NotFound or StorageErrorKind.SessionExpired))
        {
            throw BoxErrors.ToException(error, "Aborting an upload session");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_hasher is not null)
        {
            await _hasher.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task FinishAsync()
    {
        if (Interlocked.Exchange(ref _finished, 1) == 0 && _hasher is not null)
        {
            await _hasher.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void AdvanceCommitted()
    {
        lock (_gate)
        {
            long committed = _committed;
            while (committed < _total && _parts.TryGetValue(committed, out BoxUploadPart? part) && part.Size > 0)
            {
                committed += part.Size;
            }

            Interlocked.Exchange(ref _committed, committed);
        }
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session was completed or aborted.");
        }
    }

    private static Uri Endpoint(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? address)
            ? address
            : throw new StorageException(StorageErrorKind.Unknown, "The service answered the upload session request without one of its addresses.");

    private static Uri WithQuery(Uri address, string query)
    {
        var builder = new UriBuilder(address);
        builder.Query = string.IsNullOrEmpty(builder.Query) || builder.Query == "?" ? query : builder.Query.TrimStart('?') + "&" + query;
        return builder.Uri;
    }
}
