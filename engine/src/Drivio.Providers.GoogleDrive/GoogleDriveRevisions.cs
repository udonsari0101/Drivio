using System.Net;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>
/// The version history of Drive files (<c>revisions.list</c>, <c>revisions.get?alt=media</c>,
/// <c>revisions.delete</c>). Drive has no roll-back call: a version is made current again by uploading its
/// content as the newest version, so the history keeps the later versions. Versions marked "keep forever" are
/// reported as pinned. Native documents list their versions and can download them through their export
/// links; they can neither be rolled back nor deleted.
/// </summary>
internal sealed class GoogleDriveRevisions : IRevisionOperations
{
    private const RevisionActions FileActions = RevisionActions.Delete | RevisionActions.DeleteAll | RevisionActions.Restore | RevisionActions.Download;

    private readonly GoogleDriveStorageProvider _owner;

    public GoogleDriveRevisions(GoogleDriveStorageProvider owner) => _owner = owner;

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = FileActions,
        DownloadNameTemplate = "{name} ({date}){ext}",
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        DriveFile file = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        if (file.IsFolder)
        {
            throw StorageException.NotSupported("versions of folders");
        }

        bool native = DriveMimeTypes.IsNativeDocument(file.MimeType);

        // Drive lists the history oldest first; the contract wants newest first, so the whole history is read.
        var revisions = new List<DriveRevision>();
        string? token = null;
        do
        {
            DriveRevisionList page = await _owner.Api.SendJsonAsync(
                new DriveRequest
                {
                    Method = HttpMethod.Get,
                    Uri = _owner.Api.Api(
                        "files/" + file.Id + "/revisions",
                        new DriveQueryString().Add("pageSize", DriveLimits.MaxPageSize).Add("pageToken", token).Add("fields", DriveFields.RevisionList)),
                    Operation = "Listing versions",
                    FileIds = [file.Id!],
                    Item = item,
                    Idempotent = true,
                },
                DriveJsonContext.Default.DriveRevisionList,
                cancellationToken).ConfigureAwait(false);
            revisions.AddRange(page.Revisions ?? []);
            token = page.NextPageToken;
        }
        while (token is not null);

        string? head = file.HeadRevisionId ?? (revisions.Count > 0 ? revisions[^1].Id : null);
        var result = new List<Revision>(revisions.Count);
        for (int index = revisions.Count - 1; index >= 0; index--)
        {
            DriveRevision revision = revisions[index];
            if (revision.Id is null)
            {
                continue;
            }

            bool current = string.Equals(revision.Id, head, StringComparison.Ordinal);
            RevisionActions actions = native
                ? (revision.ExportLinks is { Count: > 0 } ? RevisionActions.Download : RevisionActions.None)
                : current
                    ? RevisionActions.Download
                    : RevisionActions.Download | RevisionActions.Restore | (revisions.Count > 1 ? RevisionActions.Delete : RevisionActions.None);
            result.Add(new Revision
            {
                Id = revision.Id,
                ModifiedUtc = revision.ModifiedTime?.ToUniversalTime(),
                Size = native ? null : revision.Size,
                Version = revision.Md5Checksum,
                Author = revision.LastModifyingUser?.DisplayName ?? revision.LastModifyingUser?.EmailAddress,
                Label = revision.OriginalFilename,
                State = current ? RevisionState.Current : RevisionState.None,
                Actions = actions,
                IsPinned = revision.KeepForever == true,
            });
        }

        _ = continuationToken;
        yield return new RevisionPage(result, null);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        DriveFile file = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        string fileId = file.Id!;
        if (DriveMimeTypes.IsNativeDocument(file.MimeType))
        {
            if (offset != 0 || length is not null)
            {
                throw new StorageException(StorageErrorKind.NotSupported, "Versions of native documents are exported as a whole.") { ItemId = item };
            }

            DriveRevision revision = await GetRevisionAsync(fileId, item, revisionId, cancellationToken).ConfigureAwait(false);
            string? link = PickExportLink(revision, file.MimeType);
            if (link is null || !Uri.TryCreate(link, UriKind.Absolute, out Uri? address))
            {
                throw new StorageException(StorageErrorKind.NotSupported, "This version cannot be exported.") { ItemId = item };
            }

            HttpResponseMessage exported = await _owner.Api.OpenMediaAsync(address, 0, null, "Exporting a version", fileId, !_owner.Endpoints.IsTrustedHost(address), cancellationToken).ConfigureAwait(false);
            return await GoogleDriveStorageProvider.WrapDownloadAsync(exported, 0, null, cancellationToken).ConfigureAwait(false);
        }

        if (!DriveHandle.IsValidFileId(revisionId))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }

        if (length == 0)
        {
            return new MemoryStream([], writable: false);
        }

        Uri media = _owner.Api.Api("files/" + fileId + "/revisions/" + revisionId, new DriveQueryString().Add("alt", "media"));
        HttpResponseMessage response = await _owner.Api.OpenMediaAsync(media, offset, length, "Reading a version", fileId, anonymous: false, cancellationToken).ConfigureAwait(false);
        return await GoogleDriveStorageProvider.WrapDownloadAsync(response, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        DriveFile file = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        if (DriveMimeTypes.IsNativeDocument(file.MimeType))
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Versions of native documents are restored in the browser.") { ItemId = item };
        }

        if (string.Equals(file.HeadRevisionId, revisionId, StringComparison.Ordinal))
        {
            return _owner.Map(file);
        }

        DriveRevision revision = await GetRevisionAsync(file.Id!, item, revisionId, cancellationToken).ConfigureAwait(false);
        long length = revision.Size ?? throw new StorageException(StorageErrorKind.NotSupported, "The version has no content of its own.") { ItemId = item };
        Stream content = await OpenRevisionReadAsync(item, revisionId, 0, null, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            // The newest version gets the old content; the file keeps its id, name and place.
            return await _owner.UploadAsync(UploadTarget.Replace(DriveHandle.ForFile(file.Id!)), content, length, null, null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        _ = _owner.Root;
        cancellationToken.ThrowIfCancellationRequested();
        DriveFile file = await GetFileAsync(item, cancellationToken).ConfigureAwait(false);
        if (DriveMimeTypes.IsNativeDocument(file.MimeType))
        {
            throw StorageException.NotSupported("deleting versions of native documents");
        }

        if (string.Equals(file.HeadRevisionId, revisionId, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        if (!DriveHandle.IsValidFileId(revisionId))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }

        await _owner.Api.SendAsync(
            new DriveRequest
            {
                Method = HttpMethod.Delete,
                Uri = _owner.Api.Api("files/" + file.Id + "/revisions/" + revisionId),
                Operation = "Deleting a version",
                FileIds = [file.Id!],
                Item = item,
                Idempotent = true,
            },
            notFoundIsSuccess: false,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        var earlier = new List<string>();
        await foreach (RevisionPage page in ListRevisionsAsync(item, null, cancellationToken).ConfigureAwait(false))
        {
            earlier.AddRange(page.Revisions.Where(revision => !revision.IsCurrent && revision.Actions.HasFlag(RevisionActions.Delete)).Select(revision => revision.Id));
        }

        foreach (string revisionId in earlier)
        {
            try
            {
                await DeleteRevisionAsync(item, revisionId, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && exception.ItemId == item)
            {
                // Pruned by the service meanwhile.
            }
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported("version action " + actionKey));

    /// <summary>revisions.get of one version's metadata.</summary>
    internal async Task<DriveRevision> GetRevisionAsync(string fileId, ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        if (!DriveHandle.IsValidFileId(revisionId))
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }

        var request = new DriveRequest
        {
            Method = HttpMethod.Get,
            Uri = _owner.Api.Api("files/" + fileId + "/revisions/" + revisionId, new DriveQueryString().Add("fields", DriveFields.Revision)),
            Operation = "Reading a version",
            FileIds = [fileId],
            Item = item,
            Idempotent = true,
            Accept = [404],
        };
        using HttpResponseMessage response = await _owner.Api.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        }

        return await DriveApi.ReadJsonAsync(response, DriveJsonContext.Default.DriveRevision, request.Operation, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DriveFile> GetFileAsync(ItemId item, CancellationToken cancellationToken)
    {
        DriveHandle handle = DriveHandle.Parse(item);
        if (handle.IsVirtual)
        {
            throw StorageException.NotSupported("versions of folders");
        }

        DriveFile? file = await _owner.Api.TryGetFileAsync(handle.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed || _owner.IsDeleted(handle.FileId))
        {
            throw StorageException.NotFound(item);
        }

        return file;
    }

    private string? PickExportLink(DriveRevision revision, string? documentType)
    {
        if (revision.ExportLinks is not { Count: > 0 } links)
        {
            return null;
        }

        foreach (ExportFormat format in _owner.Exports.For(documentType))
        {
            if (links.TryGetValue(format.MimeType, out string? link))
            {
                return link;
            }
        }

        return links.Values.First();
    }
}
