using System.Globalization;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

internal sealed partial class DirectCloudStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// One <c>multipart/form-data</c> request (<c>POST files/upload/{node}</c>, part <c>Filedata</c>); the
    /// service has no chunked upload. A file of the same name is overwritten by the service (and kept as a
    /// version when the company keeps versions), which is how new content replaces an existing file and how
    /// <see cref="ConflictPolicy.Replace"/> works; <see cref="ConflictPolicy.Fail"/> and
    /// <see cref="ConflictPolicy.Rename"/> look at the folder first. The service keeps no modification time
    /// of the client: <see cref="UploadOptions.ModifiedUtc"/> is ignored.
    /// </remarks>
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        DirectCloudConnection connection = RequireConnection();
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (length is not { } size)
        {
            throw StorageException.NotSupported("UploadAsync without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size, nameof(length));
        options ??= UploadOptions.Default;
        DirectCloudApi api = connection.Api;

        string node;
        string name;
        ItemId? parentId;
        if (target.Existing is { } existing)
        {
            DirectCloudRef file = DirectCloudIds.Parse(existing);
            if (file.Type != DirectCloudItemType.File)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            DirectCloudFile current = await StatFileAsync(api, file.Node, file.Seq, file.Name, cancellationToken).ConfigureAwait(false);
            node = file.Node;
            name = current.Name;
            parentId = ParentOf(node);
            _links.Remove(file.Seq, file.Node);
        }
        else
        {
            ItemId parent = target.Parent!.Value;
            DirectCloudRef folder = ParseWritableFolder(parent);
            name = target.Name!;
            CheckName(name, folder: false);
            node = folder.Node;
            parentId = parent;
            name = await ResolveUploadNameAsync(api, folder.Node, parent, name, options.Conflict, cancellationToken).ConfigureAwait(false);
        }

        var throttle = new ProgressThrottle(progress, _clock);
        var body = new MultipartUploadContent(content, size, name, options.ContentType, throttle);
        using (body)
        {
            JsonElement answer = await api.UploadAsync(DirectCloudConstants.FilesUploadPath + DirectCloudTransport.Segment(node), body, parentId, cancellationToken)
                .ConfigureAwait(false);
            DirectCloudFile uploaded = DirectCloudFile.Read(DirectCloudJson.Body(answer), node)
                ?? throw new StorageException(StorageErrorKind.Transient, "DirectCloud upload: the answer does not name the stored file.")
                {
                    ProviderCode = "invalid.response",
                    ItemId = parentId,
                };
            if (uploaded.Size is { } stored && stored != size)
            {
                throw StorageException.Integrity(
                    string.Create(CultureInfo.InvariantCulture, $"the service stored {stored} bytes of {size}"),
                    uploaded.Id);
            }

            _links.Remove(uploaded.FileSeq, node);

            // The upload answer has no time; the details have.
            DirectCloudFile? details = await TryStatFileAsync(api, node, uploaded.FileSeq, null, cancellationToken).ConfigureAwait(false);
            DirectCloudFile result = details ?? uploaded with { Size = uploaded.Size ?? size };
            return result.ToItem(parentId);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        DirectCloudRef folder = ParseWritableFolder(parent);
        CheckName(name, folder: true);
        if (await FindChildAsync(api, folder.Node, name, null, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        JsonElement answer;
        try
        {
            answer = await api.PostAsync(
                DirectCloudConstants.FoldersCreatePath + DirectCloudTransport.Segment(folder.Node),
                [new("name", name)],
                "folder creation",
                DirectCloudCallKind.Name,
                parent,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(parent, name, exception);
        }

        string? node = DirectCloudJson.Find(answer, "node") is { } nodeValue ? DirectCloudJson.AsString(nodeValue) : null;
        long? dirSeq = DirectCloudJson.Find(answer, "dir_seq") is { } seqValue && DirectCloudJson.AsString(seqValue) is { } seqText
            && long.TryParse(seqText, NumberStyles.None, CultureInfo.InvariantCulture, out long seq)
            ? seq
            : null;

        // The documented answer names the new node and path but not the folder's dir_seq: the parent's
        // listing gives the complete entry.
        IReadOnlyList<DirectCloudFolder> siblings = await ListFoldersAsync(api, folder.Node, parent, cancellationToken).ConfigureAwait(false);
        DirectCloudFolder? created = siblings.FirstOrDefault(entry =>
            (node is not null && string.Equals(entry.Node, node, StringComparison.Ordinal))
            || (dirSeq is not null && entry.DirSeq == dirSeq)
            || (node is null && dirSeq is null && string.Equals(entry.Name, name, StringComparison.Ordinal)));
        if (created is null)
        {
            throw new StorageException(StorageErrorKind.Transient, "DirectCloud folder creation: the new folder is not listed in its parent.")
            {
                ItemId = parent,
                ProviderCode = "invalid.response",
            };
        }

        return created.ToItem(parent);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The service renames and moves in separate calls (<c>files/rename</c>, <c>files/move</c>,
    /// <c>folders/rename</c>, <c>folders/move</c>); a move to another folder under another name takes two of
    /// them, ordered so that no step collides with a name in the source or destination (with a temporary name
    /// when both would). A move onto a taken name with <see cref="ConflictPolicy.Replace"/> first deletes the
    /// file in the way (into the service's trash). Handles of moved items change (see <see cref="DirectCloudIds"/>).
    /// </remarks>
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        ArgumentException.ThrowIfNullOrEmpty(newName);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        DirectCloudRef source = DirectCloudIds.Parse(item);
        if (source.Type == DirectCloudItemType.Root || source.IsTopLevel)
        {
            throw StorageException.AccessDenied("moving or renaming the account's top-level folders", item);
        }

        DirectCloudRef destination = DirectCloudIds.Parse(newParent);
        if (destination.Type == DirectCloudItemType.File)
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        if (source.Type == DirectCloudItemType.Folder
            && destination.Type == DirectCloudItemType.Folder
            && DirectCloudIds.IsSameOrBelow(destination.Node, source.Node))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
        }

        if (destination.Type == DirectCloudItemType.Root)
        {
            throw StorageException.AccessDenied("placing items at the account's top level", newParent);
        }

        return source.Type == DirectCloudItemType.File
            ? await MoveFileAsync(api, source, item, destination, newParent, newName, options.Conflict, cancellationToken).ConfigureAwait(false)
            : await MoveFolderAsync(api, source, item, destination, newParent, newName, options.Conflict, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Every delete of the service goes to its trash, which this interface can neither list nor empty:
    /// <see cref="DeleteMode.Default"/> and <see cref="DeleteMode.Trash"/> are the same call, and
    /// <see cref="DeleteMode.Permanent"/> is refused as not supported.
    /// The service deletes folders with their content; without <see cref="DeleteOptions.Recursive"/> the
    /// folder is checked for children first.
    /// </remarks>
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (!DirectCloudIds.TryParse(item, out DirectCloudRef parsed))
        {
            // Not a handle of this provider: nothing of it exists.
            return;
        }

        if (parsed.Type == DirectCloudItemType.Root || parsed.IsTopLevel)
        {
            throw StorageException.AccessDenied("deleting the root or a top-level folder of the account", item);
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            throw StorageException.NotSupported("DeleteAsync with mode " + options.Mode);
        }

        try
        {
            if (parsed.Type == DirectCloudItemType.File)
            {
                await api.PostAsync(
                    DirectCloudConstants.FilesDeletePath + DirectCloudTransport.Segment(parsed.Node),
                    [new("file_seq", parsed.Seq.ToString(CultureInfo.InvariantCulture))],
                    "file deletion",
                    DirectCloudCallKind.Change,
                    item,
                    cancellationToken).ConfigureAwait(false);
                _links.Remove(parsed.Seq, parsed.Node);
                return;
            }

            if (!options.Recursive)
            {
                IReadOnlyList<DirectCloudFolder> folders = await ListFoldersAsync(api, parsed.Node, item, cancellationToken).ConfigureAwait(false);
                if (folders.Count > 0 || (await ListFilesAsync(api, parsed.Node, 0, 1, item, cancellationToken).ConfigureAwait(false)).EntryCount > 0)
                {
                    throw StorageException.NotEmpty(item);
                }
            }

            await api.PostAsync(
                DirectCloudConstants.FoldersDeletePath + DirectCloudTransport.Segment(parsed.Node),
                [],
                "folder deletion",
                DirectCloudCallKind.Change,
                item,
                cancellationToken).ConfigureAwait(false);
            ForgetBelow(parsed.Node);
            _links.RemoveFolder(parsed.Node);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Already gone.
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Helpers

    /// <summary>A folder handle that may receive new children: not the root (the top level holds only the system folders), not a file.</summary>
    private static DirectCloudRef ParseWritableFolder(ItemId parent)
    {
        DirectCloudRef folder = DirectCloudIds.Parse(parent);
        return folder.Type switch
        {
            DirectCloudItemType.Root => throw StorageException.AccessDenied("storing items at the account's top level", parent),
            DirectCloudItemType.File => throw StorageException.WrongItemType(parent, ItemKind.Folder),
            _ => folder,
        };
    }

    /// <summary>The name a new file is stored under, by the conflict rule.</summary>
    private async Task<string> ResolveUploadNameAsync(DirectCloudApi api, string node, ItemId parent, string name, ConflictPolicy policy, CancellationToken cancellationToken)
    {
        switch (policy)
        {
            case ConflictPolicy.Replace:
            {
                // The service overwrites a file of the same name; only a folder in the way has to be found,
                // and folders come in one answer.
                IReadOnlyList<DirectCloudFolder> folders = await ListFoldersAsync(api, node, parent, cancellationToken).ConfigureAwait(false);
                if (PickByName(folders, name, folder => folder.Name) is not null)
                {
                    throw new StorageException(StorageErrorKind.WrongItemType, $"'{name}' is a folder and cannot be replaced by a file.") { ItemId = parent };
                }

                return name;
            }

            case ConflictPolicy.Fail:
                if (await FindChildAsync(api, node, name, null, cancellationToken).ConfigureAwait(false) is not null)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                return name;

            default:
                HashSet<string> taken = await ListNamesAsync(api, node, cancellationToken).ConfigureAwait(false);
                return taken.Contains(name) ? FreeName(name, taken) : name;
        }
    }

    /// <summary>A name that is not taken: <c>stem (2).ext</c>, <c>stem (3).ext</c>, ...</summary>
    internal static string FreeName(string name, ISet<string> taken)
    {
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string extension = dot > 0 ? name[dot..] : string.Empty;
        for (int number = 2; ; number++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private async Task<StorageItem> MoveFileAsync(
        DirectCloudApi api,
        DirectCloudRef source,
        ItemId item,
        DirectCloudRef destination,
        ItemId newParent,
        string newName,
        ConflictPolicy policy,
        CancellationToken cancellationToken)
    {
        CheckName(newName, folder: false);
        DirectCloudFile current = await StatFileAsync(api, source.Node, source.Seq, source.Name, cancellationToken).ConfigureAwait(false);
        bool sameFolder = string.Equals(source.Node, destination.Node, StringComparison.Ordinal);
        if (sameFolder && string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return current.ToItem(newParent);
        }

        newName = await ClearDestinationAsync(api, destination.Node, newParent, newName, (source.Seq, null), policy, cancellationToken).ConfigureAwait(false);
        _links.Remove(source.Seq, source.Node);
        if (sameFolder)
        {
            await RenameFileAsync(api, source.Node, source.Seq, newName, item, cancellationToken).ConfigureAwait(false);
            return (await StatFileAsync(api, destination.Node, source.Seq, null, cancellationToken).ConfigureAwait(false)).ToItem(newParent);
        }

        if (string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            await MoveFileCallAsync(api, source.Node, source.Seq, destination.Node, item, cancellationToken).ConfigureAwait(false);
        }
        else if (await FindChildAsync(api, source.Node, newName, (source.Seq, null), cancellationToken).ConfigureAwait(false) is null)
        {
            // Rename where the file is, then move: the new name is free on both sides.
            await RenameFileAsync(api, source.Node, source.Seq, newName, item, cancellationToken).ConfigureAwait(false);
            await SecondStepAsync(() => MoveFileCallAsync(api, source.Node, source.Seq, destination.Node, item, cancellationToken)).ConfigureAwait(false);
        }
        else if (await FindChildAsync(api, destination.Node, current.Name, (source.Seq, null), cancellationToken).ConfigureAwait(false) is null)
        {
            // Move under the old name, then rename there.
            await MoveFileCallAsync(api, source.Node, source.Seq, destination.Node, item, cancellationToken).ConfigureAwait(false);
            await SecondStepAsync(() => RenameFileAsync(api, destination.Node, source.Seq, newName, item, cancellationToken)).ConfigureAwait(false);
        }
        else
        {
            // Both names are taken on the other side: through a temporary name.
            string temporary = TemporaryName(current.Name);
            await RenameFileAsync(api, source.Node, source.Seq, temporary, item, cancellationToken).ConfigureAwait(false);
            await SecondStepAsync(async () =>
            {
                await MoveFileCallAsync(api, source.Node, source.Seq, destination.Node, item, cancellationToken).ConfigureAwait(false);
                await RenameFileAsync(api, destination.Node, source.Seq, newName, item, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        return (await StatFileAsync(api, destination.Node, source.Seq, null, cancellationToken).ConfigureAwait(false)).ToItem(newParent);
    }

    private async Task<StorageItem> MoveFolderAsync(
        DirectCloudApi api,
        DirectCloudRef source,
        ItemId item,
        DirectCloudRef destination,
        ItemId newParent,
        string newName,
        ConflictPolicy policy,
        CancellationToken cancellationToken)
    {
        CheckName(newName, folder: true);
        DirectCloudFolder current = await StatFolderAsync(api, source, checkName: true, cancellationToken).ConfigureAwait(false);
        bool sameParent = string.Equals(source.ParentNode, destination.Node, StringComparison.Ordinal);
        if (sameParent && string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return current.ToItem(newParent);
        }

        newName = await ClearDestinationAsync(api, destination.Node, newParent, newName, (null, source.Seq), policy, cancellationToken).ConfigureAwait(false);
        if (sameParent)
        {
            await RenameFolderAsync(api, source.Node, newName, item, cancellationToken).ConfigureAwait(false);
            DirectCloudFolder renamed = await StatFolderAsync(api, source, checkName: false, cancellationToken).ConfigureAwait(false);
            return renamed.ToItem(newParent);
        }

        _links.RemoveFolder(source.Node);
        if (string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            await MoveFolderCallAsync(api, source, destination.Node, item, cancellationToken).ConfigureAwait(false);
        }
        else if (await FindChildAsync(api, source.ParentNode, newName, (null, source.Seq), cancellationToken).ConfigureAwait(false) is null)
        {
            await RenameFolderAsync(api, source.Node, newName, item, cancellationToken).ConfigureAwait(false);
            await SecondStepAsync(() => MoveFolderCallAsync(api, source, destination.Node, item, cancellationToken)).ConfigureAwait(false);
        }
        else if (await FindChildAsync(api, destination.Node, current.Name, (null, source.Seq), cancellationToken).ConfigureAwait(false) is null)
        {
            await MoveFolderCallAsync(api, source, destination.Node, item, cancellationToken).ConfigureAwait(false);
            await SecondStepAsync(async () =>
            {
                DirectCloudFolder moved = await RequireMovedFolderAsync(api, destination.Node, source, cancellationToken).ConfigureAwait(false);
                await RenameFolderAsync(api, moved.Node, newName, item, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        else
        {
            string temporary = TemporaryName(current.Name);
            await RenameFolderAsync(api, source.Node, temporary, item, cancellationToken).ConfigureAwait(false);
            await SecondStepAsync(async () =>
            {
                await MoveFolderCallAsync(api, source, destination.Node, item, cancellationToken).ConfigureAwait(false);
                DirectCloudFolder moved = await RequireMovedFolderAsync(api, destination.Node, source, cancellationToken).ConfigureAwait(false);
                await RenameFolderAsync(api, moved.Node, newName, item, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        DirectCloudFolder result = await RequireMovedFolderAsync(api, destination.Node, source, cancellationToken).ConfigureAwait(false);
        return result.ToItem(newParent);
    }

    /// <summary>
    /// Makes room for <paramref name="name"/> in a folder by the conflict rule and returns the name to use:
    /// fails when the name is taken and the rule says so, picks a free name for "rename", deletes a file in
    /// the way for "replace" (a folder in the way cannot be replaced).
    /// </summary>
    private async Task<string> ClearDestinationAsync(
        DirectCloudApi api,
        string node,
        ItemId folder,
        string name,
        (long? FileSeq, long? DirSeq) self,
        ConflictPolicy policy,
        CancellationToken cancellationToken)
    {
        DirectCloudChild? existing = await FindChildAsync(api, node, name, self, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return name;
        }

        switch (policy)
        {
            case ConflictPolicy.Fail:
                throw StorageException.AlreadyExists(folder, name);
            case ConflictPolicy.Rename:
                return FreeName(name, await ListNamesAsync(api, node, cancellationToken).ConfigureAwait(false));
            default:
                if (existing.Folder is not null || self.DirSeq is not null)
                {
                    throw new StorageException(StorageErrorKind.WrongItemType, $"'{name}' cannot be replaced: folders are never replaced.") { ItemId = folder };
                }

                DirectCloudFile victim = existing.File!;
                await api.PostAsync(
                    DirectCloudConstants.FilesDeletePath + DirectCloudTransport.Segment(node),
                    [new("file_seq", victim.FileSeq.ToString(CultureInfo.InvariantCulture))],
                    "file deletion",
                    DirectCloudCallKind.Change,
                    victim.Id,
                    cancellationToken).ConfigureAwait(false);
                _links.Remove(victim.FileSeq, node);
                return name;
        }
    }

    private static Task RenameFileAsync(DirectCloudApi api, string node, long fileSeq, string name, ItemId item, CancellationToken cancellationToken) =>
        api.PostAsync(
            DirectCloudConstants.FilesRenamePath + DirectCloudTransport.Segment(node),
            [new("file_seq", fileSeq.ToString(CultureInfo.InvariantCulture)), new("name", name)],
            "file rename",
            DirectCloudCallKind.Name,
            item,
            cancellationToken);

    private static Task MoveFileCallAsync(DirectCloudApi api, string node, long fileSeq, string destinationNode, ItemId item, CancellationToken cancellationToken) =>
        api.PostAsync(
            DirectCloudConstants.FilesMovePath + DirectCloudTransport.Segment(node),
            [new("fids", fileSeq.ToString(CultureInfo.InvariantCulture) + "|" + destinationNode)],
            "file move",
            DirectCloudCallKind.Change,
            item,
            cancellationToken);

    private static Task RenameFolderAsync(DirectCloudApi api, string node, string name, ItemId item, CancellationToken cancellationToken) =>
        api.PostAsync(
            DirectCloudConstants.FoldersRenamePath + DirectCloudTransport.Segment(node),
            [new("name", name)],
            "folder rename",
            DirectCloudCallKind.Name,
            item,
            cancellationToken);

    private async Task MoveFolderCallAsync(DirectCloudApi api, DirectCloudRef folder, string destinationNode, ItemId item, CancellationToken cancellationToken)
    {
        await api.PostAsync(
            DirectCloudConstants.FoldersMovePath + DirectCloudTransport.Segment(folder.ParentNode),
            [new("nodes", folder.Node + "|" + destinationNode)],
            "folder move",
            DirectCloudCallKind.Change,
            item,
            cancellationToken).ConfigureAwait(false);
        ForgetBelow(folder.Node);
    }

    /// <summary>The moved folder in its new parent, found by its <c>dir_seq</c> (its node changed).</summary>
    private async Task<DirectCloudFolder> RequireMovedFolderAsync(DirectCloudApi api, string destinationNode, DirectCloudRef folder, CancellationToken cancellationToken) =>
        await FindFolderBySeqAsync(api, destinationNode, folder.Seq, cancellationToken).ConfigureAwait(false)
        ?? throw new StorageException(StorageErrorKind.Transient, "DirectCloud folder move: the folder is not listed in its new parent.")
        {
            ItemId = DirectCloudIds.Folder(folder.Seq, folder.Node, folder.ParentNode, folder.Name),
            ProviderCode = "invalid.response",
        };

    /// <summary>Runs the second step of a two-step move; its failure is logged as leaving an intermediate state.</summary>
    private async Task SecondStepAsync(Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            DirectCloudLog.TwoStepMoveFailed(_logger, exception.Kind, exception);
            throw;
        }
    }

    private static string TemporaryName(string name) =>
        string.Create(CultureInfo.InvariantCulture, $"~drivio-move-{Guid.NewGuid():N}{(name.LastIndexOf('.') is var dot and > 0 ? name[dot..] : string.Empty)}");
}
