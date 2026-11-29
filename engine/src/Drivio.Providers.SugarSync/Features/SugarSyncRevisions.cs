using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync.Features;

/// <summary>
/// The version history of files: the service keeps earlier versions of every file (each upload of data adds
/// one) under <c>/file/{id}/version</c>, each with its own data resource.
/// </summary>
/// <remarks>
/// Listing and downloading are the documented resources. A roll back makes an earlier version current again by
/// storing its content as a new version, so the history grows instead of losing the later versions. Deleting a
/// version sends <c>DELETE</c> to the version's resource; the service may refuse it, which is reported as it
/// comes (for example <see cref="StorageErrorKind.NotSupported"/> for 405).
/// </remarks>
internal sealed class SugarSyncRevisions : IRevisionOperations
{
    private readonly SugarSyncStorageProvider _provider;

    public SugarSyncRevisions(SugarSyncStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Download | RevisionActions.Restore | RevisionActions.Delete | RevisionActions.DeleteAll,
    };

    /// <inheritdoc />
    public IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle file = RequireFile(item);
        return ListCoreAsync(connection, file, continuationToken, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle file = RequireFile(item);
        CheckRevisionId(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        cancellationToken.ThrowIfCancellationRequested();
        return await SugarSyncStorageProvider.OpenDataAsync(
            connection, VersionPath(file, revisionId) + "/data", item, offset, length, "Downloading a file version", cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle file = RequireFile(item);
        CheckRevisionId(revisionId);
        cancellationToken.ThrowIfCancellationRequested();
        if (file.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the file belongs to a share that may only be read");
        }

        IReadOnlyList<Revision> revisions = await ReadAsync(connection, file, cancellationToken).ConfigureAwait(false);
        Revision revision = revisions.FirstOrDefault(candidate => candidate.Id == revisionId)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The version no longer exists.") { ItemId = item };
        if (revision.IsCurrent)
        {
            return await _provider.FetchItemAsync(connection, file, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
        }

        if (!revision.Actions.HasFlag(RevisionActions.Restore))
        {
            throw StorageException.NotSupported("restoring a version whose content is not on the server");
        }

        Stream content = await SugarSyncStorageProvider.OpenDataAsync(
            connection, VersionPath(file, revisionId) + "/data", item, 0, null, "Downloading a file version", cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            await SugarSyncStorageProvider.PutDataAsync(connection, file, file.Path + "/data", new UploadSource(content, revision.Size, null), cancellationToken).ConfigureAwait(false);
        }

        return await _provider.FetchItemAsync(connection, file, includeTrashed: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle file = RequireFile(item);
        CheckRevisionId(revisionId);
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<Revision> revisions = await ReadAsync(connection, file, cancellationToken).ConfigureAwait(false);
        Revision revision = revisions.FirstOrDefault(candidate => candidate.Id == revisionId)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The version no longer exists.") { ItemId = item };
        if (revision.IsCurrent)
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await DeleteVersionAsync(connection, file, revisionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        SugarSyncStorageProvider.Connection connection = _provider.Require();
        SugarSyncHandle file = RequireFile(item);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (Revision revision in await ReadAsync(connection, file, cancellationToken).ConfigureAwait(false))
        {
            if (!revision.IsCurrent)
            {
                await DeleteVersionAsync(connection, file, revision.Id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported("a service-specific version action"));

    /// <summary>Creates a new file from the content of an earlier version (a copy of that version).</summary>
    internal async Task<StorageItem> CopyRevisionAsync(
        SugarSyncStorageProvider.Connection connection,
        SugarSyncHandle source,
        string revisionId,
        SugarSyncHandle target,
        string name,
        CancellationToken cancellationToken)
    {
        CheckRevisionId(revisionId);
        IReadOnlyList<Revision> revisions = await ReadAsync(connection, source, cancellationToken).ConfigureAwait(false);
        Revision revision = revisions.FirstOrDefault(candidate => candidate.Id == revisionId)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The version no longer exists.") { ItemId = source.ToItemId() };
        Stream content = await SugarSyncStorageProvider.OpenDataAsync(
            connection, VersionPath(source, revisionId) + "/data", source.ToItemId(), 0, null, "Downloading a file version", cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            return await _provider.CreateFileWithDataAsync(
                connection, target, name, SugarSyncMapper.MediaType(name), new UploadSource(content, revision.Size, null), cancellationToken).ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<RevisionPage> ListCoreAsync(
        SugarSyncStorageProvider.Connection connection,
        SugarSyncHandle file,
        string? continuationToken,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (continuationToken is not null)
        {
            throw new StorageException(StorageErrorKind.Conflict, "The version history has a single page; the continuation token is not usable.") { ItemId = file.ToItemId() };
        }

        yield return new RevisionPage(await ReadAsync(connection, file, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>The versions of a file, newest first; the newest is the current one.</summary>
    private static async Task<IReadOnlyList<Revision>> ReadAsync(SugarSyncStorageProvider.Connection connection, SugarSyncHandle file, CancellationToken cancellationToken)
    {
        const string Operation = "Listing the versions of a file";
        XDocument document = await connection.Client.GetXmlAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Get,
                Uri = connection.Endpoints.Resolve(file.Path + "/version"),
                Operation = Operation,
                Item = file.ToItemId(),
            },
            cancellationToken).ConfigureAwait(false);

        string prefix = file.Path + "/version/";
        var versions = new List<(SsVersion Version, string Id, int Order)>();
        int order = 0;
        foreach (SsVersion version in SugarSyncXml.ReadVersions(document, Operation))
        {
            string? path = connection.Endpoints.ToPath(version.Ref);
            if (path is null || !path.StartsWith(prefix, StringComparison.Ordinal) || path.Length == prefix.Length || path.IndexOf('/', prefix.Length) >= 0)
            {
                continue;
            }

            versions.Add((version, path[prefix.Length..], order++));
        }

        var revisions = new List<Revision>(versions.Count);
        bool first = true;
        foreach ((SsVersion version, string id, _) in versions
            .OrderByDescending(entry => entry.Version.LastModified ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.Order))
        {
            RevisionActions actions = first
                ? (version.PresentOnServer ? RevisionActions.Download : RevisionActions.None)
                : version.PresentOnServer
                    ? RevisionActions.Download | RevisionActions.Restore | RevisionActions.Delete
                    : RevisionActions.Delete;
            revisions.Add(new Revision
            {
                Id = id,
                ModifiedUtc = version.LastModified,
                Size = version.Size,
                State = first ? RevisionState.Current : RevisionState.None,
                Actions = actions,
            });
            first = false;
        }

        return revisions;
    }

    private static async Task DeleteVersionAsync(SugarSyncStorageProvider.Connection connection, SugarSyncHandle file, string revisionId, CancellationToken cancellationToken)
    {
        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Delete,
                Uri = connection.Endpoints.Resolve(VersionPath(file, revisionId)),
                Operation = "Deleting a file version",
                Item = file.ToItemId(),
                ReadOnlyShare = file.Mode == ShareMode.ReadOnly,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static string VersionPath(SugarSyncHandle file, string revisionId) => file.Path + "/version/" + revisionId;

    private static SugarSyncHandle RequireFile(ItemId item)
    {
        SugarSyncHandle handle = SugarSyncHandle.Parse(item);
        return handle.IsFile ? handle : throw StorageException.NotSupported("versions of a folder");
    }

    private static void CheckRevisionId(string revisionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        if (revisionId.IndexOfAny(['/', '?', '#', '\\']) >= 0 || revisionId is "." or "..")
        {
            throw new StorageException(StorageErrorKind.NotFound, "The version id is not one of this file's versions.");
        }
    }
}
