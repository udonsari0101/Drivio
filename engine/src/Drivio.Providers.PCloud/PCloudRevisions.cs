using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

/// <summary>
/// The version history of files: <c>listrevisions</c>, <c>revertrevision</c>, and downloads of a version
/// through <c>getfilelink</c> with the documented global parameter <c>revisionid</c>. The service keeps a
/// version whenever content is replaced (an upload over an existing file, a revert). Its public interface
/// has no call that deletes a version, so deleting is not offered.
/// </summary>
internal sealed class PCloudRevisions : IRevisionOperations
{
    /// <summary>The id of the entry that stands for the current content in a listing.</summary>
    public const string CurrentId = "current";

    private static readonly RevisionSupport SupportValue = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Restore | RevisionActions.Download,
    };

    private readonly PCloudStorageProvider _provider;

    public PCloudRevisions(PCloudStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support => SupportValue;

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        long fileId = FileIdOf(item);
        if (continuationToken is not null)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The continuation token does not belong to this provider.") { ItemId = item };
        }

        JsonElement answer = await api.CallAsync("listrevisions", new PCloudQuery().Add("fileid", fileId), cancellationToken, item).ConfigureAwait(false);
        PCloudEntry current = PCloudStorageProvider.ReadMetadata(answer, "listrevisions", withContents: false);
        var earlier = new List<(DateTimeOffset? Created, long Id, Revision Revision)>();
        if (PCloudJson.Get(answer, "revisions") is { ValueKind: JsonValueKind.Array } list)
        {
            foreach (JsonElement element in list.EnumerateArray())
            {
                if (PCloudJson.GetInt64(element, "revisionid") is not { } revisionId)
                {
                    continue;
                }

                DateTimeOffset? created = PCloudJson.GetTime(element, "created");
                earlier.Add((created, revisionId, new Revision
                {
                    Id = revisionId.ToString(CultureInfo.InvariantCulture),
                    ModifiedUtc = created,
                    Size = PCloudJson.GetInt64(element, "size"),
                    Version = PCloudJson.GetString(element, "hash"),
                    State = RevisionState.None,
                    Actions = RevisionActions.Restore | RevisionActions.Download,
                }));
            }
        }

        // Newest first: the current content, then the earlier versions by time and id.
        var revisions = new List<Revision>(earlier.Count + 1)
        {
            new()
            {
                Id = CurrentId,
                ModifiedUtc = current.Modified,
                Size = current.Size,
                Version = current.ContentVersion,
                State = RevisionState.Current,
                Actions = RevisionActions.Download,
            },
        };
        revisions.AddRange(earlier
            .OrderByDescending(entry => entry.Created ?? DateTimeOffset.MinValue)
            .ThenByDescending(entry => entry.Id)
            .Select(entry => entry.Revision));
        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revisionId);
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        long fileId = FileIdOf(item);
        if (string.Equals(revisionId, CurrentId, StringComparison.Ordinal))
        {
            return _provider.OpenContentAsync(api, fileId, null, offset, length, null, cancellationToken);
        }

        return _provider.OpenContentAsync(api, fileId, ParseRevision(item, revisionId), offset, length, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revisionId);
        PCloudApi api = _provider.Api;
        cancellationToken.ThrowIfCancellationRequested();
        long fileId = FileIdOf(item);
        if (string.Equals(revisionId, CurrentId, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("restoring the current version");
        }

        // "Current file contents are saved as new revision."
        JsonElement answer = await api.CallAsync(
            "revertrevision",
            new PCloudQuery().Add("fileid", fileId).Add("revisionid", ParseRevision(item, revisionId)),
            cancellationToken,
            item).ConfigureAwait(false);
        return PCloudStorageProvider.ReadMetadata(answer, "revertrevision", withContents: false).ToItem();
    }

    /// <inheritdoc />
    public Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("deleting a version (the service has no such call)"));

    /// <inheritdoc />
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("deleting versions (the service has no such call)"));

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported("version action " + actionKey));

    private static long FileIdOf(ItemId item)
    {
        (bool isFolder, long id) = PCloudStorageProvider.ParseId(item);
        return isFolder ? throw StorageException.NotSupported("versions of folders") : id;
    }

    private static string ParseRevision(ItemId item, string revisionId) =>
        long.TryParse(revisionId, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number >= 0
            ? number.ToString(CultureInfo.InvariantCulture)
            : throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
}
