using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;

namespace Drivio.Providers.Dropbox.Features;

/// <summary>
/// The version history of files (<c>files/list_revisions</c>, <c>files/restore</c>, downloads of
/// <c>rev:</c> paths). The service lists at most one hundred versions of a file, newest first, and keeps no
/// history for folders. Single versions cannot be deleted through the API; restoring writes the old content
/// as a new version on top.
/// </summary>
internal sealed class DropboxRevisions : IRevisionOperations
{
    private readonly DropboxStorageProvider _provider;
    private readonly bool _canRestore;

    public DropboxRevisions(DropboxStorageProvider provider, bool canRestore)
    {
        _provider = provider;
        _canRestore = canRestore;
        Support = new RevisionSupport
        {
            Files = true,
            Folders = false,
            Actions = RevisionActions.Download | (canRestore ? RevisionActions.Restore : RevisionActions.None),
        };
    }

    /// <inheritdoc />
    public RevisionSupport Support { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (continuationToken is not null)
        {
            // The service answers the whole history in one page.
            yield break;
        }

        string path = FilePath(item);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            DropboxJson.WriteTag(writer, "mode", "path");
            writer.WriteNumber("limit", DropboxConstants.MaxRevisions);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_provider.Logger, "files/list_revisions", path);
        JsonElement result = await _provider.Api.CallAsync("files/list_revisions", args, "Listing versions", item, cancellationToken).ConfigureAwait(false);
        bool deleted = DropboxJson.Boolean(result, "is_deleted");
        var revisions = new List<Revision>();
        foreach (JsonElement entry in DropboxJson.Array(result, "entries"))
        {
            if (DropboxJson.String(entry, "rev") is not { Length: > 0 } rev)
            {
                continue;
            }

            bool current = revisions.Count == 0 && !deleted;
            revisions.Add(new Revision
            {
                Id = rev,
                Version = rev,
                ModifiedUtc = DropboxJson.Time(entry, "server_modified") ?? DropboxJson.Time(entry, "client_modified"),
                Size = DropboxJson.Int64(entry, "size"),
                State = current ? RevisionState.Current : RevisionState.None,
                Actions = RevisionActions.Download | (_canRestore && !current ? RevisionActions.Restore : RevisionActions.None),
            });
        }

        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        _ = FilePath(item);
        string rev = CheckRevision(item, revisionId);
        if (length == 0)
        {
            return new MemoryStream([], writable: false);
        }

        DropboxDownload download = await _provider.Api.DownloadAsync(
            "files/download", DropboxJson.Object("path", "rev:" + rev), offset, length, "Reading a version", item, cancellationToken).ConfigureAwait(false);
        if (download.Response is null)
        {
            return new MemoryStream([], writable: false);
        }

        try
        {
            Stream body = await download.Response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            long skip = (offset > 0 || length is not null) && !download.Partial ? offset : 0;
            return new DownloadStream(download, body, skip, length);
        }
        catch
        {
            download.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        _provider.RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_canRestore)
        {
            throw StorageException.NotSupported("restoring a version");
        }

        string path = FilePath(item);
        string rev = CheckRevision(item, revisionId);
        byte[] args = DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteString("rev", rev);
            writer.WriteEndObject();
        });

        DropboxLog.Request(_provider.Logger, "files/restore", path);
        JsonElement result = await _provider.Api.CallAsync("files/restore", args, "Restoring a version", item, cancellationToken).ConfigureAwait(false);
        StorageItem restored = DropboxItems.ReadItem(result, "Restoring a version");
        _provider.Observe(restored);
        return restored;
    }

    /// <inheritdoc />
    public Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("deleting a single version"));

    /// <inheritdoc />
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("deleting the version history"));

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported(actionKey));

    private static string FilePath(ItemId item)
    {
        string path = DropboxPaths.ToApi(item);
        return path.Length == 0 ? throw StorageException.WrongItemType(item, ItemKind.File) : path;
    }

    private static string CheckRevision(ItemId item, string revisionId)
    {
        ArgumentNullException.ThrowIfNull(revisionId);
        return DropboxCommit.IsRevision(revisionId)
            ? revisionId
            : throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
    }
}
