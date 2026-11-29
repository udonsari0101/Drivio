using System.Text.Json.Serialization;

namespace Drivio.Core.Storage;

/// <summary>What an entry of a store is.</summary>
public enum ItemKind
{
    /// <summary>A file with a byte stream.</summary>
    File = 0,

    /// <summary>A folder (collection, prefix, container, shared-drive root, package).</summary>
    Folder = 1,

    /// <summary>
    /// A pointer to another item (cloud shortcut, remote/shared item reference, symbolic link).
    /// <see cref="StorageItem.TargetId"/> and/or <see cref="StorageItem.LinkTarget"/> tell where it points.
    /// Providers resolve links to the target's kind whenever they can do so cheaply and only report this
    /// kind for links they could not resolve.
    /// </summary>
    Link = 2,

    /// <summary>
    /// A cloud-native document without a byte stream of its own (online word-processor, spreadsheet,
    /// presentation, drawing). It can only be opened in the browser through <see cref="StorageItem.WebUrl"/>
    /// or read through an export format (<see cref="StorageItem.ExportFormats"/>,
    /// <see cref="ReadOptions.ExportMimeType"/>).
    /// </summary>
    NativeDocument = 3,
}

/// <summary>Facts about an item that are either true or not. Absent flags mean "no" or "unknown".</summary>
[Flags]
public enum ItemFlags
{
    /// <summary>No flag.</summary>
    None = 0,

    /// <summary>The store marks the item read-only (attribute, permission bits, read-only share).</summary>
    ReadOnly = 1 << 0,

    /// <summary>The store marks the item hidden. Dot-file handling is a file-system option and not expressed here.</summary>
    Hidden = 1 << 1,

    /// <summary>The store carries the Windows "system" attribute for the item.</summary>
    System = 1 << 2,

    /// <summary>The item is shared with other accounts or through a link.</summary>
    Shared = 1 << 3,

    /// <summary>The item belongs to somebody else and was shared with the signed-in account.</summary>
    SharedWithMe = 1 << 4,

    /// <summary>The item is the top of a share (incoming or outgoing), as opposed to something inside one.</summary>
    ShareRoot = 1 << 5,

    /// <summary>The item is in the service's trash. Only reported by <see cref="ITrashOperations"/> listings.</summary>
    Trashed = 1 << 6,

    /// <summary>The service refuses to deliver the content to this account (viewer without download right, owner disabled downloads).</summary>
    NotDownloadable = 1 << 7,

    /// <summary>A synthetic folder that exists only because items exist below it (key prefix without a marker object).</summary>
    Implicit = 1 << 8,

    /// <summary>The item is locked on the server (by anyone). Details come from <see cref="IFileLockOperations"/>.</summary>
    Locked = 1 << 9,

    /// <summary>The item is checked out (by anyone). Details come from <see cref="ICheckOutOperations"/>.</summary>
    CheckedOut = 1 << 10,

    /// <summary>The content sits in an archive storage class and must be restored on the service before it can be read.</summary>
    Archived = 1 << 11,

    /// <summary>The service flagged the content (abuse, malware, copyright or policy) and restricts access to it.</summary>
    Restricted = 1 << 12,

    /// <summary>A folder-like bundle the service treats as one document (for example a notebook package).</summary>
    Package = 1 << 13,

    /// <summary>A link whose target does not exist or cannot be read.</summary>
    BrokenLink = 1 << 14,

    /// <summary>A special file-system object without regular content (device, socket, pipe).</summary>
    Special = 1 << 15,

    /// <summary>The service keeps earlier versions of this item (see <see cref="IRevisionOperations"/>).</summary>
    Versioned = 1 << 16,

    /// <summary>A provider-side thumbnail or preview exists (see <see cref="IThumbnailSource"/>).</summary>
    HasThumbnail = 1 << 17,

    /// <summary>The store carries the Windows "archive" attribute for the item.</summary>
    ArchiveAttribute = 1 << 18,
}

/// <summary>
/// What the signed-in account may do with one item, when the service tells. A missing value on
/// <see cref="StorageItem.Permissions"/> means "not reported": the caller assumes everything is allowed and
/// learns otherwise from <see cref="StorageErrorKind.AccessDenied"/>.
/// </summary>
[Flags]
public enum ItemPermissions
{
    /// <summary>Nothing is allowed.</summary>
    None = 0,

    /// <summary>Download the content (files) or see the item at all.</summary>
    Read = 1 << 0,

    /// <summary>Replace the content of a file.</summary>
    Write = 1 << 1,

    /// <summary>Enumerate the children of a folder.</summary>
    ListChildren = 1 << 2,

    /// <summary>Create files and folders inside a folder.</summary>
    AddChildren = 1 << 3,

    /// <summary>Rename the item in place.</summary>
    Rename = 1 << 4,

    /// <summary>Move the item to another folder.</summary>
    Move = 1 << 5,

    /// <summary>Delete or trash the item.</summary>
    Delete = 1 << 6,

    /// <summary>Copy the item on the server.</summary>
    Copy = 1 << 7,

    /// <summary>Create or change share links and invitations.</summary>
    Share = 1 << 8,

    /// <summary>List and download earlier versions.</summary>
    ReadRevisions = 1 << 9,

    /// <summary>Everything.</summary>
    All = Read | Write | ListChildren | AddChildren | Rename | Move | Delete | Copy | Share | ReadRevisions,
}

/// <summary>
/// A content digest reported by the store.
/// </summary>
/// <param name="Algorithm">One of <see cref="HashAlgorithms"/>, lower-case.</param>
/// <param name="Value">
/// The digest as lower-case hexadecimal text. Providers convert other encodings (Base64, upper-case) so that
/// two values of the same algorithm can be compared ordinally.
/// </param>
public sealed record ContentHash(string Algorithm, string Value)
{
    /// <summary>
    /// <c>true</c> when both digests use the same algorithm and have the same value (hexadecimal digits are
    /// compared without regard to case). <c>false</c> when <paramref name="other"/> is <c>null</c> or the
    /// algorithms differ, which means "cannot tell", not "different content".
    /// </summary>
    public bool Matches(ContentHash? other) =>
        other is not null
        && string.Equals(Algorithm, other.Algorithm, StringComparison.Ordinal)
        && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Names of the digest algorithms stores report, as used in <see cref="ContentHash.Algorithm"/>.</summary>
public static class HashAlgorithms
{
    /// <summary>MD5 of the whole content.</summary>
    public const string Md5 = "md5";

    /// <summary>SHA-1 of the whole content.</summary>
    public const string Sha1 = "sha1";

    /// <summary>SHA-256 of the whole content.</summary>
    public const string Sha256 = "sha256";

    /// <summary>CRC-32 (IEEE) of the whole content.</summary>
    public const string Crc32 = "crc32";

    /// <summary>CRC-32C (Castagnoli) of the whole content.</summary>
    public const string Crc32C = "crc32c";

    /// <summary>The rolling XOR hash Microsoft Graph reports for drive items.</summary>
    public const string QuickXor = "quickxor";

    /// <summary>The block-wise SHA-256 hash Dropbox reports as content hash.</summary>
    public const string DropboxContentHash = "dropbox";

    /// <summary>
    /// A digest whose algorithm is specific to the service and cannot be recomputed locally with a standard
    /// primitive. Only useful for equality between two listings of the same store.
    /// </summary>
    public const string ServiceSpecific = "service";
}

/// <summary>One format a native document can be exported to.</summary>
/// <param name="MimeType">The MIME type to pass as <see cref="ReadOptions.ExportMimeType"/>.</param>
/// <param name="Extension">The file extension of the exported file including the dot, lower-case, for example ".docx".</param>
public sealed record ExportFormat(string MimeType, string Extension);

/// <summary>Unix-style ownership and permission facts, as reported by SFTP and FTP servers.</summary>
public sealed record UnixFileInfo
{
    /// <summary>The permission bits (lower 12 bits of the mode, for example 0x1A4 for rw-r--r--); <c>null</c> when unknown.</summary>
    public int? Permissions { get; init; }

    /// <summary>Owner as the server reports it (name or numeric id as text); <c>null</c> when unknown.</summary>
    public string? Owner { get; init; }

    /// <summary>Group as the server reports it (name or numeric id as text); <c>null</c> when unknown.</summary>
    public string? Group { get; init; }
}

/// <summary>
/// A file, folder, link or native document as reported by a storage provider. Immutable; a snapshot of the
/// moment it was fetched.
/// </summary>
/// <remarks>
/// Only <see cref="Id"/>, <see cref="Name"/> and <see cref="Kind"/> are always present. Every other member
/// may be unknown, either because the store has no such notion or because the listing that produced the item
/// does not include it; <see cref="IStorageProvider.TryGetItemAsync"/> returns the most complete view.
/// List-valued members are never <c>null</c> unless documented; equality of two records compares list members
/// by reference.
/// </remarks>
public sealed record StorageItem
{
    /// <summary>The handle of the item; never empty.</summary>
    public required ItemId Id { get; init; }

    /// <summary>
    /// The handle of the containing folder. <c>null</c> for the root returned by
    /// <see cref="IStorageProvider.GetRootAsync"/> and when the store did not tell (some change feeds, items
    /// with several parents).
    /// </summary>
    public ItemId? ParentId { get; init; }

    /// <summary>
    /// The name exactly as the store has it: not escaped, not trimmed, possibly containing characters that
    /// are illegal on Windows. Empty only for the root.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>What the item is.</summary>
    public required ItemKind Kind { get; init; }

    /// <summary>
    /// Content length in bytes. <c>null</c> when unknown: folders, native documents, unresolved links, and
    /// files of stores that cannot tell without downloading.
    /// </summary>
    public long? Size { get; init; }

    /// <summary>Last content modification time in UTC, at the precision of <see cref="ProviderLimits.TimestampResolution"/>; <c>null</c> when unknown.</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>Creation time in UTC; <c>null</c> when the store does not keep one.</summary>
    public DateTimeOffset? CreatedUtc { get; init; }

    /// <summary>Last access time in UTC; <c>null</c> when the store does not keep one (the usual case).</summary>
    public DateTimeOffset? AccessedUtc { get; init; }

    /// <summary>
    /// Opaque change token of the item as a whole (entity tag, revision, generation, sequence number).
    /// It changes whenever content or metadata change. Compare for equality only. This is the value the
    /// <c>IfVersion</c> members of the option records are checked against. <c>null</c> when the store has
    /// nothing better than size and time.
    /// </summary>
    public string? Version { get; init; }

    /// <summary>
    /// Opaque change token of the content only, for stores that distinguish it from <see cref="Version"/>.
    /// <c>null</c> when there is no separate token; use <see cref="EffectiveContentVersion"/> for cache validation.
    /// </summary>
    public string? ContentVersion { get; init; }

    /// <summary>Digests of the content the store reported; empty when none. At most one entry per algorithm.</summary>
    public IReadOnlyList<ContentHash> Hashes { get; init; } = [];

    /// <summary>Boolean facts about the item.</summary>
    public ItemFlags Flags { get; init; }

    /// <summary>What the signed-in account may do with the item; <c>null</c> when the store does not report it.</summary>
    public ItemPermissions? Permissions { get; init; }

    /// <summary>The MIME type the store keeps for the content; <c>null</c> when unknown.</summary>
    public string? MimeType { get; init; }

    /// <summary>For <see cref="ItemKind.Link"/>: the handle of the item it points to, when it lies inside this store.</summary>
    public ItemId? TargetId { get; init; }

    /// <summary>For <see cref="ItemKind.Link"/>: the raw target text of a symbolic link (a server-side path), when the store exposes it.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>
    /// Address of the item in the service's own web interface ("view on the web"). For
    /// <see cref="ItemKind.NativeDocument"/> this is the document's editing link. <c>null</c> when unknown.
    /// </summary>
    public Uri? WebUrl { get; init; }

    /// <summary>For <see cref="ItemKind.NativeDocument"/>: the formats the document can be exported to; empty otherwise.</summary>
    public IReadOnlyList<ExportFormat> ExportFormats { get; init; } = [];

    /// <summary>Display name or address of the owner, or of the last modifier where the store only knows that; <c>null</c> when unknown.</summary>
    public string? Owner { get; init; }

    /// <summary>
    /// Identifier of the container the item lives in when one account spans several (shared drive, document
    /// library, remote drive of a shared item, mount). Opaque; <c>null</c> for the account's main container.
    /// </summary>
    public string? ContainerId { get; init; }

    /// <summary>Number of direct children of a folder when the store reports it with the folder; <c>null</c> otherwise.</summary>
    public int? ChildCount { get; init; }

    /// <summary>Unix ownership and permission bits; <c>null</c> for stores without them.</summary>
    public UnixFileInfo? Unix { get; init; }

    /// <summary><c>true</c> for <see cref="ItemKind.Folder"/>.</summary>
    public bool IsFolder => Kind == ItemKind.Folder;

    /// <summary><c>true</c> for <see cref="ItemKind.File"/>.</summary>
    public bool IsFile => Kind == ItemKind.File;

    /// <summary>The token to validate cached content with: <see cref="ContentVersion"/>, else <see cref="Version"/>.</summary>
    public string? EffectiveContentVersion => ContentVersion ?? Version;

    /// <summary>Whether every flag in <paramref name="flags"/> is set.</summary>
    public bool Has(ItemFlags flags) => (Flags & flags) == flags;

    /// <summary>
    /// Whether the account may do everything in <paramref name="permissions"/>. Returns <c>true</c> when the
    /// store did not report permissions.
    /// </summary>
    public bool Allows(ItemPermissions permissions) => Permissions is not { } granted || (granted & permissions) == permissions;

    /// <summary>The digest of the given algorithm (one of <see cref="HashAlgorithms"/>), or <c>null</c> when the store did not report it.</summary>
    public ContentHash? GetHash(string algorithm)
    {
        foreach (ContentHash hash in Hashes)
        {
            if (string.Equals(hash.Algorithm, algorithm, StringComparison.Ordinal))
            {
                return hash;
            }
        }

        return null;
    }

    /// <summary>Convenience constructor for a folder.</summary>
    public static StorageItem Folder(ItemId id, string name, ItemId? parentId = null, DateTimeOffset? modifiedUtc = null) =>
        new() { Id = id, Name = name, Kind = ItemKind.Folder, ParentId = parentId, ModifiedUtc = modifiedUtc };

    /// <summary>Convenience constructor for a file.</summary>
    public static StorageItem File(ItemId id, string name, long? size, ItemId? parentId = null, DateTimeOffset? modifiedUtc = null) =>
        new() { Id = id, Name = name, Kind = ItemKind.File, Size = size, ParentId = parentId, ModifiedUtc = modifiedUtc };
}

/// <summary>
/// One page of a folder listing.
/// </summary>
/// <param name="Items">The entries of this page, in the order the store returned them. May be empty even when more pages follow.</param>
/// <param name="ContinuationToken">
/// Opaque token for the page after this one, usable in <see cref="ListOptions.ContinuationToken"/>;
/// <c>null</c> when this is the last page or the provider cannot resume a listing in the middle.
/// </param>
public sealed record ItemPage(IReadOnlyList<StorageItem> Items, string? ContinuationToken)
{
    /// <summary>A page without entries and without continuation.</summary>
    public static ItemPage Empty { get; } = new([], null);
}

/// <summary>
/// Space accounting of a store, in bytes. Any value may be unknown (<c>null</c>).
/// </summary>
/// <param name="TotalBytes">Capacity or quota of the account or volume.</param>
/// <param name="UsedBytes">Bytes in use, including the trash where the service counts it.</param>
/// <param name="FreeBytes">Bytes still available to this account.</param>
/// <param name="TrashBytes">Bytes held by the trash, when the service reports it separately.</param>
public sealed record SpaceInfo(long? TotalBytes, long? UsedBytes, long? FreeBytes, long? TrashBytes = null)
{
    /// <summary>All values unknown.</summary>
    public static SpaceInfo Unknown { get; } = new(null, null, null);

    /// <summary><c>true</c> when neither total, used nor free space is known.</summary>
    [JsonIgnore]
    public bool IsUnknown => TotalBytes is null && UsedBytes is null && FreeBytes is null;
}

/// <summary>The account a provider is signed in with, for display on the drive.</summary>
public sealed record AccountInfo
{
    /// <summary>The service's stable identifier of the account; <c>null</c> when it has none.</summary>
    public string? Id { get; init; }

    /// <summary>What to show: the e-mail address, the user name or the display name, as the service offers.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The e-mail address when the service reports one.</summary>
    public string? Email { get; init; }

    /// <summary>Name of the organisation, team or tenant for work accounts; <c>null</c> otherwise.</summary>
    public string? Organization { get; init; }
}
