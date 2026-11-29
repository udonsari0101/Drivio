using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drivio.Providers.Box.Api;

// The response shapes of the Box Content API as the provider reads them. Members the provider does not use are
// left out; unknown members of a response are ignored.

/// <summary>A file, folder or web link (full or mini representation, depending on the requested fields).</summary>
internal sealed class BoxItem
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("etag")]
    public string? Etag { get; set; }

    [JsonPropertyName("sequence_id")]
    public string? SequenceId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("parent")]
    public BoxItem? Parent { get; set; }

    [JsonPropertyName("path_collection")]
    public BoxPathCollection? PathCollection { get; set; }

    [JsonPropertyName("content_created_at")]
    public DateTimeOffset? ContentCreatedAt { get; set; }

    [JsonPropertyName("content_modified_at")]
    public DateTimeOffset? ContentModifiedAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("modified_at")]
    public DateTimeOffset? ModifiedAt { get; set; }

    [JsonPropertyName("trashed_at")]
    public DateTimeOffset? TrashedAt { get; set; }

    [JsonPropertyName("purged_at")]
    public DateTimeOffset? PurgedAt { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("file_version")]
    public BoxFileVersion? FileVersion { get; set; }

    [JsonPropertyName("item_status")]
    public string? ItemStatus { get; set; }

    [JsonPropertyName("permissions")]
    public BoxPermissions? Permissions { get; set; }

    [JsonPropertyName("shared_link")]
    public BoxSharedLink? SharedLink { get; set; }

    [JsonPropertyName("lock")]
    public BoxLock? Lock { get; set; }

    [JsonPropertyName("owned_by")]
    public BoxUser? OwnedBy { get; set; }

    [JsonPropertyName("has_collaborations")]
    public bool? HasCollaborations { get; set; }

    [JsonPropertyName("version_number")]
    public string? VersionNumber { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

/// <summary>The ancestors of an item, from the root down.</summary>
internal sealed class BoxPathCollection
{
    [JsonPropertyName("total_count")]
    public int TotalCount { get; set; }

    [JsonPropertyName("entries")]
    public List<BoxItem>? Entries { get; set; }
}

/// <summary>A page of items (folder listing, trash listing).</summary>
internal sealed class BoxItemPage
{
    [JsonPropertyName("entries")]
    public List<BoxItem>? Entries { get; set; }

    [JsonPropertyName("total_count")]
    public long? TotalCount { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("offset")]
    public long? Offset { get; set; }

    [JsonPropertyName("next_marker")]
    public string? NextMarker { get; set; }
}

/// <summary>The answer of an upload: a collection of files with one entry.</summary>
internal sealed class BoxFiles
{
    [JsonPropertyName("total_count")]
    public int TotalCount { get; set; }

    [JsonPropertyName("entries")]
    public List<BoxItem>? Entries { get; set; }
}

/// <summary>What the signed-in account may do with an item.</summary>
internal sealed class BoxPermissions
{
    [JsonPropertyName("can_download")]
    public bool? CanDownload { get; set; }

    [JsonPropertyName("can_preview")]
    public bool? CanPreview { get; set; }

    [JsonPropertyName("can_upload")]
    public bool? CanUpload { get; set; }

    [JsonPropertyName("can_rename")]
    public bool? CanRename { get; set; }

    [JsonPropertyName("can_delete")]
    public bool? CanDelete { get; set; }

    [JsonPropertyName("can_share")]
    public bool? CanShare { get; set; }

    [JsonPropertyName("can_set_share_access")]
    public bool? CanSetShareAccess { get; set; }

    [JsonPropertyName("can_invite_collaborator")]
    public bool? CanInviteCollaborator { get; set; }
}

/// <summary>The shared link of an item.</summary>
internal sealed class BoxSharedLink
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("download_url")]
    public string? DownloadUrl { get; set; }

    [JsonPropertyName("access")]
    public string? Access { get; set; }

    [JsonPropertyName("effective_access")]
    public string? EffectiveAccess { get; set; }

    [JsonPropertyName("unshared_at")]
    public DateTimeOffset? UnsharedAt { get; set; }

    [JsonPropertyName("is_password_enabled")]
    public bool? IsPasswordEnabled { get; set; }

    [JsonPropertyName("permissions")]
    public BoxSharedLinkPermissions? Permissions { get; set; }
}

/// <summary>What a shared link allows.</summary>
internal sealed class BoxSharedLinkPermissions
{
    [JsonPropertyName("can_download")]
    public bool? CanDownload { get; set; }

    [JsonPropertyName("can_preview")]
    public bool? CanPreview { get; set; }

    [JsonPropertyName("can_edit")]
    public bool? CanEdit { get; set; }
}

/// <summary>The lock of a file.</summary>
internal sealed class BoxLock
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("created_by")]
    public BoxUser? CreatedBy { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("expired_at")]
    public DateTimeOffset? ExpiredAt { get; set; }

    [JsonPropertyName("is_download_prevented")]
    public bool? IsDownloadPrevented { get; set; }
}

/// <summary>A user (mini or full representation).</summary>
internal sealed class BoxUser
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("login")]
    public string? Login { get; set; }

    [JsonPropertyName("space_amount")]
    public long? SpaceAmount { get; set; }

    [JsonPropertyName("space_used")]
    public long? SpaceUsed { get; set; }

    [JsonPropertyName("max_upload_size")]
    public long? MaxUploadSize { get; set; }

    [JsonPropertyName("enterprise")]
    public BoxEnterprise? Enterprise { get; set; }
}

/// <summary>The enterprise of a work account.</summary>
internal sealed class BoxEnterprise
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>A version of a file.</summary>
internal sealed class BoxFileVersion
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("modified_at")]
    public DateTimeOffset? ModifiedAt { get; set; }

    [JsonPropertyName("modified_by")]
    public BoxUser? ModifiedBy { get; set; }

    [JsonPropertyName("trashed_at")]
    public DateTimeOffset? TrashedAt { get; set; }

    [JsonPropertyName("purged_at")]
    public DateTimeOffset? PurgedAt { get; set; }

    [JsonPropertyName("uploader_display_name")]
    public string? UploaderDisplayName { get; set; }

    [JsonPropertyName("version_number")]
    public string? VersionNumber { get; set; }
}

/// <summary>A page of file versions.</summary>
internal sealed class BoxFileVersionPage
{
    [JsonPropertyName("entries")]
    public List<BoxFileVersion>? Entries { get; set; }

    [JsonPropertyName("total_count")]
    public long? TotalCount { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("offset")]
    public long? Offset { get; set; }
}

/// <summary>A chunked upload session.</summary>
internal sealed class BoxUploadSessionInfo
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("session_expires_at")]
    public DateTimeOffset? SessionExpiresAt { get; set; }

    [JsonPropertyName("part_size")]
    public long PartSize { get; set; }

    [JsonPropertyName("total_parts")]
    public int TotalParts { get; set; }

    [JsonPropertyName("num_parts_processed")]
    public int NumPartsProcessed { get; set; }

    [JsonPropertyName("session_endpoints")]
    public BoxSessionEndpoints? SessionEndpoints { get; set; }
}

/// <summary>The addresses of one upload session.</summary>
internal sealed class BoxSessionEndpoints
{
    [JsonPropertyName("upload_part")]
    public string? UploadPart { get; set; }

    [JsonPropertyName("commit")]
    public string? Commit { get; set; }

    [JsonPropertyName("abort")]
    public string? Abort { get; set; }

    [JsonPropertyName("list_parts")]
    public string? ListParts { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("log_event")]
    public string? LogEvent { get; set; }
}

/// <summary>One uploaded part of a session.</summary>
internal sealed class BoxUploadPart
{
    [JsonPropertyName("part_id")]
    public string? PartId { get; set; }

    [JsonPropertyName("offset")]
    public long Offset { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }
}

/// <summary>The answer of a part upload.</summary>
internal sealed class BoxUploadedPart
{
    [JsonPropertyName("part")]
    public BoxUploadPart? Part { get; set; }
}

/// <summary>A page of the parts of a session.</summary>
internal sealed class BoxUploadPartPage
{
    [JsonPropertyName("entries")]
    public List<BoxUploadPart>? Entries { get; set; }

    [JsonPropertyName("total_count")]
    public long? TotalCount { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("offset")]
    public long? Offset { get; set; }
}

/// <summary>A page of the event stream.</summary>
internal sealed class BoxEventPage
{
    [JsonPropertyName("chunk_size")]
    public int ChunkSize { get; set; }

    /// <summary>A string or a number in the service's answers.</summary>
    [JsonPropertyName("next_stream_position")]
    public JsonElement NextStreamPosition { get; set; }

    [JsonPropertyName("entries")]
    public List<BoxEvent>? Entries { get; set; }
}

/// <summary>One event.</summary>
internal sealed class BoxEvent
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("event_id")]
    public string? EventId { get; set; }

    [JsonPropertyName("event_type")]
    public string? EventType { get; set; }

    /// <summary>The object the event is about; an item for the events the provider uses.</summary>
    [JsonPropertyName("source")]
    public JsonElement Source { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>The answer of <c>OPTIONS /events</c>: the long-poll servers.</summary>
internal sealed class BoxRealtimeServers
{
    [JsonPropertyName("chunk_size")]
    public int ChunkSize { get; set; }

    [JsonPropertyName("entries")]
    public List<BoxRealtimeServer>? Entries { get; set; }
}

/// <summary>One long-poll server. The service sends the numbers as strings.</summary>
internal sealed class BoxRealtimeServer
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("ttl")]
    public JsonElement Ttl { get; set; }

    [JsonPropertyName("max_retries")]
    public JsonElement MaxRetries { get; set; }

    [JsonPropertyName("retry_timeout")]
    public JsonElement RetryTimeout { get; set; }
}

/// <summary>The answer of the long-poll server.</summary>
internal sealed class BoxRealtimeMessage
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>The error body of every failed request.</summary>
internal sealed class BoxErrorBody
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("status")]
    public int? Status { get; set; }

    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }

    [JsonPropertyName("context_info")]
    public JsonElement ContextInfo { get; set; }
}

/// <summary>The source-generated serialisation of the response shapes.</summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = false,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    ReadCommentHandling = JsonCommentHandling.Disallow)]
[JsonSerializable(typeof(BoxItem))]
[JsonSerializable(typeof(BoxItemPage))]
[JsonSerializable(typeof(BoxFiles))]
[JsonSerializable(typeof(BoxUser))]
[JsonSerializable(typeof(BoxFileVersion))]
[JsonSerializable(typeof(BoxFileVersionPage))]
[JsonSerializable(typeof(BoxUploadSessionInfo))]
[JsonSerializable(typeof(BoxUploadedPart))]
[JsonSerializable(typeof(BoxUploadPartPage))]
[JsonSerializable(typeof(BoxEventPage))]
[JsonSerializable(typeof(BoxRealtimeServers))]
[JsonSerializable(typeof(BoxRealtimeMessage))]
[JsonSerializable(typeof(BoxErrorBody))]
internal sealed partial class BoxJsonContext : JsonSerializerContext
{
}
