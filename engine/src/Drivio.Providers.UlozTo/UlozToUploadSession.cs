using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.UlozTo;

/// <summary>
/// One resumable upload of the service's upload guide: a batch with one registered file
/// (<c>POST {base}/v1/chunked-file-upload</c>), chunks of the registered size sent in order
/// (<c>POST {base}/v1/chunked-file-upload/{private_slug}/{batch_file_id}/{chunk}</c>), the status
/// (<c>GET .../status</c>) for what arrived, then property update and commit through the API.
/// </summary>
/// <remarks>
/// <para>
/// The chunk size is dictated (<see cref="PartSize"/>): one of the three sizes the service accepts. The resume
/// token carries the batch's private slug (which authorises actions on the batch - it is stored like a
/// secret), the destination and the chunk size; resuming renews the batch's upload link and signature,
/// extends the registration's validity and asks the status which chunks arrived. An upload link close to
/// expiry is renewed the same way between two chunks.
/// </para>
/// <para>
/// Integrity: the MD5 of what was sent is computed while sending; when the session sent every byte itself,
/// the service's digest of the assembled file is checked (<c>hash-verify</c>) before the batch is committed.
/// </para>
/// </remarks>
internal sealed class UlozToUploadSession : IUploadSession
{
    private const string TokenPrefix = "ulozto1.";

    private readonly UlozToStorageProvider _provider;
    private readonly UlozToConnection _connection;
    private readonly UlozToUploadPlan _plan;
    private readonly string _privateSlug;
    private readonly long _total;
    private readonly long _chunkSize;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IncrementalHash? _digest;
    private long _digested;
    private string? _signature;
    private Uri _base;
    private DateTimeOffset? _expires;
    private long _committed;
    private bool _finished;
    private int _disposed;

    private UlozToUploadSession(
        UlozToStorageProvider provider,
        UlozToConnection connection,
        UlozToUploadPlan plan,
        string privateSlug,
        Uri resumableBase,
        string? signature,
        DateTimeOffset? expires,
        long total,
        long chunkSize,
        bool digest)
    {
        _provider = provider;
        _connection = connection;
        _plan = plan;
        _privateSlug = privateSlug;
        _base = resumableBase;
        _signature = signature;
        _expires = expires;
        _total = total;
        _chunkSize = chunkSize;
        _digest = digest ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
        ResumeToken = EncodeToken(new TokenState
        {
            PrivateSlug = privateSlug,
            Login = connection.Login,
            Parent = plan.ParentSlug,
            Name = plan.Name,
            Replaced = plan.Replaced is { } replaced ? UlozToStorageProvider.FileSlug(replaced.Id) : null,
            Size = total,
            ChunkSize = chunkSize,
        });
    }

    /// <inheritdoc />
    public string? ResumeToken { get; }

    /// <inheritdoc />
    public long? PartSize => _chunkSize;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => _expires;

    private UlozToApi Api => _connection.Api;

    private string FilePath => "v1/chunked-file-upload/" + UlozToApi.Segment(_privateSlug) + "/" + UlozToConstants.BatchFileId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Opens a new batch and registers the file.</summary>
    public static async Task<UlozToUploadSession> StartAsync(UlozToStorageProvider provider, UlozToConnection connection, UlozToUploadPlan plan, long total, CancellationToken cancellationToken)
    {
        UlozToUploadLink link = await provider.CreateUploadLinkAsync(connection, null, cancellationToken).ConfigureAwait(false);
        if (link.ResumableBase is not { } resumable || link.Signature is null)
        {
            throw UlozToErrors.InvalidResponse("POST upload link", "names no resumable upload service");
        }

        var session = new UlozToUploadSession(
            provider, connection, plan, link.PrivateSlug, resumable, link.Signature, link.ExpiresUtc, total, UlozToConstants.ChooseChunkSize(total), digest: true);
        try
        {
            await session.RegisterAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Re-attaches to the batch of a resume token: renews its link and signature, extends the registration and
    /// reads which chunks arrived. <c>null</c> when the batch or the registration is gone, already committed,
    /// or the token was not issued for this account.
    /// </summary>
    public static async Task<UlozToUploadSession?> ResumeAsync(UlozToStorageProvider provider, UlozToConnection connection, string token, CancellationToken cancellationToken)
    {
        if (!TryDecodeToken(token, out TokenState? state))
        {
            UlozToLog.ResumeRefused(provider.Logger, "malformed token");
            return null;
        }

        if (!string.Equals(state.Login, connection.Login, StringComparison.Ordinal))
        {
            UlozToLog.ResumeRefused(provider.Logger, "another account");
            return null;
        }

        UlozToUploadSession? session = null;
        try
        {
            UlozToUploadLink link = await provider.CreateUploadLinkAsync(connection, state.PrivateSlug, cancellationToken).ConfigureAwait(false);
            if (link.ResumableBase is not { } resumable || link.Signature is null)
            {
                UlozToLog.ResumeRefused(provider.Logger, "no resumable upload service");
                return null;
            }

            StorageItem? replaced = state.Replaced is { } slug ? StorageItem.File(UlozToIds.File(slug), state.Name, null) : null;
            session = new UlozToUploadSession(
                provider,
                connection,
                new UlozToUploadPlan(state.Parent, state.Name, replaced),
                state.PrivateSlug,
                resumable,
                link.Signature,
                link.ExpiresUtc,
                state.Size,
                state.ChunkSize,
                digest: false);
            await session.ExtendAsync(cancellationToken).ConfigureAwait(false);
            (int status, UploadStatus? progress) = await session.ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            if (status == (int)HttpStatusCode.BadRequest)
            {
                // The file was never registered (the first attempt failed before): register it now.
                await session.RegisterAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (progress is not null)
            {
                session.Apply(progress);
            }
            else
            {
                UlozToLog.ResumeRefused(provider.Logger, "status unavailable");
                await session.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return session;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.Conflict
            or StorageErrorKind.SessionExpired or StorageErrorKind.AccessDenied or StorageErrorKind.NotSupported or StorageErrorKind.Unknown)
        {
            UlozToLog.ResumeRefused(provider.Logger, exception.Kind.ToString());
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            return null;
        }
        catch
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFinished();
            if (offset != CommittedBytes)
            {
                throw new StorageException(StorageErrorKind.Conflict, string.Create(CultureInfo.InvariantCulture, $"The session expects the part at {CommittedBytes}, not at {offset}."));
            }

            bool lengthOk = isLast
                ? length > 0 && length <= _chunkSize && offset + length == _total
                : length == _chunkSize && offset + length < _total;
            if (!lengthOk)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"A part of {length} bytes at {offset} does not fit chunks of {_chunkSize} bytes of a {_total}-byte file."),
                    nameof(length));
            }

            await RenewIfDueAsync(cancellationToken).ConfigureAwait(false);
            long chunk = (offset / _chunkSize) + 1;
            UlozToLog.SessionChunk(_provider.Logger, chunk, length, offset);
            IncrementalHash? digest = _digest is not null && _digested == offset ? _digest : null;
            if (digest is null)
            {
                DropDigest();
            }

            var body = new UploadBodyContent(content, length, new ProgressThrottle(progress, Api.Clock), digest);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, FilePath + "/" + chunk.ToString(CultureInfo.InvariantCulture))) { Content = body };
            request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
            using var watch = new RequestWatch(Api.RequestTimeout, Api.Clock, cancellationToken);
            body.Attach(watch);
            try
            {
                using HttpResponseMessage response = await Api.SendExternalAsync(Api.Transfer, request, "chunk upload", watch, body, cancellationToken).ConfigureAwait(false);
                byte[] bytes = await Api.ReadExternalAsync(response, "chunk upload", watch, cancellationToken).ConfigureAwait(false);
                CheckAnswer(response, bytes, "chunk upload");
            }
            catch
            {
                // Bytes of a failed part may have reached the digest: it no longer covers the file.
                DropDigest();
                throw;
            }

            if (digest is not null && body.SentOnce)
            {
                _digested += length;
            }
            else
            {
                DropDigest();
            }

            Interlocked.Add(ref _committed, length);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFinished();
            (int status, UploadStatus? progress) = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            if (progress is null)
            {
                throw status == (int)HttpStatusCode.BadRequest
                    ? StorageException.SessionExpired()
                    : UlozToStorageProvider.UploadServiceFailure(status, null, "upload status", null);
            }

            Apply(progress);
            return CommittedBytes;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfFinished();
            if (CommittedBytes != _total)
            {
                throw new InvalidOperationException("Complete was called before all parts were sent.");
            }

            string slug = await WaitUntilAssembledAsync(cancellationToken).ConfigureAwait(false);
            string? md5 = null;
            if (_digest is not null && _digested == _total)
            {
                md5 = Convert.ToHexStringLower(_digest.GetHashAndReset());
                DropDigest();
                await VerifyAsync(slug, md5, cancellationToken).ConfigureAwait(false);
            }

            StorageItem item = await _provider.CommitUploadAsync(_connection, _privateSlug, UlozToConstants.BatchFileId, slug, _plan, md5, cancellationToken).ConfigureAwait(false);
            _finished = true;
            return item;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>Deletes the file's registration on the upload service; the uncommitted batch expires on its own.</remarks>
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            DropDigest();
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(_base, FilePath));
                request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
                using HttpResponseMessage response = await Api.SendExternalAsync(Api.Http, request, "upload discard", null, null, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode && (int)response.StatusCode is not (400 or 404 or 410))
                {
                    byte[] bytes = await Api.ReadExternalAsync(response, "upload discard", null, cancellationToken).ConfigureAwait(false);
                    throw UlozToStorageProvider.UploadServiceFailure((int)response.StatusCode, UlozToStorageProvider.TryParse(bytes), "upload discard", null);
                }
            }
            catch (StorageException exception)
            {
                UlozToLog.AbortFailed(_provider.Logger, exception.Kind, exception);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DropDigest();
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    private void ThrowIfFinished()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_finished)
        {
            throw new InvalidOperationException("The upload session is finished.");
        }
    }

    private void DropDigest()
    {
        _digest?.Dispose();
        _digest = null;
    }

    /// <summary>Documented: <c>POST {base}/v1/chunked-file-upload</c> with the batch file id, signature, name, size and chunk size.</summary>
    private async Task RegisterAsync(CancellationToken cancellationToken)
    {
        byte[] json = UlozToJson.Write(writer =>
        {
            writer.WriteNumber("batch_file_id", UlozToConstants.BatchFileId);
            writer.WriteString("upload_signature", _signature);
            writer.WriteString("name", _plan.Name);
            writer.WriteNumber("filesize", _total);
            writer.WriteNumber("chunksize", _chunkSize);
            writer.WriteNull("crc32");
        });
        await PostJsonAsync(new Uri(_base, "v1/chunked-file-upload"), json, "upload registration", cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _committed, 0);
    }

    /// <summary>Documented: <c>POST {base}/v1/chunked-file-upload/{private_slug}</c> with a fresh signature extends the upload's validity.</summary>
    private async Task ExtendAsync(CancellationToken cancellationToken)
    {
        byte[] json = UlozToJson.Write(writer => writer.WriteString("upload_signature", _signature));
        await PostJsonAsync(new Uri(_base, "v1/chunked-file-upload/" + UlozToApi.Segment(_privateSlug)), json, "upload extension", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Renews the link and signature of the batch and extends the upload when the link expires soon.</summary>
    private async Task RenewIfDueAsync(CancellationToken cancellationToken)
    {
        if (_expires is not { } expires || expires - UlozToConstants.UploadRenewMargin > Api.Clock.GetUtcNow())
        {
            return;
        }

        UlozToUploadLink link = await _provider.CreateUploadLinkAsync(_connection, _privateSlug, cancellationToken).ConfigureAwait(false);
        if (link.Signature is null || link.ResumableBase is null)
        {
            throw UlozToErrors.InvalidResponse("POST upload link", "names no resumable upload service");
        }

        _signature = link.Signature;
        _base = link.ResumableBase;
        _expires = link.ExpiresUtc;
        await ExtendAsync(cancellationToken).ConfigureAwait(false);
        UlozToLog.UploadLinkRenewed(_provider.Logger);
    }

    private async Task PostJsonAsync(Uri address, byte[] json, string operation, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new ByteArrayContent(json) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        using HttpResponseMessage response = await Api.SendExternalAsync(Api.Http, request, operation, null, null, cancellationToken).ConfigureAwait(false);
        byte[] bytes = await Api.ReadExternalAsync(response, operation, null, cancellationToken).ConfigureAwait(false);
        CheckAnswer(response, bytes, operation);
    }

    /// <summary>Fails unless the upload service answered with success, in the HTTP status and in <c>return_code</c>.</summary>
    private void CheckAnswer(HttpResponseMessage response, byte[] bytes, string operation)
    {
        JsonElement? answer = UlozToStorageProvider.TryParse(bytes);
        int status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode && answer is { } body && UlozToJson.GetInt64(body, "return_code") is { } code and >= 400 and <= 599)
        {
            status = (int)code;
        }

        if (status is < 200 or > 299)
        {
            throw UlozToStorageProvider.UploadServiceFailure(status, answer, operation, UlozToApi.GetRetryAfter(response, Api.Clock));
        }
    }

    /// <summary>
    /// <c>GET {base}/v1/chunked-file-upload/{private_slug}/{batch_file_id}/status</c>, with the API key and the
    /// user token as the service's own upload client sends them. HTTP 400 means the file is not registered.
    /// </summary>
    private async Task<(int Status, UploadStatus? Progress)> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, FilePath + "/status"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Api.AddSessionHeaders(request);
        using HttpResponseMessage response = await Api.SendExternalAsync(Api.Http, request, "upload status", null, null, cancellationToken).ConfigureAwait(false);
        byte[] bytes = await Api.ReadExternalAsync(response, "upload status", null, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status == (int)HttpStatusCode.BadRequest)
        {
            return (status, null);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw UlozToStorageProvider.UploadServiceFailure(status, UlozToStorageProvider.TryParse(bytes), "upload status", UlozToApi.GetRetryAfter(response, Api.Clock));
        }

        if (UlozToStorageProvider.TryParse(bytes) is not { } answer)
        {
            throw UlozToErrors.InvalidResponse("upload status", "is not JSON");
        }

        var uploaded = new HashSet<long>();
        foreach (JsonElement chunk in UlozToJson.GetArray(answer, "uploaded_chunks"))
        {
            if (chunk.ValueKind == JsonValueKind.Number && chunk.TryGetInt64(out long number))
            {
                uploaded.Add(number);
            }
        }

        var missing = new List<long>();
        foreach (JsonElement chunk in UlozToJson.GetArray(answer, "missing_chunks"))
        {
            if (chunk.ValueKind == JsonValueKind.Number && chunk.TryGetInt64(out long number))
            {
                missing.Add(number);
            }
        }

        string? slug = UlozToJson.GetObject(answer, "irpc") is { } irpc ? UlozToJson.GetString(irpc, "slug") : null;
        return (status, new UploadStatus(UlozToJson.GetString(answer, "status") ?? string.Empty, uploaded, missing, UlozToIds.IsValidSlug(slug) ? slug : null));
    }

    /// <summary>Sets the committed count to the contiguous run of chunks from the first one that arrived.</summary>
    private void Apply(UploadStatus progress)
    {
        long committed;
        if (progress.State == "finished")
        {
            committed = _total;
        }
        else
        {
            long chunks = 0;
            while (progress.Uploaded.Contains(chunks + 1))
            {
                chunks++;
            }

            committed = Math.Min(chunks * _chunkSize, _total);
        }

        if (committed < _digested)
        {
            DropDigest();
        }

        Interlocked.Exchange(ref _committed, committed);
    }

    /// <summary>Polls the status until the service assembled the file; returns the new file's slug.</summary>
    private async Task<string> WaitUntilAssembledAsync(CancellationToken cancellationToken)
    {
        TimeSpan delay = UlozToConstants.StatusPollFirstDelay;
        long started = Api.Clock.GetTimestamp();
        int missingRounds = 0;
        while (true)
        {
            (int status, UploadStatus? progress) = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            if (progress is null)
            {
                throw status == (int)HttpStatusCode.BadRequest
                    ? StorageException.SessionExpired()
                    : UlozToStorageProvider.UploadServiceFailure(status, null, "upload status", null);
            }

            UlozToLog.SessionStatus(_provider.Logger, progress.State);
            switch (progress.State)
            {
                case "finished" when progress.Slug is { } slug:
                    return slug;
                case "finished":
                    throw UlozToErrors.InvalidResponse("upload status", "names no file");
                case "bad-crc32":
                    throw StorageException.Integrity("the upload service reports a checksum mismatch");
            }

            if (progress.Missing.Count > 0 && progress.State is not "processing" && ++missingRounds >= 3)
            {
                // The service lacks chunks this session believed delivered: the caller sends them again.
                Apply(progress);
                throw new StorageException(StorageErrorKind.Conflict, "The upload service misses chunks of the file; they have to be sent again.");
            }

            if (Api.Clock.GetElapsedTime(started) > UlozToConstants.StatusPollLimit)
            {
                throw new StorageException(StorageErrorKind.Transient, "The upload service did not finish assembling the file in time; completing can be repeated.");
            }

            await Task.Delay(delay, Api.Clock, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, UlozToConstants.StatusPollMaxDelay.Ticks));
        }
    }

    /// <summary>
    /// Documented: <c>GET /v5/file/{slug}/hash-verify?md5=...</c> with the file's upload token. A mismatch
    /// discards the upload (the batch is never committed); a service that cannot verify is not an error.
    /// </summary>
    private async Task VerifyAsync(string slug, string md5, CancellationToken cancellationToken)
    {
        JsonElement? answer;
        try
        {
            answer = await Api.SendAsync(
                new UlozToRequest(HttpMethod.Get, $"v5/file/{UlozToApi.Segment(slug)}/hash-verify", "GET hash verify")
                {
                    Query = [UlozToApi.Q("md5", md5)],
                    UploadToken = _privateSlug + ":" + UlozToConstants.BatchFileId.ToString(CultureInfo.InvariantCulture),
                    Item = UlozToIds.File(slug),
                    Call = UlozToCall.Upload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.Unknown or StorageErrorKind.NotSupported or StorageErrorKind.NotFound)
        {
            UlozToLog.DigestUnavailable(_provider.Logger, UlozToIds.File(slug).Value, exception.Kind);
            return;
        }

        if (answer is { } result && UlozToJson.GetBoolean(result, "md5") == false)
        {
            UlozToLog.DigestMismatch(_provider.Logger);
            _finished = true;
            throw StorageException.Integrity("the service's MD5 of the assembled file differs from the content that was sent", UlozToIds.File(slug));
        }
    }

    private static string EncodeToken(TokenState state)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(state, TokenJson.Default.TokenState);
        return TokenPrefix + Base64Url.EncodeToString(json);
    }

    internal static bool TryDecodeToken(string token, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TokenState? state)
    {
        state = null;
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            byte[] json = Base64Url.DecodeFromChars(token.AsSpan(TokenPrefix.Length));
            TokenState? decoded = JsonSerializer.Deserialize(json, TokenJson.Default.TokenState);
            if (decoded is null
                || !UlozToIds.IsValidSlug(decoded.PrivateSlug)
                || !UlozToIds.IsValidSlug(decoded.Parent)
                || string.IsNullOrEmpty(decoded.Login)
                || string.IsNullOrEmpty(decoded.Name)
                || (decoded.Replaced is not null && !UlozToIds.IsValidSlug(decoded.Replaced))
                || decoded.Size <= 0
                || !UlozToConstants.ChunkSizes.Contains(decoded.ChunkSize))
            {
                return false;
            }

            state = decoded;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    /// <summary>What the upload service reported.</summary>
    private sealed record UploadStatus(string State, IReadOnlySet<long> Uploaded, IReadOnlyList<long> Missing, string? Slug);

    /// <summary>The content of a resume token. Confidential (the private slug authorises actions on the batch).</summary>
    internal sealed record TokenState
    {
        public required string PrivateSlug { get; init; }

        public required string Login { get; init; }

        public required string Parent { get; init; }

        public required string Name { get; init; }

        public string? Replaced { get; init; }

        public long Size { get; init; }

        public long ChunkSize { get; init; }
    }
}

/// <summary>The serialiser of resume tokens (source-generated; no reflection).</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(UlozToUploadSession.TokenState))]
internal sealed partial class TokenJson : System.Text.Json.Serialization.JsonSerializerContext
{
}
