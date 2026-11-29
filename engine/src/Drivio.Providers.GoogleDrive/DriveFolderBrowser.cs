using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// The remote folder browser of the add / edit form: one tab per folder source (My Drive, shared with me,
/// shared drives), the sub-folders of a folder (folder shortcuts included, resolved to their target), and
/// pasted folder links.
/// </summary>
internal static class DriveFolderBrowser
{
    private const int PageSize = 200;

    public static async Task<RemoteFolderPage> BrowseAsync(DriveApi api, RemoteFolderRequest request, CancellationToken cancellationToken)
    {
        string source = request.Source;
        if (request.Folder is { } folder)
        {
            if (!DriveHandle.IsValidFileId(folder.Id))
            {
                throw StorageException.NotFound(new ItemId(folder.Id));
            }

            if (DriveLinks.TryGetResourceKey(folder.WebUrl) is { } key)
            {
                api.AddResourceKey(folder.Id, key);
            }

            if (folder.ContainerId is { } container && DriveHandle.IsValidFileId(container))
            {
                api.RememberDrive(folder.Id, container);
            }

            DriveFileList children = await api.ListFilesAsync(
                DriveSearch.And(DriveSearch.InParents(folder.Id), DriveSearch.NotTrashed, DriveSearch.FoldersAndShortcuts),
                folder.Id,
                null,
                PageSize,
                request.ContinuationToken,
                DriveFields.FileList,
                cancellationToken).ConfigureAwait(false);
            if (request.ContinuationToken is null && children.Files is null or { Count: 0 })
            {
                DriveFile? self = await api.TryGetFileAsync(folder.Id, DriveFields.File, cancellationToken).ConfigureAwait(false);
                if (self is null || self.IsTrashed)
                {
                    throw StorageException.NotFound(new ItemId(folder.Id));
                }
            }

            return new RemoteFolderPage(Entries(children, source), children.NextPageToken);
        }

        switch (source)
        {
            case SubKindKeys.MyDrive:
            {
                DriveFile root = await api.GetFileAsync("root", "id,driveId", cancellationToken).ConfigureAwait(false);
                DriveFileList list = await api.ListFilesAsync(
                    DriveSearch.And(DriveSearch.InParents(root.Id!), DriveSearch.NotTrashed, DriveSearch.FoldersAndShortcuts),
                    root.Id,
                    null,
                    PageSize,
                    request.ContinuationToken,
                    DriveFields.FileList,
                    cancellationToken).ConfigureAwait(false);
                return new RemoteFolderPage(Entries(list, source), list.NextPageToken);
            }

            case SubKindKeys.SharedWithMe:
            {
                DriveFileList list = await api.ListFilesAsync(
                    DriveSearch.And(DriveSearch.SharedWithMe, DriveSearch.NotTrashed, DriveSearch.FoldersAndShortcuts),
                    null,
                    null,
                    PageSize,
                    request.ContinuationToken,
                    DriveFields.FileList,
                    cancellationToken).ConfigureAwait(false);
                return new RemoteFolderPage(Entries(list, source), list.NextPageToken);
            }

            case SubKindKeys.SharedDrives:
            {
                SharedDriveList drives = await api.ListDrivesAsync(null, DriveLimits.MaxDrivePageSize, request.ContinuationToken, cancellationToken).ConfigureAwait(false);
                var entries = new List<RemoteFolderEntry>();
                foreach (SharedDrive drive in drives.Drives ?? [])
                {
                    if (!DriveHandle.IsValidFileId(drive.Id))
                    {
                        continue;
                    }

                    entries.Add(new RemoteFolderEntry
                    {
                        Link = new RemoteFolderLink
                        {
                            Id = drive.Id!,
                            Name = drive.Name ?? drive.Id!,
                            Source = SubKindKeys.SharedDrives,
                            ContainerId = drive.Id,
                            WebUrl = new Uri(api.Endpoints.WebBase, "drive/folders/" + drive.Id).AbsoluteUri,
                        },
                        ModifiedUtc = drive.CreatedTime?.ToUniversalTime(),
                    });
                }

                return new RemoteFolderPage(entries, drives.NextPageToken);
            }

            case SubKindKeys.SharedLink or SubKindKeys.Computers:
                // These tabs take a pasted link; there is nothing to list at their top.
                return RemoteFolderPage.Empty;

            default:
                throw StorageException.NotSupported("the folder source " + source);
        }
    }

    public static async Task<RemoteFolderLink> ResolveAsync(DriveApi api, DriveLinkTarget target, string pasted, string fieldKey, CancellationToken cancellationToken)
    {
        if (target.ResourceKey is { Length: > 0 } key && DriveHandle.IsValidFileId(key))
        {
            api.AddResourceKey(target.Id, key);
        }

        DriveFile? file = await api.TryGetFileAsync(target.Id, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The linked folder does not exist or cannot be opened with the signed-in account.")
            {
                ItemId = DriveHandle.ForFile(target.Id),
                SettingKey = fieldKey,
            };
        }

        if (file.IsShortcut && file.ShortcutDetails is { TargetId: { } shortcutTarget, TargetMimeType: DriveMimeTypes.Folder })
        {
            file = await api.TryGetFileAsync(shortcutTarget, DriveFields.File, cancellationToken).ConfigureAwait(false)
                ?? throw new StorageException(StorageErrorKind.NotFound, "The linked shortcut points to a folder that no longer exists.") { SettingKey = fieldKey };
        }

        if (!file.IsFolder)
        {
            throw StorageException.InvalidConfiguration(fieldKey, "the link opens a file, not a folder");
        }

        string source = SubKindKeys.SharedLink;
        if (file.DriveId is not null)
        {
            source = SubKindKeys.SharedDrives;
        }
        else if (file.OwnedByMe == true && file.Parents is null or { Count: 0 })
        {
            // A folder of the account without a place in My Drive: the top folder of a backed-up computer.
            DriveFile? root = await api.TryGetFileAsync("root", "id", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(root?.Id, file.Id, StringComparison.Ordinal))
            {
                source = SubKindKeys.Computers;
            }
        }

        string? web = target.ResourceKey is not null && Uri.TryCreate(pasted.Trim(), UriKind.Absolute, out Uri? pastedUri)
            ? pastedUri.AbsoluteUri
            : file.WebViewLink ?? new Uri(api.Endpoints.WebBase, "drive/folders/" + file.Id).AbsoluteUri;
        return new RemoteFolderLink
        {
            Id = file.Id!,
            Name = file.Name ?? file.Id!,
            Source = source,
            ContainerId = file.DriveId,
            WebUrl = web,
        };
    }

    private static List<RemoteFolderEntry> Entries(DriveFileList list, string source)
    {
        var entries = new List<RemoteFolderEntry>();
        foreach (DriveFile file in list.Files ?? [])
        {
            if (file.Id is null || file.IsTrashed)
            {
                continue;
            }

            string id = file.Id;
            if (file.IsShortcut)
            {
                if (file.ShortcutDetails is not { TargetId: { } target, TargetMimeType: DriveMimeTypes.Folder } || !DriveHandle.IsValidFileId(target))
                {
                    continue;
                }

                id = target;
            }
            else if (!file.IsFolder)
            {
                continue;
            }

            entries.Add(new RemoteFolderEntry
            {
                Link = new RemoteFolderLink
                {
                    Id = id,
                    Name = file.Name ?? id,
                    Source = source,
                    ContainerId = file.DriveId,
                    WebUrl = file.WebViewLink,
                },
                Owner = file.Owners is { Count: > 0 } owners ? owners[0].DisplayName ?? owners[0].EmailAddress : null,
                ModifiedUtc = file.ModifiedTime?.ToUniversalTime(),
                CanEnter = file.Capabilities?.CanListChildren != false,
                CanSelect = true,
            });
        }

        return entries;
    }
}
