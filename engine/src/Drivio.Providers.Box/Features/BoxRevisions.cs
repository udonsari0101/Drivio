using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box.Features;

/// <summary>
/// The version history of files: the current version (from the file itself) followed by the earlier versions
/// the service keeps, download of any version (with ranges), roll back (the service copies the old version on
/// top), and deletion of one or all earlier versions (the service moves them to its version trash).
/// </summary>
internal sealed class BoxRevisions : IRevisionOperations
{
    private readonly BoxStorageProvider _provider;

    public BoxRevisions(BoxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Delete | RevisionActions.DeleteAll | RevisionActions.Restore | RevisionActions.Download,
    };

    /// <inheritdoc />
    public IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, CancellationToken cancellationToken)
    {
        BoxRef reference = RequireFile(item);
        return ListCoreAsync(reference, continuationToken, cancellationToken);
    }

    private async IAsyncEnumerable<RevisionPage> ListCoreAsync(BoxRef reference, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        long offset = 0;
        if (continuationToken is not null && !long.TryParse(continuationToken, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The version listing cannot be continued from this position.");
        }

        if (continuationToken is null)
        {
            BoxItem file = await _provider.GetBoxItemAsync(
                connection,
                reference,
                "file_version,size,content_modified_at,modified_at,modified_by,etag,version_number",
                "Reading a file",
                cancellationToken).ConfigureAwait(false);
            if (file.FileVersion?.Id is { Length: > 0 } currentId)
            {
                yield return new RevisionPage(
                    [
                        new Revision
                        {
                            Id = currentId,
                            ModifiedUtc = (file.ContentModifiedAt ?? file.ModifiedAt)?.ToUniversalTime(),
                            Size = file.Size,
                            Version = file.Etag,
                            Label = file.VersionNumber,
                            State = RevisionState.Current,
                            Actions = RevisionActions.Download,
                        },
                    ],
                    "0");
            }
        }

        while (true)
        {
            string query = string.Create(
                CultureInfo.InvariantCulture,
                $"{reference.Path}/versions?fields={BoxConstants.VersionFields}&limit={BoxConstants.MaxPageSize}&offset={offset}");
            BoxFileVersionPage page = await connection.Http.SendAsync(
                HttpMethod.Get,
                _provider.Endpoints.ApiUri(query),
                null,
                BoxJsonContext.Default.BoxFileVersionPage,
                "Listing the versions of a file",
                reference.ToItemId(),
                cancellationToken).ConfigureAwait(false);

            List<BoxFileVersion> entries = page.Entries ?? [];
            var revisions = new List<Revision>(entries.Count);
            foreach (BoxFileVersion version in entries.OrderByDescending(version => version.ModifiedAt ?? version.CreatedAt ?? DateTimeOffset.MinValue))
            {
                if (string.IsNullOrEmpty(version.Id) || version.TrashedAt is not null || version.PurgedAt is not null)
                {
                    continue;
                }

                revisions.Add(new Revision
                {
                    Id = version.Id,
                    ModifiedUtc = (version.ModifiedAt ?? version.CreatedAt)?.ToUniversalTime(),
                    Size = version.Size,
                    Author = version.ModifiedBy?.Name ?? version.UploaderDisplayName,
                    Label = version.VersionNumber,
                    State = RevisionState.None,
                    Actions = RevisionActions.Delete | RevisionActions.Restore | RevisionActions.Download,
                });
            }

            offset += entries.Count;
            bool more = entries.Count >= BoxConstants.MaxPageSize && (page.TotalCount is not { } total || offset < total);
            yield return new RevisionPage(revisions, more ? offset.ToString(CultureInfo.InvariantCulture) : null);
            if (!more)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        BoxRef reference = RequireFile(item);
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (length == 0)
        {
            return DownloadStream.Empty();
        }

        return await _provider.DownloadAsync(connection, reference, revisionId, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        BoxRef reference = RequireFile(item);
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        var body = new JsonObject { ["type"] = "file_version", ["id"] = revisionId };
        await connection.Http.SendAsync(
            HttpMethod.Post,
            _provider.Endpoints.ApiUri(reference.Path + "/versions/current"),
            body,
            BoxJsonContext.Default.BoxFileVersion,
            "Restoring a version",
            item,
            cancellationToken).ConfigureAwait(false);
        BoxItem file = await _provider.GetBoxItemAsync(connection, reference, BoxConstants.ItemFields, "Reading a file", cancellationToken).ConfigureAwait(false);
        return connection.Mapper.Map(file);
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        BoxRef reference = RequireFile(item);
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        BoxItem file = await _provider.GetBoxItemAsync(connection, reference, "file_version", "Reading a file", cancellationToken).ConfigureAwait(false);
        if (string.Equals(file.FileVersion?.Id, revisionId, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await DeleteVersionAsync(connection, reference, revisionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        BoxRef reference = RequireFile(item);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        var earlier = new List<string>();
        await foreach (RevisionPage page in ListCoreAsync(reference, null, cancellationToken).ConfigureAwait(false))
        {
            earlier.AddRange(page.Revisions.Where(revision => !revision.IsCurrent).Select(revision => revision.Id));
        }

        foreach (string revisionId in earlier)
        {
            await DeleteVersionAsync(connection, reference, revisionId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported("custom version action " + actionKey));

    private async Task DeleteVersionAsync(BoxStorageProvider.Connection connection, BoxRef reference, string revisionId, CancellationToken cancellationToken)
    {
        BoxResult<BoxItem> result = await connection.Http.TrySendAsync<BoxItem>(
            HttpMethod.Delete,
            _provider.Endpoints.ApiUri(reference.Path + "/versions/" + Uri.EscapeDataString(revisionId)),
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            throw BoxErrors.ToException(error, "Deleting a version", reference.ToItemId());
        }
    }

    private static BoxRef RequireFile(ItemId item)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        if (reference.Type != BoxItemType.File)
        {
            throw StorageException.NotSupported("versions of folders and web links");
        }

        return reference;
    }
}
