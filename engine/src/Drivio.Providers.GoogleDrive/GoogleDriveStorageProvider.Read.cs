using System.Net;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

internal sealed partial class GoogleDriveStorageProvider
{
    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken)
    {
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        if (!DriveHandle.TryParse(id, out DriveHandle handle))
        {
            return null;
        }

        if (handle.IsVirtual)
        {
            return id == connection.Root.Id ? VirtualRootItem(connection.Root) : null;
        }

        DriveFile? file = await Api.TryGetFileAsync(handle.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed)
        {
            return null;
        }

        if (handle.Kind == DriveHandleKind.Shortcut || file.IsShortcut)
        {
            return await ResolveShortcutAsync(file, null, cancellationToken).ConfigureAwait(false);
        }

        return Map(file);
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        if (!DriveHandle.TryParse(folder, out DriveHandle handle))
        {
            return null;
        }

        if (handle.Kind == DriveHandleKind.SharedDrivesRoot)
        {
            return folder == connection.Root.Id ? await FindSharedDriveAsync(name, cancellationToken).ConfigureAwait(false) : null;
        }

        if (handle.Kind == DriveHandleKind.SharedWithMeRoot && folder != connection.Root.Id)
        {
            return null;
        }

        List<DriveFile> matches = await FindChildrenAsync(handle, name, cancellationToken).ConfigureAwait(false);
        DriveFile? best = PickMostRecent(matches);
        return best is null ? null : Map(best, folder);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= ListOptions.Default;
        DriveHandle handle = DriveHandle.Parse(folder);
        int pageSize = Math.Clamp(options.PageSize ?? DriveLimits.MaxPageSize, 1, DriveLimits.MaxPageSize);
        string? token = options.ContinuationToken;

        if (handle.IsVirtual)
        {
            if (folder != connection.Root.Id)
            {
                throw StorageException.NotFound(folder);
            }

            if (handle.Kind == DriveHandleKind.SharedDrivesRoot)
            {
                do
                {
                    SharedDriveList drives = await ListDrivesPageAsync(null, Math.Min(pageSize, DriveLimits.MaxDrivePageSize), token, cancellationToken).ConfigureAwait(false);
                    var items = new List<StorageItem>();
                    foreach (SharedDrive drive in drives.Drives ?? [])
                    {
                        if (DriveHandle.IsValidFileId(drive.Id))
                        {
                            Api.RememberDrive(drive.Id!, drive.Id);
                            items.Add(DriveItemMapper.ToItem(drive, folder, Endpoints.WebBase));
                        }
                    }

                    token = drives.NextPageToken;
                    yield return new ItemPage(items, token);
                }
                while (token is not null);

                yield break;
            }
        }

        string query = handle.Kind == DriveHandleKind.SharedWithMeRoot
            ? DriveSearch.And(DriveSearch.SharedWithMe, DriveSearch.NotTrashed, options.FoldersOnly ? DriveSearch.FoldersAndShortcuts : null)
            : DriveSearch.And(DriveSearch.InParents(handle.ContentId), DriveSearch.NotTrashed, options.FoldersOnly ? DriveSearch.FoldersAndShortcuts : null);
        string? folderId = handle.IsVirtual ? null : handle.ContentId;
        bool first = token is null;
        do
        {
            DriveFileList list = await ListPageAsync(query, folderId, pageSize, token, folder, cancellationToken).ConfigureAwait(false);
            var items = new List<StorageItem>(list.Files?.Count ?? 0);
            foreach (DriveFile file in list.Files ?? [])
            {
                if (file.Id is null || file.IsTrashed)
                {
                    continue;
                }

                StorageItem item = Map(file, folder);
                if (options.FoldersOnly && item.Kind != ItemKind.Folder)
                {
                    continue;
                }

                items.Add(item);
            }

            token = list.NextPageToken;
            if (first && token is null && (list.Files is null || list.Files.Count == 0) && folderId is not null)
            {
                // An empty answer is also what a missing folder or a file gives: tell them apart.
                await EnsureFolderAsync(handle, folder, cancellationToken).ConfigureAwait(false);
            }

            first = false;
            yield return new ItemPage(items, token);
        }
        while (token is not null);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is { } wanted)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(wanted, nameof(length));
        }

        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        DriveHandle handle = DriveHandle.Parse(file);
        if (handle.IsVirtual)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (IsDeleted(handle.FileId))
        {
            throw StorageException.NotFound(file);
        }

        if (options?.ExportMimeType is { Length: > 0 } exportType)
        {
            return await ExportAsync(handle, file, exportType, offset, length, cancellationToken).ConfigureAwait(false);
        }

        if (length == 0)
        {
            return new MemoryStream([], writable: false);
        }

        string contentId = handle.ContentId;
        Uri address = Api.Api(
            "files/" + contentId,
            new DriveQueryString().Add("alt", "media").Add("supportsAllDrives", true));
        HttpResponseMessage response;
        try
        {
            response = await Api.OpenMediaAsync(address, offset, length, "Reading file content", contentId, anonymous: false, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotSupported or StorageErrorKind.AccessDenied or StorageErrorKind.Unknown)
        {
            throw await DiagnoseReadFailureAsync(handle, file, exception, cancellationToken).ConfigureAwait(false);
        }

        return await WrapDownloadAsync(response, offset, length, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>Turns a ranged answer into the stream of the wanted bytes.</summary>
    internal static async Task<Stream> WrapDownloadAsync(HttpResponseMessage response, long offset, long? length, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return new MemoryStream([], writable: false);
        }

        long skip = 0;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            long from = response.Content.Headers.ContentRange?.From ?? offset;
            skip = Math.Max(0, offset - from);
        }
        else if (offset > 0)
        {
            // The service ignored the range: skip to the offset.
            skip = offset;
        }

        return await DriveDownloadStream.CreateAsync(response, skip, length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists one page of files.list.</summary>
    internal async Task<DriveFileList> ListPageAsync(string query, string? folderId, int pageSize, string? token, ItemId? folder, CancellationToken cancellationToken)
    {
        string? corpusDrive = folderId is null && Root.Kind != DriveRootKind.SharedWithMe ? Root.DriveId : null;
        try
        {
            return await Api.ListFilesAsync(query, folderId, corpusDrive, pageSize, token, DriveFields.FileList, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (token is not null && DriveErrors.IsInvalidPageToken(exception))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The listing can no longer be continued from this token; start again from the first page.", exception)
            {
                ItemId = folder,
                ProviderCode = exception.ProviderCode,
            };
        }
    }

    private Task<SharedDriveList> ListDrivesPageAsync(string? query, int pageSize, string? token, CancellationToken cancellationToken) =>
        Api.ListDrivesAsync(query, pageSize, token, cancellationToken);

    /// <summary>Every live child of a folder with exactly this name (Drive's own name search is only a pre-filter).</summary>
    internal async Task<List<DriveFile>> FindChildrenAsync(DriveHandle folder, string name, CancellationToken cancellationToken)
    {
        string query = folder.Kind == DriveHandleKind.SharedWithMeRoot
            ? DriveSearch.And(DriveSearch.SharedWithMe, DriveSearch.NameIs(name), DriveSearch.NotTrashed)
            : DriveSearch.And(DriveSearch.InParents(folder.ContentId), DriveSearch.NameIs(name), DriveSearch.NotTrashed);
        string? folderId = folder.IsVirtual ? null : folder.ContentId;
        var matches = new List<DriveFile>();
        string? token = null;
        do
        {
            DriveFileList list = await ListPageAsync(query, folderId, 100, token, null, cancellationToken).ConfigureAwait(false);
            foreach (DriveFile file in list.Files ?? [])
            {
                if (file.Id is not null && !file.IsTrashed && string.Equals(file.Name, name, StringComparison.Ordinal))
                {
                    matches.Add(file);
                }
            }

            token = list.NextPageToken;
        }
        while (token is not null);

        return matches;
    }

    /// <summary>Of several items with one name, the most recently modified (the contract's deterministic choice).</summary>
    internal static DriveFile? PickMostRecent(List<DriveFile> matches) =>
        matches
            .OrderByDescending(file => file.ModifiedTime ?? DateTimeOffset.MinValue)
            .ThenBy(file => file.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    private async Task<StorageItem?> FindSharedDriveAsync(string name, CancellationToken cancellationToken)
    {
        string? token = null;
        do
        {
            SharedDriveList drives = await ListDrivesPageAsync(DriveSearch.NameIs(name), DriveLimits.MaxDrivePageSize, token, cancellationToken).ConfigureAwait(false);
            foreach (SharedDrive drive in drives.Drives ?? [])
            {
                if (DriveHandle.IsValidFileId(drive.Id) && string.Equals(drive.Name, name, StringComparison.Ordinal))
                {
                    Api.RememberDrive(drive.Id!, drive.Id);
                    return DriveItemMapper.ToItem(drive, DriveHandle.SharedDrivesRoot, Endpoints.WebBase);
                }
            }

            token = drives.NextPageToken;
        }
        while (token is not null);

        return null;
    }

    /// <summary>Fails as "not found" or "wrong item type" unless the handle names a live folder.</summary>
    private async Task EnsureFolderAsync(DriveHandle handle, ItemId id, CancellationToken cancellationToken)
    {
        DriveFile? file = await Api.TryGetFileAsync(handle.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed || (handle.Kind == DriveHandleKind.Shortcut && IsDeleted(handle.FileId)))
        {
            throw StorageException.NotFound(id);
        }

        if (!file.IsFolder)
        {
            throw StorageException.WrongItemType(id, ItemKind.Folder);
        }
    }

    /// <summary>Resolves a shortcut into the item it shows: the target's facts under the shortcut's handle and name.</summary>
    internal async Task<StorageItem> ResolveShortcutAsync(DriveFile shortcut, ItemId? parent, CancellationToken cancellationToken)
    {
        if (shortcut.ShortcutDetails?.TargetId is not { } targetId || !DriveHandle.IsValidFileId(targetId))
        {
            return Map(shortcut, parent);
        }

        DriveFile? target = await Api.TryGetFileAsync(targetId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (target is null || target.IsTrashed)
        {
            StorageItem broken = Map(shortcut, parent);
            return broken with
            {
                Kind = ItemKind.Link,
                TargetId = DriveHandle.ForFile(targetId),
                Flags = broken.Flags | ItemFlags.BrokenLink,
                ExportFormats = [],
            };
        }

        return DriveItemMapper.ToShortcutItem(shortcut, target, parent, Exports);
    }

    /// <summary>Explains a refused download: gone, a folder, a native document without export format, or the original failure.</summary>
    private async Task<StorageException> DiagnoseReadFailureAsync(DriveHandle handle, ItemId id, StorageException failure, CancellationToken cancellationToken)
    {
        DriveFile? item = await Api.TryGetFileAsync(handle.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (item is null || item.IsTrashed)
        {
            return StorageException.NotFound(id, failure);
        }

        if (item.IsFolder)
        {
            return StorageException.WrongItemType(id, ItemKind.File);
        }

        if (DriveMimeTypes.IsNativeDocument(item.MimeType))
        {
            return new StorageException(StorageErrorKind.NotSupported, "A native document has no content of its own; read it through one of its export formats.", failure)
            {
                ItemId = id,
                ProviderCode = failure.ProviderCode,
            };
        }

        return failure;
    }

    /// <summary>Reads a native document exported to a format; large documents go through their export link.</summary>
    private async Task<Stream> ExportAsync(DriveHandle handle, ItemId id, string mimeType, long offset, long? length, CancellationToken cancellationToken)
    {
        if (offset != 0 || length is not null)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Exported documents are read from the start to the end; ranges are not available.") { ItemId = id };
        }

        string contentId = handle.ContentId;
        Uri address = Api.Api("files/" + contentId + "/export", new DriveQueryString().Add("mimeType", mimeType));
        HttpResponseMessage response;
        try
        {
            response = await Api.OpenMediaAsync(address, 0, null, "Exporting a document", contentId, anonymous: false, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.TooLarge)
        {
            GoogleDriveLog.ExportLinkFallback(Logger);
            DriveFile file = await Api.GetFileAsync(contentId, "id,mimeType,exportLinks,trashed", cancellationToken).ConfigureAwait(false);
            if (file.ExportLinks is null || !file.ExportLinks.TryGetValue(mimeType, out string? link) || !Uri.TryCreate(link, UriKind.Absolute, out Uri? linkUri))
            {
                throw new StorageException(StorageErrorKind.NotSupported, "The document cannot be exported to this format.", exception) { ItemId = id };
            }

            response = await Api.OpenMediaAsync(linkUri, 0, null, "Exporting a document", contentId, anonymous: !Endpoints.IsTrustedHost(linkUri), cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind is StorageErrorKind.Unknown or StorageErrorKind.AccessDenied or StorageErrorKind.NotSupported)
        {
            StorageException diagnosed = await DiagnoseReadFailureAsync(handle, id, exception, cancellationToken).ConfigureAwait(false);
            if (diagnosed.Kind is StorageErrorKind.NotFound or StorageErrorKind.WrongItemType)
            {
                throw diagnosed;
            }

            throw new StorageException(StorageErrorKind.NotSupported, "The document cannot be exported to this format.", exception)
            {
                ItemId = id,
                ProviderCode = exception.ProviderCode,
                ProviderMessage = exception.ProviderMessage,
            };
        }

        return await WrapDownloadAsync(response, 0, null, cancellationToken).ConfigureAwait(false);
    }
}
