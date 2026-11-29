using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Blob;

/// <summary>
/// What an upload session of the Blob service needs to continue in another process: the blob, the id of the
/// session's blocks, the part size, the conditions of the commit and the content properties. Carried by the
/// resume token; contains no secret.
/// </summary>
internal sealed class BlobUploadState
{
    private const string TokenPrefix = "azblob1.";

    public required string Account { get; init; }

    public required string Container { get; init; }

    public required string Path { get; init; }

    public required string Id { get; init; }

    public required byte[] Session { get; init; }

    public required long PartSize { get; init; }

    public long? TotalLength { get; init; }

    public string? IfMatch { get; init; }

    public string? IfNoneMatch { get; init; }

    public bool IsReplace { get; init; }

    public string? ContentType { get; init; }

    public DateTimeOffset? ModifiedUtc { get; init; }

    public DateTimeOffset Created { get; init; }

    public string ToToken()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("a", Account);
            writer.WriteString("c", Container);
            writer.WriteString("p", Path);
            writer.WriteString("i", Id);
            writer.WriteString("s", Convert.ToBase64String(Session));
            writer.WriteNumber("ps", PartSize);
            if (TotalLength is { } total)
            {
                writer.WriteNumber("t", total);
            }

            WriteOptional(writer, "im", IfMatch);
            WriteOptional(writer, "inm", IfNoneMatch);
            writer.WriteBoolean("r", IsReplace);
            WriteOptional(writer, "ct", ContentType);
            WriteOptional(writer, "m", ModifiedUtc is { } modified ? AzureValues.FormatIsoTime(modified) : null);
            writer.WriteString("cr", AzureValues.FormatIsoTime(Created));
            writer.WriteEndObject();
        }

        return TokenPrefix + Base64Url.EncodeToString(buffer.ToArray());
    }

    public static BlobUploadState? TryParse(string token)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            byte[] json = Base64Url.DecodeFromChars(token.AsSpan(TokenPrefix.Length));
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            long partSize = root.GetProperty("ps").GetInt64();
            byte[] session = Convert.FromBase64String(root.GetProperty("s").GetString() ?? string.Empty);
            if (partSize <= 0 || session.Length != 16)
            {
                return null;
            }

            return new BlobUploadState
            {
                Account = root.GetProperty("a").GetString() ?? string.Empty,
                Container = root.GetProperty("c").GetString() ?? string.Empty,
                Path = root.GetProperty("p").GetString() ?? string.Empty,
                Id = root.GetProperty("i").GetString() ?? string.Empty,
                Session = session,
                PartSize = partSize,
                TotalLength = root.TryGetProperty("t", out JsonElement total) ? total.GetInt64() : null,
                IfMatch = Optional(root, "im"),
                IfNoneMatch = Optional(root, "inm"),
                IsReplace = root.TryGetProperty("r", out JsonElement replace) && replace.GetBoolean(),
                ContentType = Optional(root, "ct"),
                ModifiedUtc = AzureValues.ParseIsoTime(Optional(root, "m")),
                Created = AzureValues.ParseIsoTime(Optional(root, "cr")) ?? DateTimeOffset.UnixEpoch,
            };
        }
        catch (Exception exception) when (exception is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static string? Optional(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// An upload session of the Blob service: every part is a block (Put Block) whose id names the session and
/// the part; completing commits the blocks in order (Put Block List) under the conditions of the target.
/// Parts may be sent in parallel and out of order. Blocks that are never committed are discarded by the
/// service after a week, so a session survives a process restart for that long.
/// </summary>
internal sealed class BlobUploadSession : IUploadSession
{
    private readonly BlobStorageProvider _provider;
    private readonly AzureClient _client;
    private readonly BlobUploadState _state;
    private readonly ItemId _id;
    private readonly ConcurrentDictionary<int, long> _parts = new();
    private int _lastIndex = -1;
    private long _committed;
    private long _lastActivityTicks;
    private int _finished;
    private int _disposed;

    public BlobUploadSession(BlobStorageProvider provider, AzureClient client, BlobUploadState state)
    {
        _provider = provider;
        _client = client;
        _state = state;
        _id = new ItemId(state.Id);
        _lastActivityTicks = state.Created.UtcTicks;
    }

    /// <inheritdoc />
    public string? ResumeToken => _state.ToToken();

    /// <inheritdoc />
    public long? PartSize => _state.PartSize;

    /// <inheritdoc />
    public long CommittedBytes => Interlocked.Read(ref _committed);

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => new DateTimeOffset(Interlocked.Read(ref _lastActivityTicks), TimeSpan.Zero) + AzureConstants.UncommittedBlockLifetime;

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
            throw new StorageException(StorageErrorKind.Conflict, "The part does not start at a multiple of the session's part size.") { ItemId = _id };
        }

        if (!isLast && length != partSize)
        {
            throw new ArgumentException("Every part except the last one must have the session's part size.", nameof(length));
        }

        if (_state.TotalLength is { } total && (offset + length > total || (isLast && offset + length != total)))
        {
            throw new ArgumentException("The part does not fit the length of the upload.", nameof(length));
        }

        int index = checked((int)(offset / partSize));
        if (index >= AzureConstants.MaxBlocks)
        {
            throw StorageException.TooLarge(offset + length, partSize * AzureConstants.MaxBlocks);
        }

        if (length > 0)
        {
            var throttle = new ProgressThrottle(progress, _provider.Clock);
            await _provider.PutBlockAsync(_client, _state.Container, _state.Path, _id, BlockIds.Create(_state.Session, index), new UploadBody(content, length, throttle), cancellationToken)
                .ConfigureAwait(false);
            throttle.Flush();
        }
        else if (offset != 0 || !isLast)
        {
            throw new ArgumentException("Only the single part of an empty file may be empty.", nameof(length));
        }

        _parts[index] = length;
        if (isLast)
        {
            Interlocked.Exchange(ref _lastIndex, index);
        }

        Interlocked.Exchange(ref _lastActivityTicks, _provider.Clock.GetUtcNow().UtcTicks);
        Recompute();
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        CheckOpen();
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<int, long>? found = await ReadBlocksAsync(cancellationToken).ConfigureAwait(false);
        bool knewParts = _parts.Values.Any(size => size > 0);
        if ((found is null || found.Count == 0) && knewParts)
        {
            throw StorageException.SessionExpired();
        }

        _parts.Clear();
        foreach ((int index, long size) in found ?? [])
        {
            _parts[index] = size;
        }

        Recompute();
        return CommittedBytes;
    }

    /// <summary>Reads the blocks of the session from the service after a restart; <c>false</c> when there are none.</summary>
    public async Task<bool> ReattachAsync(CancellationToken cancellationToken)
    {
        Dictionary<int, long>? found = await ReadBlocksAsync(cancellationToken).ConfigureAwait(false);
        if (found is null || found.Count == 0)
        {
            return false;
        }

        foreach ((int index, long size) in found)
        {
            _parts[index] = size;
        }

        Recompute();
        return true;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        CheckOpen();
        cancellationToken.ThrowIfCancellationRequested();
        long partSize = _state.PartSize;
        int count;
        if (_state.TotalLength is { } total)
        {
            count = total == 0 ? 0 : checked((int)(((total - 1) / partSize) + 1));
        }
        else
        {
            int last = Volatile.Read(ref _lastIndex);
            if (last < 0)
            {
                throw new InvalidOperationException("The last part of the upload was not sent.");
            }

            count = _parts.TryGetValue(last, out long lastSize) && lastSize == 0 && last == 0 ? 0 : last + 1;
        }

        for (int index = 0; index < count; index++)
        {
            if (!_parts.ContainsKey(index))
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Part {index} of the upload was not sent."));
            }
        }

        var target = new BlobTarget(_id, _state.Container, _state.Path, _state.IfMatch, _state.IfNoneMatch, _state.IsReplace);
        var write = new BlobWrite(_state.ContentType, _state.ModifiedUtc);
        long size = 0;
        AzureHeaders headers;
        if (count == 0)
        {
            AzureRequest request = new AzureRequest(HttpMethod.Put, _state.Container, _state.Path)
                .WithHeader("x-ms-blob-type", "BlockBlob")
                .WithHeader("x-ms-blob-content-type", write.ContentType)
                .WithMetadata(write.Metadata());
            request.IfMatch = target.IfMatch;
            request.IfNoneMatch = target.IfNoneMatch;
            headers = await _provider.SendWriteAsync(_client, request, target, AzureOperation.UploadComplete, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            size = Enumerable.Range(0, count).Sum(index => _parts[index]);
            headers = await _provider.CommitBlocksAsync(
                _client,
                target,
                [.. Enumerable.Range(0, count).Select(index => BlockIds.Create(_state.Session, index))],
                write,
                md5: null,
                AzureOperation.UploadComplete,
                cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _finished, 1);
        return new StorageItem
        {
            Id = _id,
            ParentId = AzurePaths.ParentOf(_id),
            Name = AzurePaths.NameOf(_id),
            Kind = ItemKind.File,
            Size = size,
            ModifiedUtc = write.ModifiedUtc?.ToUniversalTime() ?? headers.LastModified ?? _provider.Clock.GetUtcNow(),
            Version = headers.ETag,
            ContentVersion = headers.ETag,
            MimeType = write.ContentType,
            Flags = _provider.Versioning ? ItemFlags.Versioned : ItemFlags.None,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// The Blob service has no request that discards uncommitted blocks without touching the blob, so the
    /// session simply ends: its blocks stay invisible and are removed by the service after a week.
    /// </remarks>
    public Task AbortAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _finished, 1);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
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

    /// <summary>The session's uncommitted blocks on the service by part index; <c>null</c> when the blob has no block list at all.</summary>
    private async Task<Dictionary<int, long>?> ReadBlocksAsync(CancellationToken cancellationToken)
    {
        XDocument document;
        try
        {
            (document, _) = await _client.SendForXmlAsync(
                new AzureRequest(HttpMethod.Get, _state.Container, _state.Path).WithQuery("comp", "blocklist").WithQuery("blocklisttype", "uncommitted"),
                AzureOperation.UploadQuery,
                _id,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            return null;
        }

        var found = new Dictionary<int, long>();
        foreach (BlockEntry block in AzureXml.ParseBlockList(document).Uncommitted)
        {
            if (BlockIds.Parse(block.Name, _state.Session) is { } index)
            {
                found[index] = block.Size;
            }
        }

        return found;
    }

    /// <summary>The committed bytes: the length of the run of parts from the first one without a gap.</summary>
    private void Recompute()
    {
        long partSize = _state.PartSize;
        long contiguous = 0;
        for (int index = 0; _parts.TryGetValue(index, out long size); index++)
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
