using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Blob;

/// <summary>
/// Blob versions as revisions, offered when the account keeps versions: list (newest first), download, roll
/// back (the old version is copied over the blob, which makes it the current version again while the
/// replaced content becomes a version itself), delete one version, and delete every earlier version.
/// </summary>
internal sealed class BlobRevisionOperations : IRevisionOperations
{
    private readonly BlobStorageProvider _provider;

    public BlobRevisionOperations(BlobStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Delete | RevisionActions.DeleteAll | RevisionActions.Restore | RevisionActions.Download,
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (AzureClient client, AzureLocation location) = RequireFile(item);
        if (continuationToken is not null)
        {
            // The whole history is delivered in one page; there is nothing after it.
            throw new StorageException(StorageErrorKind.Conflict, "The version listing token is not usable; start again from the newest version.") { ItemId = item };
        }

        List<Revision> revisions = await ListAllAsync(client, location, item, cancellationToken).ConfigureAwait(false);
        if (revisions.Count == 0)
        {
            throw StorageException.NotFound(item);
        }

        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        (AzureClient client, AzureLocation location) = RequireFile(item);
        return _provider.OpenBlobAsync(client, location.Container!, location.Path, revisionId, item, offset, length, ifVersion: null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        (AzureClient client, AzureLocation location) = RequireFile(item);
        AzureHeaders version = await _provider.HeadBlobAsync(client, location.Container!, location.Path, revisionId, item, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        await _provider.CopyBlobAsync(client, location.Container!, location.Path, revisionId, version.ETag, location.Container!, location.Path, item, cancellationToken)
            .ConfigureAwait(false);
        return await _provider.TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        (AzureClient client, AzureLocation location) = RequireFile(item);
        List<Revision> revisions = await ListAllAsync(client, location, item, cancellationToken).ConfigureAwait(false);
        Revision target = revisions.Find(revision => string.Equals(revision.Id, revisionId, StringComparison.Ordinal))
            ?? throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        if (target.IsCurrent)
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await DeleteVersionAsync(client, location, item, revisionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        (AzureClient client, AzureLocation location) = RequireFile(item);
        List<Revision> revisions = await ListAllAsync(client, location, item, cancellationToken).ConfigureAwait(false);
        await Parallel.ForEachAsync(
            revisions.Where(revision => !revision.IsCurrent),
            new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (revision, token) => await DeleteVersionAsync(client, location, item, revision.Id, token).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported(actionKey));

    private (AzureClient Client, AzureLocation Location) RequireFile(ItemId item)
    {
        AzurePaths.Validate(item, nameof(item));
        AzureClient client = _provider.RequireClient();
        AzureLocation location = _provider.Paths.Locate(item);
        if (location.IsFolder)
        {
            throw StorageException.NotSupported("versions of folders");
        }

        if (location.Path.Length == 0)
        {
            throw StorageException.NotFound(item);
        }

        return (client, location);
    }

    /// <summary>Every version of the blob, newest first.</summary>
    private static async Task<List<Revision>> ListAllAsync(AzureClient client, AzureLocation location, ItemId item, CancellationToken cancellationToken)
    {
        var revisions = new List<Revision>();
        string? marker = null;
        do
        {
            (XDocument document, _) = await client.SendForXmlAsync(
                new AzureRequest(HttpMethod.Get, location.Container)
                    .WithQuery("restype", "container").WithQuery("comp", "list")
                    .WithQuery("prefix", location.Path).WithQuery("include", "versions")
                    .WithQuery("maxresults", AzureConstants.MaxListResults.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .WithQuery("marker", marker),
                AzureOperation.Revision,
                item,
                cancellationToken).ConfigureAwait(false);
            (List<BlobListEntry> entries, string? next) = AzureXml.ParseBlobs(document);
            bool passed = false;
            foreach (BlobEntry blob in entries.Where(entry => entry.Blob is not null).Select(entry => entry.Blob!))
            {
                int order = string.CompareOrdinal(blob.Name, location.Path);
                if (order > 0)
                {
                    // Names come in order; once another name follows, this blob's history is complete.
                    passed = true;
                    break;
                }

                if (order == 0 && !string.IsNullOrEmpty(blob.VersionId))
                {
                    revisions.Add(ToRevision(blob));
                }
            }

            marker = passed ? null : next;
        }
        while (marker is not null);

        revisions.Sort((a, b) => string.CompareOrdinal(b.Id, a.Id));
        return revisions;
    }

    private static async Task DeleteVersionAsync(AzureClient client, AzureLocation location, ItemId item, string versionId, CancellationToken cancellationToken)
    {
        try
        {
            await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Delete, location.Container, location.Path).WithQuery("versionid", versionId),
                AzureOperation.Revision,
                item,
                cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            // Already gone.
        }
    }

    private static Revision ToRevision(BlobEntry blob) => new()
    {
        Id = blob.VersionId!,
        ModifiedUtc = blob.LastModified,
        Size = blob.Size,
        Version = blob.ETag,
        State = blob.IsCurrentVersion ? RevisionState.Current : RevisionState.None,
        Actions = blob.IsCurrentVersion ? RevisionActions.Download : RevisionActions.Delete | RevisionActions.Restore | RevisionActions.Download,
    };
}
