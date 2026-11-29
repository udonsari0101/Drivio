using System.Text.Json.Serialization;

namespace Drivio.Providers.GoogleDrive;

// The resources of the Drive API v3 as far as the provider reads or writes them. Drive sends 64-bit numbers
// as JSON strings; the serializer context reads both forms.

internal sealed class DriveUser
{
    public string? DisplayName { get; init; }

    public string? EmailAddress { get; init; }

    public string? PermissionId { get; init; }
}

internal sealed class DriveFileCapabilities
{
    public bool? CanAddChildren { get; init; }

    public bool? CanCopy { get; init; }

    public bool? CanDelete { get; init; }

    public bool? CanDownload { get; init; }

    public bool? CanEdit { get; init; }

    public bool? CanListChildren { get; init; }

    public bool? CanMoveItemWithinDrive { get; init; }

    public bool? CanReadRevisions { get; init; }

    public bool? CanRename { get; init; }

    public bool? CanShare { get; init; }

    public bool? CanTrash { get; init; }

    public bool? CanUntrash { get; init; }
}

internal sealed class DriveShortcutDetails
{
    public string? TargetId { get; init; }

    public string? TargetMimeType { get; init; }

    public string? TargetResourceKey { get; init; }
}

internal sealed class DriveContentRestriction
{
    public bool? ReadOnly { get; init; }
}

internal sealed class DriveFile
{
    public string? Id { get; init; }

    public string? Name { get; init; }

    public string? MimeType { get; init; }

    public List<string>? Parents { get; init; }

    public long? Size { get; init; }

    public DateTimeOffset? ModifiedTime { get; init; }

    public DateTimeOffset? CreatedTime { get; init; }

    public string? Md5Checksum { get; init; }

    public string? Sha1Checksum { get; init; }

    public string? Sha256Checksum { get; init; }

    public bool? Trashed { get; init; }

    public bool? ExplicitlyTrashed { get; init; }

    public DateTimeOffset? TrashedTime { get; init; }

    public DriveUser? TrashingUser { get; init; }

    public bool? Shared { get; init; }

    public bool? OwnedByMe { get; init; }

    public List<DriveUser>? Owners { get; init; }

    public DriveUser? LastModifyingUser { get; init; }

    public DriveFileCapabilities? Capabilities { get; init; }

    public DriveShortcutDetails? ShortcutDetails { get; init; }

    public string? DriveId { get; init; }

    public string? WebViewLink { get; init; }

    public string? HeadRevisionId { get; init; }

    public long? Version { get; init; }

    public bool? HasThumbnail { get; init; }

    public string? ThumbnailLink { get; init; }

    public string? ResourceKey { get; init; }

    public Dictionary<string, string>? ExportLinks { get; init; }

    public List<DriveContentRestriction>? ContentRestrictions { get; init; }

    public bool IsFolder => string.Equals(MimeType, DriveMimeTypes.Folder, StringComparison.Ordinal);

    public bool IsShortcut => string.Equals(MimeType, DriveMimeTypes.Shortcut, StringComparison.Ordinal);

    public bool IsTrashed => Trashed == true;
}

internal sealed class DriveFileList
{
    public string? NextPageToken { get; init; }

    public bool? IncompleteSearch { get; init; }

    public List<DriveFile>? Files { get; init; }
}

internal sealed class DriveStorageQuota
{
    public long? Limit { get; init; }

    public long? Usage { get; init; }

    public long? UsageInDrive { get; init; }

    public long? UsageInDriveTrash { get; init; }
}

internal sealed class DriveAbout
{
    public DriveUser? User { get; init; }

    public DriveStorageQuota? StorageQuota { get; init; }

    public Dictionary<string, List<string>>? ExportFormats { get; init; }

    public long? MaxUploadSize { get; init; }
}

internal sealed class SharedDriveCapabilities
{
    public bool? CanAddChildren { get; init; }

    public bool? CanCopy { get; init; }

    public bool? CanDeleteChildren { get; init; }

    public bool? CanDownload { get; init; }

    public bool? CanEdit { get; init; }

    public bool? CanListChildren { get; init; }

    public bool? CanReadRevisions { get; init; }

    public bool? CanRename { get; init; }

    public bool? CanShare { get; init; }

    public bool? CanTrashChildren { get; init; }
}

internal sealed class SharedDrive
{
    public string? Id { get; init; }

    public string? Name { get; init; }

    public DateTimeOffset? CreatedTime { get; init; }

    public SharedDriveCapabilities? Capabilities { get; init; }
}

internal sealed class SharedDriveList
{
    public string? NextPageToken { get; init; }

    public List<SharedDrive>? Drives { get; init; }
}

internal sealed class DriveChange
{
    public string? ChangeType { get; init; }

    public bool? Removed { get; init; }

    public string? FileId { get; init; }

    public DriveFile? File { get; init; }

    public string? DriveId { get; init; }

    public SharedDrive? Drive { get; init; }

    public DateTimeOffset? Time { get; init; }
}

internal sealed class DriveChangeList
{
    public string? NextPageToken { get; init; }

    public string? NewStartPageToken { get; init; }

    public List<DriveChange>? Changes { get; init; }
}

internal sealed class DriveStartPageToken
{
    public string? StartPageToken { get; init; }
}

internal sealed class DriveRevision
{
    public string? Id { get; init; }

    public DateTimeOffset? ModifiedTime { get; init; }

    public bool? KeepForever { get; init; }

    public long? Size { get; init; }

    public string? Md5Checksum { get; init; }

    public string? MimeType { get; init; }

    public string? OriginalFilename { get; init; }

    public DriveUser? LastModifyingUser { get; init; }

    public Dictionary<string, string>? ExportLinks { get; init; }
}

internal sealed class DriveRevisionList
{
    public string? NextPageToken { get; init; }

    public List<DriveRevision>? Revisions { get; init; }
}

internal sealed class DrivePermission
{
    public string? Id { get; init; }

    public string? Type { get; init; }

    public string? Role { get; init; }

    public string? Domain { get; init; }

    public bool? AllowFileDiscovery { get; init; }

    public DateTimeOffset? ExpirationTime { get; init; }

    public List<DrivePermissionDetail>? PermissionDetails { get; init; }
}

internal sealed class DrivePermissionDetail
{
    public bool? Inherited { get; init; }
}

internal sealed class DrivePermissionList
{
    public string? NextPageToken { get; init; }

    public List<DrivePermission>? Permissions { get; init; }
}

internal sealed class DriveErrorEnvelope
{
    public DriveError? Error { get; init; }
}

internal sealed class DriveError
{
    public int? Code { get; init; }

    public string? Message { get; init; }

    public string? Status { get; init; }

    public List<DriveErrorDetail>? Errors { get; init; }

    public List<DriveErrorInfo>? Details { get; init; }
}

internal sealed class DriveErrorInfo
{
    [JsonPropertyName("@type")]
    public string? Type { get; init; }

    public string? Reason { get; init; }
}

internal sealed class DriveErrorDetail
{
    public string? Domain { get; init; }

    public string? Reason { get; init; }

    public string? Message { get; init; }

    public string? LocationType { get; init; }

    public string? Location { get; init; }
}

// ---- request bodies

internal sealed class DriveFileWrite
{
    public string? Name { get; init; }

    public List<string>? Parents { get; init; }

    public string? MimeType { get; init; }

    /// <summary>RFC 3339 with milliseconds, UTC.</summary>
    public string? ModifiedTime { get; init; }

    public bool? Trashed { get; init; }

    public static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}

internal sealed class DrivePermissionWrite
{
    public required string Type { get; init; }

    public required string Role { get; init; }

    public string? Domain { get; init; }

    public bool? AllowFileDiscovery { get; init; }
}

internal sealed class DriveRevisionWrite
{
    public bool? KeepForever { get; init; }
}

/// <summary>The resume token of an upload session: the session address and what the session uploads. Confidential.</summary>
internal sealed class DriveResumeState
{
    public int V { get; init; } = 1;

    public required string Uri { get; init; }

    public required long Length { get; init; }

    public string? Parent { get; init; }

    public string? Existing { get; init; }

    public DateTimeOffset? Created { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(DriveFile))]
[JsonSerializable(typeof(DriveFileList))]
[JsonSerializable(typeof(DriveAbout))]
[JsonSerializable(typeof(SharedDrive))]
[JsonSerializable(typeof(SharedDriveList))]
[JsonSerializable(typeof(DriveChangeList))]
[JsonSerializable(typeof(DriveStartPageToken))]
[JsonSerializable(typeof(DriveRevision))]
[JsonSerializable(typeof(DriveRevisionList))]
[JsonSerializable(typeof(DrivePermission))]
[JsonSerializable(typeof(DrivePermissionList))]
[JsonSerializable(typeof(DriveErrorEnvelope))]
[JsonSerializable(typeof(DriveFileWrite))]
[JsonSerializable(typeof(DrivePermissionWrite))]
[JsonSerializable(typeof(DriveRevisionWrite))]
[JsonSerializable(typeof(DriveResumeState))]
internal sealed partial class DriveJsonContext : JsonSerializerContext
{
}
