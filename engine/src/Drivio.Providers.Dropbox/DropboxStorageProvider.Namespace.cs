using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox;

internal sealed partial class DropboxStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        DropboxPaths.CheckName(name);
        string path = DropboxPaths.Child(parent, name);
        await EnsureFolderAsync(parent, cancellationToken).ConfigureAwait(false);

        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteBoolean("autorename", false);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_logger, "files/create_folder_v2", path);
        JsonElement result;
        try
        {
            result = await Api.CallAsync("files/create_folder_v2", args, "Creating a folder", parent, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("conflict") && !exception.Error.Has("file_ancestor"))
        {
            throw exception.WithKind(StorageErrorKind.AlreadyExists);
        }

        JsonElement metadata = DropboxJson.Child(result, "metadata") ?? result;
        StorageItem folder = ReadFolderResult(metadata, "Creating a folder");
        Observe(folder);
        return folder;
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        string from = DropboxPaths.ToApi(item);
        if (from.Length == 0)
        {
            throw StorageException.AccessDenied("moving the root folder", item);
        }

        DropboxPaths.CheckName(newName);
        string to = DropboxPaths.Child(newParent, newName);
        if (DropboxPaths.IsSameOrBelow(from, DropboxPaths.ToApi(newParent)))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself");
        }

        StorageItem? source = null;
        if (options.IfVersion is not null || string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            source = await GetMetadataAsync(from, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            CheckVersion(item, options.IfVersion, source.Version);
            if (string.Equals(source.Name, newName, StringComparison.Ordinal) && string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            {
                // Nothing changes.
                return source;
            }
        }

        await EnsureFolderAsync(newParent, cancellationToken).ConfigureAwait(false);
        bool caseOnly = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        StorageItem moved;
        try
        {
            moved = await RelocateAsync("files/move_v2", from, to, options.Conflict, item, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (caseOnly && exception.Kind == StorageErrorKind.AlreadyExists)
        {
            // A service that sees the new spelling as the same name: through a temporary name.
            DropboxLog.CaseRename(_logger, from);
            string temporary = DropboxPaths.Child(newParent, "." + newName + ".rmt-" + Guid.NewGuid().ToString("N")[..8]);
            await RelocateAsync("files/move_v2", from, temporary, ConflictPolicy.Fail, item, cancellationToken).ConfigureAwait(false);
            moved = await RelocateAsync("files/move_v2", temporary, to, ConflictPolicy.Fail, item, cancellationToken).ConfigureAwait(false);
        }

        ForgetFolders(from);
        Observe(moved);
        return moved;
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        string from = DropboxPaths.ToApi(item);
        DropboxPaths.CheckName(newName);
        string to = DropboxPaths.Child(newParent, newName);
        if (DropboxPaths.IsSameOrBelow(from, DropboxPaths.ToApi(newParent)))
        {
            throw StorageException.Conflict(item, "a folder cannot be copied into itself");
        }

        await EnsureFolderAsync(newParent, cancellationToken).ConfigureAwait(false);
        StorageItem copy = options.SourceRevisionId is { } revision
            ? await CopyRevisionAsync(item, revision, newParent, to, options.Conflict, cancellationToken).ConfigureAwait(false)
            : await RelocateAsync("files/copy_v2", from, to, options.Conflict, item, cancellationToken).ConfigureAwait(false);
        Observe(copy);
        return copy;
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        string path = DropboxPaths.ToApi(item);
        if (path.Length == 0)
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        if (options.Mode == DeleteMode.Permanent && !Info.Can(ProviderCapabilities.PermanentDelete))
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Dropbox keeps deleted files of this account; only team accounts can delete past that.") { ItemId = item };
        }

        string? parentRev = null;
        if (options.IfVersion is { } version)
        {
            StorageItem? current = await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            CheckVersion(item, version, current.Version);
            parentRev = current.IsFolder ? null : version;
        }

        if (!options.Recursive)
        {
            // The service always deletes a folder with everything below it; the contract wants that asked for.
            bool? hasChildren = await HasChildrenAsync(path, item, cancellationToken).ConfigureAwait(false);
            if (hasChildren is null)
            {
                // Nothing lives there any more.
                return;
            }

            if (hasChildren.Value)
            {
                throw StorageException.NotEmpty(item);
            }
        }

        try
        {
            if (options.Mode == DeleteMode.Permanent)
            {
                DropboxLog.Request(_logger, "files/permanently_delete", path);
                await Api.CallAsync("files/permanently_delete", DropboxJson.Object("path", path), "Deleting an item permanently", item, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeleteToDeletedFilesAsync(path, parentRev, item, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (DropboxApiException exception) when (exception.Kind == StorageErrorKind.NotFound && parentRev is null)
        {
            // Already gone.
        }
        catch (DropboxApiException exception) when (parentRev is not null && exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.AlreadyExists)
        {
            throw exception.WithKind(StorageErrorKind.Conflict);
        }

        ForgetFolders(path);
    }

    /// <summary>
    /// Whether a folder has children: <c>true</c> or <c>false</c> for a folder, <c>false</c> for a file, and
    /// <c>null</c> when nothing lives at the path.
    /// </summary>
    private async Task<bool?> HasChildrenAsync(string path, ItemId item, CancellationToken cancellationToken)
    {
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteBoolean("recursive", false);
            writer.WriteBoolean("include_deleted", false);
            writer.WriteNumber("limit", 1);
            writer.WriteEndObject();
        });

        try
        {
            JsonElement result = await Api.CallAsync("files/list_folder", args, "Checking a folder", item, cancellationToken).ConfigureAwait(false);
            return DropboxJson.Array(result, "entries").Any();
        }
        catch (DropboxApiException exception) when (exception.Kind == StorageErrorKind.WrongItemType)
        {
            return false;
        }
        catch (DropboxApiException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    private async Task DeleteToDeletedFilesAsync(string path, string? parentRev, ItemId item, CancellationToken cancellationToken)
    {
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            if (parentRev is not null)
            {
                writer.WriteString("parent_rev", parentRev);
            }

            writer.WriteEndObject();
        });

        DropboxLog.Request(_logger, "files/delete_v2", path);
        try
        {
            await Api.CallAsync("files/delete_v2", args, "Deleting an item", item, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("too_many_files"))
        {
            // A folder with more items than one request may touch: the batch job.
            DropboxLog.BatchFallback(_logger, "files/delete_v2");
            byte[] batch = DropboxJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("entries");
                writer.WriteStartObject();
                writer.WriteString("path", path);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
            JsonElement done = await DropboxJobs.RunAsync(Api, "files/delete_batch", batch, "files/delete_batch/check", "Deleting an item", _clock, _logger, null, cancellationToken).ConfigureAwait(false);
            ThrowIfEntryFailed(done, "files/delete_batch/check", "Deleting an item", item);
        }
    }

    /// <summary>
    /// Moves or copies one item (<c>files/move_v2</c>, <c>files/copy_v2</c>) with the contract's conflict
    /// rule; falls back to the batch job when the item holds more than one request may touch.
    /// </summary>
    internal async Task<StorageItem> RelocateAsync(string route, string from, string to, ConflictPolicy conflict, ItemId item, CancellationToken cancellationToken)
    {
        string operation = route == "files/copy_v2" ? "Copying an item" : "Moving an item";
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await RelocateOnceAsync(route, from, to, conflict == ConflictPolicy.Rename, item, operation, cancellationToken).ConfigureAwait(false);
            }
            catch (DropboxApiException exception) when (exception.Error.Has("to") && exception.Error.Has("conflict"))
            {
                if (conflict != ConflictPolicy.Replace || attempt > 0)
                {
                    throw exception.WithKind(StorageErrorKind.AlreadyExists);
                }

                // The service never overwrites on a move or copy: the file in the way goes to the deleted files first.
                StorageItem? source = await GetMetadataAsync(from, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
                StorageItem? existing = await GetMetadataAsync(to, cancellationToken).ConfigureAwait(false);
                if (existing is null)
                {
                    continue;
                }

                if (source.IsFolder || existing.IsFolder)
                {
                    throw StorageException.WrongItemType(existing.Id, ItemKind.File);
                }

                await DeleteToDeletedFilesAsync(DropboxPaths.ToApi(existing.Id), null, existing.Id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<StorageItem> RelocateOnceAsync(string route, string from, string to, bool autorename, ItemId item, string operation, CancellationToken cancellationToken)
    {
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("from_path", from);
            writer.WriteString("to_path", to);
            writer.WriteBoolean("autorename", autorename);
            writer.WriteBoolean("allow_ownership_transfer", false);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_logger, route, from);
        JsonElement result;
        try
        {
            result = await Api.CallAsync(route, args, operation, item, cancellationToken).ConfigureAwait(false);
        }
        catch (DropboxApiException exception) when (exception.Error.Has("too_many_files"))
        {
            DropboxLog.BatchFallback(_logger, route);
            bool copy = route == "files/copy_v2";
            byte[] batch = DropboxJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("entries");
                writer.WriteStartObject();
                writer.WriteString("from_path", from);
                writer.WriteString("to_path", to);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteBoolean("autorename", autorename);
                if (!copy)
                {
                    writer.WriteBoolean("allow_ownership_transfer", false);
                }

                writer.WriteEndObject();
            });
            string launch = copy ? "files/copy_batch_v2" : "files/move_batch_v2";
            string check = copy ? "files/copy_batch/check_v2" : "files/move_batch/check_v2";
            JsonElement done = await DropboxJobs.RunAsync(Api, launch, batch, check, operation, _clock, _logger, null, cancellationToken).ConfigureAwait(false);
            JsonElement entry = ThrowIfEntryFailed(done, check, operation, item);
            JsonElement metadata = entry.TryGetProperty("success", out JsonElement success) ? success : entry;
            return ReadFolderOrFile(metadata, operation);
        }

        return ReadFolderOrFile(DropboxJson.Child(result, "metadata") ?? result, operation);
    }

    private async Task<StorageItem> CopyRevisionAsync(ItemId item, string revision, ItemId newParent, string to, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        if (!DropboxCommit.IsRevision(revision))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }

        string target = to;
        StorageItem? existing = await GetMetadataAsync(to, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, DropboxPaths.NameOf(to));
                case ConflictPolicy.Replace when existing.IsFolder:
                    throw StorageException.WrongItemType(existing.Id, ItemKind.File);
                case ConflictPolicy.Rename:
                    target = await FreeNameAsync(newParent, DropboxPaths.NameOf(to), cancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        // A revision is written to any path by restoring it there.
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", target);
            writer.WriteString("rev", revision);
            writer.WriteEndObject();
        });
        JsonElement result = await Api.CallAsync("files/restore", args, "Copying a version", item, cancellationToken).ConfigureAwait(false);
        return ReadFolderOrFile(result, "Copying a version");
    }

    /// <summary>A path in the folder whose name is not taken: "name (2).ext", "name (3).ext", ...</summary>
    internal async Task<string> FreeNameAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; number < 1000; number++)
        {
            string candidate = DropboxPaths.Child(folder, $"{stem} ({number}){extension}");
            if (await GetMetadataAsync(candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(folder, name);
    }

    /// <summary>The single entry of a finished batch job; fails with the entry's failure.</summary>
    internal static JsonElement ThrowIfEntryFailed(JsonElement done, string route, string operation, ItemId item)
    {
        JsonElement entry = DropboxJson.Array(done, "entries").FirstOrDefault();
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new StorageException(StorageErrorKind.Transient, $"{operation}: the job finished without a result.") { ItemId = item };
        }

        if (DropboxJson.Tag(entry) == "failure")
        {
            JsonElement failure = entry.TryGetProperty("failure", out JsonElement value) ? value : entry;
            throw DropboxErrors.ToException(DropboxErrors.FromUnion(failure, route), operation, item);
        }

        return entry;
    }

    private static StorageItem ReadFolderResult(JsonElement metadata, string operation)
    {
        // create_folder_v2 answers FolderMetadata without the union tag.
        if (DropboxJson.Tag(metadata) is null && DropboxItems.ReadEntry(metadata) is { PathLower: { } lower, Name: { } name })
        {
            return new StorageItem
            {
                Id = DropboxPaths.FromApi(lower),
                ParentId = DropboxPaths.ParentOf(lower),
                Name = name,
                Kind = ItemKind.Folder,
            };
        }

        return DropboxItems.ReadItem(metadata, operation);
    }

    private static StorageItem ReadFolderOrFile(JsonElement metadata, string operation) => DropboxItems.ReadItem(metadata, operation);
}
