using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;

namespace Drivio.Providers.Filen;

/// <summary>
/// Earlier versions of Filen files: when new content is uploaded under a name that a file already has, the
/// service keeps the replaced file as an earlier version. Versions are listed through <c>/v3/file/versions</c>,
/// read like any file (each version is a file of its own, with its own uuid, chunks and key) and made current
/// again through <c>/v3/file/version/restore</c>.
/// </summary>
/// <remarks>
/// Filen's SDK deletes a verified earlier version through the same permanent-delete endpoint that takes a file uuid.
/// A restored version becomes the current file under its own uuid: <see cref="RestoreRevisionAsync"/> returns that item,
/// whose handle differs from the handle passed in. Like the service's own clients, a restore also sets the
/// modification time to now so that caches notice the change.
/// </remarks>
internal sealed class FilenRevisions(FilenStorageProvider provider) : IRevisionOperations
{
    private readonly SemaphoreSlim _mutationGate = new(1, 1);

    /// <inheritdoc />
    public RevisionSupport Support { get; } = new()
    {
        Files = true,
        Folders = false,
        Actions = RevisionActions.Download | (provider.IsReadOnly ? RevisionActions.None
            : RevisionActions.Restore | RevisionActions.Delete | RevisionActions.DeleteAll),
        DownloadNameTemplate = "{name} ({date}){ext}",
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<RevisionPage> ListRevisionsAsync(ItemId item, string? continuationToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        FilenStorageProvider.Connection connection = provider.Enter(cancellationToken);
        if (continuationToken is not null)
        {
            // Every history is delivered in one page; there is nothing after it.
            yield break;
        }

        FilenFile current = await RequireCurrentAsync(connection, item, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<FilenFile> versions = await ListVersionsAsync(connection, current, cancellationToken).ConfigureAwait(false);
        var revisions = new List<Revision> { ToRevision(current, isCurrent: true) };
        foreach (FilenFile version in versions.Where(version => version.Uuid != current.Uuid).OrderByDescending(TimeOf))
        {
            revisions.Add(ToRevision(version, isCurrent: false));
        }

        yield return new RevisionPage(revisions, null);
    }

    /// <inheritdoc />
    public async Task<Stream> OpenRevisionReadAsync(ItemId item, string revisionId, long offset, long? length, CancellationToken cancellationToken)
    {
        FilenStorageProvider.Connection connection = provider.Enter(cancellationToken);
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        FilenFile current = await RequireCurrentAsync(connection, item, cancellationToken).ConfigureAwait(false);
        FilenFile version = revisionId == current.Uuid
            ? current
            : await FindVersionAsync(connection, current, revisionId, item, cancellationToken).ConfigureAwait(false);
        return provider.OpenStream(version, item, offset, length, sequential: true);
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        CheckWritable();
        await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RestoreCoreAsync(item, revisionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<StorageItem> RestoreCoreAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        FilenStorageProvider.Connection connection = provider.Enter(cancellationToken);
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        FilenFile current = await RequireCurrentAsync(connection, item, cancellationToken).ConfigureAwait(false);
        if (revisionId == current.Uuid)
        {
            return FilenEntries.ToItem(current);
        }

        FilenFile version = await FindVersionAsync(connection, current, revisionId, item, cancellationToken).ConfigureAwait(false);
        await provider.Api.PostAsync(
            "/v3/file/version/restore",
            new VersionRestoreRequest(version.Uuid, current.Uuid),
            FilenJsonContext.Default.VersionRestoreRequest,
            cancellationToken,
            item).ConfigureAwait(false);

        FilenFile restored = await provider.GetFileAsync(connection, version.Uuid, includeHidden: true, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(FilenHandle.File(version.Uuid));
        FilenFileMetadata touched = restored.Metadata with
        {
            Name = current.Name,
            LastModified = FilenEntries.ToServiceTime(provider.Clock.GetUtcNow()),
        };
        string encrypted = await provider.WriteFileMetadataAsync(connection, restored, touched, cancellationToken).ConfigureAwait(false);
        return FilenEntries.ToItem(restored with { Metadata = touched, EncryptedMetadata = encrypted, Parent = current.Parent });
    }

    /// <inheritdoc />
    public Task DeleteRevisionAsync(ItemId item, string revisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(revisionId);
        return DeleteRevisionsAsync(item, revisionId, cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteAllRevisionsAsync(ItemId item, CancellationToken cancellationToken) =>
        DeleteRevisionsAsync(item, revisionId: null, cancellationToken);

    private async Task DeleteRevisionsAsync(ItemId item, string? revisionId, CancellationToken cancellationToken)
    {
        CheckWritable();
        await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            provider.Enter(cancellationToken);
            string uuid = RequireFileUuid(item);
            FileInfoResponse? current = await provider.GetFileInfoAsync(uuid, cancellationToken).ConfigureAwait(false);
            if (current is null || current.Trash || current.Versioned)
            {
                throw StorageException.NotFound(item);
            }

            if (!string.Equals(current.Uuid, uuid, StringComparison.Ordinal))
            {
                throw StorageException.UntrustedServer("Filen returned a different file for the version history.");
            }

            if (string.Equals(revisionId, uuid, StringComparison.OrdinalIgnoreCase))
            {
                throw StorageException.NotSupported("deleting the current version of a Filen file");
            }

            FileVersionsResponse history = await ReadVersionsAsync(uuid, cancellationToken).ConfigureAwait(false);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DirContentFile version in history.Versions
                ?? throw StorageException.Transient("Filen did not return the requested version history."))
            {
                if (string.Equals(version.Uuid, uuid, StringComparison.OrdinalIgnoreCase)
                    || (revisionId is not null && !string.Equals(version.Uuid, revisionId, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!Guid.TryParseExact(version.Uuid, "D", out _) || !targets.Add(version.Uuid!)
                    || DifferentLineage(current.StableUuid, version.StableUuid))
                {
                    throw StorageException.UntrustedServer("Filen returned an invalid entry in the file's version history.");
                }
            }

            if (revisionId is not null && targets.Count == 0)
            {
                throw MissingVersion(item);
            }

            // The delete endpoint takes just a UUID, so recheck that each target is still an earlier version.
            // The service has no version-only delete precondition for concurrent changes from another client.
            foreach (string target in targets)
            {
                FileInfoResponse version = await provider.GetFileInfoAsync(target, cancellationToken).ConfigureAwait(false)
                    ?? throw MissingVersion(item);
                if (!string.Equals(version.Uuid, target, StringComparison.Ordinal)
                    || DifferentLineage(current.StableUuid, version.StableUuid))
                {
                    throw StorageException.UntrustedServer("Filen returned a different file for the version to delete.");
                }

                if (!version.Versioned || version.Trash)
                {
                    throw StorageException.Conflict(item, "The Filen version is no longer an earlier version of this file.");
                }

                await provider.DeletePermanentlyAsync(target, isFolder: false, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private static bool DifferentLineage(string? first, string? second) =>
        !string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(second)
        && !string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private void CheckWritable()
    {
        if (provider.IsReadOnly)
        {
            throw StorageException.NotSupported("changing versions on a read-only Filen drive");
        }
    }

    /// <inheritdoc />
    public Task<RevisionActionResult> InvokeCustomActionAsync(ItemId item, string revisionId, string actionKey, CancellationToken cancellationToken) =>
        Task.FromException<RevisionActionResult>(StorageException.NotSupported("version actions of Filen"));

    private async Task<FilenFile> RequireCurrentAsync(FilenStorageProvider.Connection connection, ItemId item, CancellationToken cancellationToken)
    {
        string uuid = RequireFileUuid(item);
        return await provider.GetFileAsync(connection, uuid, includeHidden: false, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
    }

    private static string RequireFileUuid(ItemId item)
    {
        (string uuid, bool isFolder) = FilenHandle.Parse(item, nameof(item));
        if (isFolder)
        {
            throw StorageException.NotSupported("versions of Filen folders");
        }

        return uuid;
    }

    private async Task<IReadOnlyList<FilenFile>> ListVersionsAsync(FilenStorageProvider.Connection connection, FilenFile current, CancellationToken cancellationToken)
    {
        FileVersionsResponse answer = await ReadVersionsAsync(current.Uuid, cancellationToken).ConfigureAwait(false);
        var versions = new List<FilenFile>(answer.Versions?.Count ?? 0);
        foreach (DirContentFile entry in answer.Versions ?? [])
        {
            if (FilenEntries.DecryptFile(entry, connection.Keyring) is { } version)
            {
                versions.Add(string.IsNullOrEmpty(version.Parent) ? version with { Parent = current.Parent } : version);
            }
        }

        return versions;
    }

    private Task<FileVersionsResponse> ReadVersionsAsync(string uuid, CancellationToken cancellationToken) =>
        provider.Api.PostAsync("/v3/file/versions", new UuidRequest(uuid), FilenJsonContext.Default.UuidRequest,
            FilenJsonContext.Default.FileVersionsResponse, cancellationToken, FilenHandle.File(uuid));

    private async Task<FilenFile> FindVersionAsync(FilenStorageProvider.Connection connection, FilenFile current, string revisionId, ItemId item, CancellationToken cancellationToken)
    {
        IReadOnlyList<FilenFile> versions = await ListVersionsAsync(connection, current, cancellationToken).ConfigureAwait(false);
        return versions.FirstOrDefault(version => version.Uuid == revisionId)
            ?? throw MissingVersion(item);
    }

    private static StorageException MissingVersion(ItemId item) =>
        new(StorageErrorKind.NotFound, "The Filen file has no such version.") { ItemId = item };

    private static long TimeOf(FilenFile file) =>
        FilenEntries.FromServiceTime(file.Timestamp)?.ToUnixTimeMilliseconds()
        ?? FilenEntries.FromServiceTime(file.Metadata.LastModified)?.ToUnixTimeMilliseconds()
        ?? 0;

    private Revision ToRevision(FilenFile file, bool isCurrent) => new()
    {
        Id = file.Uuid,
        ModifiedUtc = FilenEntries.FromServiceTime(file.Metadata.LastModified) ?? FilenEntries.FromServiceTime(file.Timestamp),
        Size = file.Size,
        Version = FilenEntries.VersionOf(file),
        State = isCurrent ? RevisionState.Current : RevisionState.None,
        Actions = isCurrent ? RevisionActions.Download : Support.Actions & ~RevisionActions.DeleteAll,
    };
}
