using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The persistent state of a resumable upload: what a resume token carries. The session address authorises
/// uploads to the bucket by itself, so the token is confidential (stored like a secret, never logged).
/// </summary>
internal sealed record GcsUploadState
{
    private const int CurrentVersion = 1;
    private const string Prefix = "gcsru.";

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("b")]
    public required string Bucket { get; init; }

    /// <summary>The session address returned by the service.</summary>
    [JsonPropertyName("u")]
    public required string SessionUri { get; init; }

    /// <summary>The handle of the file being written.</summary>
    [JsonPropertyName("i")]
    public required string Id { get; init; }

    [JsonPropertyName("t")]
    public long? TotalLength { get; init; }

    /// <summary>The upload must not replace an object that appeared meanwhile.</summary>
    [JsonPropertyName("f")]
    public bool FailIfExists { get; init; }

    [JsonPropertyName("e")]
    public string? IfVersion { get; init; }

    [JsonPropertyName("c")]
    public string? ContentType { get; init; }

    [JsonPropertyName("m")]
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>When the session was started (UTC), for its expiry.</summary>
    [JsonPropertyName("s")]
    public DateTimeOffset Started { get; init; }

    /// <summary>The CRC-32C of the first <see cref="CrcLength"/> bytes, when every one of them went through the session.</summary>
    [JsonPropertyName("h")]
    public uint? Crc { get; init; }

    /// <summary>How many bytes <see cref="Crc"/> covers.</summary>
    [JsonPropertyName("n")]
    public long? CrcLength { get; init; }

    public string ToToken() => Prefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(this, GcsUploadStateJson.Default.GcsUploadState));

    public static GcsUploadState? TryParse(string token)
    {
        if (!token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            byte[] json = Base64Url.DecodeFromChars(token.AsSpan(Prefix.Length));
            GcsUploadState? state = JsonSerializer.Deserialize(json, GcsUploadStateJson.Default.GcsUploadState);
            return state is { Version: CurrentVersion, TotalLength: null or >= 0 }
                && state.Id.StartsWith('/') && !state.Id.EndsWith('/')
                && Uri.TryCreate(state.SessionUri, UriKind.Absolute, out _)
                ? state
                : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}

[JsonSerializable(typeof(GcsUploadState))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class GcsUploadStateJson : JsonSerializerContext
{
}

/// <summary>
/// A resumable upload of the JSON API as an <see cref="IUploadSession"/>: chunks of a multiple of 256 KiB sent
/// in order to the session address, resumable within the process and - through its resume token - after a
/// restart, for as long as the service keeps the session (a week). The service may keep fewer bytes of a chunk
/// than were sent; the session sends the rest again. When every byte went through this object, the final
/// request carries the CRC-32C of the whole content and the service refuses to finish on a mismatch.
/// </summary>
internal sealed class GcsUploadSession : IUploadSession
{
    private readonly GcsStorageProvider _provider;
    private readonly GcsSession _session;
    private readonly GcsUploadState _state;
    private readonly Uri _address;
    private readonly ItemId _id;
    private readonly string? _expectedMd5;
    private readonly Lock _gate = new();
    private Crc32C? _crc;
    private long _committed;
    private GcsObject? _completed;
    private StorageException? _failure;
    private int _finished;

    public GcsUploadSession(GcsStorageProvider provider, GcsSession session, GcsUploadState state, bool fresh, string? expectedMd5)
    {
        _provider = provider;
        _session = session;
        _state = state with { Crc = null, CrcLength = null };
        _address = new Uri(state.SessionUri);
        _id = new ItemId(state.Id);
        _expectedMd5 = expectedMd5;
        _crc = fresh
            ? new Crc32C()
            : state is { Crc: { } value, CrcLength: { } length and >= 0 } ? Crc32C.Resume(value, length) : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The token also carries the checksum of the bytes sent so far, so that a session resumed from a token
    /// read after the last part can still have the whole content verified by the service.
    /// </remarks>
    public string? ResumeToken
    {
        get
        {
            lock (_gate)
            {
                return (_crc is { } running ? _state with { Crc = running.Value, CrcLength = running.Length } : _state).ToToken();
            }
        }
    }

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => _state.Started + GcsConstants.SessionLifetime;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ThrowIfFinished();
        CheckPart(offset, length, isLast);

        long committed = CommittedBytes;
        long skip = Math.Max(0, committed - offset);
        if (skip > 0)
        {
            // Bytes the service already keeps are not sent again.
            if (content.CanSeek)
            {
                content.Position += Math.Min(skip, length);
            }
            else
            {
                await DiscardAsync(content, Math.Min(skip, length), cancellationToken).ConfigureAwait(false);
            }
        }

        long remaining = length - Math.Min(skip, length);
        var throttle = new ProgressThrottle(progress, _provider.Clock);
        throttle.Reach(length - remaining);
        if (remaining == 0 && !isLast)
        {
            // The service keeps the whole part already.
            throttle.Flush();
            return;
        }

        if (remaining <= GcsConstants.MaxBufferedPart)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, remaining));
            try
            {
                int read = await ReadFullAsync(content, buffer, (int)remaining, cancellationToken).ConfigureAwait(false);
                if (read < remaining)
                {
                    throw new IOException($"The content ended after {offset + skip + read} bytes; {offset + length} were announced.");
                }

                await WriteBufferAsync(offset + (length - remaining), buffer.AsMemory(0, read), isLast, sent => throttle.Reach(length - remaining + sent), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        else
        {
            await WriteStreamAsync(offset + (length - remaining), content, remaining, isLast, sent => throttle.Reach(length - remaining + sent), cancellationToken).ConfigureAwait(false);
        }

        throttle.Flush();
    }

    /// <summary>Sends the bytes of a buffer that start at <paramref name="offset"/> of the file, resending what the service did not keep.</summary>
    internal async Task WriteBufferAsync(long offset, ReadOnlyMemory<byte> data, bool isLast, Action<long>? progress, CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        CheckPart(offset, data.Length, isLast);
        long end = offset + data.Length;
        long? total = isLast ? end : _state.TotalLength;
        Hash(offset, data.Span);

        long start = Math.Max(offset, CommittedBytes);
        if (start >= end && !isLast)
        {
            return;
        }

        for (int round = 0; ; round++)
        {
            ReadOnlyMemory<byte> slice = data[(int)(start - offset)..];
            long sliceStart = start;
            ChunkResult result = await SendChunkAsync(
                start,
                slice.Length,
                total,
                isLast,
                () =>
                {
                    var body = new BufferContent(slice, written => progress?.Invoke(sliceStart - offset + written));
                    return body;
                },
                replayable: true,
                cancellationToken).ConfigureAwait(false);

            if (result.Completed is not null || result.Committed >= end)
            {
                progress?.Invoke(data.Length);
                return;
            }

            if (result.Committed < offset)
            {
                throw new StorageException(StorageErrorKind.Transient, "The service lost bytes of an earlier chunk; ask for the stored length and send from there.")
                {
                    ItemId = _id,
                };
            }

            if (round >= GcsConstants.MaxChunkResends)
            {
                throw new StorageException(StorageErrorKind.Transient, "The service keeps refusing part of a chunk.") { ItemId = _id };
            }

            GcsLog.PartialChunk(_provider.Logger, result.Committed - start, end - start);
            start = result.Committed;
        }
    }

    /// <summary>Sends a long part straight from the caller's stream; parts that were only partly kept are sent again when the stream can be rewound.</summary>
    private async Task WriteStreamAsync(long offset, Stream content, long length, bool isLast, Action<long>? progress, CancellationToken cancellationToken)
    {
        long end = offset + length;
        long? total = isLast ? end : _state.TotalLength;
        long origin = content.CanSeek ? content.Position : -1;
        long start = offset;
        for (int round = 0; ; round++)
        {
            long sliceStart = start;
            ChunkResult result = await SendChunkAsync(
                start,
                end - start,
                total,
                isLast,
                () => new StreamSliceContent(content, end - sliceStart, (bytes, position) =>
                {
                    Hash(sliceStart + position, bytes);
                    progress?.Invoke(sliceStart - offset + position + bytes.Length);
                }),
                replayable: false,
                cancellationToken).ConfigureAwait(false);

            if (result.Completed is not null || result.Committed >= end)
            {
                return;
            }

            if (origin < 0 || result.Committed < offset || round >= GcsConstants.MaxChunkResends)
            {
                throw new StorageException(StorageErrorKind.Transient, "The service kept only part of the content; ask for the stored length and send the rest again.")
                {
                    ItemId = _id,
                };
            }

            GcsLog.PartialChunk(_provider.Logger, result.Committed - start, end - start);
            start = result.Committed;
            content.Position = origin + (start - offset);
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        ChunkResult result = await SendChunkAsync(0, 0, _state.TotalLength, finalize: false, null, replayable: true, cancellationToken).ConfigureAwait(false);
        return result.Completed is not null ? CommittedBytes : result.Committed;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _failure) is { } failure)
        {
            throw failure;
        }

        ThrowIfFinished();
        GcsObject? completed = Volatile.Read(ref _completed);
        if (completed is null)
        {
            if (_state.TotalLength is not { } total || CommittedBytes != total)
            {
                throw new InvalidOperationException("Not every part of the upload was sent.");
            }

            // Every byte is stored but the session was not finished yet: finish it with an empty final request.
            ChunkResult result = await SendChunkAsync(total, 0, total, finalize: true, null, replayable: true, cancellationToken).ConfigureAwait(false);
            completed = result.Completed ?? throw new StorageException(StorageErrorKind.Transient, "The service did not finish the upload.") { ItemId = _id };
        }

        Finish();
        return _provider.FileItem(_session, completed, _id);
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        await CancelAsync(_session, _address, _id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // Local state only: the service keeps the session so that it can be resumed through the token.
        return ValueTask.CompletedTask;
    }

    /// <summary>Asks the service for the stored length of a resumed session; <c>null</c> when the session is gone or finished.</summary>
    internal async Task<bool> TryAttachAsync(CancellationToken cancellationToken)
    {
        try
        {
            ChunkResult result = await SendChunkAsync(0, 0, _state.TotalLength, finalize: false, null, replayable: true, cancellationToken).ConfigureAwait(false);
            return result.Completed is null;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            return false;
        }
    }

    /// <summary>Cancels a session at the service, best effort: answers that say it is gone count as success.</summary>
    internal static async Task CancelAsync(GcsSession session, Uri address, ItemId item, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await session.Client.SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Delete, address) { Content = new ByteArrayContent([]) };
                return request;
            },
            new GcsRequest { Operation = "Cancelling an upload session", Context = GcsErrorContext.UploadSession, Item = item, Idempotent = true, Accept = [499, 404, 410] },
            cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------

    private readonly record struct ChunkResult(long Committed, GcsObject? Completed);

    /// <summary>
    /// Sends one request to the session address: a chunk (<paramref name="count"/> bytes from <paramref name="first"/>),
    /// a status query (no bytes, not final) or the empty request that finishes a session whose bytes are all stored.
    /// </summary>
    private async Task<ChunkResult> SendChunkAsync(long first, long count, long? total, bool finalize, Func<HttpContent>? body, bool replayable, CancellationToken cancellationToken)
    {
        string range = count > 0
            ? GcsStorageProvider.ContentRange(first, count, finalize ? total : _state.TotalLength)
            : GcsStorageProvider.ContentRange(0, 0, finalize ? total : _state.TotalLength);
        string? hash = finalize ? FinalHashHeader(total) : null;

        try
        {
            using HttpResponseMessage response = await _session.Client.SendAsync(
                () =>
                {
                    HttpContent content = body?.Invoke() ?? new ByteArrayContent([]);
                    content.Headers.TryAddWithoutValidation("Content-Range", range);
                    var request = new HttpRequestMessage(HttpMethod.Put, _address) { Content = content };
                    if (hash is not null)
                    {
                        request.Headers.TryAddWithoutValidation("X-Goog-Hash", hash);
                    }

                    if (replayable)
                    {
                        request.Options.Set(ProviderHttpRequestOptions.Resendable, true);
                    }

                    return request;
                },
                new GcsRequest
                {
                    Operation = count > 0 ? "Uploading a chunk" : finalize ? "Finishing an upload" : "Asking for the stored length",
                    Context = hash is not null ? GcsErrorContext.UploadSessionFinal : GcsErrorContext.UploadSession,
                    Item = _id,
                    Idempotent = replayable,
                    Accept = [308],
                },
                cancellationToken).ConfigureAwait(false);

            if ((int)response.StatusCode == 308)
            {
                long committed = ParseRange(response);
                lock (_gate)
                {
                    Interlocked.Exchange(ref _committed, committed);
                }

                return new ChunkResult(committed, null);
            }

            GcsObject completed = await GcsClient.ReadJsonAsync(response, GcsJsonContext.Default.GcsObject, "Finishing an upload", cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _completed, completed);
            Interlocked.Exchange(ref _committed, completed.Size ?? total ?? first + count);
            return new ChunkResult(CommittedBytes, completed);
        }
        catch (StorageException exception) when (finalize || (count > 0 && total is not null && first + count == total))
        {
            StorageException mapped = exception.Kind switch
            {
                StorageErrorKind.Conflict when _state.FailIfExists && _state.IfVersion is null =>
                    new StorageException(StorageErrorKind.AlreadyExists, "An object of this name appeared while the upload ran.", exception) { ItemId = _id, ProviderCode = exception.ProviderCode },
                StorageErrorKind.Conflict => StorageException.Conflict(_id, "the version no longer matches", exception),
                _ => exception,
            };

            if (!mapped.IsTransient)
            {
                Volatile.Write(ref _failure, mapped);
                Finish();
            }

            throw mapped;
        }
    }

    /// <summary>The <c>X-Goog-Hash</c> value of the final request, when every byte of the content went through this object.</summary>
    private string? FinalHashHeader(long? total)
    {
        string? crc = null;
        lock (_gate)
        {
            if (_crc is { } running && total is { } length && running.Length == length)
            {
                crc = "crc32c=" + running.ToBase64();
            }
        }

        if (_expectedMd5 is null)
        {
            return crc;
        }

        string md5 = "md5=" + Convert.ToBase64String(Convert.FromHexString(_expectedMd5));
        return crc is null ? md5 : crc + "," + md5;
    }

    /// <summary>Feeds bytes at a file offset to the running checksum; a gap makes the checksum unusable.</summary>
    private void Hash(long offset, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (_crc is not { } running)
            {
                return;
            }

            long hashed = running.Length;
            if (offset > hashed)
            {
                _crc = null;
                return;
            }

            long skip = hashed - offset;
            if (skip < bytes.Length)
            {
                running.Append(bytes[(int)skip..]);
            }
        }
    }

    private void CheckPart(long offset, long length, bool isLast)
    {
        if (Volatile.Read(ref _completed) is not null)
        {
            throw new InvalidOperationException("The upload is already complete.");
        }

        if (offset > CommittedBytes)
        {
            throw StorageException.Conflict(_id, "a part must start where the stored bytes end");
        }

        if (!isLast && ((offset + length) % GcsConstants.ChunkAlignment != 0 || length == 0))
        {
            throw StorageException.Conflict(_id, "every part except the last ends at a multiple of 256 KiB");
        }

        if (_state.TotalLength is { } total && (offset + length > total || (isLast && offset + length != total)))
        {
            throw StorageException.Conflict(_id, "the part does not fit the announced length");
        }
    }

    private static long ParseRange(HttpResponseMessage response)
    {
        // "Range: bytes=0-N" names the last stored byte; no header means nothing is stored.
        if (!response.Headers.TryGetValues("Range", out IEnumerable<string>? values))
        {
            return 0;
        }

        foreach (string value in values)
        {
            int dash = value.LastIndexOf('-');
            if (dash > 0 && long.TryParse(value.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long last))
            {
                return last + 1;
            }
        }

        throw new StorageException(StorageErrorKind.Transient, "The service named the stored range in an unknown form.") { ProviderCode = "invalid.range" };
    }

    private static async Task DiscardAsync(Stream content, long count, CancellationToken cancellationToken)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (count > 0)
            {
                int read = await content.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, count)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("The content ended before the part's start.");
                }

                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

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

    private void Finish() => Interlocked.Exchange(ref _finished, 1);

    private void ThrowIfFinished()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session is already completed or aborted.");
        }
    }
}
