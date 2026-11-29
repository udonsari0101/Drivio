using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.MicrosoftGraph;

internal sealed partial class SharePointRestClient
{
    private const string TrashPrefix = "sptrash:";
    private const string SecondStageTrashPrefix = "sptrash2:";
    private const string TrashFields = "$select=Id,LeafName,LeafNamePath,DirName,DirNamePath,ItemType,Size,DeletedDate,ItemState";

    internal async IAsyncEnumerable<TrashPage> ListTrashAsync(
        TrashListOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        options ??= new TrashListOptions();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<TrashEntry> entries;
        try
        {
            Uri site = await GetMountedSiteAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<TrashRoot> roots = await GetTrashRootsAsync(site, cancellationToken).ConfigureAwait(false);
            if (options.OriginalFolder is { } folder)
            {
                if (folder != GraphIds.SiteRoot)
                {
                    if (GraphIds.IsVirtual(folder))
                    {
                        throw StorageException.NotSupported("filtering by this virtual folder");
                    }

                    Uri filter = await GetGraphItemWebUrlAsync(GraphIds.Parse(folder), cancellationToken).ConfigureAwait(false);
                    string filterPath = DecodeUrlPath(filter);
                    roots = roots.Where(root => string.Equals(filter.Host, site.Host, StringComparison.OrdinalIgnoreCase)
                            && SameOrChild(filterPath, root.Path))
                        .Select(root => root with { Path = filterPath }).ToArray();
                }
            }

            entries = [];
            var seen = new HashSet<Guid>();
            await foreach (JsonElement value in ListValuesAsync(site,
                "web/RecycleBin?" + TrashFields, cancellationToken).ConfigureAwait(false))
            {
                if (ParseTrash(value, site, roots, secondStage: false, out _) is { } entry)
                {
                    CheckUniqueTrashId(seen, entry);
                    entries.Add(entry);
                }

                if (entries.Count > 100_000)
                {
                    throw StorageException.Transient("The SharePoint recycle bin is too large to list safely.");
                }
            }

            // Site.RecycleBin also includes the second stage. Access to it may be restricted to site owners.
            // A denied or unavailable site collection must not remove access to the first-stage web bin.
            var secondStageEntries = new List<TrashEntry>();
            var secondStageSeen = new HashSet<Guid>(seen);
            try
            {
                await foreach (JsonElement value in ListValuesAsync(site,
                    "site/RecycleBin?" + TrashFields, cancellationToken).ConfigureAwait(false))
                {
                    if (ParseTrash(value, site, roots, secondStage: true, out _) is { } entry)
                    {
                        CheckUniqueTrashId(secondStageSeen, entry);
                        secondStageEntries.Add(entry);
                    }

                    if (entries.Count + secondStageEntries.Count > 100_000)
                    {
                        throw StorageException.Transient("The SharePoint recycle bin is too large to list safely.");
                    }
                }
            }
            catch (StorageException exception) when (exception.Kind is StorageErrorKind.AccessDenied or StorageErrorKind.NotFound)
            {
                // The first-stage entries remain usable without site-collection administration rights.
                secondStageEntries.Clear();
            }

            entries.AddRange(secondStageEntries);
        }
        finally
        {
            _operationGate.Release();
        }

        int offset = 0;
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', entries.Select(entry => entry.Item.Id.Value + "|" + entry.OriginalPath)))))[..16];
        if (options.ContinuationToken is { } continuation)
        {
            string[] parts = continuation.Split('/');
            int slash = continuation.IndexOf('/', StringComparison.Ordinal);
            if (slash <= 0
                || parts.Length != 3
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out offset)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                || count != entries.Count || offset > count || !string.Equals(parts[2], fingerprint, StringComparison.Ordinal))
            {
                throw StorageException.Conflict(ItemId.Empty, "The SharePoint recycle bin changed during listing.");
            }
        }

        int pageSize = Math.Clamp(options.PageSize ?? 200, 1, 1000);
        for (int start = offset; start < entries.Count; start += pageSize)
        {
            int end = Math.Min(start + pageSize, entries.Count);
            string? next = end < entries.Count ? $"{end}/{entries.Count}/{fingerprint}" : null;
            yield return new TrashPage(entries.GetRange(start, end - start), next);
        }
    }

    internal async Task<StorageItem> RestoreTrashAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        options ??= new RestoreOptions();
        if (options.Parent is not null || options.Name is not null || options.Conflict != ConflictPolicy.Fail)
        {
            throw StorageException.NotSupported("restoring a SharePoint recycle-bin item to another destination or with another conflict rule");
        }

        (Guid id, bool secondStage) = ParseTrashId(trashedItem);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Uri site = await GetMountedSiteAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<TrashRoot> roots = await GetTrashRootsAsync(site, cancellationToken).ConfigureAwait(false);
            string path = (secondStage ? "site" : "web") + "/RecycleBin(guid'"
                + id.ToString("D", CultureInfo.InvariantCulture) + "')";
            using JsonDocument found = await SendJsonAsync(site, HttpMethod.Get, path + "?" + TrashFields, cancellationToken).ConfigureAwait(false);
            TrashEntry entry = ParseTrash(found.RootElement, site, roots, secondStage, out TrashRoot? root)
                ?? throw StorageException.NotSupported("restoring a recycle-bin item outside the mounted drive");
            if (entry.Item.Id != trashedItem)
            {
                throw StorageException.UntrustedServer("SharePoint returned a different recycle-bin item.");
            }

            using JsonDocument ignored = await SendJsonAsync(site, HttpMethod.Post, path + "/restore()", cancellationToken).ConfigureAwait(false);
            return await FindRestoredItemAsync(root!, entry.OriginalPath!, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<IReadOnlyList<TrashRoot>> GetTrashRootsAsync(Uri site, CancellationToken cancellationToken)
    {
        GraphConnection connection = provider.RequireConnection();
        if (connection.Kind == GraphRootKind.SharedWithMe)
        {
            throw StorageException.NotSupported("the recycle bin of items shared by other accounts");
        }

        if (connection.Kind == GraphRootKind.SiteLibraries)
        {
            var siteRoots = new List<TrashRoot>(connection.Libraries.Count);
            foreach (GraphLibrary library in connection.Libraries)
            {
                Uri libraryUrl = await GetGraphItemWebUrlAsync(library.Root, cancellationToken).ConfigureAwait(false);
                string libraryPath = DecodeUrlPath(libraryUrl);
                if (!string.Equals(libraryUrl.Host, site.Host, StringComparison.OrdinalIgnoreCase)
                    || !SameOrChild(libraryPath, DecodeUrlPath(site)))
                {
                    throw StorageException.UntrustedServer("A document library differs from the mounted SharePoint site.");
                }

                siteRoots.Add(new TrashRoot(library.Root, libraryPath));
            }

            return siteRoots;
        }

        if (connection.Root is not { } root)
        {
            return [];
        }

        Uri url = await GetGraphItemWebUrlAsync(root, cancellationToken).ConfigureAwait(false);
        string path = DecodeUrlPath(url);
        if (!string.Equals(url.Host, site.Host, StringComparison.OrdinalIgnoreCase)
            || !SameOrChild(path, DecodeUrlPath(site)))
        {
            throw StorageException.UntrustedServer("The mounted folder differs from its SharePoint site.");
        }

        return [new TrashRoot(root, path)];
    }

    private async Task<Uri> GetGraphItemWebUrlAsync(GraphRef reference, CancellationToken cancellationToken)
    {
        JsonElement value = await provider.Client.GetJsonAsync(
            provider.Client.Resolve(reference.Path + "?$select=id,webUrl"), "GET mounted folder URL",
            reference.ToItemId(), GraphErrorContext.Item, cancellationToken).ConfigureAwait(false);
        if (!Uri.TryCreate(value.GetString("webUrl"), UriKind.Absolute, out Uri? url))
        {
            throw StorageException.NotSupported("the mounted folder's SharePoint URL");
        }

        return ValidateItemUrl(url, provider.Endpoints.Cloud);
    }

    private static TrashEntry? ParseTrash(JsonElement value, Uri site, IReadOnlyList<TrashRoot> roots, bool secondStage, out TrashRoot? root)
    {
        root = null;
        long? stage = value.GetInt64("ItemState");
        if (secondStage ? stage != 2 : stage is not (null or 1))
        {
            return null;
        }

        // The ResourcePath members are already decoded. In the legacy response only DirName is a URL.
        string? name = value.GetObject("LeafNamePath")?.GetString("DecodedUrl") ?? value.GetString("LeafName");
        string? dir = value.GetObject("DirNamePath")?.GetString("DecodedUrl");
        if (dir is null && value.GetString("DirName") is { } legacyDir && !legacyDir.Contains('#'))
        {
            dir = Uri.UnescapeDataString(legacyDir);
        }

        if (!Guid.TryParse(value.GetString("Id"), out Guid id) || id == Guid.Empty
            || !StoragePath.IsValidSegment(name) || name.IndexOfAny(['\\', ':', '?']) >= 0 || name.Any(char.IsControl)
            || dir is null
            || value.GetInt64("ItemType") is not (1 or 5))
        {
            return null;
        }

        string? original = GetOriginalPath(site, dir, name, secondStage);
        root = original is null ? null : roots.FirstOrDefault(candidate => SameOrChild(original, candidate.Path));
        if (root is null)
        {
            return null;
        }

        ItemKind kind = value.GetInt64("ItemType") == 5 ? ItemKind.Folder : ItemKind.File;
        DateTimeOffset? deleted = DateTimeOffset.TryParse(value.GetString("DeletedDate"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset when) ? when : null;
        return new TrashEntry
        {
            Item = new StorageItem
            {
                Id = new ItemId((secondStage ? SecondStageTrashPrefix : TrashPrefix)
                    + id.ToString("D", CultureInfo.InvariantCulture)),
                Name = name,
                Kind = kind,
                Size = value.GetInt64("Size"),
                Flags = ItemFlags.Trashed,
            },
            OriginalPath = "/" + original![root.Path.TrimEnd('/').Length..].TrimStart('/'),
            TrashedUtc = deleted,
        };
    }

    private static string? GetOriginalPath(Uri site, string directory, string name, bool secondStage)
    {
        if (directory.IndexOfAny(['\\', ':', '?']) >= 0 || directory.Any(char.IsControl)
            || directory.Contains("//", StringComparison.Ordinal))
        {
            return null;
        }

        string dir = directory.Trim('/');
        if (dir.Split('/').Any(segment => segment is "." or ".."))
        {
            return null;
        }

        string sitePath = DecodeUrlPath(site);
        string siteNoSlash = sitePath.Trim('/');
        string fullDir;
        if (directory.StartsWith('/') || string.Equals(dir, siteNoSlash, StringComparison.OrdinalIgnoreCase)
            || dir.StartsWith(siteNoSlash + "/", StringComparison.OrdinalIgnoreCase))
        {
            fullDir = "/" + dir;
        }
        else if (secondStage || dir.StartsWith("sites/", StringComparison.OrdinalIgnoreCase)
            || dir.StartsWith("personal/", StringComparison.OrdinalIgnoreCase)
            || dir.StartsWith("teams/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        else
        {
            fullDir = sitePath + "/" + dir;
        }
        return fullDir.TrimEnd('/') + "/" + name;
    }

    private static string DecodeUrlPath(Uri url) => Uri.UnescapeDataString(url.AbsolutePath).TrimEnd('/');

    // Both operands are already decoded. A literal percent sequence is part of the file or folder name.
    private static bool SameOrChild(string child, string parent)
    {
        return string.Equals(child, parent, StringComparison.OrdinalIgnoreCase)
            || child.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<StorageItem> FindRestoredItemAsync(TrashRoot root, string relative, CancellationToken cancellationToken)
    {
        string encoded = string.Join('/', relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(GraphPaths.Segment));
        string graphPath = root.Reference.Path + ":/" + encoded + ":?$select=" + GraphConstants.ItemSelect;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            JsonElement? current = await provider.Client.TryGetJsonAsync(
                provider.Client.Resolve(graphPath), "GET restored item", null, cancellationToken).ConfigureAwait(false);
            if (current is { } found)
            {
                return GraphJson.ReadItem(found, root.Reference.DriveId, root.Reference.DriveId);
            }

            if (attempt < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
            }
        }

        throw StorageException.Transient("SharePoint restored the item, but Microsoft Graph has not made it visible yet.");
    }

    private static void CheckUniqueTrashId(HashSet<Guid> seen, TrashEntry entry)
    {
        string idText = entry.Item.Id.Value;
        int colon = idText.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || !Guid.TryParse(idText[(colon + 1)..], out Guid id) || !seen.Add(id))
        {
            throw StorageException.Transient("SharePoint returned the same recycle-bin ID more than once.");
        }
    }

    private static (Guid Id, bool SecondStage) ParseTrashId(ItemId item)
    {
        bool secondStage = item.Value.StartsWith(SecondStageTrashPrefix, StringComparison.Ordinal);
        string prefix = secondStage ? SecondStageTrashPrefix : TrashPrefix;
        if (!item.Value.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParse(item.Value[prefix.Length..], out Guid id) || id == Guid.Empty)
        {
            throw StorageException.NotFound(item);
        }

        return (id, secondStage);
    }

    private sealed record TrashRoot(GraphRef Reference, string Path);
}
