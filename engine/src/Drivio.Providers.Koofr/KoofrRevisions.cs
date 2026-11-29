using System.Net;
using System.Runtime.CompilerServices;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The version history of Koofr files: <c>files/versions</c> lists the earlier versions,
/// <c>files/versions/recover</c> writes one back.
/// </summary>
/// <remarks>
/// <para>
/// The list starts with the file's current content (<see cref="CurrentRevisionId"/>), followed by the earlier
/// versions the service keeps, newest first. When the service lists the current content itself (its newest
/// entry has the file's time and size) that entry is marked current instead.
/// </para>
/// <para>
/// Roll back recovers the version and, where the service writes the recovered content next to the file,
/// puts it back under the file's own name as new content (the replaced content becomes an earlier version in
/// turn) and removes the recovered copy. The service-specific action <see cref="RestoreAsCopyAction"/> keeps
/// the recovered copy as a file of its own. The API publishes no request to download or delete a single
/// version, so those actions are not offered.
/// </para>
/// </remarks>
internal sealed class KoofrRevisions : IRevisionOperations
{
    /// <summary>The id of the entry that stands for the file's current content.</summary>
    public const string CurrentRevisionId = "current";

    /// <summary>The key of the action "restore as a separate file".</summary>
    public const string RestoreAsCopyAction = "koofr.restore-as-copy";

    /// <summary>The string key of the caption of <see cref="RestoreAsCopyAction"/> (<see cref="ProviderStringKeys.RevisionLabels.KoofrRestoreAsCopy"/>).</summary>
    public const string RestoreAsCopyLabelKey = ProviderStringKeys.RevisionLabels.KoofrRestoreAsCopy;

    private readonly KoofrStorageProvider _provider;

    public KoofrRevisions(KoofrStorageProvider provider)
    {
        _provider = provider;
    }

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Restore | RevisionActions.Custom1,
        CustomActions = [new RevisionCustomAction(RestoreAsCopyAction, RestoreAsCopyLabelKey, RevisionActions.Custom1)],
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        (KoofrHandle handle, StorageItem current) = await GetFileAsync(api, connection, item, cancellationToken).ConfigureAwait(false);
        if (continuationToken is not null)
        {
            // The history is delivered in one page; there is nothing after it.
            yield break;
        }

        using HttpResponseMessage response = await api.ListVersionsAsync(handle.MountId!, handle.Path, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            StorageException failure = await api.FailureAsync(response, "files/versions", item, cancellationToken).ConfigureAwait(false);
            throw response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone ? StorageException.NotFound(item, failure) : failure;
        }

        List<KoofrVersion> versions = await api.ReadVersionsAsync(response, cancellationToken).ConfigureAwait(false);
        var earlier = versions
            .Where(version => !string.IsNullOrEmpty(version.Id) && !string.Equals(version.Id, CurrentRevisionId, StringComparison.Ordinal))
            .OrderByDescending(version => version.Modified ?? long.MinValue)
            .ToList();

        var revisions = new List<Revision>(earlier.Count + 1);
        long? currentModified = current.ModifiedUtc?.ToUnixTimeMilliseconds();
        bool currentListed = earlier.Count > 0 && earlier[0].Modified == currentModified && earlier[0].Size == current.Size;
        if (!currentListed)
        {
            revisions.Add(new Revision
            {
                Id = CurrentRevisionId,
                ModifiedUtc = current.ModifiedUtc,
                Size = current.Size,
                Version = current.Version,
                State = RevisionState.Current,
                Actions = RevisionActions.None,
            });
        }

        for (int index = 0; index < earlier.Count; index++)
        {
            KoofrVersion version = earlier[index];
            bool isCurrent = currentListed && index == 0;
            revisions.Add(new Revision
            {
                Id = version.Id!,
                ModifiedUtc = KoofrStorageProvider.FromMilliseconds(version.Modified),
                Size = version.Size is >= 0 ? version.Size : null,
                State = isCurrent ? RevisionState.Current : RevisionState.None,
                Actions = isCurrent ? RevisionActions.None : RevisionActions.Restore | RevisionActions.Custom1,
            });
        }

        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        return Task.FromException<Stream>(StorageException.NotSupported("downloading an earlier version of a Koofr file"));
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        (KoofrHandle handle, StorageItem current) = await GetFileAsync(api, connection, item, cancellationToken).ConfigureAwait(false);
        if (string.Equals(revisionId, CurrentRevisionId, StringComparison.Ordinal))
        {
            return current;
        }

        KoofrStorageProvider.EnsureWritable(await _provider.RequirePlaceAsync(api, handle, cancellationToken).ConfigureAwait(false));
        KoofrHandle recovered = await RecoverAsync(api, handle, revisionId, item, cancellationToken).ConfigureAwait(false);
        if (recovered.SameItem(handle))
        {
            KoofrLog.VersionExchange(_provider.Logger, "restore", handle.Path, "recovered in place");
            return await _provider.StatAsync(api, connection, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        // The service wrote the version next to the file: its content becomes the file's new content.
        StorageItem copy = await _provider.StatAsync(api, connection, recovered, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.Transient, "The recovered version of the Koofr file could not be found.") { ItemId = item };
        StorageItem restored;
        Stream content = await _provider.OpenReadAsync(copy.Id, 0, null, new ReadOptions { Sequential = true }, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            restored = await _provider.UploadAsync(UploadTarget.Replace(current.Id), content, copy.Size ?? 0, null, null, cancellationToken).ConfigureAwait(false);
        }

        await _provider.DeleteAsync(copy.Id, new DeleteOptions { Recursive = true }, cancellationToken).ConfigureAwait(false);
        KoofrLog.VersionExchange(_provider.Logger, "restore", handle.Path, "content written back");
        return restored;
    }

    /// <inheritdoc />
    public Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        return Task.FromException(StorageException.NotSupported("deleting an earlier version of a Koofr file"));
    }

    /// <inheritdoc />
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken)
    {
        _provider.Enter(cancellationToken);
        return Task.FromException(StorageException.NotSupported("deleting the earlier versions of a Koofr file"));
    }

    /// <inheritdoc />
    public async Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentException.ThrowIfNullOrEmpty(actionKey);
        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        if (!string.Equals(actionKey, RestoreAsCopyAction, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("the Koofr version action '" + actionKey + "'");
        }

        if (string.Equals(revisionId, CurrentRevisionId, StringComparison.Ordinal))
        {
            throw StorageException.NotSupported("restoring the current content as a copy");
        }

        (KoofrHandle handle, _) = await GetFileAsync(api, connection, item, cancellationToken).ConfigureAwait(false);
        KoofrStorageProvider.EnsureWritable(await _provider.RequirePlaceAsync(api, handle, cancellationToken).ConfigureAwait(false));
        KoofrHandle recovered = await RecoverAsync(api, handle, revisionId, item, cancellationToken).ConfigureAwait(false);
        StorageItem? copy = await _provider.StatAsync(api, connection, recovered, cancellationToken).ConfigureAwait(false);
        KoofrLog.VersionExchange(_provider.Logger, "restore as copy", handle.Path, recovered.Path);
        return new RevisionActionResult(copy, null);
    }

    private async Task<(KoofrHandle Handle, StorageItem Current)> GetFileAsync(KoofrApi api, KoofrStorageProvider.Connection connection, ItemId item, CancellationToken cancellationToken)
    {
        KoofrHandle handle = KoofrStorageProvider.Resolve(item, connection, nameof(item));
        if (handle.IsVirtualRoot || handle.IsMountRoot)
        {
            throw StorageException.NotSupported("versions of folders");
        }

        StorageItem current = await _provider.StatAsync(api, connection, handle, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (!current.IsFile)
        {
            throw StorageException.NotSupported("versions of folders");
        }

        return (KoofrHandle.TryParse(current.Id, out KoofrHandle stored) ? stored : handle, current);
    }

    private static async Task<KoofrHandle> RecoverAsync(KoofrApi api, KoofrHandle handle, string revisionId, ItemId item, CancellationToken cancellationToken)
    {
        // A version or file the service does not know is a 404, mapped to "not found" for the item.
        string? newPath = await api.RecoverVersionAsync(handle.MountId!, handle.Path, revisionId, item, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(newPath))
        {
            return handle;
        }

        string normalized = StoragePath.Parse(newPath).Value;
        if (!KoofrHandle.IsValidPath(normalized) || normalized.Length == 1)
        {
            throw new StorageException(StorageErrorKind.Transient, "Koofr reported an unusable path for the recovered version.") { ItemId = item };
        }

        return new KoofrHandle(handle.MountId, normalized);
    }
}
