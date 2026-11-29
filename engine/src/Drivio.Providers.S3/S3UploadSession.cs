using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.S3.Model;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// The persistent state of a multipart upload: what a resume token carries. Holds no secret; the upload id
/// alone does not authorise anything without the drive's keys.
/// </summary>
internal sealed record S3UploadState
{
    private const int CurrentVersion = 1;
    private const string Prefix = "s3mpu.";

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("b")]
    public required string Bucket { get; init; }

    [JsonPropertyName("r")]
    public required string RootPrefix { get; init; }

    /// <summary>The handle of the file being written.</summary>
    [JsonPropertyName("i")]
    public required string Id { get; init; }

    [JsonPropertyName("u")]
    public required string UploadId { get; init; }

    [JsonPropertyName("p")]
    public required long PartSize { get; init; }

    [JsonPropertyName("t")]
    public long? TotalLength { get; init; }

    /// <summary>The upload must not replace an item that appeared meanwhile.</summary>
    [JsonPropertyName("f")]
    public bool FailIfExists { get; init; }

    [JsonPropertyName("e")]
    public string? IfVersion { get; init; }

    [JsonPropertyName("c")]
    public string? ContentType { get; init; }

    [JsonPropertyName("m")]
    public DateTimeOffset? ModifiedUtc { get; init; }

    public string ToToken()
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this, S3UploadStateJson.Default.S3UploadState);
        return Prefix + Base64Url.EncodeToString(json);
    }

    public static S3UploadState? TryParse(string token)
    {
        if (!token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            byte[] json = Base64Url.DecodeFromChars(token.AsSpan(Prefix.Length));
            S3UploadState? state = JsonSerializer.Deserialize(json, S3UploadStateJson.Default.S3UploadState);
            return state is { Version: CurrentVersion, PartSize: > 0 } && state.Id.StartsWith('/') && !state.Id.EndsWith('/') && state.UploadId.Length > 0
                ? state
                : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}

[JsonSerializable(typeof(S3UploadState))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class S3UploadStateJson : JsonSerializerContext
{
}

/// <summary>
/// A multipart upload as an <see cref="IUploadSession"/>: parts of the session's fixed size addressed by
/// offset, sent in any order and in parallel, resumable within the process and - through its resume
/// token - after a restart, as long as the service keeps the upload.
/// </summary>
internal sealed class S3UploadSession : IUploadSession
{
    private readonly S3StorageProvider _provider;
    private readonly S3Session _session;
    private readonly S3UploadState _state;
    private readonly ItemId _id;
    private readonly string _key;
    private readonly ConcurrentDictionary<int, (string ETag, long Size)> _parts = new();
    private readonly object _gate = new();
    private long _committed;
    private long? _finalLength;
    private int _finished;

    public S3UploadSession(S3StorageProvider provider, S3Session session, S3UploadState state, IEnumerable<PartDetail>? parts)
    {
        _provider = provider;
        _session = session;
        _state = state;
        _id = new ItemId(state.Id);
        _key = session.Keys.ToKey(_id);
        _finalLength = state.TotalLength;
        ResumeToken = state.ToToken();
        if (parts is not null)
        {
            Replace(parts);
        }
    }

    /// <inheritdoc />
    public string? ResumeToken { get; }

    /// <inheritdoc />
    public long? PartSize => _state.PartSize;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ThrowIfFinished();

        long partSize = _state.PartSize;
        if (offset % partSize != 0)
        {
            throw StorageException.Conflict(_id, "a part must start at a multiple of the part size");
        }

        long index = offset / partSize;
        if (index >= S3Constants.MaxParts)
        {
            throw StorageException.TooLarge(offset + length, partSize * S3Constants.MaxParts);
        }

        if ((!isLast && length != partSize) || length > partSize)
        {
            throw StorageException.Conflict(_id, "every part except the last has exactly the session's part size");
        }

        if (_state.TotalLength is { } total && (offset + length > total || (isLast && offset + length != total)))
        {
            throw StorageException.Conflict(_id, "the part does not fit the announced length");
        }

        if (length == 0 && offset > 0)
        {
            // An empty final part of a file whose length is a multiple of the part size: nothing to send.
            lock (_gate)
            {
                _finalLength = offset;
                Recount();
            }

            return;
        }

        int partNumber = (int)index + 1;
        var throttle = new ProgressThrottle(progress, _provider.Clock);
        long start = content.CanSeek ? content.Position : -1;
        UploadBodyStream? body = null;
        UploadPartResponse response = await _provider.CallAsync(
            _session,
            "Uploading a part",
            async (client, watch) =>
            {
                if (body is { BytesRead: > 0 } previous)
                {
                    throttle.Subtract(previous.BytesRead);
                    content.Position = start;
                }

                body = new UploadBodyStream(content, length, throttle);
                body.Attach(watch);
                var request = new UploadPartRequest
                {
                    BucketName = _session.Bucket,
                    Key = _key,
                    UploadId = _state.UploadId,
                    PartNumber = partNumber,
                    PartSize = length,
                    InputStream = body,
                };
                S3StorageProvider.ApplyPayloadMode(_session, request);
                return await client.UploadPartAsync(request, watch.Token).ConfigureAwait(false);
            },
            cancellationToken,
            _id,
            S3ErrorContext.UploadSession,
            repeatable: content.CanSeek).ConfigureAwait(false);

        throttle.Flush();
        lock (_gate)
        {
            _parts[partNumber] = (response.ETag, length);
            if (isLast)
            {
                _finalLength = offset + length;
            }

            Recount();
        }

        _provider.TouchMultipart(_session, _id, _state.UploadId);
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        var parts = new List<PartDetail>();
        int? marker = null;
        while (true)
        {
            int? current = marker;
            ListPartsResponse response = await _provider.CallAsync(
                _session,
                "Listing uploaded parts",
                (client, watch) => client.ListPartsAsync(
                    new ListPartsRequest
                    {
                        BucketName = _session.Bucket,
                        Key = _key,
                        UploadId = _state.UploadId,
                        PartNumberMarker = current?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    },
                    watch.Token),
                cancellationToken,
                _id,
                S3ErrorContext.UploadSession).ConfigureAwait(false);

            if (response.Parts is { } page)
            {
                parts.AddRange(page);
            }

            if (response.IsTruncated != true || response.NextPartNumberMarker is not { } next || next == current)
            {
                break;
            }

            marker = next;
        }

        lock (_gate)
        {
            Replace(parts);
        }

        _provider.TouchMultipart(_session, _id, _state.UploadId);
        return Interlocked.Read(ref _committed);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        long length;
        Dictionary<int, string> etags;
        lock (_gate)
        {
            if (_finalLength is not { } final || Interlocked.Read(ref _committed) != final)
            {
                throw new InvalidOperationException("Not every part of the upload was sent.");
            }

            length = final;
            etags = _parts.ToDictionary(pair => pair.Key, pair => pair.Value.ETag);
        }

        if (_state.FailIfExists || _state.IfVersion is not null)
        {
            GetObjectMetadataResponse? head = await _provider.HeadAsync(_session, _id, cancellationToken).ConfigureAwait(false);
            if (_state.FailIfExists && head is not null)
            {
                Finish();
                throw StorageException.AlreadyExists(S3Keys.ParentOf(_id)!.Value, S3Keys.NameOf(_id));
            }

            if (head is not null)
            {
                try
                {
                    S3StorageProvider.CheckVersion(_id, head, _state.IfVersion);
                }
                catch (StorageException)
                {
                    Finish();
                    throw;
                }
            }
        }

        try
        {
            string? etag = await _provider.CompleteMultipartAsync(_session, _id, _state.UploadId, etags, cancellationToken).ConfigureAwait(false);
            Finish();
            var write = new S3ObjectWrite(_state.ContentType, _state.ModifiedUtc);
            return new StorageItem
            {
                Id = _id,
                ParentId = S3Keys.ParentOf(_id),
                Name = S3Keys.NameOf(_id),
                Kind = ItemKind.File,
                Size = length,
                ModifiedUtc = write.ModifiedUtc is { } kept
                    ? _session.IsBackblazeB2
                        ? DateTimeOffset.FromUnixTimeMilliseconds(kept.ToUnixTimeMilliseconds())
                        : new DateTimeOffset(kept.UtcTicks - (kept.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero)
                    : TruncatedNow(),
                Version = etag,
                ContentVersion = etag,
                Hashes = S3Keys.Md5FromETag(etag) is { } md5 ? [md5] : [],
                MimeType = write.ContentType,
                Flags = _session.VersioningEnabled ? ItemFlags.Versioned : ItemFlags.None,
            };
        }
        catch (StorageException exception) when (!exception.IsTransient)
        {
            Finish();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        _provider.CloseMultipart(_session, _id, _state.UploadId);

        try
        {
            await _provider.CallAsync(
                _session,
                "Aborting a multipart upload",
                (client, watch) => client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest { BucketName = _session.Bucket, Key = _key, UploadId = _state.UploadId },
                    watch.Token),
                cancellationToken,
                _id,
                S3ErrorContext.UploadSession).ConfigureAwait(false);
            _provider.ForgetMultipart(_session, _id, _state.UploadId);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            // Already gone: nothing to discard.
            _provider.ForgetMultipart(_session, _id, _state.UploadId);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // Local state only: the service keeps the upload so that it can be resumed through the token.
        _provider.CloseMultipart(_session, _id, _state.UploadId);
        return ValueTask.CompletedTask;
    }

    private void Replace(IEnumerable<PartDetail> parts)
    {
        _parts.Clear();
        foreach (PartDetail part in parts)
        {
            if (part.PartNumber is { } number && part.ETag is { } etag)
            {
                _parts[number] = (etag, part.Size ?? 0);
            }
        }

        Recount();
    }

    /// <summary>Recomputes the contiguous prefix of stored bytes; called under the lock.</summary>
    private void Recount()
    {
        long partSize = _state.PartSize;
        long committed = 0;
        for (int number = 1; _parts.TryGetValue(number, out (string ETag, long Size) part); number++)
        {
            committed += part.Size;
            if (part.Size != partSize)
            {
                // Only the final part may be shorter; nothing can follow it, and it fixes the length.
                _finalLength ??= committed;
                break;
            }
        }

        if (_finalLength is { } final && committed > final)
        {
            committed = final;
        }

        Interlocked.Exchange(ref _committed, committed);
    }

    private DateTimeOffset TruncatedNow()
    {
        DateTimeOffset now = _provider.Clock.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    private void Finish()
    {
        Interlocked.Exchange(ref _finished, 1);
        _provider.CloseMultipart(_session, _id, _state.UploadId);
    }

    private void ThrowIfFinished()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session is already completed or aborted.");
        }
    }
}
