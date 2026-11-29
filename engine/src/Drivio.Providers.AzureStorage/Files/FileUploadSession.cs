using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Files;

/// <summary>What an upload session of the File service needs to continue in another process. Contains no secret.</summary>
internal sealed class FileUploadState
{
    private const string TokenPrefix = "azfile1.";

    public required string Account { get; init; }

    /// <summary>The handle of the target file.</summary>
    public required string Id { get; init; }

    /// <summary>The handle of the temporary file the content is written into.</summary>
    public required string Temporary { get; init; }

    public required bool Replace { get; init; }

    public required long PartSize { get; init; }

    public long? TotalLength { get; init; }

    public string ToToken()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("a", Account);
            writer.WriteString("i", Id);
            writer.WriteString("t", Temporary);
            writer.WriteBoolean("r", Replace);
            writer.WriteNumber("ps", PartSize);
            if (TotalLength is { } total)
            {
                writer.WriteNumber("n", total);
            }

            writer.WriteEndObject();
        }

        return TokenPrefix + Base64Url.EncodeToString(buffer.ToArray());
    }

    public static FileUploadState? TryParse(string token)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(Base64Url.DecodeFromChars(token.AsSpan(TokenPrefix.Length)));
            JsonElement root = document.RootElement;
            long partSize = root.GetProperty("ps").GetInt64();
            string id = root.GetProperty("i").GetString() ?? string.Empty;
            string temporary = root.GetProperty("t").GetString() ?? string.Empty;
            if (partSize <= 0 || !id.StartsWith('/') || !temporary.StartsWith('/'))
            {
                return null;
            }

            return new FileUploadState
            {
                Account = root.GetProperty("a").GetString() ?? string.Empty,
                Id = id,
                Temporary = temporary,
                Replace = root.GetProperty("r").GetBoolean(),
                PartSize = partSize,
                TotalLength = root.TryGetProperty("n", out JsonElement total) ? total.GetInt64() : null,
            };
        }
        catch (Exception exception) when (exception is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// An upload session of the File service: the content is written in ranges into a temporary file next to
/// the target, which completing renames over the target. Parts may be sent in parallel and out of order; the
/// temporary file keeps them across a process restart until the session is completed or aborted, and the
/// service's list of written ranges tells how much arrived.
/// </summary>
internal sealed class FileUploadSession : IUploadSession
{
    private readonly FileShareProvider _provider;
    private readonly AzureClient _client;
    private readonly FileUploadState _state;
    private readonly FileTarget _target;
    private readonly ItemId _temporaryId;
    private readonly AzureLocation _temporary;
    private readonly ConcurrentDictionary<long, long> _parts = new();
    private readonly SemaphoreSlim _resize = new(1, 1);
    private AzureHeaders? _head;
    private long _length;
    private long _lastEnd = -1;
    private long _committed;
    private int _finished;
    private int _disposed;

    public FileUploadSession(FileShareProvider provider, AzureClient client, FileUploadState state, FileTarget target, long knownLength)
    {
        _provider = provider;
        _client = client;
        _state = state;
        _target = target;
        _temporaryId = new ItemId(state.Temporary);
        _temporary = provider.Paths.Locate(_temporaryId);
        _length = knownLength;
    }

    /// <inheritdoc />
    public string? ResumeToken => _state.ToToken();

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
        CheckOpen();
        cancellationToken.ThrowIfCancellationRequested();
        long partSize = _state.PartSize;
        if (offset % partSize != 0)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The part does not start at a multiple of the session's part size.") { ItemId = _target.Id };
        }

        if (!isLast && length != partSize)
        {
            throw new ArgumentException("Every part except the last one must have the session's part size.", nameof(length));
        }

        if (_state.TotalLength is { } total && (offset + length > total || (isLast && offset + length != total)))
        {
            throw new ArgumentException("The part does not fit the length of the upload.", nameof(length));
        }

        if (length == 0 && (offset != 0 || !isLast))
        {
            throw new ArgumentException("Only the single part of an empty file may be empty.", nameof(length));
        }

        if (offset + length > Interlocked.Read(ref _length))
        {
            await GrowAsync(offset + length, cancellationToken).ConfigureAwait(false);
        }

        var throttle = new ProgressThrottle(progress, _provider.Clock);
        long done = 0;
        try
        {
            while (done < length)
            {
                long piece = Math.Min(AzureConstants.MaxRangeSize, length - done);
                await FileShareProvider.PutRangeAsync(_client, _temporary, offset + done, new UploadBody(content, piece, throttle), _target.Id, cancellationToken)
                    .ConfigureAwait(false);
                done += piece;
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // The temporary file is gone: the session no longer exists.
            throw StorageException.SessionExpired(exception);
        }

        throttle.Flush();
        _parts[offset / partSize] = length;
        if (isLast)
        {
            Interlocked.Exchange(ref _lastEnd, offset + length);
        }

        Recompute();
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        CheckOpen();
        cancellationToken.ThrowIfCancellationRequested();
        XDocument document;
        AzureHeaders headers;
        try
        {
            (document, headers) = await _client.SendForXmlAsync(
                FileShareProvider.FileRequest(HttpMethod.Get, _temporary).WithQuery("comp", "rangelist"),
                AzureOperation.UploadQuery,
                _target.Id,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotFound)
        {
            throw StorageException.SessionExpired(exception);
        }

        long size = AzureValues.ParseLong(headers["x-ms-content-length"]) ?? Interlocked.Read(ref _length);
        Interlocked.Exchange(ref _length, size);

        // The run of written bytes from the start, cut back to whole parts: a part that broke off is sent again.
        long contiguous = 0;
        foreach ((long start, long end) in AzureXml.ParseRanges(document).OrderBy(range => range.Start))
        {
            if (start > contiguous)
            {
                break;
            }

            contiguous = Math.Max(contiguous, end + 1);
        }

        long partSize = _state.PartSize;
        bool complete = _state.TotalLength is { } total && contiguous >= total;
        contiguous = complete ? _state.TotalLength!.Value : Math.Min(contiguous, size) / partSize * partSize;

        _parts.Clear();
        for (long index = 0; index * partSize < contiguous; index++)
        {
            _parts[index] = Math.Min(partSize, contiguous - (index * partSize));
        }

        if (complete)
        {
            Interlocked.Exchange(ref _lastEnd, contiguous);
        }

        Interlocked.Exchange(ref _committed, contiguous);
        return contiguous;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        CheckOpen();
        cancellationToken.ThrowIfCancellationRequested();
        long length = _state.TotalLength ?? Interlocked.Read(ref _lastEnd);
        if (length < 0)
        {
            throw new InvalidOperationException("The last part of the upload was not sent.");
        }

        long partSize = _state.PartSize;
        for (long index = 0; index * partSize < length; index++)
        {
            if (!_parts.ContainsKey(index))
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Part {index} of the upload was not sent."));
            }
        }

        if (Interlocked.Read(ref _length) != length)
        {
            AzureHeaders head = await HeadAsync(cancellationToken).ConfigureAwait(false);
            await FileShareProvider.SetFilePropertiesAsync(_client, _temporary, head, length, null, null, _target.Id, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _length, length);
        }

        AzureHeaders renamed = await _provider.RenameIntoPlaceAsync(_client, _temporary, _target, cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _finished, 1);
        return new StorageItem
        {
            Id = _target.Id,
            ParentId = AzurePaths.ParentOf(_target.Id),
            Name = _target.Name,
            Kind = ItemKind.File,
            Size = length,
            ModifiedUtc = AzureValues.ParseIsoTime(renamed["x-ms-file-last-write-time"]) ?? renamed.LastModified,
            CreatedUtc = AzureValues.ParseIsoTime(renamed["x-ms-file-creation-time"]),
            Version = renamed.ETag,
            ContentVersion = renamed.ETag,
        };
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        await FileShareProvider.DeleteFileAsync(_client, _temporary, _temporaryId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _resize.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private void CheckOpen()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload session is finished.");
        }
    }

    /// <summary>Makes the temporary file at least <paramref name="length"/> bytes long (uploads of unknown length grow it part by part).</summary>
    private async Task GrowAsync(long length, CancellationToken cancellationToken)
    {
        await _resize.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (length <= Interlocked.Read(ref _length))
            {
                return;
            }

            AzureHeaders head = await HeadAsync(cancellationToken).ConfigureAwait(false);
            await FileShareProvider.SetFilePropertiesAsync(_client, _temporary, head, length, null, null, _target.Id, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _length, length);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw StorageException.SessionExpired(exception);
        }
        finally
        {
            _resize.Release();
        }
    }

    private async Task<AzureHeaders> HeadAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _head) is { } known)
        {
            return known;
        }

        AzureHeaders head = await _provider.HeadFileAsync(_client, _temporary, _temporaryId, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.SessionExpired();
        Volatile.Write(ref _head, head);
        return head;
    }

    /// <summary>The committed bytes: the length of the run of parts from the first one without a gap.</summary>
    private void Recompute()
    {
        long partSize = _state.PartSize;
        long contiguous = 0;
        for (long index = 0; _parts.TryGetValue(index, out long size); index++)
        {
            contiguous += size;
            if (size != partSize)
            {
                break;
            }
        }

        Interlocked.Exchange(ref _committed, contiguous);
    }
}
