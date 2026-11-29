using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>
/// The persistent state of an upload session: what a resume token carries. Holds no secret: segments are
/// ordinary objects of the account and nothing in the token authorises anything without the drive's sign-in.
/// </summary>
internal sealed record SwiftUploadState
{
    private const int CurrentVersion = 1;
    private const string Prefix = "swslo.";

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("c")]
    public required string Container { get; init; }

    [JsonPropertyName("s")]
    public required string SegmentContainer { get; init; }

    /// <summary>The prefix of the session's segments in the segment container, ending with '/'.</summary>
    [JsonPropertyName("x")]
    public required string SegmentPrefix { get; init; }

    /// <summary>The handle of the file being written.</summary>
    [JsonPropertyName("i")]
    public required string Id { get; init; }

    [JsonPropertyName("p")]
    public required long PartSize { get; init; }

    [JsonPropertyName("t")]
    public long? TotalLength { get; init; }

    /// <summary>The upload must not replace an object that appeared meanwhile.</summary>
    [JsonPropertyName("f")]
    public bool FailIfExists { get; init; }

    [JsonPropertyName("y")]
    public string? ContentType { get; init; }

    [JsonPropertyName("m")]
    public DateTimeOffset? ModifiedUtc { get; init; }

    public string ToToken()
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this, SwiftUploadStateJson.Default.SwiftUploadState);
        return Prefix + Base64Url.EncodeToString(json);
    }

    public static SwiftUploadState? TryParse(string token)
    {
        if (!token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            byte[] json = Base64Url.DecodeFromChars(token.AsSpan(Prefix.Length));
            SwiftUploadState? state = JsonSerializer.Deserialize(json, SwiftUploadStateJson.Default.SwiftUploadState);
            return state is { Version: CurrentVersion, PartSize: > 0 }
                && state.Id.StartsWith('/') && !state.Id.EndsWith('/') && state.Id.Length > 1
                && state.SegmentPrefix.EndsWith('/') && state.Container.Length > 0 && state.SegmentContainer.Length > 0
                ? state
                : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}

[JsonSerializable(typeof(SwiftUploadState))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class SwiftUploadStateJson : JsonSerializerContext
{
}

/// <summary>
/// A static large object being assembled, as an <see cref="IUploadSession"/>: segments of the session's fixed
/// size stored as objects of the segment container (named by their position), sent in any order and in
/// parallel, resumable within the process and - through the resume token - after a restart, because stored
/// segments stay until the session is completed or aborted. Completing writes the manifest.
/// </summary>
internal sealed class SwiftUploadSession : IUploadSession
{
    private readonly SwiftStorageProvider _provider;
    private readonly SwiftSession _session;
    private readonly SwiftUploadState _state;
    private readonly ItemId _id;
    private readonly ConcurrentDictionary<int, SegmentRef> _parts = new();
    private readonly object _gate = new();
    private long _committed;
    private long? _finalLength;
    private int _finished;

    public SwiftUploadSession(SwiftStorageProvider provider, SwiftSession session, SwiftUploadState state)
    {
        _provider = provider;
        _session = session;
        _state = state;
        _id = new ItemId(state.Id);
        _finalLength = state.TotalLength;
        ResumeToken = state.ToToken();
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
        cancellationToken.ThrowIfCancellationRequested();

        long partSize = _state.PartSize;
        if (offset % partSize != 0)
        {
            throw StorageException.Conflict(_id, "a part must start at a multiple of the part size");
        }

        long index = offset / partSize;
        if (index >= _session.Info.MaxManifestSegments)
        {
            throw StorageException.TooLarge(offset + length, partSize * _session.Info.MaxManifestSegments);
        }

        if ((!isLast && length != partSize) || length > partSize)
        {
            throw StorageException.Conflict(_id, "every part except the last has exactly the session's part size");
        }

        if (_state.TotalLength is { } total && (offset + length > total || (isLast && offset + length != total)))
        {
            throw StorageException.Conflict(_id, "the part does not fit the announced length");
        }

        if (length == 0)
        {
            // An empty final part (an empty file, or a file whose length is a multiple of the part size):
            // a segment cannot be empty, so nothing is sent.
            lock (_gate)
            {
                _finalLength = offset;
                Recount();
            }

            return;
        }

        int number = (int)index;
        string segmentName = _state.SegmentPrefix + SwiftStorageProvider.SegmentNumber(number);
        var throttle = new TransferProgress(progress, _provider.Clock);
        var body = new UploadBody(content, length, throttle);
        using HttpResponseMessage response = await _session.SendAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Put,
                Path = _session.SegmentPath(segmentName),
                Operation = "Uploading a segment",
                Item = _id,
                ErrorContext = SwiftErrorContext.NewName,
                Body = body,
            },
            cancellationToken).ConfigureAwait(false);
        throttle.Flush();

        string? etag = SwiftPaths.NormalizeETag(ObjectHead.Get(response, "ETag")) ?? body.Md5;
        UploadDigest.Verify(body.Md5, etag, _id);
        lock (_gate)
        {
            _parts[number] = new SegmentRef(_state.SegmentContainer, segmentName, etag ?? string.Empty, length);
            if (isLast)
            {
                _finalLength = offset + length;
            }

            Recount();
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        var parts = new Dictionary<int, SegmentRef>();
        try
        {
            await foreach (SwiftObjectEntry entry in _provider.EnumerateObjectsAsync(_session, _state.SegmentContainer, _state.SegmentPrefix, _id, cancellationToken).ConfigureAwait(false))
            {
                string rest = entry.Name![_state.SegmentPrefix.Length..];
                if (rest.Length == 8 && int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && entry.Hash is { } hash && entry.Bytes is > 0 and { } bytes)
                {
                    parts[number] = new SegmentRef(_state.SegmentContainer, entry.Name, SwiftPaths.NormalizeETag(hash)!, bytes);
                }
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw StorageException.SessionExpired(exception);
        }

        lock (_gate)
        {
            _parts.Clear();
            foreach ((int number, SegmentRef segment) in parts)
            {
                _parts[number] = segment;
            }

            Recount();
            return Interlocked.Read(ref _committed);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        long length;
        List<SegmentRef> segments;
        lock (_gate)
        {
            if (_finalLength is not { } final || Interlocked.Read(ref _committed) != final)
            {
                throw new InvalidOperationException("Not every part of the upload was sent.");
            }

            length = final;
            segments = [];
            long covered = 0;
            for (int number = 0; covered < final && _parts.TryGetValue(number, out SegmentRef? part); number++)
            {
                segments.Add(part);
                covered += part.Size;
            }
        }

        // The marker proves that nobody aborted the session meanwhile.
        ObjectHead? marker = await SwiftStorageProvider.HeadAsync(_session, _state.SegmentContainer, MarkerName, _id, cancellationToken).ConfigureAwait(false);
        if (marker is null)
        {
            Finish();
            throw StorageException.SessionExpired();
        }

        ObjectHead? existing = await _provider.HeadAsync(_session, SwiftPaths.ToName(_id), _id, cancellationToken).ConfigureAwait(false);
        if (existing is { IsDirectoryMarker: true } || (_state.FailIfExists && existing is not null))
        {
            await AbortAsync(cancellationToken).ConfigureAwait(false);
            throw StorageException.AlreadyExists(SwiftPaths.ParentOf(_id)!.Value, SwiftPaths.NameOf(_id));
        }

        IReadOnlyList<ObjectRef>? replaced = await _provider.CaptureSegmentsAsync(_session, existing, cancellationToken).ConfigureAwait(false);
        var write = new SwiftWrite(_state.ContentType, _state.ModifiedUtc);
        try
        {
            string? etag = length == 0
                // A static large object cannot be empty: an empty file is a plain empty object.
                ? await _provider.PutEmptyAsync(_session, _id, write, _state.FailIfExists, cancellationToken).ConfigureAwait(false)
                : await _provider.PutManifestAsync(_session, _id, segments, write, _state.FailIfExists, cancellationToken).ConfigureAwait(false);

            Finish();
            await RemoveMarkerAsync().ConfigureAwait(false);
            HashSet<ObjectRef> keep = [.. segments.Select(segment => new ObjectRef(segment.Container, segment.Name))];
            await _provider.ReleaseSegmentsAsync(_session, replaced, keep).ConfigureAwait(false);
            return _provider.NewFileItem(_id, length, etag, write, large: length > 0);
        }
        catch (StorageException exception) when (!exception.IsTransient)
        {
            // The session is over. Its segments (and marker) go unless the failure concerns the connection
            // (sign-in, trust): then they stay for a resume through the token.
            Finish();
            if (!exception.Kind.AffectsConnection() && exception.Kind != StorageErrorKind.SessionExpired)
            {
                await _provider.DiscardSegmentsAsync(_session, _state.SegmentPrefix).ConfigureAwait(false);
            }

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

        cancellationToken.ThrowIfCancellationRequested();
        await _provider.DiscardSegmentsAsync(_session, _state.SegmentPrefix).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // Local state only: the segments stay so that the session can be resumed through the token.
        return ValueTask.CompletedTask;
    }

    private string MarkerName => _state.SegmentPrefix + SwiftConstants.SessionMarkerName;

    private async Task RemoveMarkerAsync()
    {
        using var limit = new CancellationTokenSource(_session.RequestTimeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMinutes(2) : _session.RequestTimeout);
        try
        {
            await SwiftStorageProvider.DeleteObjectAsync(_session, new ObjectRef(_state.SegmentContainer, MarkerName), _id, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            SwiftLog.AbortFailed(_session.Logger, exception);
        }
    }

    /// <summary>Recomputes the contiguous prefix of stored bytes; called under the lock.</summary>
    private void Recount()
    {
        long partSize = _state.PartSize;
        long committed = 0;
        for (int number = 0; _parts.TryGetValue(number, out SegmentRef? part); number++)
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

    private void Finish() => Interlocked.Exchange(ref _finished, 1);

    private void ThrowIfFinished()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session is already completed or aborted.");
        }
    }
}
