using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;

namespace Drivio.Providers.Filen;

internal sealed partial class FilenStorageProvider
{
    private const string SharedRootUuid = "shared-in";
    private const string SharedFolderPrefix = "sd:";
    private const string SharedFilePrefix = "sf:";
    private const string SharedRootName = "Shared with me";
    private readonly ConcurrentDictionary<string, SharedEntry> _sharedEntries = new(StringComparer.Ordinal);

    private sealed record SharedEntry(StorageItem Item, string Parent, FilenFile? File);

    private static ItemId SharedFolder(string uuid) => new(SharedFolderPrefix + uuid);

    private static ItemId SharedFile(string uuid) => new(SharedFilePrefix + uuid);

    private static bool TrySharedId(ItemId id, out string uuid, out bool isFolder)
    {
        isFolder = id.Value.StartsWith(SharedFolderPrefix, StringComparison.Ordinal);
        if ((isFolder || id.Value.StartsWith(SharedFilePrefix, StringComparison.Ordinal)) && id.Value.Length > 3)
        {
            uuid = id.Value[3..];
            return true;
        }

        uuid = string.Empty;
        return false;
    }

    private static StorageItem SharedRootItem(Connection connection, string name) => new()
    {
        Id = SharedFolder(SharedRootUuid),
        ParentId = FilenHandle.Folder(connection.Root),
        Name = name,
        Kind = ItemKind.Folder,
        Flags = ItemFlags.ReadOnly | ItemFlags.Implicit,
        Permissions = ItemPermissions.Read | ItemPermissions.ListChildren,
    };

    private static string SharedRootDisplayName(IEnumerable<string> ownNames)
    {
        var names = new HashSet<string>(ownNames, StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(SharedRootName))
        {
            return SharedRootName;
        }

        for (int index = 2; ; index++)
        {
            string candidate = $"{SharedRootName} ({index})";
            if (!names.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private async Task<IReadOnlyList<SharedEntry>> ReadSharedAsync(Connection connection, string parent, CancellationToken cancellationToken)
    {
        SharedInResponse response = await Api.PostAsync(
            "/v3/shared/in",
            new UuidRequest(parent),
            FilenJsonContext.Default.UuidRequest,
            FilenJsonContext.Default.SharedInResponse,
            cancellationToken,
            SharedFolder(parent)).ConfigureAwait(false);

        if ((response.Folders?.Count ?? 0) == 0 && (response.Uploads?.Count ?? 0) == 0)
        {
            foreach ((string key, SharedEntry entry) in _sharedEntries)
            {
                if (entry.Parent == parent)
                {
                    _sharedEntries.TryRemove(key, out _);
                }
            }

            return [];
        }

        if (connection.Keyring.PrivateKey is not { } privateKey)
        {
            throw new StorageException(StorageErrorKind.Integrity, "The account's private key is unavailable for incoming shares.");
        }

        using RSA rsa = RSA.Create();
        try
        {
            byte[] der = Convert.FromBase64String(privateKey);
            try
            {
                rsa.ImportPkcs8PrivateKey(der, out _);
            }
            catch (CryptographicException)
            {
                rsa.ImportRSAPrivateKey(der, out _);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(der);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw new StorageException(StorageErrorKind.Integrity, "The incoming share private key is invalid.", exception);
        }

        var result = new List<SharedEntry>((response.Folders?.Count ?? 0) + (response.Uploads?.Count ?? 0));
        int undecryptable = 0;
        foreach (SharedInFolder entry in response.Folders ?? [])
        {
            if (string.IsNullOrEmpty(entry.Uuid) || !TryPrivateMetadata(rsa, entry.Metadata, FilenJsonContext.Default.FilenFolderMetadata, out FilenFolderMetadata? metadata)
                || metadata is not { Name.Length: > 0 })
            {
                undecryptable++;
                continue;
            }

            string place = string.IsNullOrEmpty(entry.Parent) ? SharedRootUuid : entry.Parent;
            var folder = new FilenFolder(entry.Uuid, place, metadata.Name, entry.Timestamp);
            StorageItem item = FilenEntries.ToItem(folder, isRoot: false) with
            {
                Id = SharedFolder(entry.Uuid),
                ParentId = SharedFolder(place),
                Flags = ItemFlags.SharedWithMe | ItemFlags.ReadOnly | (place == SharedRootUuid ? ItemFlags.ShareRoot : ItemFlags.None),
                Permissions = ItemPermissions.Read | ItemPermissions.ListChildren | ItemPermissions.Copy,
                Owner = entry.SharerEmail,
            };
            result.Add(new SharedEntry(item, parent, null));
        }

        foreach (SharedInFile entry in response.Uploads ?? [])
        {
            if (string.IsNullOrEmpty(entry.Uuid) || !TryPrivateMetadata(rsa, entry.Metadata, FilenJsonContext.Default.FilenFileMetadata, out FilenFileMetadata? metadata)
                || metadata is not { Name.Length: > 0, Key.Length: > 0, Size: >= 0 })
            {
                undecryptable++;
                continue;
            }

            string place = string.IsNullOrEmpty(entry.Parent) ? SharedRootUuid : entry.Parent;
            var file = new FilenFile(entry.Uuid, place, metadata, entry.Metadata!, entry.Region ?? string.Empty,
                entry.Bucket ?? string.Empty, entry.Chunks > 0 || metadata.Size == 0 ? entry.Chunks : FilenEntries.ChunkCount(metadata.Size),
                entry.Version, entry.Timestamp);
            StorageItem item = FilenEntries.ToItem(file) with
            {
                Id = SharedFile(entry.Uuid),
                ParentId = SharedFolder(place),
                Flags = ItemFlags.SharedWithMe | ItemFlags.ReadOnly | (place == SharedRootUuid ? ItemFlags.ShareRoot : ItemFlags.None),
                Permissions = ItemPermissions.Read | ItemPermissions.Copy,
                Owner = entry.SharerEmail,
            };
            result.Add(new SharedEntry(item, parent, file));
        }

        if (undecryptable > 0)
        {
            FilenLog.UndecryptableItems(_logger, undecryptable);
        }

        var live = new HashSet<string>(result.Select(entry => entry.Item.Id.Value), StringComparer.Ordinal);
        foreach ((string key, SharedEntry entry) in _sharedEntries)
        {
            if (entry.Parent == parent && !live.Contains(key))
            {
                _sharedEntries.TryRemove(key, out _);
            }
        }

        foreach (SharedEntry entry in result)
        {
            _sharedEntries[entry.Item.Id.Value] = entry;
        }

        return result.OrderBy(entry => entry.Item.Kind).ThenBy(entry => entry.Item.Id.Value, StringComparer.Ordinal).ToArray();
    }

    private static bool TryPrivateMetadata<T>(RSA rsa, string? encoded, JsonTypeInfo<T> typeInfo, out T? metadata)
    {
        metadata = default;
        if (string.IsNullOrEmpty(encoded))
        {
            return false;
        }

        try
        {
            byte[] plaintext = rsa.Decrypt(Convert.FromBase64String(encoded), RSAEncryptionPadding.OaepSHA512);
            try
            {
                metadata = JsonSerializer.Deserialize(plaintext, typeInfo);
                return metadata is not null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            return false;
        }
    }

    private async Task<SharedEntry?> FindSharedAsync(Connection connection, ItemId id, CancellationToken cancellationToken)
    {
        if (!TrySharedId(id, out _, out _))
        {
            return null;
        }

        if (_sharedEntries.TryGetValue(id.Value, out SharedEntry? cached))
        {
            return (await ReadSharedAsync(connection, cached.Parent, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(entry => entry.Item.Id == id);
        }

        // Direct lookups after a reconnect have no parent hint. Walk a bounded incoming-share tree.
        var pending = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue(SharedRootUuid);
        while (pending.Count > 0 && seen.Count < 512)
        {
            string parent = pending.Dequeue();
            if (!seen.Add(parent))
            {
                continue;
            }

            IReadOnlyList<SharedEntry> entries = await ReadSharedAsync(connection, parent, cancellationToken).ConfigureAwait(false);
            if (entries.FirstOrDefault(entry => entry.Item.Id == id) is { } found)
            {
                return found;
            }

            foreach (SharedEntry entry in entries.Where(entry => entry.Item.Kind == ItemKind.Folder))
            {
                pending.Enqueue(entry.Item.Id.Value[SharedFolderPrefix.Length..]);
            }
        }

        return null;
    }
}
