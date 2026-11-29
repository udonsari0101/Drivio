using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;

namespace Drivio.Providers.OpenDrive.Features;

/// <summary>
/// The versions of files, on accounts that keep them (<c>FVersioning</c> above 0): <c>file/fileversions.json</c>
/// by the file's group id, the content of a version through <c>download/file.json</c> with the version's own
/// file id, and <c>file/removefileversion.json</c> (API guide 4.3, 4.18).
/// </summary>
/// <remarks>
/// The actions are list, download and delete. There is no roll-back: the checklist row of the service states
/// "no roll back", and the version history keeps that shape although the current API guide also documents
/// <c>file/restoreversion.json</c>. The current version cannot be deleted through the history.
/// </remarks>
internal sealed class OpenDriveRevisions : IRevisionOperations
{
    private static readonly RevisionSupport Supported = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Delete | RevisionActions.Download,
    };

    private readonly OpenDriveStorageProvider _provider;

    public OpenDriveRevisions(OpenDriveStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support => Supported;

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        string fileId = RequireFile(item);
        OdFile current = await api.FileInfoAsync(fileId, item, cancellationToken).ConfigureAwait(false) is { Trashed: not > 0 } live
            ? live
            : throw StorageException.NotFound(item);
        if (continuationToken is not null)
        {
            // The history comes in one page.
            yield break;
        }

        var revisions = new List<Revision>();
        if (current.GroupId != 0)
        {
            IReadOnlyList<OdVersion> versions = await api.FileVersionsAsync(current.GroupId, item, cancellationToken).ConfigureAwait(false);
            foreach (OdVersion version in versions)
            {
                if (version.DeletedAt is > 0)
                {
                    continue;
                }

                bool isCurrent = string.Equals(version.FileId, fileId, StringComparison.Ordinal);
                revisions.Add(new Revision
                {
                    Id = version.FileId,
                    ModifiedUtc = JsonFields.UnixTime(version.Modified) ?? JsonFields.UnixTime(version.Uploaded),
                    Size = version.Size,
                    Version = version.Version,
                    Label = version.Version,
                    Author = version.Owner,
                    State = isCurrent ? RevisionState.Current : RevisionState.None,
                    Actions = isCurrent ? RevisionActions.Download : RevisionActions.Download | RevisionActions.Delete,
                });
            }
        }

        if (!revisions.Exists(revision => revision.IsCurrent))
        {
            revisions.Insert(0, new Revision
            {
                Id = current.Id,
                ModifiedUtc = JsonFields.UnixTime(current.Modified),
                Size = current.Size,
                Version = current.Version,
                Label = current.Version,
                Author = current.Owner,
                State = RevisionState.Current,
                Actions = RevisionActions.Download,
            });
        }

        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        _ = RequireFile(item);
        return await _provider.OpenReadAsync(OpenDriveIds.File(revisionId), offset, length, null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken) =>
        Task.FromException<StorageItem>(StorageException.NotSupported("rolling back to an earlier version"));

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        OpenDriveApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        string fileId = RequireFile(item);
        if (string.Equals(revisionId, fileId, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await api.RemoveFileVersionAsync(revisionId, item, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("deleting all earlier versions"));

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported(actionKey));

    private static string RequireFile(ItemId item) =>
        OpenDriveIds.Parse(item) switch
        {
            (OpenDriveItemType.File, string id) => id,
            (OpenDriveItemType.Folder, _) => throw StorageException.NotSupported("versions of folders"),
            _ => throw StorageException.NotFound(item),
        };
}
