using System.Collections.Concurrent;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>A B2 Native large-file upload, using one upload URL per concurrently sent part.</summary>
internal sealed class B2NativeUploadSession : IUploadSession
{
    private readonly B2NativeStorageProvider _provider;
    private readonly ItemId _destination;
    private readonly string _fileId;
    private readonly long _totalLength;
    private readonly long _partSize;
    private readonly ConcurrentDictionary<int, B2Part> _parts = new();
    private int _finished;

    public B2NativeUploadSession(B2NativeStorageProvider provider, ItemId destination, string fileId,
        long totalLength, long partSize)
    {
        _provider = provider;
        _destination = destination;
        _fileId = fileId;
        _totalLength = totalLength;
        _partSize = partSize;
    }

    /// <inheritdoc />
    public string? ResumeToken => null;

    /// <inheritdoc />
    public long? PartSize => _partSize;

    /// <inheritdoc />
    public long CommittedBytes
    {
        get
        {
            long committed = 0;
            for (int number = 1; _parts.TryGetValue(number, out B2Part? part); number++)
            {
                committed += part.ContentLength;
            }

            return committed;
        }
    }

    /// <inheritdoc />
    public DateTimeOffset? ExpiresUtc => null;

    /// <inheritdoc />
    public async Task WritePartAsync(long offset, Stream content, long length, bool isLast,
        IProgress<long>? progress, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload has finished.");
        }

        ArgumentNullException.ThrowIfNull(content);
        if (offset < 0 || offset % _partSize != 0 || length <= 0 || offset + length > _totalLength
            || (!isLast && length != _partSize) || (isLast && offset + length != _totalLength))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The part offset or length is invalid.");
        }

        int number = checked((int)(offset / _partSize) + 1);
        B2UploadAddress address = await _provider.Client.CallAsync<B2UploadAddress>("b2_get_upload_part_url",
            new { fileId = _fileId }, cancellationToken).ConfigureAwait(false);
        B2Part part = await _provider.Client.UploadAsync<B2Part>(address, content, length,
            _provider.Key(_destination), "application/octet-stream", null, number, null, progress, cancellationToken)
            .ConfigureAwait(false);
        if (part.PartNumber != number || part.ContentLength != length || part.ContentSha1.Length != 40)
        {
            throw new StorageException(StorageErrorKind.Integrity, "The B2 part response did not match the request.");
        }

        _parts[number] = part;
    }

    /// <inheritdoc />
    public async Task<long> QueryCommittedAsync(CancellationToken cancellationToken)
    {
        int? next = null;
        do
        {
            B2PartPage page = await _provider.Client.CallAsync<B2PartPage>("b2_list_parts", new
            {
                fileId = _fileId,
                startPartNumber = next,
                maxPartCount = 1000,
            }, cancellationToken).ConfigureAwait(false);
            foreach (B2Part part in page.Parts)
            {
                _parts[part.PartNumber] = part;
            }

            next = page.NextPartNumber;
        }
        while (next is not null);
        return CommittedBytes;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CompleteAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _finished) != 0)
        {
            throw new InvalidOperationException("The upload has finished.");
        }

        var sha1s = new List<string>();
        long length = 0;
        for (int number = 1; _parts.TryGetValue(number, out B2Part? part); number++)
        {
            sha1s.Add(part.ContentSha1);
            length += part.ContentLength;
        }

        if (sha1s.Count < 2 || length != _totalLength || sha1s.Count != _parts.Count)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The native large file has incomplete parts.");
        }

        B2File finished = await _provider.Client.CallAsync<B2File>("b2_finish_large_file",
            new { fileId = _fileId, partSha1Array = sha1s }, cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _finished, 1);
        return _provider.FileItem(finished);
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
            await _provider.Client.CallAsync<B2File>("b2_cancel_large_file", new { fileId = _fileId },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // The server already removed the unfinished upload.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _finished) == 0)
        {
            await AbortAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
