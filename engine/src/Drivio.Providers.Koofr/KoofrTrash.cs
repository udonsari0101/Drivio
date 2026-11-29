using System.Globalization;
using System.Runtime.CompilerServices;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The service's trash: Koofr's public REST API v2 exposes <c>GET /trash</c> for deleted files.
/// Its published SDK exposes no restore or purge request, so the listing is read-only.
/// </summary>
/// <remarks>Stateless and thread-safe.</remarks>
internal sealed class KoofrTrash : ITrashOperations
{
    private readonly KoofrStorageProvider _provider;

    public KoofrTrash(KoofrStorageProvider provider)
    {
        _provider = provider;
    }

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.List;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (KoofrApi api, KoofrStorageProvider.Connection connection) = _provider.Enter(cancellationToken);
        options ??= new TrashListOptions();
        KoofrHandle? filter = options.OriginalFolder is { } original
            ? KoofrStorageProvider.Resolve(original, connection, nameof(options))
            : null;
        int pageSize = Math.Clamp(options.PageSize ?? KoofrStorageProvider.MaxListPageSize, 1, KoofrStorageProvider.MaxListPageSize);

        KoofrTrashList response = await api.GetTrashAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<TrashEntry>();
        int ordinal = 0;
        foreach (KoofrTrashFile deleted in response.Files ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!KoofrHandle.IsValidMountId(deleted.MountId)
                || !KoofrHandle.IsValidPath(deleted.Path ?? string.Empty))
            {
                continue;
            }

            string path = deleted.Path!;
            string name = deleted.Name ?? (path.Length > 1 ? path[(path.LastIndexOf('/') + 1)..] : string.Empty);
            if (!StoragePath.IsValidSegment(name))
            {
                continue;
            }

            // The SDK supplies both path and name; path may be either the full old path or its parent.
            if (!string.Equals(path[(path.LastIndexOf('/') + 1)..], name, StringComparison.OrdinalIgnoreCase))
            {
                path = KoofrHandle.CombinePath(path, name);
            }

            var handle = new KoofrHandle(deleted.MountId, path);
            if (connection.RootMountId is { } root && !string.Equals(root, handle.MountId, StringComparison.Ordinal))
            {
                continue;
            }

            if (filter is { } folder && !folder.IsSameOrAncestorOf(handle))
            {
                continue;
            }

            KoofrHandle parent = handle.Parent;
            DateTimeOffset? trashed = KoofrStorageProvider.FromMilliseconds(deleted.Deleted);
            DateTimeOffset? purge = null;
            if (response.RetentionDays is > 0 and <= 36500 && trashed is { } date)
            {
                try
                {
                    purge = date.AddDays(response.RetentionDays.Value);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // A malformed retention period must not hide the deleted item.
                }
            }
            entries.Add(new TrashEntry
            {
                Item = new StorageItem
                {
                    Id = new ItemId(string.Create(CultureInfo.InvariantCulture, $"trash:{handle.MountId}:{handle.Path}:{deleted.VersionId}:{deleted.Deleted}:{ordinal++}")),
                    Name = name,
                    Kind = ItemKind.File,
                    Size = deleted.Size is >= 0 ? deleted.Size : null,
                    MimeType = deleted.ContentType,
                    Version = deleted.VersionId,
                    Flags = ItemFlags.Trashed,
                },
                OriginalParentId = parent.ToItemId(),
                OriginalPath = path,
                TrashedUtc = trashed,
                PurgeUtc = purge,
            });
        }

        int offset = 0;
        if (options.ContinuationToken is { } token)
        {
            int separator = token.IndexOf('/', StringComparison.Ordinal);
            if (separator <= 0
                || !int.TryParse(token.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out offset)
                || !int.TryParse(token.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int total)
                || total != entries.Count || offset > total)
            {
                throw StorageException.Conflict(ItemId.Empty, "the trash changed since the listing started");
            }
        }

        for (int start = offset; start < entries.Count; start += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int next = Math.Min(entries.Count, start + pageSize);
            string? nextToken = next < entries.Count
                ? string.Create(CultureInfo.InvariantCulture, $"{next}/{entries.Count}")
                : null;
            yield return new TrashPage(entries.GetRange(start, next - start), nextToken);
        }
    }

    /// <inheritdoc />
    public Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return Task.FromException<StorageItem>(StorageException.NotSupported(nameof(RestoreAsync)));
    }

    /// <inheritdoc />
    public Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return Task.FromException(StorageException.NotSupported(nameof(DeleteFromTrashAsync)));
    }

    /// <inheritdoc />
    public Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return Task.FromException(StorageException.NotSupported(nameof(EmptyTrashAsync)));
    }

    private void Check(CancellationToken cancellationToken) => _ = _provider.Enter(cancellationToken);
}
