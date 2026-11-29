using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen;

internal sealed partial class FilenStorageProvider
{
    private const string ListTokenPrefix = "filen-list:1:";

    /// <summary>The longest chain of parent folders walked when checking a folder move.</summary>
    private const int MaxFolderDepth = 1000;

    /// <summary>How many "name (n)" candidates are tried before a random suffix is used.</summary>
    private const int MaxRenameCandidates = 50;

    // ------------------------------------------------------------------------------------------ stat

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        return ValueTask.FromResult(RootItem(connection));
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        if (TrySharedId(id, out string sharedUuid, out _))
        {
            if (sharedUuid == SharedRootUuid && id == SharedFolder(SharedRootUuid))
            {
                IReadOnlyList<SharedEntry> top = await ReadSharedAsync(connection, SharedRootUuid, cancellationToken).ConfigureAwait(false);
                if (top.Count == 0)
                {
                    return null;
                }

                (List<FilenFolder> ownFolders, List<FilenFile> ownFiles) = await ReadFolderAsync(connection, connection.Root, foldersOnly: false, cancellationToken).ConfigureAwait(false);
                return SharedRootItem(connection, SharedRootDisplayName(ownFolders.Select(entry => entry.Name).Concat(ownFiles.Select(entry => entry.Name))));
            }

            return (await FindSharedAsync(connection, id, cancellationToken).ConfigureAwait(false))?.Item;
        }

        if (!FilenHandle.TryParse(id, out string? uuid, out bool isFolder))
        {
            return null;
        }

        if (isFolder)
        {
            if (uuid == connection.Root)
            {
                return RootItem(connection);
            }

            FilenFolder? folder = await GetFolderAsync(connection, uuid, includeTrashed: false, cancellationToken).ConfigureAwait(false);
            return folder is null ? null : FilenEntries.ToItem(folder, isRoot: false);
        }

        FilenFile? file = await GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false);
        return file is null ? null : FilenEntries.ToItem(file);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!FilenHandle.TryParse(folder, out string? parent, out bool isFolder) || !isFolder || Info.Names.Check(name) != NameProblem.None)
        {
            if (!TrySharedId(folder, out string sharedParent, out bool sharedFolder) || !sharedFolder || Info.Names.Check(name) != NameProblem.None)
            {
                return null;
            }

            if (sharedParent != SharedRootUuid && await FindSharedAsync(connection, folder, cancellationToken).ConfigureAwait(false) is null)
            {
                return null;
            }

            return (await ReadSharedAsync(connection, sharedParent, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(entry => string.Equals(entry.Item.Name, name, StringComparison.OrdinalIgnoreCase))?.Item;
        }

        if (parent == connection.Root && name.StartsWith(SharedRootName, StringComparison.OrdinalIgnoreCase))
        {
            return (await ListFolderAsync(connection, parent, foldersOnly: false, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        ChildRef? child = await FindChildAsync(connection, parent, name, cancellationToken).ConfigureAwait(false);
        if (child is null)
        {
            return null;
        }

        if (child.IsFolder)
        {
            FilenFolder? found = await GetFolderAsync(connection, child.Uuid, includeTrashed: false, cancellationToken).ConfigureAwait(false);
            return found is null ? null : FilenEntries.ToItem(found, isRoot: false);
        }

        FilenFile? file = await GetFileAsync(connection, child.Uuid, includeHidden: false, cancellationToken).ConfigureAwait(false);
        return file is null ? null : FilenEntries.ToItem(file);
    }

    // ------------------------------------------------------------------------------------------ list

    /// <inheritdoc />
    /// <remarks>
    /// The service delivers a folder in one answer; it is decrypted, put in a stable order (folders, then files,
    /// each by uuid) and cut into pages here. A continuation token is the position in that order; resuming lists
    /// the folder again and skips to it.
    /// </remarks>
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        options ??= ListOptions.Default;
        bool shared = TrySharedId(folder, out string sharedUuid, out bool sharedFolder);
        string uuid = shared ? sharedFolder ? sharedUuid : throw StorageException.WrongItemType(folder, ItemKind.Folder) : RequireFolder(folder, nameof(folder));
        int offset = 0;
        if (options.ContinuationToken is { } token && !TryReadListToken(token, out offset))
        {
            throw StorageException.Conflict(folder, "the listing token is not one of this drive");
        }

        IReadOnlyList<StorageItem> items;
        if (shared)
        {
            if (uuid != SharedRootUuid && await FindSharedAsync(connection, folder, cancellationToken).ConfigureAwait(false) is null)
            {
                throw StorageException.NotFound(folder);
            }

            items = (await ReadSharedAsync(connection, uuid, cancellationToken).ConfigureAwait(false))
                .Where(entry => !options.FoldersOnly || entry.Item.Kind == ItemKind.Folder)
                .Select(entry => entry.Item).ToArray();
        }
        else
        {
            items = await ListFolderAsync(connection, uuid, options.FoldersOnly, cancellationToken).ConfigureAwait(false);
        }
        if (offset > items.Count)
        {
            throw StorageException.Conflict(folder, "the folder changed since the listing token was issued");
        }

        int pageSize = Math.Clamp(options.PageSize ?? MaxListPageSize, 1, MaxListPageSize);
        for (int start = offset; start < items.Count; start += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int end = Math.Min(start + pageSize, items.Count);
            string? next = end < items.Count ? ListTokenPrefix + end.ToString(CultureInfo.InvariantCulture) : null;
            yield return new ItemPage([.. items.Skip(start).Take(end - start)], next);
        }
    }

    /// <summary>Lists and decrypts a folder in the stable order of the listing.</summary>
    internal async Task<IReadOnlyList<StorageItem>> ListFolderAsync(Connection connection, string uuid, bool foldersOnly, CancellationToken cancellationToken)
    {
        (List<FilenFolder> folders, List<FilenFile> files) = await ReadFolderAsync(connection, uuid, foldersOnly && uuid != connection.Root, cancellationToken).ConfigureAwait(false);
        var items = new List<StorageItem>(folders.Count + files.Count);
        items.AddRange(folders.OrderBy(entry => entry.Uuid, StringComparer.Ordinal).Select(entry => FilenEntries.ToItem(entry, isRoot: false)));
        if (uuid == connection.Root && (await ReadSharedAsync(connection, SharedRootUuid, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            items.Add(SharedRootItem(connection, SharedRootDisplayName(folders.Select(entry => entry.Name).Concat(files.Select(entry => entry.Name)))));
        }

        if (!foldersOnly)
        {
            items.AddRange(files.OrderBy(entry => entry.Uuid, StringComparer.Ordinal).Select(entry => FilenEntries.ToItem(entry)));
        }

        return items;
    }

    /// <summary>
    /// Reads and decrypts a folder (or the trash, with <c>uuid</c> "trash"). Items the keys do not open are left out
    /// and counted in the log. A folder that does not exist (or is in the trash) fails as not found.
    /// </summary>
    internal async Task<(List<FilenFolder> Folders, List<FilenFile> Files)> ReadFolderAsync(Connection connection, string uuid, bool foldersOnly, CancellationToken cancellationToken)
    {
        DirContentResponse content;
        try
        {
            content = await Api.PostAsync(
                "/v3/dir/content",
                new DirContentRequest(uuid, foldersOnly ? true : null),
                FilenJsonContext.Default.DirContentRequest,
                FilenJsonContext.Default.DirContentResponse,
                cancellationToken,
                FilenHandle.Folder(uuid)).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw StorageException.NotFound(FilenHandle.Folder(uuid), exception);
        }

        var folders = new List<FilenFolder>(content.Folders?.Count ?? 0);
        var files = new List<FilenFile>(content.Uploads?.Count ?? 0);
        int undecryptable = 0;
        foreach (DirContentFolder entry in content.Folders ?? [])
        {
            if (FilenEntries.DecryptFolder(entry, connection.Keyring) is { } decrypted)
            {
                folders.Add(decrypted);
            }
            else
            {
                undecryptable++;
            }
        }

        if (!foldersOnly)
        {
            foreach (DirContentFile entry in content.Uploads ?? [])
            {
                if (FilenEntries.DecryptFile(entry, connection.Keyring) is { } decrypted)
                {
                    files.Add(decrypted);
                }
                else
                {
                    undecryptable++;
                }
            }
        }

        if (undecryptable > 0)
        {
            FilenLog.UndecryptableItems(_logger, undecryptable);
        }

        // An empty answer for a folder that is gone (or trashed) must not look like an empty folder.
        bool special = uuid is "trash" || uuid == connection.Root;
        if (!special && (content.Folders?.Count ?? 0) == 0 && (content.Uploads?.Count ?? 0) == 0
            && !await IsFolderLiveAsync(uuid, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotFound(FilenHandle.Folder(uuid));
        }

        return (folders, files);
    }

    private static bool TryReadListToken(string token, out int offset)
    {
        offset = 0;
        return token.StartsWith(ListTokenPrefix, StringComparison.Ordinal)
            && int.TryParse(token.AsSpan(ListTokenPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out offset)
            && offset >= 0;
    }

    // ------------------------------------------------------------------------------------------ create

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        CheckName(name);
        string parentUuid = RequireFolder(parent, nameof(parent));
        if (await FindChildAsync(connection, parentUuid, name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        string uuid = Guid.NewGuid().ToString("D");
        IReadOnlyList<PreparedShare> shared = await PrepareShareOutAsync(
            parentUuid, FilenEntries.FolderNameJson(name), cancellationToken).ConfigureAwait(false);
        var request = new DirCreateRequest(uuid, connection.Keyring.Encrypt(FilenEntries.FolderNameJson(name)),
            connection.Keyring.HashName(name), parentUuid);
        RecordPendingShareOut(uuid, parentUuid, "folder", shared);
        UuidResponse created;
        try
        {
            created = await Api.PostAsync(
                "/v3/dir/create", request, FilenJsonContext.Default.DirCreateRequest,
                FilenJsonContext.Default.UuidResponse, cancellationToken, parent).ConfigureAwait(false);
        }
        catch (StorageException exception) when (IsDefiniteCreationRejection(exception))
        {
            ForgetRejectedShareOut(uuid);
            throw;
        }

        var folder = new FilenFolder(string.IsNullOrEmpty(created.Uuid) ? uuid : created.Uuid, parentUuid, name, FilenEntries.ToServiceTime(_context.Clock.GetUtcNow()));
        RekeyPendingShareOut(uuid, folder.Uuid);
        await DeliverShareOutAsync(folder.Uuid, parentUuid, "folder", shared, cancellationToken).ConfigureAwait(false);
        return FilenEntries.ToItem(folder, isRoot: false);
    }

    // ------------------------------------------------------------------------------------------ move

    /// <inheritdoc />
    /// <remarks>
    /// A rename in place and a move under the same name are one call each. A move with a new name renames the item
    /// to a temporary random name first, moves it, and gives it the new name (so that neither the source folder
    /// nor the destination sees a collision on the way); a failure in between is undone as far as possible.
    /// </remarks>
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        options ??= MoveOptions.Default;
        CheckName(newName);
        (string uuid, bool isFolder) = FilenHandle.Parse(item, nameof(item));
        string destination = RequireFolder(newParent, nameof(newParent));
        if (isFolder && uuid == connection.Root)
        {
            throw StorageException.AccessDenied("moving the root of the drive", item);
        }

        (string currentParent, string currentName) = await GetPlaceAsync(connection, uuid, isFolder, item, cancellationToken).ConfigureAwait(false);
        if (currentParent == destination && string.Equals(currentName, newName, StringComparison.Ordinal))
        {
            return await RequireItemAsync(connection, uuid, isFolder, item, cancellationToken).ConfigureAwait(false);
        }

        if (isFolder && destination != currentParent)
        {
            await EnsureNotBelowAsync(connection, uuid, destination, item, cancellationToken).ConfigureAwait(false);
        }

        bool sameItemOnly = currentParent == destination && string.Equals(currentName, newName, StringComparison.OrdinalIgnoreCase);
        if (!sameItemOnly)
        {
            ChildRef? taken = await FindChildAsync(connection, destination, newName, cancellationToken).ConfigureAwait(false);
            if (taken is not null && taken.Uuid != uuid)
            {
                switch (options.Conflict)
                {
                    case ConflictPolicy.Fail:
                        throw StorageException.AlreadyExists(newParent, newName);
                    case ConflictPolicy.Replace:
                        if (taken.IsFolder || isFolder)
                        {
                            throw StorageException.WrongItemType(taken.IsFolder ? FilenHandle.Folder(taken.Uuid) : FilenHandle.File(taken.Uuid), ItemKind.File);
                        }

                        await TrashAsync(taken.Uuid, isFolder: false, cancellationToken).ConfigureAwait(false);
                        break;
                    case ConflictPolicy.Rename:
                        newName = await FreeNameAsync(connection, destination, newName, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }

        if (destination == currentParent)
        {
            await RenameAsync(connection, uuid, isFolder, newName, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(currentName, newName, StringComparison.Ordinal))
        {
            await MoveItemAsync(uuid, isFolder, destination, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await MoveAndRenameAsync(connection, uuid, isFolder, currentParent, currentName, destination, newName, cancellationToken).ConfigureAwait(false);
        }

        return await RequireItemAsync(connection, uuid, isFolder, item, cancellationToken).ConfigureAwait(false);
    }

    private async Task MoveAndRenameAsync(
        Connection connection,
        string uuid,
        bool isFolder,
        string currentParent,
        string currentName,
        string destination,
        string newName,
        CancellationToken cancellationToken)
    {
        string temporary = ".drivio-move-" + FilenCrypto.RandomString(16);
        await RenameAsync(connection, uuid, isFolder, temporary, cancellationToken).ConfigureAwait(false);
        try
        {
            await MoveItemAsync(uuid, isFolder, destination, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            await UndoAsync(() => RenameAsync(connection, uuid, isFolder, currentName, CancellationToken.None)).ConfigureAwait(false);
            throw;
        }

        try
        {
            await RenameAsync(connection, uuid, isFolder, newName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            await UndoAsync(async () =>
            {
                await MoveItemAsync(uuid, isFolder, currentParent, CancellationToken.None).ConfigureAwait(false);
                await RenameAsync(connection, uuid, isFolder, currentName, CancellationToken.None).ConfigureAwait(false);
            }).ConfigureAwait(false);
            throw;
        }
    }

    private async Task UndoAsync(Func<Task> undo)
    {
        try
        {
            using var limit = new CancellationTokenSource(_context.Timeouts.Request);
            await undo().WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException or TimeoutException)
        {
            FilenLog.MoveRollbackFailed(_logger, exception is StorageException storage ? storage.Kind : StorageErrorKind.Timeout, exception);
        }
    }

    /// <summary>Fails with <see cref="StorageErrorKind.Conflict"/> when <paramref name="destination"/> is the folder itself or lies below it.</summary>
    private async Task EnsureNotBelowAsync(Connection connection, string folder, string destination, ItemId item, CancellationToken cancellationToken)
    {
        string? current = destination;
        for (int depth = 0; depth < MaxFolderDepth && !string.IsNullOrEmpty(current) && current != connection.Root; depth++)
        {
            if (current == folder)
            {
                throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
            }

            DirInfoResponse? info = await GetFolderInfoAsync(current, cancellationToken).ConfigureAwait(false);
            if (info is null || info.Trash)
            {
                throw StorageException.NotFound(FilenHandle.Folder(destination));
            }

            current = info.Parent;
        }
    }

    /// <summary>Renames a file (name in its metadata, its own name field and the hash) or a folder (name metadata and hash).</summary>
    internal async Task RenameAsync(Connection connection, string uuid, bool isFolder, string newName, CancellationToken cancellationToken)
    {
        FilenKeyring keyring = connection.Keyring;
        if (isFolder)
        {
            await Api.PostAsync(
                "/v3/dir/rename",
                new DirRenameRequest(uuid, keyring.Encrypt(FilenEntries.FolderNameJson(newName)), keyring.HashName(newName)),
                FilenJsonContext.Default.DirRenameRequest,
                cancellationToken,
                FilenHandle.Folder(uuid)).ConfigureAwait(false);
            return;
        }

        FilenFile file = await GetFileAsync(connection, uuid, includeHidden: true, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(FilenHandle.File(uuid));
        FilenFileMetadata metadata = file.Metadata with { Name = newName };
        await Api.PostAsync(
            "/v3/file/rename",
            new FileMetadataRequest(
                uuid,
                keyring.EncryptWithFileKey(newName, file.Key),
                keyring.HashName(newName),
                keyring.Encrypt(FilenEntries.FileMetadataJson(metadata))),
            FilenJsonContext.Default.FileMetadataRequest,
            cancellationToken,
            FilenHandle.File(uuid)).ConfigureAwait(false);
    }

    private Task MoveItemAsync(string uuid, bool isFolder, string destination, CancellationToken cancellationToken) =>
        Api.PostAsync(
            isFolder ? "/v3/dir/move" : "/v3/file/move",
            new MoveRequest(uuid, destination),
            FilenJsonContext.Default.MoveRequest,
            cancellationToken,
            isFolder ? FilenHandle.Folder(uuid) : FilenHandle.File(uuid));

    // ------------------------------------------------------------------------------------------ delete

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        options ??= DeleteOptions.Default;
        (string uuid, bool isFolder) = FilenHandle.Parse(item, nameof(item));
        if (isFolder && uuid == connection.Root)
        {
            throw StorageException.AccessDenied("deleting the root of the drive", item);
        }

        try
        {
            if (isFolder && !options.Recursive)
            {
                (List<FilenFolder> folders, List<FilenFile> files) = await ReadFolderAsync(connection, uuid, foldersOnly: false, cancellationToken).ConfigureAwait(false);
                if (folders.Count > 0 || files.Count > 0)
                {
                    throw StorageException.NotEmpty(item);
                }
            }

            if (options.Mode == DeleteMode.Permanent)
            {
                await DeletePermanentlyAsync(uuid, isFolder, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await TrashAsync(uuid, isFolder, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Gone already: a delete of something that no longer exists succeeds.
        }
    }

    /// <summary>Moves an item to the trash; an item that is already gone or trashed counts as done.</summary>
    internal async Task TrashAsync(string uuid, bool isFolder, CancellationToken cancellationToken)
    {
        try
        {
            await Api.PostAsync(
                isFolder ? "/v3/dir/trash" : "/v3/file/trash",
                new UuidRequest(uuid),
                FilenJsonContext.Default.UuidRequest,
                cancellationToken,
                isFolder ? FilenHandle.Folder(uuid) : FilenHandle.File(uuid)).ConfigureAwait(false);
        }
        catch (StorageException exception) when (!exception.IsTransient && exception.Kind != StorageErrorKind.AuthenticationRequired)
        {
            // A refusal because the item is not there to trash any more (gone, or trashed already) means done.
            if (await IsLiveAsync(uuid, isFolder, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }
    }

    /// <summary>Removes an item for good, from wherever it is.</summary>
    internal Task DeletePermanentlyAsync(string uuid, bool isFolder, CancellationToken cancellationToken) =>
        Api.PostAsync(
            isFolder ? "/v3/dir/delete/permanent" : "/v3/file/delete/permanent",
            new UuidRequest(uuid),
            FilenJsonContext.Default.UuidRequest,
            cancellationToken,
            isFolder ? FilenHandle.Folder(uuid) : FilenHandle.File(uuid));

    // ------------------------------------------------------------------------------------------ times

    /// <inheritdoc />
    /// <remarks>Files keep both times in their encrypted metadata, which is written anew; folders keep none.</remarks>
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        (string uuid, bool isFolder) = FilenHandle.Parse(item, nameof(item));
        if (isFolder)
        {
            if (modifiedUtc is null && createdUtc is null)
            {
                return await RequireItemAsync(connection, uuid, isFolder, item, cancellationToken).ConfigureAwait(false);
            }

            throw StorageException.NotSupported("setting the times of a Filen folder");
        }

        FilenFile file = await GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (modifiedUtc is null && createdUtc is null)
        {
            return FilenEntries.ToItem(file);
        }

        FilenFileMetadata metadata = file.Metadata with
        {
            LastModified = modifiedUtc is { } modified ? FilenEntries.ToServiceTime(modified) : file.Metadata.LastModified,
            Creation = createdUtc is { } created ? FilenEntries.ToServiceTime(created) : file.Metadata.Creation,
        };
        string encrypted = await WriteFileMetadataAsync(connection, file, metadata, cancellationToken).ConfigureAwait(false);
        return FilenEntries.ToItem(file with { Metadata = metadata, EncryptedMetadata = encrypted });
    }

    /// <summary>Writes the metadata of a file (and with it its name fields) anew; returns the stored text.</summary>
    internal async Task<string> WriteFileMetadataAsync(Connection connection, FilenFile file, FilenFileMetadata metadata, CancellationToken cancellationToken)
    {
        FilenKeyring keyring = connection.Keyring;
        string name = metadata.Name ?? file.Name;
        string encrypted = keyring.Encrypt(FilenEntries.FileMetadataJson(metadata));
        await Api.PostAsync(
            "/v3/file/metadata",
            new FileMetadataRequest(file.Uuid, keyring.EncryptWithFileKey(name, file.Key), keyring.HashName(name), encrypted),
            FilenJsonContext.Default.FileMetadataRequest,
            cancellationToken,
            FilenHandle.File(file.Uuid)).ConfigureAwait(false);
        return encrypted;
    }

    // ------------------------------------------------------------------------------------------ lookups

    /// <summary>A child found by name: uuid and kind.</summary>
    internal sealed record ChildRef(string Uuid, bool IsFolder);

    /// <summary>Finds a child by name through the name hash (files first, then folders); <c>null</c> when there is none or the folder is gone.</summary>
    internal async Task<ChildRef?> FindChildAsync(Connection connection, string parent, string name, CancellationToken cancellationToken)
    {
        var request = new ExistsRequest(parent, connection.Keyring.HashName(name));
        Task<ExistsResponse?> file = ExistsAsync("/v3/file/exists", request, cancellationToken);
        Task<ExistsResponse?> folder = ExistsAsync("/v3/dir/exists", request, cancellationToken);
        ExistsResponse? fileAnswer = await file.ConfigureAwait(false);
        ExistsResponse? folderAnswer = await folder.ConfigureAwait(false);
        if (fileAnswer is { Exists: true, Uuid.Length: > 0 })
        {
            return new ChildRef(fileAnswer.Uuid, IsFolder: false);
        }

        return folderAnswer is { Exists: true, Uuid.Length: > 0 } ? new ChildRef(folderAnswer.Uuid, IsFolder: true) : null;
    }

    private async Task<ExistsResponse?> ExistsAsync(string path, ExistsRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await Api.PostAsync(path, request, FilenJsonContext.Default.ExistsRequest, FilenJsonContext.Default.ExistsResponse, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>A name that is free in a folder: the name itself, else "name (n).ext".</summary>
    internal async Task<string> FreeNameAsync(Connection connection, string parent, string name, CancellationToken cancellationToken)
    {
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int n = 1; n <= MaxRenameCandidates; n++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({n}){extension}");
            if (Info.Names.IsValid(candidate) && await FindChildAsync(connection, parent, candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{stem} ({FilenCrypto.RandomString(8)}){extension}");
    }

    /// <summary>
    /// The decrypted state of a file; <c>null</c> when the service does not know it, or (without
    /// <paramref name="includeHidden"/>) when it is in the trash or an earlier version.
    /// </summary>
    internal async Task<FilenFile?> GetFileAsync(Connection connection, string uuid, bool includeHidden, CancellationToken cancellationToken)
    {
        FileInfoResponse? info = await GetFileInfoAsync(uuid, cancellationToken).ConfigureAwait(false);
        if (info is null || (!includeHidden && (info.Trash || info.Versioned)))
        {
            return null;
        }

        return FilenEntries.DecryptFile(info, connection.Keyring)
            ?? throw new StorageException(StorageErrorKind.ContentUnavailable, "The metadata of a Filen file cannot be decrypted with the account's keys.")
            {
                ItemId = FilenHandle.File(uuid),
            };
    }

    /// <summary>The service's record of a file; <c>null</c> when it does not know it.</summary>
    internal async Task<FileInfoResponse?> GetFileInfoAsync(string uuid, CancellationToken cancellationToken)
    {
        try
        {
            return await Api.PostAsync(
                "/v3/file",
                new UuidRequest(uuid),
                FilenJsonContext.Default.UuidRequest,
                FilenJsonContext.Default.FileInfoResponse,
                cancellationToken,
                FilenHandle.File(uuid)).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>The decrypted state of a folder; <c>null</c> when the service does not know it or (without <paramref name="includeTrashed"/>) it is in the trash.</summary>
    internal async Task<FilenFolder?> GetFolderAsync(Connection connection, string uuid, bool includeTrashed, CancellationToken cancellationToken)
    {
        DirInfoResponse? info = await GetFolderInfoAsync(uuid, cancellationToken).ConfigureAwait(false);
        if (info is null || (!includeTrashed && info.Trash))
        {
            return null;
        }

        return FilenEntries.DecryptFolder(info, connection.Keyring)
            ?? throw new StorageException(StorageErrorKind.ContentUnavailable, "The name of a Filen folder cannot be decrypted with the account's keys.")
            {
                ItemId = FilenHandle.Folder(uuid),
            };
    }

    /// <summary>The service's record of a folder; <c>null</c> when it does not know it.</summary>
    internal async Task<DirInfoResponse?> GetFolderInfoAsync(string uuid, CancellationToken cancellationToken)
    {
        try
        {
            return await Api.PostAsync(
                "/v3/dir",
                new UuidRequest(uuid),
                FilenJsonContext.Default.UuidRequest,
                FilenJsonContext.Default.DirInfoResponse,
                cancellationToken,
                FilenHandle.Folder(uuid)).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>Whether an item exists, outside the trash and (for files) as the current version.</summary>
    internal async Task<bool> IsLiveAsync(string uuid, bool isFolder, CancellationToken cancellationToken)
    {
        if (isFolder)
        {
            return await IsFolderLiveAsync(uuid, cancellationToken).ConfigureAwait(false);
        }

        PresentResponse? present = await PresentAsync("/v3/file/present", uuid, cancellationToken).ConfigureAwait(false);
        return present is { Present: true, Trash: false, Versioned: false };
    }

    private async Task<bool> IsFolderLiveAsync(string uuid, CancellationToken cancellationToken)
    {
        PresentResponse? present = await PresentAsync("/v3/dir/present", uuid, cancellationToken).ConfigureAwait(false);
        return present is { Present: true, Trash: false };
    }

    private async Task<PresentResponse?> PresentAsync(string path, string uuid, CancellationToken cancellationToken)
    {
        try
        {
            return await Api.PostAsync(path, new UuidRequest(uuid), FilenJsonContext.Default.UuidRequest, FilenJsonContext.Default.PresentResponse, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>Where an item is: its parent's uuid and its name.</summary>
    private async Task<(string Parent, string Name)> GetPlaceAsync(Connection connection, string uuid, bool isFolder, ItemId item, CancellationToken cancellationToken)
    {
        if (isFolder)
        {
            FilenFolder folder = await GetFolderAsync(connection, uuid, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            return (folder.Parent ?? string.Empty, folder.Name);
        }

        FilenFile file = await GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        return (file.Parent, file.Name);
    }

    private async Task<StorageItem> RequireItemAsync(Connection connection, string uuid, bool isFolder, ItemId item, CancellationToken cancellationToken)
    {
        if (isFolder)
        {
            FilenFolder folder = await GetFolderAsync(connection, uuid, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            return FilenEntries.ToItem(folder, isRoot: uuid == connection.Root);
        }

        FilenFile file = await GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        return FilenEntries.ToItem(file);
    }

    private static StorageItem RootItem(Connection connection) =>
        FilenEntries.ToItem(new FilenFolder(connection.Root, null, string.Empty, 0), isRoot: true);
}
