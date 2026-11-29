using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// The trash of a Mail.ru Cloud account: listing, restoring to the original place, emptying.
/// </summary>
/// <remarks>
/// <para>
/// That deleted items go to a trash that can be restored and emptied is public (the service's help pages; the
/// rclone documentation: "deleted files and directories move to the trash", "rclone cleanup" empties it). The
/// requests are <i>inferred</i> from the web client: <c>GET trashbin</c> answers every entry with
/// <c>deleted_at</c>, <c>deleted_from</c>, <c>deleted_by</c> and the revision <c>rev</c>;
/// <c>POST trashbin/restore</c> takes the original <c>path</c>, the <c>restore_revision</c> and a
/// <c>conflict</c> rule; <c>POST trashbin/empty</c> empties the whole trash. The service has no request that
/// removes a single entry, and the trash cannot be filtered on the service: pages are cut locally from one
/// listing, and <see cref="TrashListOptions.OriginalFolder"/> is applied locally.
/// </para>
/// <para>
/// The handle of a trash entry is <c>trash:{rev}:{original path}</c>; it is only meaningful to this interface.
/// </para>
/// </remarks>
internal sealed class MailRuTrash : ITrashOperations
{
    private const string HandlePrefix = "trash:";
    private const string TokenPrefix = "offset:";
    private const int NativePageSize = 500;

    private readonly MailRuStorageProvider _provider;

    public MailRuTrash(MailRuStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.List | TrashActions.Restore | TrashActions.Empty;

    /// <inheritdoc />
    public async IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        options ??= new TrashListOptions();
        string? within = options.OriginalFolder is { } folder ? MailRuPath.FromId(folder, nameof(options)) : null;
        int size = Math.Clamp(options.PageSize ?? NativePageSize, 1, MailRuStorageProvider.MaxListPageSize);
        int offset = 0;
        if (options.ContinuationToken is { } token)
        {
            if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal)
                || !int.TryParse(token.AsSpan(TokenPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out offset))
            {
                throw new StorageException(StorageErrorKind.Conflict, "The continuation token of the trash listing is not usable.");
            }
        }

        var entries = new List<TrashEntry>();
        foreach (MailRuItem item in await api.GetTrashAsync(cancellationToken).ConfigureAwait(false))
        {
            if (ToEntry(item) is { } entry
                && (within is null || MailRuPath.IsSelfOrBelow(entry.OriginalPath!, within) && !MailRuPath.SameItem(entry.OriginalPath!, within)))
            {
                entries.Add(entry);
            }
        }

        if (entries.Count == 0)
        {
            yield return new TrashPage([], null);
            yield break;
        }

        for (int start = offset; start < entries.Count; start += size)
        {
            int end = Math.Min(entries.Count, start + size);
            yield return new TrashPage(entries.GetRange(start, end - start), end < entries.Count ? TokenPrefix + end.ToString(CultureInfo.InvariantCulture) : null);
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        (long revision, string path) = ParseHandle(trashedItem);
        options ??= new RestoreOptions();
        if (options.Parent is not null || options.Name is not null)
        {
            throw StorageException.NotSupported("restoring a Mail.ru Cloud trash entry to another place");
        }

        string conflict = options.Conflict switch
        {
            ConflictPolicy.Fail => MailRuApi.ConflictStrict,
            ConflictPolicy.Rename => MailRuApi.ConflictRename,
            _ => throw StorageException.NotSupported("restoring a Mail.ru Cloud trash entry over an existing item"),
        };

        using MailRuResult result = await api.RestoreAsync(path, revision, conflict, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw result.Error.Code == "exists"
                ? StorageException.AlreadyExists(StoragePath.Parse(path))
                : result.IsNotFound ? StorageException.NotFound(trashedItem) : result.ToException("trashbin/restore", trashedItem);
        }

        string restored = MailRuPath.Normalize(await MailRuApi.ReadBodyTextAsync(result.Response!, "trashbin/restore", cancellationToken).ConfigureAwait(false)) ?? path;
        return await _provider.StatAsync(api, restored, cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageErrorKind.Transient, "The restored item is not visible yet.") { ItemId = MailRuPath.ToId(restored) };
    }

    /// <inheritdoc />
    public Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken) =>
        Task.FromException(StorageException.NotSupported("removing a single entry from the Mail.ru Cloud trash"));

    /// <inheritdoc />
    public async Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = _provider.Enter(cancellationToken);
        await api.EmptyTrashAsync(cancellationToken).ConfigureAwait(false);
    }

    private static TrashEntry? ToEntry(MailRuItem item)
    {
        if (item.Name is not { Length: > 0 } name || !StoragePath.IsValidSegment(name) || item.Rev is not { } revision)
        {
            return null;
        }

        string? from = MailRuPath.Normalize(item.DeletedFrom);
        string? original = from is not null ? MailRuPath.Combine(from, name) : MailRuPath.Normalize(item.Home);
        if (original is null || original == MailRuPath.Root)
        {
            return null;
        }

        bool folder = MailRuStorageProvider.IsFolder(item);
        string? hash = folder || !MailRuHash.IsValid(item.Hash) ? null : item.Hash!.ToLowerInvariant();
        return new TrashEntry
        {
            Item = new StorageItem
            {
                Id = new ItemId(HandlePrefix + revision.ToString(CultureInfo.InvariantCulture) + ":" + original),
                Name = name,
                Kind = folder ? ItemKind.Folder : ItemKind.File,
                Size = folder ? null : item.Size,
                ModifiedUtc = folder ? null : MailRuStorageProvider.FromSeconds(item.Mtime),
                Hashes = hash is null ? [] : [new ContentHash(HashAlgorithms.ServiceSpecific, hash)],
                Flags = ItemFlags.Trashed,
            },
            OriginalParentId = MailRuPath.ToId(MailRuPath.Parent(original)!),
            OriginalPath = original,
            TrashedUtc = MailRuStorageProvider.FromSeconds(item.DeletedAt),
            DeletedBy = item.DeletedBy is { } by ? by.ValueKind switch
            {
                JsonValueKind.String => by.GetString(),
                JsonValueKind.Number => by.GetRawText(),
                _ => null,
            } : null,
        };
    }

    private static (long Revision, string Path) ParseHandle(ItemId handle)
    {
        string value = handle.Value;
        int separator = value.IndexOf(':', HandlePrefix.Length);
        if (!value.StartsWith(HandlePrefix, StringComparison.Ordinal)
            || separator < 0
            || !long.TryParse(value.AsSpan(HandlePrefix.Length, separator - HandlePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long revision)
            || MailRuPath.Normalize(value[(separator + 1)..]) is not { } path
            || path == MailRuPath.Root)
        {
            throw new ArgumentException($"'{handle}' is not a handle of a Mail.ru Cloud trash entry.", nameof(handle));
        }

        return (revision, path);
    }
}
