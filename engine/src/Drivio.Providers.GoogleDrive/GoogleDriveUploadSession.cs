using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// A resumable upload of the Drive API: the session address from the initial request, chunks sent with
/// <c>PUT</c> and <c>Content-Range</c>, <c>308 Resume Incomplete</c> with the received <c>Range</c> after each
/// chunk, <c>200</c>/<c>201</c> with the file after the last one, and the status query with
/// <c>Content-Range: bytes */length</c>. The session survives the process for a week through its resume token.
/// </summary>
/// <remarks>
/// Chunks are sent one after the other (no parallel parts); every chunk but the last is a multiple of 256 KiB.
/// A session the service forgot answers 404 and is reported as <see cref="StorageErrorKind.SessionExpired"/>.
/// </remarks>
internal sealed class GoogleDriveUploadSession : IUploadSession
{
    private readonly GoogleDriveStorageProvider _owner;
    private readonly Uri _address;
    private readonly long _length;
    private readonly DriveUploadPlan _plan;
    private readonly DateTimeOffset? _created;
    private long _committed;
    private DriveFile? _result;
    private int _finished;

    public GoogleDriveUploadSession(GoogleDriveStorageProvider owner, Uri address, long length, DriveUploadPlan plan, DateTimeOffset? created, long committed)
    {
        _owner = owner;
        _address = address;
        _length = length;
        _plan = plan;
        _created = created;
        _committed = committed;
    }

    /// <inheritdoc />
    public string? ResumeToken
    {
        get
        {
            var state = new DriveResumeState
            {
                Uri = _address.AbsoluteUri,
                Length = _length,
                Parent = _plan.ResultParent?.Value,
                Existing = _plan.ExistingId,
                Created = _created,
            };
            return Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(state, DriveJsonContext.Default.DriveResumeState));
        }
    }

    /// <inheritdoc />
    public long? PartSize => null;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => _created + DriveLimits.UploadSessionLifetime;

    /// <summary>Whether an address may be a session address of this service: the upload host, never another one.</summary>
    public static bool IsUploadAddress(GoogleDriveEndpoints endpoints, Uri address) =>
        address.IsAbsoluteUri
        && string.Equals(address.Scheme, endpoints.UploadBase.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(address.Host, endpoints.UploadBase.Host, StringComparison.OrdinalIgnoreCase)
        && address.Port == endpoints.UploadBase.Port
        && address.AbsolutePath.StartsWith(endpoints.UploadBase.AbsolutePath, StringComparison.Ordinal);

    /// <summary>Re-attaches to a session through its token; <c>null</c> when it is unusable, finished or gone.</summary>
    public static async Task<IUploadSession?> ResumeAsync(GoogleDriveStorageProvider owner, string token, CancellationToken cancellationToken)
    {
        DriveResumeState? state;
        try
        {
            state = JsonSerializer.Deserialize(Base64Url.DecodeFromChars(token), DriveJsonContext.Default.DriveResumeState);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }

        if (state is not { V: 1 } || state.Length < 0
            || !Uri.TryCreate(state.Uri, UriKind.Absolute, out Uri? address)
            || !IsUploadAddress(owner.Endpoints, address))
        {
            // A token that would send content (and the access token) anywhere else is never followed.
            return null;
        }

        ItemId? parent = state.Parent is { Length: > 0 } parentValue ? new ItemId(parentValue) : null;
        string? existing = state.Existing is { Length: > 0 } existingId && DriveHandle.IsValidFileId(existingId) ? existingId : null;
        var plan = new DriveUploadPlan(existing, null, parent, DriveMimeTypes.OctetStream, new DriveFileWrite(), null);
        var session = new GoogleDriveUploadSession(owner, address, state.Length, plan, state.Created, committed: 0);
        try
        {
            await session.QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            return null;
        }

        // A session that already finished cannot take more content.
        return session._result is null ? session : null;
    }

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfFinished();
        cancellationToken.ThrowIfCancellationRequested();
        if (offset != CommittedBytes)
        {
            throw new StorageException(StorageErrorKind.Conflict, $"The session holds {CommittedBytes} bytes; a part must start there, not at {offset}.");
        }

        if (length < 0 || offset + length > _length || (length == 0 && _length > 0) || (isLast && offset + length != _length) || (!isLast && offset + length == _length && _length > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The part does not fit the announced length of the upload.");
        }

        if (!isLast && length % DriveLimits.ChunkAlignment != 0)
        {
            throw new ArgumentException("Every part but the last must be a multiple of 256 KiB.", nameof(length));
        }

        await SendPartAsync(offset, content, length, isLast, progress, 0, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends one chunk; progress is reported as <paramref name="progressBase"/> plus the bytes of this chunk.</summary>
    internal async Task SendPartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, long progressBase, CancellationToken cancellationToken)
    {
        bool rewindable = content.CanSeek;
        long start = rewindable ? content.Position : 0;
        HttpResponseMessage response;
        try
        {
            response = await _owner.Api.SendAsync(
                new DriveRequest
                {
                    Method = HttpMethod.Put,
                    Uri = _address,
                    Operation = "Uploading a part",
                    Content = () =>
                    {
                        if (rewindable)
                        {
                            content.Position = start;
                        }

                        HttpContent body = length == 0
                            ? new ByteArrayContent([])
                            : new StreamContent(new UploadSourceStream(content, length, progress, progressBase, _owner.Context.Clock), 81920);
                        body.Headers.ContentLength = length;
                        body.Headers.ContentRange = length == 0
                            ? new ContentRangeHeaderValue(_length)
                            : new ContentRangeHeaderValue(offset, offset + length - 1, _length);
                        return body;
                    },
                    Resendable = rewindable,
                    Accept = [308, 404, 410],
                    Item = _plan.ExistingId is null ? _plan.ResultParent : DriveHandle.ForFile(_plan.ExistingId),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && TransferFailures.FindTooShort(exception) is { } tooShort)
        {
            throw TransferFailures.TooShort(tooShort);
        }

        using (response)
        {
            await ApplyStatusAsync(response, cancellationToken).ConfigureAwait(false);
        }

        if (_result is null && CommittedBytes < offset + length)
        {
            // The service kept fewer bytes than were sent: the caller asks for the committed count and sends the rest again.
            throw new StorageException(StorageErrorKind.Transient, $"The service stored {CommittedBytes} of {offset + length} bytes; the rest has to be sent again.");
        }

        if (isLast && _result is null)
        {
            throw new StorageException(StorageErrorKind.Transient, "The service did not confirm the end of the upload; ask for the committed count and repeat the last part.");
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        cancellationToken.ThrowIfCancellationRequested();
        if (_result is not null)
        {
            return CommittedBytes;
        }

        using HttpResponseMessage response = await _owner.Api.SendAsync(
            new DriveRequest
            {
                Method = HttpMethod.Put,
                Uri = _address,
                Operation = "Asking for the upload status",
                Content = () =>
                {
                    var body = new ByteArrayContent([]);
                    body.Headers.ContentRange = new ContentRangeHeaderValue(_length);
                    return body;
                },
                Idempotent = true,
                Accept = [308, 404, 410],
            },
            cancellationToken).ConfigureAwait(false);
        await ApplyStatusAsync(response, cancellationToken).ConfigureAwait(false);
        return CommittedBytes;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        DriveFile file = await CompleteRawAsync(cancellationToken).ConfigureAwait(false);
        StorageItem item = await _owner.FinishUploadAsync(_plan, file, cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _finished, 1);
        return item;
    }

    /// <summary>The file the last chunk created, asking the service when the answer to it was lost.</summary>
    internal async Task<DriveFile> CompleteRawAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        if (_result is null)
        {
            await QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
        }

        return _result ?? throw new StorageException(
            StorageErrorKind.Conflict,
            $"The upload is not complete: the service holds {CommittedBytes} of {_length} bytes.");
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        try
        {
            using HttpResponseMessage response = await _owner.Api.SendAsync(
                new DriveRequest
                {
                    Method = HttpMethod.Delete,
                    Uri = _address,
                    Operation = "Cancelling an upload session",
                    Idempotent = true,
                    Accept = [404, 410, 499],
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            // The service keeps an abandoned session for a week at most and never shows its content.
            GoogleDriveLog.AbortFailed(_owner.Logger, exception.Kind, exception);
        }
    }

    /// <summary>Aborts without a caller's token and without failing, for clean-up after a failed internal upload.</summary>
    internal async Task AbortQuietlyAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await AbortAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            GoogleDriveLog.AbortFailed(_owner.Logger, StorageErrorKind.Timeout, exception);
        }
        catch (ObjectDisposedException exception)
        {
            GoogleDriveLog.AbortFailed(_owner.Logger, StorageErrorKind.Unknown, exception);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void ThrowIfFinished()
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session was completed or aborted.");
        }
    }

    /// <summary>Takes the status of a chunk or status answer: 308 with the received range, 200/201 with the file, 404 for a forgotten session.</summary>
    private async Task ApplyStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        switch ((int)response.StatusCode)
        {
            case 308:
                long received = 0;
                if (response.Headers.TryGetValues("Range", out IEnumerable<string>? values) && ParseRangeEnd(values.FirstOrDefault()) is { } end)
                {
                    received = end + 1;
                }

                Interlocked.Exchange(ref _committed, received);
                break;
            case 404 or 410:
                throw StorageException.SessionExpired();
            case (int)HttpStatusCode.OK or (int)HttpStatusCode.Created:
                _result = await DriveApi.ReadJsonAsync(response, DriveJsonContext.Default.DriveFile, "Finishing an upload", cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _committed, _length);
                break;
            default:
                throw new StorageException(StorageErrorKind.Transient, $"The upload session answered with HTTP {(int)response.StatusCode}.");
        }
    }

    /// <summary>The last byte of "bytes=0-n".</summary>
    internal static long? ParseRangeEnd(string? range)
    {
        if (range is null)
        {
            return null;
        }

        int dash = range.LastIndexOf('-');
        return dash >= 0 && long.TryParse(range.AsSpan(dash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long end)
            ? end
            : null;
    }
}
