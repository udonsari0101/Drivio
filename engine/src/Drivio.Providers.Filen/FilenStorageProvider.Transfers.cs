using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen;

internal sealed partial class FilenStorageProvider
{
    /// <summary>Chunks a read stream fetches ahead of its reader (inside the requested range only).</summary>
    internal const int ReadAheadChunks = 2;

    /// <summary>Chunks a sequential read stream fetches ahead of its reader.</summary>
    internal const int SequentialReadAheadChunks = 4;

    // ------------------------------------------------------------------------------------------ read

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
        }

        if (TrySharedId(file, out _, out bool sharedFolder))
        {
            if (sharedFolder)
            {
                throw StorageException.WrongItemType(file, ItemKind.File);
            }

            FilenFile shared = (await FindSharedAsync(connection, file, cancellationToken).ConfigureAwait(false))?.File
                ?? throw StorageException.NotFound(file);
            if (options?.IfVersion is { } sharedVersion && !string.Equals(sharedVersion, FilenEntries.VersionOf(shared), StringComparison.Ordinal))
            {
                throw StorageException.Conflict(file, "the shared file changed since the version was read");
            }

            return OpenStream(shared, file, offset, length, options?.Sequential == true);
        }

        (string uuid, bool isFolder) = FilenHandle.Parse(file, nameof(file));
        if (isFolder)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        FilenFile found = await GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(file);
        if (options?.IfVersion is { } expected && !string.Equals(expected, FilenEntries.VersionOf(found), StringComparison.Ordinal))
        {
            throw StorageException.Conflict(file, "the file changed since the version was read");
        }

        return OpenStream(found, file, offset, length, options?.Sequential == true);
    }

    /// <summary>A read stream over a decrypted file (the current one or an earlier version).</summary>
    internal Stream OpenStream(FilenFile file, ItemId item, long offset, long? length, bool sequential) =>
        FilenReadStream.Open(Api, file, item, offset, length, sequential ? SequentialReadAheadChunks : ReadAheadChunks);

    // ------------------------------------------------------------------------------------------ upload

    /// <inheritdoc />
    /// <remarks>
    /// The content is read in 1 MiB chunks, each encrypted and sent to an ingest host while the next ones are read
    /// (<see cref="UploadChunksInFlight"/> at a time). The file appears only with the final call, so a failed or
    /// cancelled upload leaves nothing under the target name.
    /// </remarks>
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        options ??= UploadOptions.Default;
        if (length is not { } total)
        {
            throw StorageException.NotSupported("uploading to Filen without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total);
        FilenUploadDestination destination = await ResolveUploadAsync(connection, target, options, cancellationToken).ConfigureAwait(false);
        var upload = new FilenUpload(this, connection, destination, options, _context.Clock.GetUtcNow());
        int chunks = FilenEntries.ChunkCount(total);
        var counter = new FilenProgress(progress);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new List<Task>(UploadChunksInFlight);
        try
        {
            for (int index = 0; index < chunks; index++)
            {
                int size = (int)Math.Min(FilenCrypto.ChunkSize, total - ((long)index * FilenCrypto.ChunkSize));
                byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
                bool handedOver = false;
                try
                {
                    int read = await content.ReadAtLeastAsync(buffer.AsMemory(0, size), size, throwOnEndOfStream: false, abort.Token).ConfigureAwait(false);
                    if (read < size)
                    {
                        throw StorageException.Integrity(string.Create(
                            CultureInfo.InvariantCulture,
                            $"the content ended after {((long)index * FilenCrypto.ChunkSize) + read} of the announced {total} bytes"));
                    }

                    hash.AppendData(buffer, 0, size);
                    if (inFlight.Count >= UploadChunksInFlight)
                    {
                        Task finished = await Task.WhenAny(inFlight).ConfigureAwait(false);
                        inFlight.Remove(finished);
                        await finished.ConfigureAwait(false);
                    }

                    inFlight.Add(SendChunkAsync(upload, index, buffer, size, counter, abort.Token));
                    handedOver = true;
                }
                finally
                {
                    if (!handedOver)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
            }

            await Task.WhenAll(inFlight).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Every chunk still in flight is stopped and waited for before the failure is reported.
            await abort.CancelAsync().ConfigureAwait(false);
            foreach (Task task in inFlight)
            {
                await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            if (exception is IOException io)
            {
                // The local source failed, not the service: not a connection problem.
                throw new StorageException(StorageErrorKind.Unknown, "Reading the content of a Filen upload failed: " + io.Message, io);
            }

            throw;
        }

        return await upload.CompleteAsync(total, chunks, Convert.ToHexStringLower(hash.GetHashAndReset()), cancellationToken).ConfigureAwait(false);
    }

    private static async Task SendChunkAsync(FilenUpload upload, int index, byte[] plaintext, int size, FilenProgress progress, CancellationToken cancellationToken)
    {
        try
        {
            await upload.SendChunkAsync(index, plaintext.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plaintext);
        }

        progress.Add(size);
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        options ??= UploadOptions.Default;
        if (totalLength is not { } total)
        {
            throw StorageException.NotSupported("an upload session to Filen without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total);
        FilenUploadDestination destination = await ResolveUploadAsync(connection, target, options, cancellationToken).ConfigureAwait(false);
        return new FilenUploadSession(new FilenUpload(this, connection, destination, options, _context.Clock.GetUtcNow()), total);
    }

    /// <summary>
    /// Resolves where an upload goes: the place of the file it replaces, or a new name in a folder after the
    /// conflict rule was applied (the service itself does not refuse a taken name).
    /// </summary>
    private async Task<FilenUploadDestination> ResolveUploadAsync(Connection connection, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            (string uuid, bool isFolder) = FilenHandle.Parse(existing, nameof(target));
            if (isFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            FilenFile file = await GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existing);
            return await RejectSharedReplacementAsync(connection,
                new FilenUploadDestination(file.Parent, file.Name, file.Uuid), cancellationToken).ConfigureAwait(false);
        }

        ItemId parentId = target.Parent!.Value;
        string parent = RequireFolder(parentId, nameof(target));
        string name = target.Name!;
        CheckName(name);
        ChildRef? taken = await FindChildAsync(connection, parent, name, cancellationToken).ConfigureAwait(false);
        if (taken is null)
        {
            return new FilenUploadDestination(parent, name, null);
        }

        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                throw StorageException.AlreadyExists(parentId, name);
            case ConflictPolicy.Rename:
                return new FilenUploadDestination(parent, await FreeNameAsync(connection, parent, name, cancellationToken).ConfigureAwait(false), null);
            default:
                FilenUploadDestination destination = taken.IsFolder
                    ? throw StorageException.WrongItemType(FilenHandle.Folder(taken.Uuid), ItemKind.File)
                    : new FilenUploadDestination(parent, name, taken.Uuid);
                return await RejectSharedReplacementAsync(connection, destination, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Rejects a shared-file replacement before chunk uploads create unreachable remote data.</summary>
    private async Task<FilenUploadDestination> RejectSharedReplacementAsync(
        Connection connection, FilenUploadDestination destination, CancellationToken cancellationToken)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string folder = destination.Parent;
        while (visited.Add(folder) && visited.Count <= 64)
        {
            DirSharedResponse sharing = await Api.PostAsync(
                "/v3/dir/shared", new UuidRequest(folder), FilenJsonContext.Default.UuidRequest,
                FilenJsonContext.Default.DirSharedResponse, cancellationToken,
                FilenHandle.Folder(folder)).ConfigureAwait(false);
            if (sharing.Sharing)
            {
                throw StorageException.NotSupported(
                    "replacing a file below an already shared Filen folder until recipient versions can be updated safely");
            }

            if (folder == connection.Root)
            {
                return destination;
            }

            DirInfoResponse info = await GetFolderInfoAsync(folder, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(FilenHandle.Folder(folder));
            if (info.Trash || string.IsNullOrWhiteSpace(info.Parent))
            {
                throw new StorageException(StorageErrorKind.Integrity,
                    "The parent chain of a Filen file cannot be verified before replacement.");
            }

            folder = info.Parent;
        }

        throw new StorageException(StorageErrorKind.Integrity,
            "The parent chain of a Filen file is cyclic or too deep to verify before replacement.");
    }

    /// <summary>
    /// After new content for a name was completed: the file it replaced has become an earlier version on the
    /// service; when the service kept it listed instead (versions switched off), it goes to the trash. A failure
    /// here does not fail the upload, which already succeeded; it is logged.
    /// </summary>
    internal async Task CleanUpReplacedAsync(string? replaced, CancellationToken cancellationToken)
    {
        if (replaced is null)
        {
            return;
        }

        try
        {
            if (await IsLiveAsync(replaced, isFolder: false, cancellationToken).ConfigureAwait(false))
            {
                await TrashAsync(replaced, isFolder: false, cancellationToken).ConfigureAwait(false);
                FilenLog.ReplacedFileTrashed(_logger);
            }
        }
        catch (StorageException exception)
        {
            FilenLog.ReplaceCleanupFailed(_logger, exception.Kind, exception);
        }
    }
}
