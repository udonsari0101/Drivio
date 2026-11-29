using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.WebDav.Upload;

/// <summary>What the final assembly of a chunked upload does when the target name is taken.</summary>
internal enum ChunkedUploadConflict
{
    Replace = 0,
    Fail = 1,
    Rename = 2,
    ReplaceExisting = 3,
}

/// <summary>
/// Everything needed to continue a chunked upload, in this process or after a restart. Serialised as the
/// session's resume token (Base64url JSON); it holds paths and sizes only, no credentials.
/// </summary>
internal sealed record ChunkedUploadState
{
    private const int Version = 1;

    public required string UploadId { get; init; }

    /// <summary>The decoded absolute server path of the upload folder, ending with '/'.</summary>
    public required string UploadPath { get; init; }

    /// <summary>The handle of the file being written.</summary>
    public required string TargetHandle { get; init; }

    public long? TotalLength { get; init; }

    public required long PartSize { get; init; }

    public ChunkedUploadConflict Conflict { get; init; }

    public string? IfVersion { get; init; }

    public DateTimeOffset? ModifiedUtc { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public string ToToken()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteString("id", UploadId);
            writer.WriteString("up", UploadPath);
            writer.WriteString("t", TargetHandle);
            if (TotalLength is { } total)
            {
                writer.WriteNumber("len", total);
            }

            writer.WriteNumber("ps", PartSize);
            writer.WriteNumber("c", (int)Conflict);
            if (IfVersion is not null)
            {
                writer.WriteString("iv", IfVersion);
            }

            if (ModifiedUtc is { } modified)
            {
                writer.WriteNumber("m", modified.ToUnixTimeSeconds());
            }

            writer.WriteNumber("cr", CreatedUtc.ToUnixTimeSeconds());
            writer.WriteEndObject();
        }

        return Convert.ToBase64String(buffer.WrittenSpan).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static ChunkedUploadState? TryParse(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            string base64 = token.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            using JsonDocument document = JsonDocument.Parse(Convert.FromBase64String(base64));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out JsonElement version) || version.GetInt32() != Version)
            {
                return null;
            }

            string? id = root.GetProperty("id").GetString();
            string? uploadPath = root.GetProperty("up").GetString();
            string? target = root.GetProperty("t").GetString();
            long partSize = root.GetProperty("ps").GetInt64();
            int conflict = root.GetProperty("c").GetInt32();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(uploadPath) || !uploadPath.EndsWith('/')
                || string.IsNullOrEmpty(target) || target[0] != '/' || target.EndsWith('/')
                || partSize <= 0 || !Enum.IsDefined((ChunkedUploadConflict)conflict))
            {
                return null;
            }

            return new ChunkedUploadState
            {
                UploadId = id,
                UploadPath = uploadPath,
                TargetHandle = target,
                TotalLength = root.TryGetProperty("len", out JsonElement length) ? length.GetInt64() : null,
                PartSize = partSize,
                Conflict = (ChunkedUploadConflict)conflict,
                IfVersion = root.TryGetProperty("iv", out JsonElement ifVersion) ? ifVersion.GetString() : null,
                ModifiedUtc = root.TryGetProperty("m", out JsonElement modified) ? DateTimeOffset.FromUnixTimeSeconds(modified.GetInt64()) : null,
                CreatedUtc = root.TryGetProperty("cr", out JsonElement created) ? DateTimeOffset.FromUnixTimeSeconds(created.GetInt64()) : DateTimeOffset.UnixEpoch,
            };
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"ChunkedUploadState {{ UploadId = {UploadId}, PartSize = {PartSize}, TotalLength = {TotalLength} }}");
}

/// <summary>
/// A Nextcloud chunked upload (chunking v2): an upload folder below <c>/remote.php/dav/uploads/&lt;user&gt;/</c>
/// that receives numbered chunks - in any order and in parallel - and a final MOVE of its virtual
/// <c>.file</c> onto the target, which assembles them. The folder survives dropped connections and process
/// restarts (for a day), so the session is resumable and persistent.
/// </summary>
internal sealed class NextcloudUploadSession : IUploadSession
{
    private readonly WebDavStorageProvider _owner;
    private readonly ChunkedUploadState _state;
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private readonly Dictionary<int, long> _parts = [];
    private long _committed;
    private long? _finalLength;
    private DateTimeOffset _lastActivity;
    private int _finished;
    private int _disposed;

    public NextcloudUploadSession(WebDavStorageProvider owner, ChunkedUploadState state, TimeProvider clock)
    {
        _owner = owner;
        _state = state;
        _clock = clock;
        _lastActivity = clock.GetUtcNow();
        _finalLength = state.TotalLength;
    }

    /// <inheritdoc />
    public string? ResumeToken => _state.ToToken();

    /// <inheritdoc />
    public long? PartSize => _state.PartSize;

    /// <inheritdoc />
    public long CommittedBytes
    {
        get
        {
            lock (_sync)
            {
                return _committed;
            }
        }
    }

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc
    {
        get
        {
            lock (_sync)
            {
                return _lastActivity + TimeSpan.FromHours(24);
            }
        }
    }

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        long partSize = _state.PartSize;
        if (offset % partSize != 0)
        {
            throw StorageException.Conflict(new ItemId(_state.TargetHandle), string.Create(CultureInfo.InvariantCulture, $"offset {offset} is not a multiple of the part size {partSize}"));
        }

        if (!isLast && length != partSize)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "Every part but the last must have the session's part size.");
        }

        if (isLast && length > partSize)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The last part must not be larger than the session's part size.");
        }

        if (length == 0 && !(isLast && offset == 0))
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "Only the single part of an empty file may be empty.");
        }

        if (_state.TotalLength is { } total && (offset + length > total || (isLast && offset + length != total)))
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The part does not fit the announced total length.");
        }

        long number = (offset / partSize) + 1;
        if (number > WebDavStorageProvider.NextcloudMaxChunks)
        {
            throw StorageException.TooLarge(offset + length, partSize * WebDavStorageProvider.NextcloudMaxChunks);
        }

        await _owner.PutChunkAsync(_state, (int)number, content, length, progress, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            _parts[(int)number] = length;
            if (isLast)
            {
                _finalLength = offset + length;
            }

            _lastActivity = _clock.GetUtcNow();
            Recompute();
        }
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        IReadOnlyDictionary<int, long> chunks = await _owner.ListChunksAsync(_state, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.SessionExpired();
        ApplyServerParts(chunks);
        return CommittedBytes;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfFinished();
        long total;
        lock (_sync)
        {
            total = _finalLength ?? throw new InvalidOperationException("The last part has not been sent yet.");
        }

        if (CommittedBytes < total)
        {
            await QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
            if (CommittedBytes < total)
            {
                throw new InvalidOperationException("CompleteAsync was called before every part was stored.");
            }
        }

        try
        {
            StorageItem item = await _owner.AssembleAsync(_state, total, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _finished, 1);
            return item;
        }
        catch (StorageException exception) when (!exception.IsTransient)
        {
            Volatile.Write(ref _finished, 1);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
        {
            return;
        }

        await _owner.AbortChunksAsync(_state, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // Local resources only: the server keeps the upload folder so that the upload can be resumed.
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    /// <summary>Takes the chunks the server reported as the truth about what is stored.</summary>
    internal void ApplyServerParts(IReadOnlyDictionary<int, long> chunks)
    {
        lock (_sync)
        {
            _parts.Clear();
            foreach (KeyValuePair<int, long> chunk in chunks)
            {
                _parts[chunk.Key] = chunk.Value;
            }

            _lastActivity = _clock.GetUtcNow();
            Recompute();
        }
    }

    private void Recompute()
    {
        long committed = 0;
        for (int number = 1; _parts.TryGetValue(number, out long size); number++)
        {
            bool complete = size == _state.PartSize
                || (_finalLength is { } final && committed + size == final);
            if (!complete)
            {
                break;
            }

            committed += size;
            if (size < _state.PartSize)
            {
                break;
            }
        }

        if (_finalLength is { } length && committed > length)
        {
            committed = length;
        }

        _committed = committed;
    }

    private void ThrowIfFinished()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        if (Volatile.Read(ref _finished) == 1)
        {
            throw new InvalidOperationException("The upload session is already completed or aborted.");
        }
    }

    public override string ToString() => _state.ToString();
}
