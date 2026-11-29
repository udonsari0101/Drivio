using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync;

internal sealed partial class SugarSyncStorageProvider
{
    /// <summary>
    /// Builds the drive's top level: the sync folders of the sync-folder collection and of every workspace,
    /// the Magic Briefcase, the Web Archive and Mobile Photos (each once, by address), and the readable received
    /// shares. The "Deleted Files" folder is left out. A source other than the sync-folder collection that the
    /// account cannot read is left out rather than failing the listing.
    /// </summary>
    internal async Task<TopLevel> ComposeTopLevelAsync(Connection connection, CancellationToken cancellationToken)
    {
        var items = new List<StorageItem>();
        var own = new HashSet<string>(StringComparer.Ordinal);
        var shares = new Dictionary<string, ShareMode>(StringComparer.Ordinal);
        SugarSyncEndpoints endpoints = connection.Endpoints;
        string? deleted = connection.DeletedPath;

        void AddOwn(string? address, string name, DateTimeOffset? created)
        {
            string? path = endpoints.ToPath(address);
            if (path is null || string.Equals(path, deleted, StringComparison.Ordinal) || !own.Add(path))
            {
                return;
            }

            items.Add(SugarSyncMapper.Folder(name, new SugarSyncHandle(path, ShareMode.Own), SugarSyncHandle.RootId, created, shareRoot: false));
        }

        // The sync-folder collection: required.
        await foreach (SsEntry entry in ListEntriesAsync(connection, connection.SyncFoldersContentsPath, foldersOnly: false, null, cancellationToken).ConfigureAwait(false))
        {
            if (entry.Collection is { } collection)
            {
                AddOwn(collection.Ref, collection.Name, collection.TimeCreated);
            }
        }

        // The sync folders of every workspace (computer).
        if (endpoints.ToPath(connection.User.Workspaces) is { } workspaces)
        {
            try
            {
                var computers = new List<SsCollection>();
                await foreach (SsEntry entry in ListEntriesAsync(connection, workspaces, foldersOnly: false, null, cancellationToken).ConfigureAwait(false))
                {
                    if (entry.Collection is { } collection)
                    {
                        computers.Add(collection);
                    }
                }

                foreach (SsCollection computer in computers)
                {
                    string? contents = endpoints.ToPath(computer.Contents) ?? (endpoints.ToPath(computer.Ref) is { } reference ? reference + "/contents" : null);
                    if (contents is null)
                    {
                        continue;
                    }

                    await foreach (SsEntry entry in ListEntriesAsync(connection, contents, foldersOnly: false, null, cancellationToken).ConfigureAwait(false))
                    {
                        if (entry.Collection is { } collection)
                        {
                            AddOwn(collection.Ref, collection.Name, collection.TimeCreated);
                        }
                    }
                }
            }
            catch (StorageException exception) when (IsSkippable(exception))
            {
                SugarSyncLog.TopLevelSourceSkipped(_logger, exception.Kind);
            }
        }

        // The special folders the user resource names, when the collections above did not list them.
        foreach (string? special in new[] { connection.User.MagicBriefcase, connection.User.WebArchive, connection.User.MobilePhotos })
        {
            string? path = endpoints.ToPath(special);
            if (path is null || own.Contains(path) || string.Equals(path, deleted, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                SsCollection folder = await ReadFolderAsync(connection, new SugarSyncHandle(path, ShareMode.Own), cancellationToken).ConfigureAwait(false);
                AddOwn(special, folder.Name, folder.TimeCreated);
            }
            catch (StorageException exception) when (IsSkippable(exception))
            {
                SugarSyncLog.TopLevelSourceSkipped(_logger, exception.Kind);
            }
        }

        // The folders other users shared with the account.
        if (endpoints.ToPath(connection.User.ReceivedShares) is { } receivedShares)
        {
            try
            {
                const string Operation = "Listing the received shares";
                XDocument document = await connection.Client.GetXmlAsync(
                    new SugarSyncRequest { Method = HttpMethod.Get, Uri = endpoints.Resolve(receivedShares), Operation = Operation },
                    cancellationToken).ConfigureAwait(false);
                foreach (SsReceivedShare share in SugarSyncXml.ReadReceivedShares(document, Operation))
                {
                    if (!share.ReadAllowed)
                    {
                        SugarSyncLog.ShareSkipped(_logger, "the share may not be read");
                        continue;
                    }

                    string? path = endpoints.ToPath(share.SharedFolder);
                    if (path is null)
                    {
                        SugarSyncLog.ShareSkipped(_logger, "the share names no folder on the API host");
                        continue;
                    }

                    ShareMode mode = share.WriteAllowed ? ShareMode.ReadWrite : ShareMode.ReadOnly;
                    if (own.Contains(path) || !shares.TryAdd(path, mode))
                    {
                        continue;
                    }

                    items.Add(SugarSyncMapper.Folder(share.Name, new SugarSyncHandle(path, mode), SugarSyncHandle.RootId, share.TimeReceived, shareRoot: true));
                }
            }
            catch (StorageException exception) when (IsSkippable(exception))
            {
                SugarSyncLog.TopLevelSourceSkipped(_logger, exception.Kind);
            }
        }

        var top = new TopLevel(items.AsReadOnly(), shares.ToFrozenDictionary(StringComparer.Ordinal), own.ToFrozenSet(StringComparer.Ordinal));
        connection.TopLevel = top;
        return top;
    }

    /// <summary>
    /// Enumerates a collection listing (a folder's <c>/contents</c>, the sync-folder or workspace collection)
    /// page by page from the given index, following <c>hasMore</c>.
    /// </summary>
    internal async IAsyncEnumerable<SsEntry> ListEntriesAsync(
        Connection connection,
        string contentsPath,
        bool foldersOnly,
        ItemId? item,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int start = 0;
        while (true)
        {
            SsPage page = await ReadPageAsync(connection, contentsPath, start, SugarSyncConstants.MaxPageSize, foldersOnly, item, cancellationToken).ConfigureAwait(false);
            foreach (SsEntry entry in page.Entries)
            {
                yield return entry;
            }

            if (!page.HasMore || page.End < start || page.Entries.Count == 0)
            {
                yield break;
            }

            start = page.End + 1;
        }
    }

    /// <summary>Reads one page of a collection listing.</summary>
    internal static async Task<SsPage> ReadPageAsync(
        Connection connection,
        string contentsPath,
        int start,
        int max,
        bool foldersOnly,
        ItemId? item,
        CancellationToken cancellationToken)
    {
        const string Operation = "Listing a folder";
        string query = string.Create(CultureInfo.InvariantCulture, $"?start={start}&max={max}") + (foldersOnly ? "&type=folder" : string.Empty);
        XDocument document = await connection.Client.GetXmlAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Get,
                Uri = new Uri(connection.Endpoints.Resolve(contentsPath).AbsoluteUri + query),
                Operation = Operation,
                Item = item,
            },
            cancellationToken).ConfigureAwait(false);
        return SugarSyncXml.ReadPage(document, Operation);
    }

    /// <summary>Whether a failure of an optional top-level source only means that the source is left out.</summary>
    private static bool IsSkippable(StorageException exception) =>
        exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.AccessDenied or StorageErrorKind.NotSupported
            or StorageErrorKind.Unknown or StorageErrorKind.WrongItemType;
}
