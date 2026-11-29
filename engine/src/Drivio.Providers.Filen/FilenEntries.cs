using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;

namespace Drivio.Providers.Filen;

/// <summary>
/// The handles of a Filen drive: <c>d:&lt;uuid&gt;</c> for a folder, <c>f:&lt;uuid&gt;</c> for a file. The service
/// addresses items by uuid and keeps the uuid across rename and move; new content of a file gets a new uuid.
/// </summary>
internal static class FilenHandle
{
    private const string FolderPrefix = "d:";
    private const string FilePrefix = "f:";

    /// <summary>The handle of a folder.</summary>
    public static ItemId Folder(string uuid) => new(FolderPrefix + uuid);

    /// <summary>The handle of a file.</summary>
    public static ItemId File(string uuid) => new(FilePrefix + uuid);

    /// <summary>Reads a handle; <c>false</c> when it is not one of this provider.</summary>
    public static bool TryParse(ItemId id, [NotNullWhen(true)] out string? uuid, out bool isFolder)
    {
        string value = id.Value;
        isFolder = value.StartsWith(FolderPrefix, StringComparison.Ordinal);
        if ((isFolder || value.StartsWith(FilePrefix, StringComparison.Ordinal)) && value.Length > 2)
        {
            uuid = value[2..];
            return true;
        }

        uuid = null;
        return false;
    }

    /// <summary>Reads a handle or fails as a caller error.</summary>
    /// <exception cref="ArgumentException">Not a handle of this provider.</exception>
    public static (string Uuid, bool IsFolder) Parse(ItemId id, string parameterName) =>
        TryParse(id, out string? uuid, out bool isFolder)
            ? (uuid, isFolder)
            : id.Value.StartsWith("sd:", StringComparison.Ordinal) || id.Value.StartsWith("sf:", StringComparison.Ordinal)
                ? throw StorageException.AccessDenied("changing an incoming shared item", id)
            : throw new ArgumentException($"'{id}' is not a handle of a Filen drive.", parameterName);
}

/// <summary>A decrypted file: where its chunks are and what its metadata says.</summary>
/// <param name="Uuid">The file's uuid.</param>
/// <param name="Parent">The uuid of the folder it is in (for a trashed file: the folder it was deleted from).</param>
/// <param name="Metadata">The decrypted metadata.</param>
/// <param name="EncryptedMetadata">The metadata as stored, for the change token.</param>
/// <param name="Region">The region of its chunks.</param>
/// <param name="Bucket">The bucket of its chunks.</param>
/// <param name="Chunks">The number of chunks.</param>
/// <param name="Version">The content encryption version.</param>
/// <param name="Timestamp">The service's time stamp of the upload (Unix seconds or milliseconds).</param>
internal sealed record FilenFile(
    string Uuid,
    string Parent,
    FilenFileMetadata Metadata,
    string EncryptedMetadata,
    string Region,
    string Bucket,
    int Chunks,
    int Version,
    long Timestamp)
{
    /// <summary>The file name.</summary>
    public string Name => Metadata.Name ?? string.Empty;

    /// <summary>The content length.</summary>
    public long Size => Metadata.Size;

    /// <summary>The content key. Confidential.</summary>
    public string Key => Metadata.Key ?? string.Empty;

    /// <summary>Hides the key.</summary>
    public override string ToString() => $"FilenFile {{ Uuid = {Uuid}, Size = {Size} }}";
}

/// <summary>A decrypted folder.</summary>
/// <param name="Uuid">The folder's uuid.</param>
/// <param name="Parent">The uuid of the folder it is in; <c>null</c> when the service did not say.</param>
/// <param name="Name">The decrypted name.</param>
/// <param name="Timestamp">The service's creation time stamp (Unix seconds or milliseconds).</param>
internal sealed record FilenFolder(string Uuid, string? Parent, string Name, long Timestamp);

/// <summary>Decryption of the service's records and their mapping to <see cref="StorageItem"/>.</summary>
internal static class FilenEntries
{
    /// <summary>Values below this are Unix seconds, above it milliseconds (the boundary is in 1973 as milliseconds and in 5138 as seconds).</summary>
    private const long MillisecondThreshold = 100_000_000_000L;

    private const long MaxMilliseconds = 253_402_300_799_999L;

    /// <summary>Decrypts a file of a listing or a version list; <c>null</c> when the keys do not open its metadata.</summary>
    public static FilenFile? DecryptFile(DirContentFile entry, FilenKeyring keyring)
    {
        if (string.IsNullOrEmpty(entry.Uuid) || !TryDecryptFileMetadata(entry.Metadata, keyring, out FilenFileMetadata? metadata))
        {
            return null;
        }

        return new FilenFile(
            entry.Uuid,
            entry.Parent ?? string.Empty,
            metadata,
            entry.Metadata!,
            entry.Region ?? string.Empty,
            entry.Bucket ?? string.Empty,
            entry.Chunks > 0 || metadata.Size == 0 ? entry.Chunks : ChunkCount(metadata.Size),
            entry.Version,
            entry.Timestamp);
    }

    /// <summary>Decrypts the answer of <c>/v3/file</c>; <c>null</c> when the keys do not open its metadata.</summary>
    public static FilenFile? DecryptFile(FileInfoResponse info, FilenKeyring keyring)
    {
        if (string.IsNullOrEmpty(info.Uuid) || !TryDecryptFileMetadata(info.Metadata, keyring, out FilenFileMetadata? metadata))
        {
            return null;
        }

        return new FilenFile(
            info.Uuid,
            info.Parent ?? string.Empty,
            metadata,
            info.Metadata!,
            info.Region ?? string.Empty,
            info.Bucket ?? string.Empty,
            ChunkCount(metadata.Size),
            info.Version,
            info.Timestamp ?? 0);
    }

    /// <summary>Decrypts a folder of a listing; <c>null</c> when the keys do not open its name.</summary>
    public static FilenFolder? DecryptFolder(DirContentFolder entry, FilenKeyring keyring) =>
        string.IsNullOrEmpty(entry.Uuid) || !TryDecryptFolderName(entry.Name, keyring, out string? name)
            ? null
            : new FilenFolder(entry.Uuid, entry.Parent, name, entry.Timestamp);

    /// <summary>Decrypts the answer of <c>/v3/dir</c>; <c>null</c> when the keys do not open its name.</summary>
    public static FilenFolder? DecryptFolder(DirInfoResponse info, FilenKeyring keyring) =>
        string.IsNullOrEmpty(info.Uuid) || !TryDecryptFolderName(info.NameEncrypted, keyring, out string? name)
            ? null
            : new FilenFolder(info.Uuid, info.Parent, name, info.Timestamp ?? 0);

    /// <summary>The number of 1 MiB chunks of a content length.</summary>
    public static int ChunkCount(long size) => size <= 0 ? 0 : (int)(((size - 1) / FilenCrypto.ChunkSize) + 1);

    /// <summary>The name metadata of a folder: <c>{"name": …}</c>.</summary>
    public static string FolderNameJson(string name) =>
        JsonSerializer.Serialize(new FilenFolderMetadata { Name = name }, FilenJsonContext.Default.FilenFolderMetadata);

    /// <summary>The metadata of a file as JSON.</summary>
    public static string FileMetadataJson(FilenFileMetadata metadata) =>
        JsonSerializer.Serialize(metadata, FilenJsonContext.Default.FilenFileMetadata);

    /// <summary>A time of the service: Unix seconds or milliseconds; <c>null</c> when missing or out of range.</summary>
    public static DateTimeOffset? FromServiceTime(long? value)
    {
        if (value is not { } raw || raw <= 0)
        {
            return null;
        }

        long milliseconds = raw < MillisecondThreshold ? raw * 1000 : raw;
        return milliseconds <= MaxMilliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
    }

    /// <summary>A time as the Unix milliseconds the service's clients write.</summary>
    public static long ToServiceTime(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    /// <summary>The change token of a file: its uuid (content never changes under a uuid) and a digest of its stored metadata.</summary>
    public static string VersionOf(FilenFile file) =>
        file.Uuid + "." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file.EncryptedMetadata)).AsSpan(0, 8));

    /// <summary>The item of a file.</summary>
    public static StorageItem ToItem(FilenFile file, ItemFlags flags = ItemFlags.None) => new()
    {
        Id = FilenHandle.File(file.Uuid),
        ParentId = string.IsNullOrEmpty(file.Parent) ? null : FilenHandle.Folder(file.Parent),
        Name = file.Name,
        Kind = ItemKind.File,
        Size = file.Size,
        ModifiedUtc = FromServiceTime(file.Metadata.LastModified) ?? FromServiceTime(file.Timestamp),
        CreatedUtc = FromServiceTime(file.Metadata.Creation),
        Version = VersionOf(file),
        ContentVersion = file.Uuid,
        MimeType = string.IsNullOrWhiteSpace(file.Metadata.Mime) ? null : file.Metadata.Mime,
        Flags = flags,
    };

    /// <summary>The item of a folder; the root has no parent and an empty name.</summary>
    public static StorageItem ToItem(FilenFolder folder, bool isRoot, ItemFlags flags = ItemFlags.None) => new()
    {
        Id = FilenHandle.Folder(folder.Uuid),
        ParentId = isRoot || string.IsNullOrEmpty(folder.Parent) ? null : FilenHandle.Folder(folder.Parent),
        Name = isRoot ? string.Empty : folder.Name,
        Kind = ItemKind.Folder,
        ModifiedUtc = FromServiceTime(folder.Timestamp),
        CreatedUtc = FromServiceTime(folder.Timestamp),
        Flags = flags,
    };

    /// <summary>Decrypts and parses file metadata; <c>false</c> when no key opens it or it lacks a name or key.</summary>
    public static bool TryDecryptFileMetadata(string? encrypted, FilenKeyring keyring, [NotNullWhen(true)] out FilenFileMetadata? metadata)
    {
        metadata = null;
        if (!keyring.TryDecrypt(encrypted, out string? json))
        {
            return false;
        }

        try
        {
            metadata = JsonSerializer.Deserialize(json, FilenJsonContext.Default.FilenFileMetadata);
        }
        catch (JsonException)
        {
            return false;
        }

        return metadata is { Name.Length: > 0, Key.Length: > 0, Size: >= 0 };
    }

    private static bool TryDecryptFolderName(string? encrypted, FilenKeyring keyring, [NotNullWhen(true)] out string? name)
    {
        name = null;
        if (!keyring.TryDecrypt(encrypted, out string? json))
        {
            return false;
        }

        try
        {
            name = JsonSerializer.Deserialize(json, FilenJsonContext.Default.FilenFolderMetadata)?.Name;
        }
        catch (JsonException)
        {
            return false;
        }

        return !string.IsNullOrEmpty(name);
    }
}
