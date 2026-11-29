using System.Globalization;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

internal sealed partial class B2NativeStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        options ??= CopyOptions.Default;
        StorageItem source = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        ItemId destination = await ResolveDestinationAsync(newParent, newName, source.IsFolder,
            options.Conflict, cancellationToken).ConfigureAwait(false);
        if (source.IsFolder)
        {
            if (destination.Value.StartsWith(item.Value, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorKind.Conflict, "A folder cannot be copied into itself.");
            }

            await foreach (B2File file in WalkTreeAsync(Key(item), cancellationToken).ConfigureAwait(false))
            {
                string suffix = file.FileName![Key(item).Length..];
                await CopyFileAsync(file, Key(destination) + suffix, cancellationToken).ConfigureAwait(false);
            }

            return FolderItem(destination);
        }

        B2File original = await FindExactAsync(Key(item), cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (options.SourceRevisionId is { } revisionId)
        {
            original = await FindVersionAsync(item, revisionId, cancellationToken).ConfigureAwait(false);
        }

        return FileItem(await CopyFileAsync(original, Key(destination), cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        options ??= MoveOptions.Default;
        StorageItem source = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (options.IfVersion is { } version && !string.Equals(source.Version, version, StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The source changed before the move.");
        }

        ItemId destination = Child(newParent, newName, source.IsFolder);
        if (destination == item)
        {
            return source;
        }

        StorageItem copied = await CopyAsync(item, newParent, newName, new CopyOptions { Conflict = options.Conflict },
            cancellationToken).ConfigureAwait(false);
        await DeleteAsync(item, new DeleteOptions { Recursive = source.IsFolder }, cancellationToken).ConfigureAwait(false);
        return copied;
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        if (item == RootId)
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        options ??= DeleteOptions.Default;
        StorageItem? source = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return;
        }

        EnsureWritable();
        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("B2 Native has versions but no trash container.");
        }

        if (options.IfVersion is { } wanted && !string.Equals(source.Version, wanted, StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The item changed before deletion.");
        }

        if (source.IsFolder)
        {
            var files = new List<B2File>();
            await foreach (B2File file in WalkTreeAsync(Key(item), cancellationToken).ConfigureAwait(false))
            {
                if (!options.Recursive && file.FileName != Key(item))
                {
                    throw new StorageException(StorageErrorKind.NotEmpty, "The folder has children.");
                }

                files.Add(file);
            }

            if (options.Mode == DeleteMode.Permanent)
            {
                // A hidden descendant is absent from list_file_names, but permanent folder deletion
                // must still remove its historical versions and hide markers.
                var versions = new List<B2File>();
                await foreach (B2File version in WalkVersionsAsync(Key(item), cancellationToken).ConfigureAwait(false))
                {
                    versions.Add(version);
                }

                foreach (B2File version in versions)
                {
                    await Client.CallAsync<B2File>("b2_delete_file_version",
                        new { fileName = version.FileName, fileId = version.FileId }, cancellationToken)
                        .ConfigureAwait(false);
                }

                return;
            }

            foreach (B2File file in files.OrderByDescending(file => file.FileName!.Length))
            {
                await DeleteFileAsync(file.FileName!, options.Mode, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await DeleteFileAsync(Key(item), options.Mode, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteFileAsync(string key, DeleteMode mode, CancellationToken cancellationToken)
    {
        if (mode != DeleteMode.Permanent)
        {
            await Client.CallAsync<B2File>("b2_hide_file", new { bucketId = BucketId, fileName = key },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        ItemId item = FromKey(key, key.EndsWith("/", StringComparison.Ordinal));
        var versions = new List<B2File>();
        await foreach (B2File version in new B2NativeRevisions(this).EnumerateAsync(item, cancellationToken)
            .ConfigureAwait(false))
        {
            versions.Add(version);
        }

        foreach (B2File version in versions)
        {
            await Client.CallAsync<B2File>("b2_delete_file_version",
                new { fileName = key, fileId = version.FileId }, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<B2File> CopyFileAsync(B2File source, string destinationKey, CancellationToken cancellationToken,
        Dictionary<string, string>? replacementInfo = null)
    {
        if (source.FileId is null)
        {
            throw StorageException.NotSupported("copying a folder placeholder");
        }

        if (source.ContentLength <= MaxSimpleSize)
        {
            return await Client.CallAsync<B2File>("b2_copy_file", new
            {
                sourceFileId = source.FileId,
                fileName = destinationKey,
                destinationBucketId = BucketId,
                metadataDirective = replacementInfo is null ? "COPY" : "REPLACE",
                contentType = replacementInfo is null ? null : source.ContentType ?? "b2/x-auto",
                fileInfo = replacementInfo,
            }, cancellationToken).ConfigureAwait(false);
        }

        long partSize = Math.Clamp(Math.Max(Client.Session.RecommendedPartSize,
            (source.ContentLength + 9_999) / 10_000), 5_000_000, MaxPartSize);
        B2File started = await Client.CallAsync<B2File>("b2_start_large_file", new
        {
            bucketId = BucketId,
            fileName = destinationKey,
            contentType = source.ContentType ?? "b2/x-auto",
            fileInfo = replacementInfo ?? source.FileInfo ?? new Dictionary<string, string>(),
        }, cancellationToken).ConfigureAwait(false);
        string largeId = started.FileId ?? throw new StorageException(StorageErrorKind.NotSupported,
            "The B2 large-file start response had no file ID.");
        try
        {
            var sha1s = new List<string>();
            for (long offset = 0; offset < source.ContentLength; offset += partSize)
            {
                long end = Math.Min(source.ContentLength, offset + partSize) - 1;
                B2Part part = await Client.CallAsync<B2Part>("b2_copy_part", new
                {
                    sourceFileId = source.FileId,
                    largeFileId = largeId,
                    partNumber = sha1s.Count + 1,
                    range = string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-{end}"),
                }, cancellationToken).ConfigureAwait(false);
                sha1s.Add(part.ContentSha1);
            }

            return await Client.CallAsync<B2File>("b2_finish_large_file",
                new { fileId = largeId, partSha1Array = sha1s }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await Client.CallAsync<B2File>("b2_cancel_large_file", new { fileId = largeId }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (StorageException)
            {
                // A failed cleanup leaves only the unfinished upload; the original failure remains authoritative.
            }

            throw;
        }
    }

    private async Task<B2File> FindVersionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        await foreach (B2File version in new B2NativeRevisions(this).EnumerateAsync(item, cancellationToken)
            .ConfigureAwait(false))
        {
            if (string.Equals(version.FileId, revisionId, StringComparison.Ordinal) && version.Action == "upload")
            {
                return version;
            }
        }

        throw StorageException.NotFound(item);
    }

    private async Task<ItemId> ResolveDestinationAsync(ItemId parent, string name, bool folder,
        ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        StorageItem container = await TryGetItemAsync(parent, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(parent);
        if (!container.IsFolder)
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        ItemId destination = Child(parent, name, folder);
        StorageItem? occupied = await TryGetChildAsync(parent, name, cancellationToken).ConfigureAwait(false);
        if (occupied is null)
        {
            return destination;
        }

        if (occupied.IsFolder != folder)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        if (conflict == ConflictPolicy.Replace)
        {
            return destination;
        }

        if (conflict == ConflictPolicy.Fail)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        for (int suffix = 2; suffix < 10_000; suffix++)
        {
            destination = Child(parent, name + " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")", folder);
            if (await TryGetItemAsync(destination, cancellationToken).ConfigureAwait(false) is null)
            {
                return destination;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    private async IAsyncEnumerable<B2File> WalkTreeAsync(string prefix,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? cursor = null;
        while (true)
        {
            B2FilePage page = await ListNamesAsync(prefix, null, 1000, cursor, cancellationToken).ConfigureAwait(false);
            foreach (B2File file in page.Files)
            {
                if (file.Action == "upload" && file.FileName?.StartsWith(prefix, StringComparison.Ordinal) == true)
                {
                    yield return file;
                }
            }

            if (page.NextFileName is null)
            {
                yield break;
            }

            cursor = page.NextFileName;
        }
    }

    private async IAsyncEnumerable<B2File> WalkVersionsAsync(string prefix,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? startName = null;
        string? startId = null;
        while (true)
        {
            B2FilePage page = await Client.CallAsync<B2FilePage>("b2_list_file_versions", new
            {
                bucketId = BucketId,
                prefix,
                startFileName = startName,
                startFileId = startId,
                maxFileCount = 1000,
            }, cancellationToken).ConfigureAwait(false);
            foreach (B2File file in page.Files)
            {
                if (file.FileName?.StartsWith(prefix, StringComparison.Ordinal) == true && file.FileId is not null)
                {
                    yield return file;
                }
            }

            if (page.NextFileName is null || page.NextFileId is null)
            {
                yield break;
            }

            startName = page.NextFileName;
            startId = page.NextFileId;
        }
    }
}
