using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// Object generations as revisions, offered when object versioning is enabled on the bucket: list, download,
/// roll back (the old generation is rewritten over the live object, which becomes a noncurrent generation
/// itself), delete one generation, and delete every noncurrent generation.
/// </summary>
internal sealed class GcsRevisionOperations : IRevisionOperations
{
    private readonly GcsStorageProvider _provider;
    private readonly bool _writable;

    public GcsRevisionOperations(GcsStorageProvider provider, bool writable)
    {
        _provider = provider;
        _writable = writable;
        Support = new RevisionSupport
        {
            Files = true,
            Folders = false,
            Actions = writable
                ? RevisionActions.Delete | RevisionActions.DeleteAll | RevisionActions.Restore | RevisionActions.Download
                : RevisionActions.Download,
        };
    }

    /// <inheritdoc />
    public RevisionSupport Support { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        GcsSession session = RequireFile(item);
        if (continuationToken is not null)
        {
            // Every version is delivered in the first page; there is nothing to continue.
            throw new StorageException(StorageErrorKind.Conflict, "The version listing token is not usable; start again from the newest version.") { ItemId = item };
        }

        List<GcsObject> generations = await ListGenerationsAsync(session, item, cancellationToken).ConfigureAwait(false);
        if (generations.Count == 0)
        {
            throw StorageException.NotFound(item);
        }

        yield return new RevisionPage(
            [.. generations.OrderByDescending(entry => entry.Generation ?? 0).Select(ToRevision)],
            null);
    }

    /// <inheritdoc />
    public Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        GcsSession session = RequireFile(item);
        return _provider.OpenObjectAsync(session, item, ParseGeneration(item, revisionId), offset, length, ifVersion: null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        GcsSession session = RequireWritableFile(item, RevisionActions.Restore);
        long generation = ParseGeneration(item, revisionId);
        string name = GcsKeys.ToName(item);
        GcsObject restored = await _provider.RewriteAsync(session, name, generation, null, name, failIfExists: false, item, cancellationToken).ConfigureAwait(false);
        return _provider.FileItem(session, restored, item);
    }

    /// <inheritdoc />
    public async Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        GcsSession session = RequireWritableFile(item, RevisionActions.Delete);
        long generation = ParseGeneration(item, revisionId);
        List<GcsObject> generations = await ListGenerationsAsync(session, item, cancellationToken).ConfigureAwait(false);
        GcsObject target = generations.FirstOrDefault(entry => entry.Generation == generation)
            ?? throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };
        if (target.TimeDeleted is null)
        {
            throw StorageException.NotSupported("deleting the current version");
        }

        await DeleteGenerationAsync(session, item, generation, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        GcsSession session = RequireWritableFile(item, RevisionActions.DeleteAll);
        List<GcsObject> generations = await ListGenerationsAsync(session, item, cancellationToken).ConfigureAwait(false);
        foreach (GcsObject entry in generations.Where(entry => entry.TimeDeleted is not null && entry.Generation is not null))
        {
            await DeleteGenerationAsync(session, item, entry.Generation!.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported(actionKey));

    private GcsSession RequireFile(ItemId item)
    {
        GcsKeys.Validate(item, nameof(item));
        GcsSession session = _provider.RequireSession();
        if (GcsKeys.IsFolder(item))
        {
            throw StorageException.NotSupported("versions of folders");
        }

        return session;
    }

    private GcsSession RequireWritableFile(ItemId item, RevisionActions action)
    {
        GcsSession session = RequireFile(item);
        if (!_writable)
        {
            throw StorageException.NotSupported(action + " of a version with a read-only sign-in");
        }

        return session;
    }

    /// <summary>Every generation of one object name - the live one and the noncurrent ones - in the order the service lists them.</summary>
    private async Task<List<GcsObject>> ListGenerationsAsync(GcsSession session, ItemId item, CancellationToken cancellationToken)
    {
        string name = GcsKeys.ToName(item);
        var generations = new List<GcsObject>();
        string? token = null;
        do
        {
            string? current = token;
            GcsObjectList page = await session.Client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, session.Client.Api(
                    session.ObjectsPath,
                    new GcsQuery().Add("prefix", name).Add("versions", "true").Add("maxResults", GcsConstants.MaxListResults).Add("pageToken", current))),
                GcsJsonContext.Default.GcsObjectList,
                new GcsRequest { Operation = "Listing versions", Item = item, Idempotent = true },
                cancellationToken).ConfigureAwait(false);

            bool passed = false;
            foreach (GcsObject entry in page.Items ?? [])
            {
                if (string.Equals(entry.Name, name, StringComparison.Ordinal))
                {
                    generations.Add(entry);
                }
                else if (string.CompareOrdinal(entry.Name, name) > 0)
                {
                    // Generations come name by name; once a later name shows up, this name's history is complete.
                    passed = true;
                }
            }

            token = passed || string.IsNullOrEmpty(page.NextPageToken) || page.NextPageToken == current ? null : page.NextPageToken;
        }
        while (token is not null);

        return generations;
    }

    private async Task DeleteGenerationAsync(GcsSession session, ItemId item, long generation, CancellationToken cancellationToken)
    {
        string name = GcsKeys.ToName(item);
        using HttpResponseMessage response = await session.Client.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, session.Client.Api(session.ObjectPath(name), new GcsQuery().Add("generation", generation))),
            new GcsRequest { Operation = "Deleting a version", Item = item, Idempotent = true, Accept = [404] },
            cancellationToken).ConfigureAwait(false);
    }

    private static long ParseGeneration(ItemId item, string revisionId) =>
        long.TryParse(revisionId, NumberStyles.None, CultureInfo.InvariantCulture, out long generation)
            ? generation
            : throw new StorageException(StorageErrorKind.NotFound, "The version does not exist.") { ItemId = item };

    private Revision ToRevision(GcsObject entry)
    {
        bool current = entry.TimeDeleted is null;
        RevisionActions actions = !_writable
            ? RevisionActions.Download
            : current
                ? RevisionActions.Download
                : RevisionActions.Delete | RevisionActions.Restore | RevisionActions.Download;
        return new Revision
        {
            Id = (entry.Generation ?? 0).ToString(CultureInfo.InvariantCulture),
            ModifiedUtc = entry.TimeCreated is { } created ? GcsStorageProvider.TruncateToSeconds(created) : null,
            Size = entry.Size,
            Version = GcsStorageProvider.VersionOf(entry),
            State = current ? RevisionState.Current : RevisionState.None,
            Actions = actions,
        };
    }
}
