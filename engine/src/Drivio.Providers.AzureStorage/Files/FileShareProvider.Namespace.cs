using System.Globalization;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Files;

internal sealed partial class FileShareProvider
{
    /// <inheritdoc />
    public override async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        CheckId(item, nameof(item));
        CheckId(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        TransferPlan plan = await PlanTransferAsync(client, item, newParent, newName, options.Conflict, cancellationToken).ConfigureAwait(false);
        if (plan.Unchanged)
        {
            return plan.Source;
        }

        AzureLocation from = Paths.Locate(item);
        AzureLocation to = Paths.Locate(plan.Destination);
        bool isFolder = AzurePaths.IsFolder(item);
        if (!from.IsContainerRoot && !to.IsContainerRoot && string.Equals(from.Container, to.Container, StringComparison.Ordinal))
        {
            // Inside one share: one rename, which also replaces a file when asked to.
            AzureHeaders headers;
            try
            {
                headers = await RenameAsync(client, from, to, isFolder, replace: plan.Replaces, item, AzureOperation.Move, cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
            {
                throw StorageException.AlreadyExists(newParent, newName, exception);
            }
            catch (AzureRequestException exception) when (exception.ErrorCode == "ParentNotFound")
            {
                throw StorageException.NotFound(newParent, exception);
            }

            return plan.Source with
            {
                Id = plan.Destination,
                ParentId = AzurePaths.ParentOf(plan.Destination),
                Name = AzurePaths.NameOf(plan.Destination),
                Version = headers.ETag ?? plan.Source.Version,
                ContentVersion = isFolder ? null : headers.ETag ?? plan.Source.ContentVersion,
            };
        }

        // Between shares (or a whole share): a copy, then the source is deleted.
        StorageItem copied = await CopyResolvedAsync(client, plan, cancellationToken).ConfigureAwait(false);
        await DeleteTreeAsync(client, item, from, cancellationToken).ConfigureAwait(false);
        return copied;
    }

    /// <inheritdoc />
    public override async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        CheckId(item, nameof(item));
        CheckId(newParent, nameof(newParent));
        ArgumentException.ThrowIfNullOrEmpty(newName);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        TransferPlan plan = await PlanTransferAsync(client, item, newParent, newName, options.Conflict, cancellationToken).ConfigureAwait(false);

        // A copy onto the item itself, also under another letter case: the name is taken by the source.
        if (plan.Unchanged || string.Equals(plan.Destination.Value, item.Value, StringComparison.OrdinalIgnoreCase))
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                    return plan.Source;
                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(newParent, newName, AzurePaths.IsFolder(item), cancellationToken).ConfigureAwait(false);
                    plan = plan with { Destination = AzurePaths.Child(newParent, free, AzurePaths.IsFolder(item)), Unchanged = false, Replaces = false };
                    break;
                default:
                    throw StorageException.AlreadyExists(newParent, newName);
            }
        }

        return await CopyResolvedAsync(client, plan, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        CheckId(item, nameof(item));
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (AzurePaths.IsRoot(item))
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("moving items to a trash");
        }

        AzureLocation location = Paths.Locate(item);
        if (!location.IsFolder)
        {
            if (location.Path.Length > 0)
            {
                await DeleteFileAsync(client, location, item, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (location.IsContainerRoot)
        {
            if (!options.Recursive && await HasEntriesAsync(client, location, item, cancellationToken).ConfigureAwait(false))
            {
                throw StorageException.NotEmpty(item);
            }

            await DeleteShareAsync(client, location.Container!, item, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (options.Recursive)
        {
            await DeleteTreeAsync(client, item, location, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await client.SendForHeadersAsync(DirectoryRequest(HttpMethod.Delete, location), AzureOperation.Delete, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            // Already gone.
        }
        catch (AzureRequestException exception) when (exception.Kind == StorageErrorKind.NotEmpty)
        {
            throw StorageException.NotEmpty(item);
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Planning

    /// <summary>A checked copy or move: source, destination and whether an existing file there is replaced.</summary>
    internal sealed record TransferPlan(StorageItem Source, ItemId Destination, bool Replaces, bool Unchanged);

    private async Task<TransferPlan> PlanTransferAsync(AzureClient client, ItemId item, ItemId newParent, string newName, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        if (AzurePaths.IsRoot(item))
        {
            throw StorageException.AccessDenied("moving or copying the root folder", item);
        }

        if (!AzurePaths.IsFolder(newParent))
        {
            throw StorageException.WrongItemType(newParent, ItemKind.Folder);
        }

        bool isFolder = AzurePaths.IsFolder(item);
        Paths.CheckNewName(newParent, newName, isFolder);
        ItemId destination = AzurePaths.Child(newParent, newName, isFolder);
        if (isFolder && AzurePaths.IsSelfOrBelow(item, newParent, StringComparison.OrdinalIgnoreCase))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
        }

        StorageItem source = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (destination == item)
        {
            return new TransferPlan(source, destination, Replaces: false, Unchanged: true);
        }

        Task<bool> parentExists = DirectoryExistsAsync(client, newParent, cancellationToken);
        Task<StorageItem?> taken = TryGetChildAsync(newParent, newName, cancellationToken).AsTask();
        await Task.WhenAll(parentExists, taken).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(newParent);
        }

        StorageItem? existing = await taken.ConfigureAwait(false);

        // A change of letter case only: the name the share matches is the item itself.
        if (existing is null || string.Equals(existing.Id.Value, item.Value, StringComparison.OrdinalIgnoreCase))
        {
            return new TransferPlan(source, destination, Replaces: false, Unchanged: false);
        }

        switch (conflict)
        {
            case ConflictPolicy.Fail:
                throw StorageException.AlreadyExists(newParent, newName);

            case ConflictPolicy.Rename:
                string free = await FindFreeNameAsync(newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                return new TransferPlan(source, AzurePaths.Child(newParent, free, isFolder), Replaces: false, Unchanged: false);

            default:
                if (isFolder || existing.IsFolder)
                {
                    // Replacing a folder, or replacing something with a folder, is not a replace.
                    throw StorageException.WrongItemType(existing.IsFolder ? existing.Id : item, isFolder ? ItemKind.File : ItemKind.Folder);
                }

                return new TransferPlan(source, AzurePaths.Child(newParent, existing.Name, isFolder: false), Replaces: true, Unchanged: false);
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Copies and trees

    private async Task<StorageItem> CopyResolvedAsync(AzureClient client, TransferPlan plan, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        AzureLocation from = Paths.Locate(item);
        AzureLocation to = Paths.Locate(destination);
        if (!from.IsFolder)
        {
            AzureHeaders headers = await CopyFileAsync(client, from, to, destination, cancellationToken).ConfigureAwait(false);
            return plan.Source with
            {
                Id = destination,
                ParentId = AzurePaths.ParentOf(destination),
                Name = AzurePaths.NameOf(destination),
                Version = headers.ETag ?? plan.Source.Version,
                ContentVersion = headers.ETag ?? plan.Source.ContentVersion,
            };
        }

        await CopyTreeAsync(client, item, from, destination, to, plan.Source, cancellationToken).ConfigureAwait(false);
        return await TryGetItemAsync(destination, cancellationToken).ConfigureAwait(false)
            ?? StorageItem.Folder(destination, AzurePaths.NameOf(destination), AzurePaths.ParentOf(destination), Now());
    }

    /// <summary>Creates the destination directory (or share) and copies everything below the source into it, level by level.</summary>
    private async Task CopyTreeAsync(AzureClient client, ItemId source, AzureLocation from, ItemId destination, AzureLocation to, StorageItem sourceItem, CancellationToken cancellationToken)
    {
        if (to.IsContainerRoot)
        {
            try
            {
                await client.SendForHeadersAsync(new AzureRequest(HttpMethod.Put, to.Container).WithQuery("restype", "share"), AzureOperation.Copy, destination, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.ErrorCode == "ShareAlreadyExists")
            {
                throw StorageException.AlreadyExists(AzurePaths.RootId, to.Container!, exception);
            }
        }
        else
        {
            AzureRequest create = DirectoryRequest(HttpMethod.Put, to)
                .WithHeader("x-ms-file-last-write-time", sourceItem.ModifiedUtc is { } modified ? AzureValues.FormatIsoTime(modified) : "now")
                .WithHeader("x-ms-file-creation-time", sourceItem.CreatedUtc is { } created ? AzureValues.FormatIsoTime(created) : "now");
            await client.SendForHeadersAsync(create, AzureOperation.Copy, destination, cancellationToken).ConfigureAwait(false);
        }

        List<FileEntry> entries = await CollectEntriesAsync(client, from, source, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            entries.Where(entry => !entry.IsDirectory),
            new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                ItemId target = AzurePaths.Child(destination, entry.Name, isFolder: false);
                await CopyFileAsync(client, Paths.Locate(AzurePaths.Child(source, entry.Name, isFolder: false)), Paths.Locate(target), target, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        foreach (FileEntry directory in entries.Where(entry => entry.IsDirectory))
        {
            ItemId childSource = AzurePaths.Child(source, directory.Name, isFolder: true);
            ItemId childTarget = AzurePaths.Child(destination, directory.Name, isFolder: true);
            await CopyTreeAsync(client, childSource, Paths.Locate(childSource), childTarget, Paths.Locate(childTarget), EntryItem(directory, source), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Copies a file on the server (Copy File), keeping its times: synchronous when the service finishes the
    /// copy at once, otherwise the destination's copy status is watched until it succeeded.
    /// </summary>
    private async Task<AzureHeaders> CopyFileAsync(AzureClient client, AzureLocation from, AzureLocation to, ItemId destination, CancellationToken cancellationToken)
    {
        Uri source = client.BuildUri(from.Container, from.TrimmedPath);
        AzureRequest request = FileRequest(HttpMethod.Put, to)
            .WithHeader("x-ms-copy-source", source.AbsoluteUri)
            .WithHeader("x-ms-source-allow-trailing-dot", "true")
            .WithHeader("x-ms-file-last-write-time", "source")
            .WithHeader("x-ms-file-creation-time", "source");
        AzureHeaders headers;
        try
        {
            headers = await client.SendForHeadersAsync(request, AzureOperation.Copy, destination, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ParentNotFound")
        {
            throw StorageException.NotFound(AzurePaths.ParentOf(destination) ?? AzurePaths.RootId, exception);
        }

        if (string.Equals(headers["x-ms-copy-status"], "pending", StringComparison.OrdinalIgnoreCase))
        {
            headers = await WaitForCopyAsync(
                client,
                async token => await HeadFileAsync(client, to, destination, token).ConfigureAwait(false) ?? throw StorageException.NotFound(destination),
                headers["x-ms-copy-id"],
                destination,
                cancellationToken).ConfigureAwait(false);
        }

        return headers;
    }

    /// <summary>Deletes a file, or a directory with everything below it (files first, then the directories bottom-up), or a whole share.</summary>
    private async Task DeleteTreeAsync(AzureClient client, ItemId item, AzureLocation location, CancellationToken cancellationToken)
    {
        if (!location.IsFolder)
        {
            await DeleteFileAsync(client, location, item, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (location.IsContainerRoot)
        {
            await DeleteShareAsync(client, location.Container!, item, cancellationToken).ConfigureAwait(false);
            return;
        }

        List<FileEntry> entries;
        try
        {
            entries = await CollectEntriesAsync(client, location, item, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            return;
        }

        await Parallel.ForEachAsync(
            entries.Where(entry => !entry.IsDirectory),
            new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                ItemId child = AzurePaths.Child(item, entry.Name, isFolder: false);
                await DeleteFileAsync(client, Paths.Locate(child), child, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        foreach (FileEntry directory in entries.Where(entry => entry.IsDirectory))
        {
            ItemId child = AzurePaths.Child(item, directory.Name, isFolder: true);
            await DeleteTreeAsync(client, child, Paths.Locate(child), cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await client.SendForHeadersAsync(DirectoryRequest(HttpMethod.Delete, location), AzureOperation.Delete, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            // Already gone.
        }
    }

    private static async Task DeleteShareAsync(AzureClient client, string share, ItemId item, CancellationToken cancellationToken)
    {
        try
        {
            await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Delete, share).WithQuery("restype", "share").WithHeader("x-ms-delete-snapshots", "include"),
                AzureOperation.Delete,
                item,
                cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            // Already gone.
        }
    }

    /// <summary>Whether a directory (or share) has any entry.</summary>
    private static async Task<bool> HasEntriesAsync(AzureClient client, AzureLocation directory, ItemId item, CancellationToken cancellationToken)
    {
        (XDocument document, _) = await client.SendForXmlAsync(
            DirectoryRequest(HttpMethod.Get, directory).WithQuery("comp", "list").WithQuery("maxresults", "1"),
            AzureOperation.Delete,
            item,
            cancellationToken).ConfigureAwait(false);
        return AzureXml.ParseFiles(document).Entries.Count > 0;
    }

    /// <summary>Every entry of a directory, following all pages.</summary>
    private static async Task<List<FileEntry>> CollectEntriesAsync(AzureClient client, AzureLocation directory, ItemId item, CancellationToken cancellationToken)
    {
        var entries = new List<FileEntry>();
        string? marker = null;
        do
        {
            XDocument document;
            try
            {
                (document, _) = await client.SendForXmlAsync(
                    DirectoryRequest(HttpMethod.Get, directory)
                        .WithQuery("comp", "list")
                        .WithQuery("marker", marker)
                        .WithQuery("maxresults", AzureConstants.MaxListResults.ToString(CultureInfo.InvariantCulture))
                        .WithQuery("include", "Timestamps,ETag,Attributes")
                        .WithHeader("x-ms-file-extended-info", "true"),
                    AzureOperation.List,
                    item,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Status == 404)
            {
                throw StorageException.NotFound(item, exception);
            }

            (List<FileEntry> page, string? next) = AzureXml.ParseFiles(document);
            entries.AddRange(page.Where(entry => AzurePaths.IsListableName(entry.Name)));
            marker = next;
        }
        while (marker is not null);

        return entries;
    }

    // ------------------------------------------------------------------------------------------------------
    // Upload sessions

    /// <inheritdoc />
    public override async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "The length must not be negative.");
        }

        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (totalLength > AzureConstants.MaxShareFileSize)
        {
            throw StorageException.TooLarge(totalLength, AzureConstants.MaxShareFileSize);
        }

        FileTarget resolved = await ResolveUploadTargetAsync(client, target, options, cancellationToken).ConfigureAwait(false);
        string temporary = TemporaryName();
        ItemId temporaryId = AzurePaths.Child(AzurePaths.ParentOf(resolved.Id)!.Value, temporary, isFolder: false);
        await CreateFileAsync(client, Paths.Locate(temporaryId), totalLength ?? 0, options.ContentType, options.ModifiedUtc, options.CreatedUtc, resolved.Id, cancellationToken)
            .ConfigureAwait(false);
        var state = new FileUploadState
        {
            Account = client.Settings.Account,
            Id = resolved.Id.Value,
            Temporary = temporaryId.Value,
            Replace = resolved.Replace,
            PartSize = PartSizeOfSessions,
            TotalLength = totalLength,
        };
        return new FileUploadSession(this, client, state, resolved, knownLength: totalLength ?? 0);
    }

    /// <inheritdoc />
    public override async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        FileUploadState? state = FileUploadState.TryParse(resumeToken);
        if (state is null || !string.Equals(state.Account, client.Settings.Account, StringComparison.Ordinal))
        {
            return null;
        }

        ItemId id = new(state.Id);
        ItemId temporary = new(state.Temporary);
        if (AzurePaths.IsFolder(id) || AzurePaths.ParentOf(id) != AzurePaths.ParentOf(temporary))
        {
            return null;
        }

        AzureHeaders? head = await HeadFileAsync(client, Paths.Locate(temporary), temporary, cancellationToken).ConfigureAwait(false);
        if (head is null)
        {
            return null;
        }

        var target = new FileTarget(id, Paths.Locate(AzurePaths.ParentOf(id)!.Value), AzurePaths.NameOf(id), state.Replace);
        var session = new FileUploadSession(this, client, state, target, knownLength: head.ContentLength ?? 0);
        try
        {
            await session.QueryCommittedAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }
}
