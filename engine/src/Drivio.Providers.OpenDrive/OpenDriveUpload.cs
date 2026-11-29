using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// One opened upload of the service (API guide 12): the file entry it goes to, the upload location, the bytes
/// the service confirmed and the MD5 digest of exactly those bytes. Chunks are sent one after the other in
/// order; each is held in memory until the service confirmed it, so it can be sent again in smaller pieces
/// when the service asks for that (413 with <c>X-OD-Max-Chunk-Size</c>) and skipped where the service already
/// has it (an earlier attempt whose answer was lost: "Incorrect chunk offset: uploaded=N").
/// </summary>
/// <remarks>Not thread-safe: the owner sends one chunk at a time.</remarks>
internal sealed class OpenDriveUpload : IDisposable
{
    private readonly OpenDriveStorageProvider _provider;
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
    private int _chunkSize;
    private long _committed;
    private int _disposed;

    public OpenDriveUpload(OpenDriveStorageProvider provider, string fileId, ItemId? parent, bool createdNew, long length, OdUploadTicket ticket)
    {
        _provider = provider;
        FileId = fileId;
        Parent = parent;
        CreatedNew = createdNew;
        Length = length;
        TempLocation = ticket.TempLocation;
        HashOnly = ticket.RequireHashOnly;
        _chunkSize = provider.ChunkSizeFor(ticket.SpeedLimit);
    }

    /// <summary>The file entry the data goes to.</summary>
    public string FileId { get; }

    /// <summary>The handle of the file entry.</summary>
    public ItemId Item => OpenDriveIds.File(FileId);

    /// <summary>The folder of a new file, when known.</summary>
    public ItemId? Parent { get; }

    /// <summary>Whether the file entry was created for this upload (and is removed again when it fails).</summary>
    public bool CreatedNew { get; }

    /// <summary>The size of the file.</summary>
    public long Length { get; }

    /// <summary>Where the data goes; <c>null</c> for an upload the service completes from a digest alone.</summary>
    public string? TempLocation { get; }

    /// <summary>The service has the content already (same MD5 and size): the upload closes without data.</summary>
    public bool HashOnly { get; }

    /// <summary>Bytes from the start of the file the service confirmed.</summary>
    public long Committed => Interlocked.Read(ref _committed);

    /// <summary>The largest chunk this upload sends.</summary>
    public int ChunkSize => _chunkSize;

    /// <summary>
    /// Reads exactly <paramref name="length"/> bytes from <paramref name="source"/> and sends them, starting at
    /// <see cref="Committed"/>.
    /// </summary>
    /// <param name="source">The bytes; not disposed.</param>
    /// <param name="length">How many bytes to send.</param>
    /// <param name="progress">The transfer's progress; set to the confirmed bytes minus <paramref name="progressBase"/> after every chunk.</param>
    /// <param name="progressBase">The confirmed bytes the progress counts from.</param>
    /// <param name="cancellationToken">Cancels the transfer.</param>
    public async Task WriteAsync(Stream source, long length, TransferProgress progress, long progressBase, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (TempLocation is null)
        {
            throw new InvalidOperationException("The upload has no location for data.");
        }

        if (Committed + length > Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The data goes past the announced length of the file.");
        }

        long remaining = length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max(1, _chunkSize), Math.Max(1, remaining)));
        try
        {
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(Math.Min(buffer.Length, _chunkSize), remaining);
                int read = await source.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (read < wanted)
                {
                    throw StorageException.Integrity("the content ended before the announced length", Item);
                }

                await SendAsync(buffer.AsMemory(0, read), progress, progressBase, cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Closes the upload and returns the file as the service reports it. The MD5 of the bytes sent goes along,
    /// so the service checks the stored file against it (API guide 12.2).
    /// </summary>
    /// <param name="expectedMd5">The caller's digest of the content, for an upload completed from a digest alone.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<OdFile> CloseAsync(string? expectedMd5, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        string? md5;
        if (HashOnly)
        {
            md5 = expectedMd5 ?? throw new InvalidOperationException("An upload completed from a digest needs the digest.");
        }
        else
        {
            if (Committed != Length)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Only {Committed} of {Length} bytes were sent."));
            }

            md5 = Convert.ToHexStringLower(_md5.GetCurrentHash());
            if (expectedMd5 is not null && !string.Equals(md5, expectedMd5, StringComparison.OrdinalIgnoreCase))
            {
                throw StorageException.Integrity("the content does not have the digest the caller expected", Item);
            }
        }

        OdFile file = await _provider.Api.CloseUploadAsync(FileId, Length, HashOnly ? null : TempLocation, md5, Item, cancellationToken).ConfigureAwait(false);
        if (file.Size is { } size && size != Length)
        {
            throw StorageException.Integrity(string.Create(CultureInfo.InvariantCulture, $"the service stored {size} of {Length} bytes"), Item);
        }

        return file;
    }

    /// <summary>
    /// Removes the file entry when it was created for this upload: best effort, with a time limit of its own
    /// (the caller's token may be cancelled already). Failures are logged.
    /// </summary>
    public async Task DiscardAsync()
    {
        if (!CreatedNew)
        {
            return;
        }

        using var limit = new CancellationTokenSource(OpenDriveConstants.CleanupTimeout);
        try
        {
            await _provider.Api.DeleteFileAsync(FileId, Item, limit.Token).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Gone already.
        }
        catch (StorageException exception)
        {
            OpenDriveLog.UploadCleanupFailed(_provider.Logger, exception.Kind, exception);
        }
        catch (OperationCanceledException exception)
        {
            OpenDriveLog.UploadCleanupFailed(_provider.Logger, StorageErrorKind.Timeout, exception);
        }
        catch (ObjectDisposedException exception)
        {
            OpenDriveLog.UploadCleanupFailed(_provider.Logger, StorageErrorKind.Unknown, exception);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _md5.Dispose();
        }
    }

    private async Task SendAsync(ReadOnlyMemory<byte> data, TransferProgress progress, long progressBase, CancellationToken cancellationToken)
    {
        int position = 0;
        while (position < data.Length)
        {
            ReadOnlyMemory<byte> piece = data.Slice(position, Math.Min(_chunkSize, data.Length - position));
            long offset = Committed;
            (ChunkOutcome outcome, long value) = await _provider.Api
                .UploadChunkAsync(FileId, TempLocation!, offset, piece, progress, Item, cancellationToken)
                .ConfigureAwait(false);
            switch (outcome)
            {
                case ChunkOutcome.Stored:
                    _md5.AppendData(piece.Span);
                    Interlocked.Add(ref _committed, piece.Length);
                    position += piece.Length;
                    break;

                case ChunkOutcome.TooLarge:
                    int limit = (int)Math.Clamp(value, 1, int.MaxValue);
                    _chunkSize = limit;
                    _provider.LearnChunkLimit(limit);
                    OpenDriveLog.ChunkLimitLearned(_provider.Logger, limit);
                    break;

                case ChunkOutcome.AlreadyHave:
                    int skip = (int)(value - offset);
                    _md5.AppendData(piece.Span[..skip]);
                    Interlocked.Add(ref _committed, skip);
                    position += skip;
                    if (_provider.Logger.IsEnabled(LogLevel.Debug))
                    {
                        OpenDriveLog.UploadResynchronised(_provider.Logger, Item.Value, value);
                    }

                    break;
            }

            progress.Set(Committed - progressBase);
            progress.Flush();
        }
    }
}
