using System.Buffers;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen;

/// <summary>Where an upload goes, resolved against the folder's current content.</summary>
/// <param name="Parent">The parent folder's uuid.</param>
/// <param name="Name">The name the file gets.</param>
/// <param name="Replaces">The uuid of the file the upload supersedes; <c>null</c> for a new name.</param>
internal sealed record FilenUploadDestination(string Parent, string Name, string? Replaces);

/// <summary>
/// One upload of a file: its new uuid and content key, the upload key that ties the chunks together, the
/// encryption of the chunks and the final <c>/v3/upload/done</c> (or <c>/v3/upload/empty</c>). Thread-safe:
/// chunks may be sent concurrently and in any order.
/// </summary>
internal sealed class FilenUpload
{
    private readonly FilenStorageProvider _provider;
    private readonly FilenStorageProvider.Connection _connection;
    private readonly byte[] _key;
    private readonly Lock _gate = new();
    private string? _bucket;
    private string? _region;

    /// <summary>Prepares the upload; no I/O.</summary>
    public FilenUpload(
        FilenStorageProvider provider,
        FilenStorageProvider.Connection connection,
        FilenUploadDestination destination,
        UploadOptions options,
        DateTimeOffset now)
    {
        _provider = provider;
        _connection = connection;
        Destination = destination;
        Uuid = Guid.NewGuid().ToString("D");
        Version = connection.Keyring.FileVersion;
        FileKey = connection.Keyring.NewFileKey();
        _key = FilenCrypto.FileKeyBytes(FileKey, Version);
        UploadKey = FilenCrypto.RandomString(32);
        Rm = FilenCrypto.RandomString(32);
        Mime = string.IsNullOrWhiteSpace(options.ContentType) ? FilenMime.Guess(destination.Name) : options.ContentType.Trim();
        LastModified = FilenEntries.ToServiceTime(options.ModifiedUtc ?? now);
        Creation = options.CreatedUtc is { } created ? FilenEntries.ToServiceTime(created) : LastModified;
        Started = FilenEntries.ToServiceTime(now);
    }

    /// <summary>Where the file goes.</summary>
    public FilenUploadDestination Destination { get; }

    /// <summary>The new file's uuid.</summary>
    public string Uuid { get; }

    /// <summary>The content encryption version.</summary>
    public int Version { get; }

    /// <summary>The content key. Confidential.</summary>
    public string FileKey { get; }

    /// <summary>The random key that ties the chunks of this upload together.</summary>
    public string UploadKey { get; }

    /// <summary>The random value the service keeps with the file.</summary>
    public string Rm { get; }

    /// <summary>The content type stored in the metadata.</summary>
    public string Mime { get; }

    /// <summary>The modification time stored in the metadata (Unix milliseconds).</summary>
    public long LastModified { get; }

    /// <summary>The creation time stored in the metadata (Unix milliseconds).</summary>
    public long Creation { get; }

    /// <summary>When the upload started (Unix milliseconds).</summary>
    public long Started { get; }

    /// <summary>Encrypts and sends one chunk. The plaintext is consumed before the first network wait.</summary>
    /// <param name="index">The chunk index, from 0.</param>
    /// <param name="plaintext">At most one chunk of content.</param>
    /// <param name="cancellationToken">Cancels the transfer of the chunk.</param>
    public async Task SendChunkAsync(int index, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        byte[] encrypted = ArrayPool<byte>.Shared.Rent(plaintext.Length + FilenCrypto.ChunkOverhead);
        int length = FilenCrypto.EncryptChunk(plaintext.Span, _key, Version, encrypted);
        UploadChunkResponse answer = await _provider.Api.UploadChunkAsync(
            Uuid, index, Destination.Parent, UploadKey, encrypted.AsMemory(0, length), cancellationToken).ConfigureAwait(false);

        // Only a completed exchange certainly has no reader of the buffer left; a failed one leaves it to the collector.
        ArrayPool<byte>.Shared.Return(encrypted);
        lock (_gate)
        {
            _bucket ??= answer.Bucket;
            _region ??= answer.Region;
        }
    }

    /// <summary>Makes the file visible: <c>/v3/upload/done</c> after the chunks, <c>/v3/upload/empty</c> for no content.</summary>
    /// <param name="size">The content length.</param>
    /// <param name="chunks">The number of chunks sent.</param>
    /// <param name="hash">SHA-512 of the whole content in hexadecimal, when known.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The new file.</returns>
    public async Task<StorageItem> CompleteAsync(long size, int chunks, string? hash, CancellationToken cancellationToken)
    {
        FilenKeyring keyring = _connection.Keyring;
        var metadata = new FilenFileMetadata
        {
            Name = Destination.Name,
            Size = size,
            Mime = Mime,
            Key = FileKey,
            LastModified = LastModified,
            Creation = Creation,
            Hash = hash,
        };
        string metadataJson = FilenEntries.FileMetadataJson(metadata);
        IReadOnlyList<FilenStorageProvider.PreparedShare> shared = await _provider.PrepareShareOutAsync(
            Destination.Parent, metadataJson, cancellationToken, metadata).ConfigureAwait(false);
        if (Destination.Replaces is not null && shared.Count > 0)
        {
            throw StorageException.NotSupported("replacing a file in an already shared Filen folder until existing recipient metadata can be updated safely");
        }

        string encryptedMetadata = keyring.Encrypt(metadataJson);
        string name = keyring.EncryptWithFileKey(Destination.Name, FileKey);
        string sizeText = keyring.EncryptWithFileKey(size.ToString(System.Globalization.CultureInfo.InvariantCulture), FileKey);
        string mime = keyring.EncryptWithFileKey(Mime, FileKey);
        string nameHashed = keyring.HashName(Destination.Name);

        string bucket = string.Empty;
        string region = string.Empty;
        if (size != 0)
        {
            lock (_gate)
            {
                bucket = _bucket ?? string.Empty;
                region = _region ?? string.Empty;
            }

            if (bucket.Length == 0)
            {
                throw new StorageException(StorageErrorKind.Conflict, "A Filen upload was completed before any of its chunks reached the service.");
            }
        }

        _provider.RecordPendingShareOut(Uuid, Destination.Parent, "file", shared);
        try
        {
            if (size == 0)
            {
                await _provider.Api.PostAsync(
                    "/v3/upload/empty",
                    new UploadEmptyRequest(Uuid, name, nameHashed, sizeText, Destination.Parent, mime, encryptedMetadata, Version),
                    FilenJsonContext.Default.UploadEmptyRequest,
                    FilenJsonContext.Default.UploadDoneResponse,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _provider.Api.PostAsync(
                    "/v3/upload/done",
                    new UploadDoneRequest(Uuid, name, nameHashed, sizeText, chunks, mime, Rm, encryptedMetadata, Version, UploadKey),
                    FilenJsonContext.Default.UploadDoneRequest,
                    FilenJsonContext.Default.UploadDoneResponse,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception) when (FilenStorageProvider.IsDefiniteCreationRejection(exception))
        {
            _provider.ForgetRejectedShareOut(Uuid);
            throw;
        }

        await _provider.DeliverShareOutAsync(Uuid, Destination.Parent, "file", shared, cancellationToken).ConfigureAwait(false);
        await _provider.CleanUpReplacedAsync(Destination.Replaces, cancellationToken).ConfigureAwait(false);
        var file = new FilenFile(Uuid, Destination.Parent, metadata, encryptedMetadata, region, bucket, chunks, Version, Started);
        return FilenEntries.ToItem(file);
    }

    /// <summary>Hides the keys.</summary>
    public override string ToString() => $"FilenUpload {{ Uuid = {Uuid} }}";
}

/// <summary>Cumulative progress of a transfer whose pieces finish on several threads; never goes backwards.</summary>
internal sealed class FilenProgress(IProgress<long>? target)
{
    private readonly Lock _gate = new();
    private long _total;

    /// <summary>Adds finished bytes and reports the new total.</summary>
    public void Add(long bytes)
    {
        if (target is null)
        {
            return;
        }

        lock (_gate)
        {
            _total += bytes;
            target.Report(_total);
        }
    }
}

/// <summary>The content types the service's clients store, guessed from the extension.</summary>
internal static class FilenMime
{
    private const string Fallback = "application/octet-stream";

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".htm"] = "text/html",
        [".html"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "text/javascript",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".7z"] = "application/x-7z-compressed",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".rar"] = "application/vnd.rar",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".heic"] = "image/heic",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".mp4"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".mkv"] = "video/x-matroska",
        [".webm"] = "video/webm",
        [".avi"] = "video/x-msvideo",
    };

    /// <summary>The type of a file name, or <c>application/octet-stream</c>.</summary>
    public static string Guess(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot >= 0 && Types.TryGetValue(name[dot..], out string? type) ? type : Fallback;
    }
}
