using System.Collections.Concurrent;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Blob;

internal sealed partial class BlobStorageProvider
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
        TransferPlan plan = await PlanTransferAsync(client, item, newParent, newName, options.Conflict, options.IfVersion, sourceVersionId: null, cancellationToken)
            .ConfigureAwait(false);
        if (plan.Unchanged)
        {
            return plan.Source;
        }

        StorageItem copied = await CopyResolvedAsync(client, plan, cancellationToken).ConfigureAwait(false);
        await DeleteSourceAsync(client, plan, cancellationToken).ConfigureAwait(false);
        await KeepFolderAsync(client, AzurePaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
        return copied with { ModifiedUtc = plan.Source.ModifiedUtc ?? copied.ModifiedUtc };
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
        string? versionId = Versioning ? options.SourceRevisionId : null;
        if (versionId is not null && AzurePaths.IsFolder(item))
        {
            throw StorageException.NotSupported("copying an earlier version of a folder");
        }

        TransferPlan plan = await PlanTransferAsync(client, item, newParent, newName, options.Conflict, ifVersion: null, versionId, cancellationToken)
            .ConfigureAwait(false);
        if (plan.Unchanged)
        {
            // A copy onto the item itself: the name is taken by the source.
            switch (options.Conflict)
            {
                case ConflictPolicy.Replace:
                    return plan.Source;
                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(newParent, newName, AzurePaths.IsFolder(item), cancellationToken).ConfigureAwait(false);
                    plan = plan with { Destination = AzurePaths.Child(newParent, free, AzurePaths.IsFolder(item)), Unchanged = false };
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
            if (location.Path.Length == 0)
            {
                return;
            }

            await DeleteBlobAsync(client, location.Container!, location.Path, item, options.IfVersion, cancellationToken).ConfigureAwait(false);
            await KeepFolderAsync(client, AzurePaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (location.IsContainerRoot)
        {
            if (!options.Recursive && await HasChildrenAsync(client, location, cancellationToken).ConfigureAwait(false))
            {
                throw StorageException.NotEmpty(item);
            }

            try
            {
                await client.SendForHeadersAsync(
                    new AzureRequest(HttpMethod.Delete, location.Container).WithQuery("restype", "container"),
                    AzureOperation.Delete,
                    item,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AzureRequestException exception) when (exception.Status == 404)
            {
                // Already gone.
            }

            return;
        }

        if (!options.Recursive)
        {
            if (await HasChildrenAsync(client, location, cancellationToken).ConfigureAwait(false))
            {
                throw StorageException.NotEmpty(item);
            }

            await DeleteMarkersAsync(client, location, item, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            List<BlobEntry> blobs = await CollectTreeAsync(client, location.Container!, location.Path, item, cancellationToken).ConfigureAwait(false);
            await Parallel.ForEachAsync(
                blobs,
                new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
                async (blob, token) => await DeleteBlobAsync(client, location.Container!, blob.Name, item, null, token).ConfigureAwait(false)).ConfigureAwait(false);
            await DeleteMarkersAsync(client, location, item, cancellationToken).ConfigureAwait(false);
        }

        await KeepFolderAsync(client, AzurePaths.ParentOf(item), cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Planning

    /// <summary>A checked copy or move: source, destination and the source's state.</summary>
    internal sealed record TransferPlan(StorageItem Source, ItemId Destination, string? SourceETag, string? SourceVersionId, bool Unchanged);

    /// <summary>
    /// Checks a copy or move and resolves its destination: source and destination folder exist, the
    /// destination is not inside the source, the name is valid, and the conflict rule is applied.
    /// </summary>
    private async Task<TransferPlan> PlanTransferAsync(
        AzureClient client,
        ItemId item,
        ItemId newParent,
        string newName,
        ConflictPolicy conflict,
        string? ifVersion,
        string? sourceVersionId,
        CancellationToken cancellationToken)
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
        if (isFolder && AzurePaths.IsSelfOrBelow(item, newParent, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved or copied into itself");
        }

        StorageItem source;
        string? etag = null;
        if (isFolder)
        {
            source = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }
        else
        {
            AzureLocation location = Paths.Locate(item);
            AzureHeaders head = await HeadBlobAsync(client, location.Container ?? string.Empty, location.Path, sourceVersionId, item, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            CheckVersion(item, head.ETag, ifVersion);
            etag = head.ETag;
            source = FileItem(head, item);
        }

        if (destination == item && sourceVersionId is null)
        {
            return new TransferPlan(source, destination, etag, sourceVersionId, Unchanged: true);
        }

        Task<bool> parentExists = FolderExistsAsync(client, newParent, cancellationToken);
        Task<StorageItem?> taken = TryGetChildAsync(newParent, newName, cancellationToken).AsTask();
        await Task.WhenAll(parentExists, taken).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(newParent);
        }

        StorageItem? existing = await taken.ConfigureAwait(false);
        if (existing is not null && existing.Id != item)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);

                case ConflictPolicy.Rename:
                    string free = await FindFreeNameAsync(newParent, newName, isFolder, cancellationToken).ConfigureAwait(false);
                    destination = AzurePaths.Child(newParent, free, isFolder);
                    break;

                default:
                    if (isFolder || existing.IsFolder)
                    {
                        // Replacing a folder, or replacing something with a folder, is not a replace.
                        throw StorageException.WrongItemType(existing.IsFolder ? existing.Id : item, isFolder ? ItemKind.File : ItemKind.Folder);
                    }

                    break;
            }
        }

        return new TransferPlan(source, destination, etag, sourceVersionId, Unchanged: false);
    }

    // ------------------------------------------------------------------------------------------------------
    // Execution

    private async Task<StorageItem> CopyResolvedAsync(AzureClient client, TransferPlan plan, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        ItemId destination = plan.Destination;
        AzureLocation from = Paths.Locate(item);
        AzureLocation to = Paths.Locate(destination);
        if (!from.IsFolder)
        {
            AzureHeaders headers = await CopyBlobAsync(client, from.Container!, from.Path, plan.SourceVersionId, plan.SourceETag, to.Container!, to.Path, destination, cancellationToken)
                .ConfigureAwait(false);
            return plan.Source with
            {
                Id = destination,
                ParentId = AzurePaths.ParentOf(destination),
                Name = AzurePaths.NameOf(destination),
                Version = headers.ETag ?? plan.Source.Version,
                ContentVersion = headers.ETag ?? plan.Source.ContentVersion,
            };
        }

        if (to.IsContainerRoot)
        {
            await CreateContainerAsync(client, destination, to.Container!, cancellationToken).ConfigureAwait(false);
        }

        List<BlobEntry> blobs = await CollectTreeAsync(client, from.Container!, from.Path, item, cancellationToken).ConfigureAwait(false);

        // A container needs no marker: the source folder's own marker is not copied into a new container.
        IEnumerable<BlobEntry> copied = to.IsContainerRoot ? blobs.Where(blob => blob.Name.Length > from.Path.Length) : blobs;
        await Parallel.ForEachAsync(
            copied,
            new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (blob, token) =>
            {
                string target = to.Path + blob.Name[from.Path.Length..];
                await CopyBlobAsync(client, from.Container!, blob.Name, null, blob.ETag, to.Container!, target, destination, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        // A folder that was empty or kept by a marker of the other convention gets a marker of its own.
        if (!to.IsContainerRoot && !blobs.Exists(blob => blob.Name.Length == from.Path.Length))
        {
            await PutMarkerAsync(client, to, plan.Source.ModifiedUtc, onlyIfAbsent: false, destination, cancellationToken).ConfigureAwait(false);
        }

        return StorageItem.Folder(destination, AzurePaths.NameOf(destination), AzurePaths.ParentOf(destination), plan.Source.ModifiedUtc ?? Now());
    }

    private async Task DeleteSourceAsync(AzureClient client, TransferPlan plan, CancellationToken cancellationToken)
    {
        ItemId item = plan.Source.Id;
        AzureLocation from = Paths.Locate(item);
        if (!from.IsFolder)
        {
            await DeleteBlobAsync(client, from.Container!, from.Path, item, plan.SourceETag, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (from.IsContainerRoot)
        {
            await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Delete, from.Container).WithQuery("restype", "container"),
                AzureOperation.Move,
                item,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        List<BlobEntry> blobs = await CollectTreeAsync(client, from.Container!, from.Path, item, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            blobs,
            new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (blob, token) => await DeleteBlobAsync(client, from.Container!, blob.Name, item, null, token).ConfigureAwait(false)).ConfigureAwait(false);
        await DeleteMarkersAsync(client, from, item, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a blob on the server (Copy Blob): the copy is synchronous when the service finishes it at once,
    /// otherwise the destination's copy status is watched until it succeeded.
    /// </summary>
    internal async Task<AzureHeaders> CopyBlobAsync(
        AzureClient client,
        string sourceContainer,
        string sourcePath,
        string? sourceVersionId,
        string? sourceETag,
        string container,
        string path,
        ItemId destination,
        CancellationToken cancellationToken)
    {
        Uri source = client.BuildUri(
            sourceContainer,
            sourcePath,
            sourceVersionId is null ? null : [new KeyValuePair<string, string>("versionid", sourceVersionId)]);
        AzureRequest request = new AzureRequest(HttpMethod.Put, container, path)
            .WithHeader("x-ms-copy-source", source.AbsoluteUri)
            .WithHeader("x-ms-source-if-match", sourceETag is null ? null : AzureValues.QuoteETag(sourceETag));
        AzureHeaders headers;
        try
        {
            headers = await client.SendForHeadersAsync(request, AzureOperation.Copy, destination, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.ErrorCode is "CannotVerifyCopySource" or "BlobNotFound" && exception.Status == 404)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The source of the copy no longer exists.", exception) { ProviderCode = exception.ProviderCode };
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ContainerNotFound")
        {
            throw StorageException.NotFound(AzurePaths.ParentOf(destination) ?? AzurePaths.RootId, exception);
        }

        if (string.Equals(headers["x-ms-copy-status"], "pending", StringComparison.OrdinalIgnoreCase))
        {
            string? copyId = headers["x-ms-copy-id"];
            headers = await WaitForCopyAsync(
                client,
                async token => await HeadBlobAsync(client, container, path, null, destination, token).ConfigureAwait(false) ?? throw StorageException.NotFound(destination),
                copyId,
                destination,
                cancellationToken).ConfigureAwait(false);
        }

        return headers;
    }

    /// <summary>Deletes a blob with its snapshots; a blob that is already gone is fine.</summary>
    internal async Task DeleteBlobAsync(AzureClient client, string container, string path, ItemId item, string? ifVersion, CancellationToken cancellationToken)
    {
        AzureRequest request = new AzureRequest(HttpMethod.Delete, container, path).WithHeader("x-ms-delete-snapshots", "include");
        request.IfMatch = ifVersion is null ? null : AzureValues.QuoteETag(ifVersion);
        try
        {
            await client.SendForHeadersAsync(request, AzureOperation.Delete, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            // Already gone.
        }
        catch (AzureRequestException exception) when (exception.IsConditionFailure)
        {
            throw StorageException.Conflict(item, "the version no longer matches", exception);
        }
    }

    /// <summary>Deletes the markers of a folder in both conventions (<c>folder/</c> and a <c>folder</c> blob with the directory metadata).</summary>
    private async Task DeleteMarkersAsync(AzureClient client, AzureLocation folder, ItemId item, CancellationToken cancellationToken)
    {
        await DeleteBlobAsync(client, folder.Container!, folder.Path, item, null, cancellationToken).ConfigureAwait(false);
        AzureHeaders? other = await HeadBlobAsync(client, folder.Container!, folder.TrimmedPath, null, item, cancellationToken).ConfigureAwait(false);
        if (other is not null && IsFolderMarker(other.Metadata))
        {
            await DeleteBlobAsync(client, folder.Container!, folder.TrimmedPath, item, other.ETag, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether anything lives below a folder other than its own marker.</summary>
    private static async Task<bool> HasChildrenAsync(AzureClient client, AzureLocation folder, CancellationToken cancellationToken)
    {
        (XDocument document, _) = await client.SendForXmlAsync(
            new AzureRequest(HttpMethod.Get, folder.Container)
                .WithQuery("restype", "container").WithQuery("comp", "list")
                .WithQuery("prefix", folder.Path.Length == 0 ? null : folder.Path).WithQuery("maxresults", "2"),
            AzureOperation.Delete,
            null,
            cancellationToken).ConfigureAwait(false);
        return AzureXml.ParseBlobs(document).Entries.Any(entry => entry.Blob is { } blob && !string.Equals(blob.Name, folder.Path, StringComparison.Ordinal));
    }

    /// <summary>Every blob below a prefix (markers included), following all pages.</summary>
    internal static async Task<List<BlobEntry>> CollectTreeAsync(AzureClient client, string container, string prefix, ItemId item, CancellationToken cancellationToken)
    {
        var blobs = new List<BlobEntry>();
        string? marker = null;
        do
        {
            (XDocument document, _) = await client.SendForXmlAsync(
                new AzureRequest(HttpMethod.Get, container)
                    .WithQuery("restype", "container").WithQuery("comp", "list")
                    .WithQuery("prefix", prefix.Length == 0 ? null : prefix)
                    .WithQuery("maxresults", AzureConstants.MaxListResults.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithQuery("marker", marker),
                AzureOperation.List,
                item,
                cancellationToken).ConfigureAwait(false);
            (List<BlobListEntry> entries, string? next) = AzureXml.ParseBlobs(document);
            blobs.AddRange(entries.Where(entry => entry.Blob is not null).Select(entry => entry.Blob!));
            marker = next;
        }
        while (marker is not null);

        return blobs;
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
        if (totalLength > AzureConstants.MaxBlobSize)
        {
            throw StorageException.TooLarge(totalLength, AzureConstants.MaxBlobSize);
        }

        BlobTarget resolved = await ResolveUploadTargetAsync(client, target, options, cancellationToken).ConfigureAwait(false);
        var state = new BlobUploadState
        {
            Account = client.Settings.Account,
            Container = resolved.Container,
            Path = resolved.Path,
            Id = resolved.Id.Value,
            Session = BlockIds.NewSession(),
            PartSize = ChooseBlockSize(totalLength),
            TotalLength = totalLength,
            IfMatch = resolved.IfMatch,
            IfNoneMatch = resolved.IfNoneMatch,
            IsReplace = resolved.IsReplace,
            ContentType = options.ContentType,
            ModifiedUtc = options.ModifiedUtc,
            Created = Now(),
        };
        return new BlobUploadSession(this, client, state);
    }

    /// <inheritdoc />
    public override async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        BlobUploadState? state = BlobUploadState.TryParse(resumeToken);
        if (state is null
            || !string.Equals(state.Account, client.Settings.Account, StringComparison.Ordinal)
            || (Paths.FixedContainer is { } container && !string.Equals(container, state.Container, StringComparison.Ordinal)))
        {
            return null;
        }

        var session = new BlobUploadSession(this, client, state);
        try
        {
            if (!await session.ReattachAsync(cancellationToken).ConfigureAwait(false))
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return session;
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.SessionExpired or StorageErrorKind.NotFound)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }
}
