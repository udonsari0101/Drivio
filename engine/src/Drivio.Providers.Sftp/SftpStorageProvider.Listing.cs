using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Sftp.Internal;
using Renci.SshNet.Sftp;

namespace Drivio.Providers.Sftp;

public sealed partial class SftpStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// SFTP reads a directory through one handle from start to end and cannot resume in the middle, so pages
    /// carry no continuation token. Symbolic links are followed to report their target's kind, at most
    /// <see cref="SftpDefaults.LinkResolutionParallelism"/> at a time. The provider's own temporary files
    /// (uploads in progress) are not listed.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        if (options.ContinuationToken is not null)
        {
            throw new StorageException(StorageErrorKind.Conflict, "An SFTP listing cannot be resumed in the middle; list the folder from its first page.") { ItemId = folder };
        }

        if (folder.IsEmpty || !IsOwnHandle(folder))
        {
            throw StorageException.NotFound(folder);
        }

        int pageSize = Math.Clamp(options.PageSize ?? SftpDefaults.DefaultListPageSize, 1, SftpDefaults.MaxListPageSize);
        string path = RemotePath.ToServer(state.Root, folder);

        (SftpLease lease, byte[] handle) = await OpenListingAsync(state, folder, path, cancellationToken).ConfigureAwait(false);
        try
        {
            var page = new List<StorageItem>(pageSize);
            bool first = true;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                KeyValuePair<string, SftpFileAttributes>[] batch = await ReadBatchAsync(lease, handle, folder, path, first, cancellationToken).ConfigureAwait(false);
                first = false;
                if (batch.Length == 0)
                {
                    break;
                }

                IReadOnlyList<StorageItem> items = await ToItemsAsync(lease, state, folder, path, batch, options.FoldersOnly, cancellationToken).ConfigureAwait(false);
                foreach (StorageItem item in items)
                {
                    page.Add(item);
                    if (page.Count == pageSize)
                    {
                        yield return new ItemPage(page, null);
                        page = new List<StorageItem>(pageSize);
                    }
                }
            }

            if (page.Count > 0)
            {
                yield return new ItemPage(page, null);
            }
        }
        finally
        {
            await CloseQuietlyAsync(lease.Connection, handle).ConfigureAwait(false);
            lease.Dispose();
        }
    }

    /// <summary>Opens the directory handle, on a fresh connection once when the connection was lost.</summary>
    private async Task<(SftpLease Lease, byte[] Handle)> OpenListingAsync(ConnectedState state, ItemId folder, string path, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            SftpLease lease = await AcquireAsync(state, "Listing a folder", cancellationToken).ConfigureAwait(false);
            try
            {
                byte[] handle = await lease.Connection.Raw.OpenDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
                return (lease, handle);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lease.Dispose();
                throw;
            }
            catch (Exception exception)
            {
                bool lost = SftpErrors.IsConnectionLoss(exception) || !lease.Connection.IsUsable;
                if (lost)
                {
                    lease.MarkBroken();
                    lease.Dispose();
                    if (attempt == 0)
                    {
                        SftpLog.RetryingAfterConnectionLoss(_logger, "Listing a folder");
                        continue;
                    }

                    throw SftpErrors.Map(exception, "Listing a folder", folder);
                }

                try
                {
                    throw await ClassifyFolderFailureAsync(lease.Connection, path, folder, exception, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    lease.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Servers answer an opendir of a file or of a missing path alike (many with "no such file"); the
    /// attributes of the path tell which it was.
    /// </summary>
    private static async Task<StorageException> ClassifyFolderFailureAsync(SftpConnection connection, string path, ItemId folder, Exception failure, CancellationToken cancellationToken)
    {
        SftpFileAttributes? attributes;
        try
        {
            attributes = await TryLStatAsync(connection, path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return SftpErrors.Map(failure, "Listing a folder", folder);
        }

        if (attributes is null)
        {
            return StorageException.NotFound(folder, failure);
        }

        if (!attributes.IsDirectory && !attributes.IsSymbolicLink)
        {
            return StorageException.WrongItemType(folder, ItemKind.Folder);
        }

        return SftpErrors.Map(failure, "Listing a folder", folder);
    }

    private static async Task<KeyValuePair<string, SftpFileAttributes>[]> ReadBatchAsync(
        SftpLease lease,
        byte[] handle,
        ItemId folder,
        string path,
        bool first,
        CancellationToken cancellationToken)
    {
        try
        {
            return await lease.Connection.Raw.ReadDirectoryAsync(handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (SftpErrors.IsConnectionLoss(exception))
            {
                lease.MarkBroken();
                throw SftpErrors.Map(exception, "Listing a folder", folder);
            }

            // Some servers open any path as a directory and fail only when it is read.
            if (first)
            {
                throw await ClassifyFolderFailureAsync(lease.Connection, path, folder, exception, cancellationToken).ConfigureAwait(false);
            }

            throw SftpErrors.Map(exception, "Listing a folder", folder);
        }
    }

    private async Task<IReadOnlyList<StorageItem>> ToItemsAsync(
        SftpLease lease,
        ConnectedState state,
        ItemId folder,
        string folderPath,
        KeyValuePair<string, SftpFileAttributes>[] batch,
        bool foldersOnly,
        CancellationToken cancellationToken)
    {
        StoragePath folderStoragePath = folder.ToPath();
        var items = new StorageItem?[batch.Length];
        List<Task>? links = null;
        using var linkSlots = new SemaphoreSlim(SftpDefaults.LinkResolutionParallelism);
        for (int i = 0; i < batch.Length; i++)
        {
            (string name, SftpFileAttributes attributes) = (batch[i].Key, batch[i].Value);
            if (!StoragePath.IsValidSegment(name) || RemotePath.IsTemporaryName(name))
            {
                continue;
            }

            ItemId id = folderStoragePath.Child(name).ToItemId();
            if (!attributes.IsSymbolicLink)
            {
                items[i] = ToItem(id, name, folder, attributes, null);
                continue;
            }

            int index = i;
            (links ??= []).Add(ResolveEntryAsync());

            async Task ResolveEntryAsync()
            {
                await linkSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ResolvedLink? link = await ResolveLinkAsync(lease.Connection, state, RemotePath.Child(folderPath, name), cancellationToken).ConfigureAwait(false);
                    items[index] = ToItem(id, name, folder, attributes, link);
                }
                finally
                {
                    linkSlots.Release();
                }
            }
        }

        if (links is not null)
        {
            try
            {
                await Task.WhenAll(links).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (SftpErrors.IsConnectionLoss(exception))
                {
                    lease.MarkBroken();
                }

                throw SftpErrors.Map(exception, "Listing a folder", folder);
            }
        }

        var result = new List<StorageItem>(batch.Length);
        foreach (StorageItem? item in items)
        {
            if (item is not null && (!foldersOnly || item.IsFolder))
            {
                result.Add(item);
            }
        }

        return result;
    }
}
