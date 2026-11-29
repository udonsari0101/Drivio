using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

internal sealed partial class GcsStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(item, nameof(item));
        GcsKeys.Validate(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        GcsSession session = RequireWritableSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        TransferPlan plan = await PlanTransferAsync(session, item, newParent, newName, options.Conflict, options.IfVersion, sourceGeneration: null, cancellationToken)
            .ConfigureAwait(false);
        return plan.Unchanged ? plan.Source : await MoveResolvedAsync(session, plan, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(item, nameof(item));
        GcsKeys.Validate(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        GcsSession session = RequireWritableSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        long? generation = null;
        if (session.Versioning && options.SourceRevisionId is { } revision)
        {
            if (GcsKeys.IsFolder(item))
            {
                throw StorageException.NotSupported("copying an earlier version of a folder");
            }

            generation = long.TryParse(revision, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long parsed)
                ? parsed
                : throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }

        TransferPlan plan = await PlanTransferAsync(session, item, newParent, newName, options.Conflict, ifVersion: null, generation, cancellationToken)
            .ConfigureAwait(false);
        if (plan.Unchanged)
        {
            // A copy onto the item itself: the name is taken by the source.
            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                    return plan.Source;
                case ConflictPolicy.Rename:
                    bool isFolder = GcsKeys.IsFolder(item);
                    string free = await FindFreeNameAsync(session, newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                    plan = plan with { Destination = GcsKeys.Child(newParent, free, isFolder), Unchanged = false, FailIfExists = true };
                    break;
                default:
                    throw StorageException.AlreadyExists(newParent, newName);
            }
        }

        return await CopyResolvedAsync(session, plan, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        GcsKeys.Validate(item, nameof(item));
        GcsSession session = RequireWritableSession();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (GcsKeys.IsRoot(item))
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("moving items to a trash");
        }

        if (!GcsKeys.IsFolder(item))
        {
            GcsVersion? version = null;
            if (options.IfVersion is { } expected)
            {
                version = GcsVersion.Parse(expected) ?? throw StorageException.Conflict(item, "the version no longer matches");
            }

            try
            {
                await DeleteObjectAsync(session, GcsKeys.ToName(item), item, version, generation: null, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
            {
                throw StorageException.Conflict(item, "the version no longer matches", exception);
            }

            await KeepFolderAsync(session, GcsKeys.ParentOf(item), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!options.Recursive)
        {
            if (await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) is null)
            {
                return;
            }

            if (await HasChildrenAsync(session, item, cancellationToken).ConfigureAwait(false))
            {
                throw StorageException.NotEmpty(item);
            }

            if (session.Hierarchical)
            {
                await DeleteFolderResourceAsync(session, GcsKeys.ToName(item), item, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeleteObjectAsync(session, GcsKeys.ToName(item), item, null, null, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await DeleteTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        }

        await KeepFolderAsync(session, GcsKeys.ParentOf(item), cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Planning

    /// <summary>A checked copy or move: source, destination and the preconditions of the destination.</summary>
    /// <param name="Source">The source item.</param>
    /// <param name="Destination">The destination handle.</param>
    /// <param name="SourceGeneration">The generation of the source object that was checked (files only).</param>
    /// <param name="RevisionGeneration">An earlier generation to copy instead of the live object; <c>null</c> for the live one.</param>
    /// <param name="Unchanged">The destination is the source itself.</param>
    /// <param name="FailIfExists">The service must refuse when a live object has the destination name.</param>
    internal sealed record TransferPlan(StorageItem Source, ItemId Destination, long? SourceGeneration, long? RevisionGeneration, bool Unchanged, bool FailIfExists);

    /// <summary>
    /// Checks a copy or move and resolves its destination: source and destination folder exist, the
    /// destination is not inside the source, the name is valid, and the conflict rule is applied.
    /// </summary>
    internal async Task<TransferPlan> PlanTransferAsync(
        GcsSession session,
        ItemId item,
        ItemId newParent,
        string newName,
        ConflictPolicy conflict,
        string? ifVersion,
        long? sourceGeneration,
        CancellationToken cancellationToken)
    {
        if (GcsKeys.IsRoot(item))
        {
            throw StorageException.AccessDenied("moving or copying the root folder", item);
        }

        if (!GcsKeys.IsFolder(newParent))
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        bool isFolder = GcsKeys.IsFolder(item);
        GcsKeys.CheckNewName(newParent, newName, isFolder);
        ItemId destination = GcsKeys.Child(newParent, newName, isFolder);
        if (isFolder && GcsKeys.IsSelfOrBelow(item, newParent))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
        }

        GcsObject? sourceObject = null;
        StorageItem source;
        if (isFolder)
        {
            source = await ProbeFolderAsync(session, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }
        else
        {
            sourceObject = await GetObjectAsync(session, item, cancellationToken, sourceGeneration).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            CheckVersion(item, sourceObject, ifVersion);
            source = FileItem(session, sourceObject, item);
        }

        if (destination == item && sourceGeneration is null)
        {
            return new TransferPlan(source, destination, sourceObject?.Generation, null, Unchanged: true, FailIfExists: false);
        }

        Task<bool> parentExists = FolderExistsAsync(session, newParent, cancellationToken);
        Task<StorageItem?> folderThere = ProbeFolderAsync(session, GcsKeys.Child(newParent, newName, isFolder: true), cancellationToken);
        Task<GcsObject?> fileThere = GetObjectAsync(session, GcsKeys.Child(newParent, newName, isFolder: false), cancellationToken);
        await Task.WhenAll(parentExists, folderThere, fileThere).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(newParent);
        }

        bool folderTaken = await folderThere.ConfigureAwait(false) is not null && GcsKeys.Child(newParent, newName, isFolder: true) != item;
        bool fileTaken = await fileThere.ConfigureAwait(false) is not null && GcsKeys.Child(newParent, newName, isFolder: false) != item;
        bool failIfExists = conflict != ConflictPolicy.Replace;
        if (folderTaken || fileTaken)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);

                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(session, newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                    destination = GcsKeys.Child(newParent, free, isFolder);
                    break;

                default:
                    if (isFolder || folderTaken)
                    {
                        // Replacing a folder, or replacing something with a folder, is not a replace.
                        throw StorageException.WrongItemType(
                            folderTaken ? GcsKeys.Child(newParent, newName, isFolder: true) : item,
                            isFolder ? ItemKind.File : ItemKind.Folder);
                    }

                    break;
            }
        }

        return new TransferPlan(source, destination, sourceObject?.Generation, sourceGeneration, Unchanged: false, failIfExists);
    }

    // ------------------------------------------------------------------------------------------------------
    // Execution

    internal async Task<StorageItem> MoveResolvedAsync(GcsSession session, TransferPlan plan, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        string sourceName = GcsKeys.ToName(item);
        string destinationName = GcsKeys.ToName(destination);

        if (!GcsKeys.IsFolder(item))
        {
            GcsObject moved;
            if (session.Hierarchical)
            {
                moved = await MoveObjectAsync(session, sourceName, destinationName, plan, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                moved = await RewriteAsync(session, sourceName, null, plan.SourceGeneration, destinationName, plan.FailIfExists, item, cancellationToken).ConfigureAwait(false);
                await DeleteObjectAsync(session, sourceName, item, null, plan.SourceGeneration, cancellationToken).ConfigureAwait(false);
                await KeepFolderAsync(session, GcsKeys.ParentOf(item), cancellationToken).ConfigureAwait(false);
            }

            return FileItem(session, moved, destination);
        }

        if (session.Hierarchical)
        {
            await RenameFolderAsync(session, sourceName, destinationName, item, cancellationToken).ConfigureAwait(false);
            return await ProbeFolderAsync(session, destination, cancellationToken).ConfigureAwait(false)
                ?? plan.Source with { Id = destination, ParentId = GcsKeys.ParentOf(destination), Name = GcsKeys.NameOf(destination) };
        }

        // A flat bucket: every object below the prefix is rewritten to the new prefix, then the originals go.
        List<GcsObject> objects = await CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        var copied = new ConcurrentBag<GcsObject>();
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = GcsConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                string target = destinationName + entry.Name![sourceName.Length..];
                await RewriteAsync(session, entry.Name, null, entry.Generation, target, failIfExists: false, item, token).ConfigureAwait(false);
                copied.Add(entry);
            }).ConfigureAwait(false);

        await Parallel.ForEachAsync(
            copied,
            new ParallelOptions { MaxDegreeOfParallelism = GcsConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) => await DeleteObjectAsync(session, entry.Name!, item, null, entry.Generation, token).ConfigureAwait(false)).ConfigureAwait(false);

        await KeepFolderAsync(session, GcsKeys.ParentOf(item), cancellationToken).ConfigureAwait(false);
        return plan.Source with
        {
            Id = destination,
            ParentId = GcsKeys.ParentOf(destination),
            Name = GcsKeys.NameOf(destination),
            Flags = plan.Source.Flags,
        };
    }

    internal async Task<StorageItem> CopyResolvedAsync(GcsSession session, TransferPlan plan, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        string sourceName = GcsKeys.ToName(item);
        string destinationName = GcsKeys.ToName(destination);

        if (!GcsKeys.IsFolder(item))
        {
            GcsObject copy = await RewriteAsync(
                session,
                sourceName,
                plan.RevisionGeneration,
                plan.SourceGeneration,
                destinationName,
                plan.FailIfExists,
                item,
                cancellationToken).ConfigureAwait(false);
            return FileItem(session, copy, destination);
        }

        if (session.Hierarchical)
        {
            // Folders first (empty ones would otherwise be lost), parents before children.
            await InsertFolderAsync(session, destination, cancellationToken).ConfigureAwait(false);
            List<GcsFolder> folders = await CollectFoldersAsync(session, sourceName, item, cancellationToken).ConfigureAwait(false);
            foreach (GcsFolder folder in folders.Where(entry => entry.Name is { } name && name != sourceName).OrderBy(entry => entry.Name, StringComparer.Ordinal))
            {
                ItemId target = GcsKeys.FromName(destinationName + folder.Name![sourceName.Length..], isFolder: true);
                await InsertFolderAsync(session, target, cancellationToken).ConfigureAwait(false);
            }
        }

        List<GcsObject> objects = await CollectTreeAsync(session, item, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = GcsConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
                await RewriteAsync(session, entry.Name!, null, entry.Generation, destinationName + entry.Name![sourceName.Length..], failIfExists: false, item, token).ConfigureAwait(false))
            .ConfigureAwait(false);

        if (!session.Hierarchical && objects.Count == 0)
        {
            await PutMarkerAsync(session, destination, null, failIfExists: false, cancellationToken).ConfigureAwait(false);
        }

        return await ProbeFolderAsync(session, destination, cancellationToken).ConfigureAwait(false)
            ?? StorageItem.Folder(destination, GcsKeys.NameOf(destination), GcsKeys.ParentOf(destination), Now());
    }

    // ------------------------------------------------------------------------------------------------------
    // Requests

    /// <summary>
    /// Copies an object on the server with <c>objects.rewrite</c>, calling again with the rewrite token until
    /// the service reports the copy done (large objects, other locations or storage classes take several calls).
    /// </summary>
    /// <param name="session">The connection.</param>
    /// <param name="sourceName">The source object.</param>
    /// <param name="sourceGeneration">A generation to copy instead of the live one; <c>null</c> for the live object.</param>
    /// <param name="ifSourceGeneration">Copy only when the live source still has this generation.</param>
    /// <param name="destinationName">The destination object.</param>
    /// <param name="failIfExists">Refuse when a live object has the destination name.</param>
    /// <param name="item">The item, for failures.</param>
    /// <param name="cancellationToken">Stops waiting; a rewrite in progress is abandoned (the service forgets its token after a week).</param>
    internal async Task<GcsObject> RewriteAsync(
        GcsSession session,
        string sourceName,
        long? sourceGeneration,
        long? ifSourceGeneration,
        string destinationName,
        bool failIfExists,
        ItemId item,
        CancellationToken cancellationToken)
    {
        GcsLog.Request(_logger, "Rewrite", sourceName + " -> " + destinationName);
        string path = session.ObjectPath(sourceName) + "/rewriteTo/" + session.ObjectPath(destinationName);
        string? token = null;
        while (true)
        {
            var query = new GcsQuery().Add("sourceGeneration", sourceGeneration);
            if (sourceGeneration is null)
            {
                query.Add("ifSourceGenerationMatch", ifSourceGeneration);
            }

            if (failIfExists)
            {
                query.Add("ifGenerationMatch", 0L);
            }

            query.Add("rewriteToken", token);
            Uri address = session.Client.Api(path, query);
            GcsRewriteResponse response;
            try
            {
                response = await session.Client.SendJsonAsync(
                    () => new HttpRequestMessage(HttpMethod.Post, address) { Content = new ByteArrayContent([]) },
                    GcsJsonContext.Default.GcsRewriteResponse,
                    new GcsRequest { Operation = "Copying an object", Item = item, Idempotent = true },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict && failIfExists)
            {
                // Either the source changed or the destination appeared; tell them apart.
                if (await GetObjectByNameAsync(session, destinationName, item, cancellationToken).ConfigureAwait(false) is not null)
                {
                    throw new StorageException(StorageErrorKind.AlreadyExists, "The destination name is taken.", exception) { ItemId = item, ProviderCode = exception.ProviderCode };
                }

                throw StorageException.Conflict(item, "the source changed", exception);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
            {
                throw StorageException.Conflict(item, "the source changed", exception);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
            {
                throw StorageException.NotFound(item, exception);
            }

            if (response.Done)
            {
                return response.Resource ?? throw new StorageException(StorageErrorKind.Transient, "The service finished a copy without describing it.") { ItemId = item };
            }

            if (string.IsNullOrEmpty(response.RewriteToken))
            {
                throw new StorageException(StorageErrorKind.Transient, "The service did not finish a copy and gave no token to continue it.") { ItemId = item };
            }

            GcsLog.RewriteProgress(_logger, sourceName, response.TotalBytesRewritten ?? 0, response.ObjectSize ?? 0);
            token = response.RewriteToken;
        }
    }

    /// <summary>Renames an object of a bucket with hierarchical namespace in one operation (<c>objects.move</c>).</summary>
    private async Task<GcsObject> MoveObjectAsync(GcsSession session, string sourceName, string destinationName, TransferPlan plan, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        var query = new GcsQuery().Add("ifSourceGenerationMatch", plan.SourceGeneration);
        if (plan.FailIfExists)
        {
            query.Add("ifGenerationMatch", 0L);
        }

        Uri address = session.Client.Api(session.ObjectPath(sourceName) + "/moveTo/o/" + GcsKeys.Escape(destinationName), query);
        GcsLog.Request(_logger, "Move", sourceName + " -> " + destinationName);
        try
        {
            return await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Post, address) { Content = new ByteArrayContent([]) },
                GcsJsonContext.Default.GcsObject,
                new GcsRequest { Operation = "Moving an object", Item = item, Idempotent = true },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            // Either the source changed or the destination appeared; tell them apart.
            if (plan.FailIfExists && await GetObjectByNameAsync(session, destinationName, item, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new StorageException(StorageErrorKind.AlreadyExists, "The destination name is taken.", exception) { ItemId = item, ProviderCode = exception.ProviderCode };
            }

            throw StorageException.Conflict(item, "the source changed", exception);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw StorageException.NotFound(item, exception);
        }
    }

    /// <summary>
    /// Renames a folder of a bucket with hierarchical namespace in one server-side operation and waits for the
    /// long-running operation to finish (the service cannot cancel it once started).
    /// </summary>
    private async Task RenameFolderAsync(GcsSession session, string sourceName, string destinationName, ItemId item, CancellationToken cancellationToken)
    {
        Uri address = session.Client.Api(session.FolderPath(sourceName) + "/renameTo/folders/" + GcsKeys.Escape(destinationName));
        GcsLog.Request(_logger, "Rename folder", sourceName + " -> " + destinationName);
        GcsOperation operation;
        try
        {
            operation = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Post, address) { Content = new ByteArrayContent([]) },
                GcsJsonContext.Default.GcsOperation,
                new GcsRequest { Operation = "Renaming a folder", Item = item },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw new StorageException(StorageErrorKind.AlreadyExists, "The destination folder exists.", exception) { ItemId = item, ProviderCode = exception.ProviderCode };
        }

        TimeSpan pause = _hooks?.OperationPoll ?? GcsConstants.FirstOperationPoll;
        while (!operation.Done)
        {
            string id = OperationId(operation.Name) ?? throw new StorageException(StorageErrorKind.Transient, "The service started a folder rename without naming the operation.") { ItemId = item };
            GcsLog.RenameRunning(_logger, sourceName, destinationName, ProgressOf(operation));
            await Task.Delay(pause, _clock, cancellationToken).ConfigureAwait(false);
            if (_hooks?.OperationPoll is null)
            {
                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, GcsConstants.MaxOperationPoll.Ticks));
            }

            operation = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(session.BucketPath + "/operations/" + GcsKeys.Escape(id))),
                GcsJsonContext.Default.GcsOperation,
                new GcsRequest { Operation = "Waiting for a folder rename", Item = item, Idempotent = true },
                cancellationToken).ConfigureAwait(false);
        }

        if (operation.Error is { } error)
        {
            throw OperationFailure(error, item);
        }
    }

    /// <summary>The id of an operation from its name <c>projects/_/buckets/{bucket}/operations/{id}</c>.</summary>
    internal static string? OperationId(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        int index = name.LastIndexOf("/operations/", StringComparison.Ordinal);
        string id = index < 0 ? name : name[(index + "/operations/".Length)..];
        return id.Length == 0 ? null : id;
    }

    private static int ProgressOf(GcsOperation operation)
    {
        if (operation.Metadata is { ValueKind: System.Text.Json.JsonValueKind.Object } metadata
            && metadata.TryGetProperty("commonMetadata", out System.Text.Json.JsonElement common)
            && common.ValueKind == System.Text.Json.JsonValueKind.Object
            && common.TryGetProperty("progressPercent", out System.Text.Json.JsonElement percent)
            && percent.TryGetInt32(out int value))
        {
            return value;
        }

        return -1;
    }

    /// <summary>Maps the status of a failed operation (codes of google.rpc.Code) onto the storage error taxonomy.</summary>
    internal static StorageException OperationFailure(GcsStatus error, ItemId item)
    {
        StorageErrorKind kind = error.Code switch
        {
            3 => StorageErrorKind.InvalidName,
            4 => StorageErrorKind.Timeout,
            5 => StorageErrorKind.NotFound,
            6 => StorageErrorKind.AlreadyExists,
            7 => StorageErrorKind.AccessDenied,
            8 => StorageErrorKind.Throttled,
            9 or 10 => StorageErrorKind.Conflict,
            14 => StorageErrorKind.Transient,
            16 => StorageErrorKind.AuthenticationRequired,
            _ => StorageErrorKind.Unknown,
        };

        return new StorageException(kind, "The folder rename failed.")
        {
            ItemId = item,
            ProviderCode = "operation/" + error.Code.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ProviderMessage = error.Message,
        };
    }

    /// <summary>Deletes one object (or one generation of it); an object that does not exist counts as deleted.</summary>
    internal async Task DeleteObjectAsync(GcsSession session, string name, ItemId item, GcsVersion? ifVersion, long? generation, CancellationToken cancellationToken)
    {
        var query = new GcsQuery();
        if (ifVersion is { } version)
        {
            version.AddPreconditions(query);
        }
        else if (generation is { } match)
        {
            query.Add("ifGenerationMatch", match);
        }

        GcsLog.Request(_logger, "Delete", name);
        using HttpResponseMessage response = await session.Client.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, session.Client.Api(session.ObjectPath(name), query)),
            new GcsRequest { Operation = "Deleting an object", Item = item, Idempotent = true, Accept = [404] },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an empty folder resource of a bucket with hierarchical namespace; a folder that is gone counts as deleted.</summary>
    private async Task DeleteFolderResourceAsync(GcsSession session, string name, ItemId item, CancellationToken cancellationToken)
    {
        GcsLog.Request(_logger, "Delete folder", name);
        try
        {
            using HttpResponseMessage response = await session.Client.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Delete, session.Client.Api(session.FolderPath(name))),
                new GcsRequest { Operation = "Deleting a folder", Item = item, Idempotent = true, Accept = [404] },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.Conflict)
        {
            throw StorageException.NotEmpty(item);
        }
    }

    /// <summary>Deletes a folder with everything below it: the objects (several at a time), then - in a bucket with hierarchical namespace - the folders, deepest first.</summary>
    private async Task DeleteTreeAsync(GcsSession session, ItemId folder, CancellationToken cancellationToken)
    {
        List<GcsObject> objects = await CollectTreeAsync(session, folder, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            objects,
            new ParallelOptions { MaxDegreeOfParallelism = GcsConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) => await DeleteObjectAsync(session, entry.Name!, folder, null, null, token).ConfigureAwait(false)).ConfigureAwait(false);

        if (!session.Hierarchical)
        {
            return;
        }

        string prefix = GcsKeys.ToName(folder);
        List<GcsFolder> folders = await CollectFoldersAsync(session, prefix, folder, cancellationToken).ConfigureAwait(false);
        foreach (GcsFolder entry in folders.OrderByDescending(entry => entry.Name!.Count(c => c == '/')).ThenByDescending(entry => entry.Name, StringComparer.Ordinal))
        {
            await DeleteFolderResourceAsync(session, entry.Name!, folder, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every live object whose name starts with a folder's prefix (its marker included), in name order.</summary>
    internal async IAsyncEnumerable<GcsObject> EnumerateTreeAsync(GcsSession session, ItemId folder, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string prefix = GcsKeys.ToName(folder);
        string? token = null;
        do
        {
            string? current = token;
            GcsObjectList page = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(
                    session.ObjectsPath,
                    new GcsQuery().Add("prefix", prefix.Length == 0 ? null : prefix).Add("maxResults", GcsConstants.MaxListResults).Add("pageToken", current))),
                GcsJsonContext.Default.GcsObjectList,
                new GcsRequest { Operation = "Listing a folder tree", Item = folder, Idempotent = true },
                cancellationToken).ConfigureAwait(false);

            foreach (GcsObject entry in page.Items ?? [])
            {
                if (entry.Name is { } name && name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    yield return entry;
                }
            }

            token = string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
        }
        while (token is not null);
    }

    internal async Task<List<GcsObject>> CollectTreeAsync(GcsSession session, ItemId folder, CancellationToken cancellationToken)
    {
        var objects = new List<GcsObject>();
        await foreach (GcsObject entry in EnumerateTreeAsync(session, folder, cancellationToken).ConfigureAwait(false))
        {
            objects.Add(entry);
        }

        return objects;
    }

    /// <summary>Every folder resource whose name starts with a prefix (the folder itself included).</summary>
    private async Task<List<GcsFolder>> CollectFoldersAsync(GcsSession session, string prefix, ItemId item, CancellationToken cancellationToken)
    {
        var folders = new List<GcsFolder>();
        string? token = null;
        do
        {
            string? current = token;
            GcsFolderList page = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(
                    session.FoldersPath,
                    new GcsQuery().Add("prefix", prefix.Length == 0 ? null : prefix).Add("maxResults", GcsConstants.MaxListResults).Add("pageToken", current))),
                GcsJsonContext.Default.GcsFolderList,
                new GcsRequest { Operation = "Listing folders", Item = item, Idempotent = true },
                cancellationToken).ConfigureAwait(false);
            folders.AddRange((page.Items ?? []).Where(entry => entry.Name is { } name && name.StartsWith(prefix, StringComparison.Ordinal)));
            token = string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
        }
        while (token is not null);

        return folders;
    }
}
