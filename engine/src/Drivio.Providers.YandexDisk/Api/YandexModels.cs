using System.Text.Json.Serialization;

namespace Drivio.Providers.YandexDisk.Api;

/// <summary>
/// A file or folder (the <c>Resource</c> object). Only the members the provider uses are declared; unknown
/// members are ignored, so that additions to the service do not break the client.
/// </summary>
internal sealed class YandexResource
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary><c>dir</c> or <c>file</c>.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("created")]
    public DateTimeOffset? Created { get; set; }

    [JsonPropertyName("modified")]
    public DateTimeOffset? Modified { get; set; }

    [JsonPropertyName("md5")]
    public string? Md5 { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("mime_type")]
    public string? MimeType { get; set; }

    [JsonPropertyName("resource_id")]
    public string? ResourceId { get; set; }

    [JsonPropertyName("revision")]
    public long? Revision { get; set; }

    [JsonPropertyName("public_key")]
    public string? PublicKey { get; set; }

    [JsonPropertyName("public_url")]
    public string? PublicUrl { get; set; }

    [JsonPropertyName("preview")]
    public string? Preview { get; set; }

    /// <summary>Trash only: where the item was before it was deleted.</summary>
    [JsonPropertyName("origin_path")]
    public string? OriginPath { get; set; }

    /// <summary>Trash only: when the item was deleted.</summary>
    [JsonPropertyName("deleted")]
    public DateTimeOffset? Deleted { get; set; }

    /// <summary>Folders only: the children of the requested page.</summary>
    [JsonPropertyName("_embedded")]
    public YandexResourceList? Embedded { get; set; }

    [JsonIgnore]
    public bool IsFolder => string.Equals(Type, "dir", StringComparison.Ordinal);
}

/// <summary>The children of a folder (the <c>ResourceList</c> object).</summary>
internal sealed class YandexResourceList
{
    [JsonPropertyName("items")]
    public List<YandexResource>? Items { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("offset")]
    public int? Offset { get; set; }

    [JsonPropertyName("total")]
    public int? Total { get; set; }

    [JsonPropertyName("sort")]
    public string? Sort { get; set; }
}

/// <summary>An address to follow (the <c>Link</c> object; for uploads with the operation's id).</summary>
internal sealed class YandexLink
{
    [JsonPropertyName("href")]
    public string? Href { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("templated")]
    public bool? Templated { get; set; }

    /// <summary>Uploads only: the operation that moves the uploaded file into the disk.</summary>
    [JsonPropertyName("operation_id")]
    public string? OperationId { get; set; }
}

/// <summary>The state of an asynchronous operation (the <c>Operation</c> object).</summary>
internal sealed class YandexOperation
{
    /// <summary><c>success</c>, <c>failed</c> or <c>in-progress</c>.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

/// <summary>The account's disk (the <c>Disk</c> object).</summary>
internal sealed class YandexDiskInfo
{
    [JsonPropertyName("total_space")]
    public long? TotalSpace { get; set; }

    [JsonPropertyName("used_space")]
    public long? UsedSpace { get; set; }

    [JsonPropertyName("trash_size")]
    public long? TrashSize { get; set; }

    [JsonPropertyName("max_file_size")]
    public long? MaxFileSize { get; set; }

    [JsonPropertyName("is_paid")]
    public bool? IsPaid { get; set; }

    [JsonPropertyName("user")]
    public YandexUser? User { get; set; }

    [JsonPropertyName("system_folders")]
    public Dictionary<string, string>? SystemFolders { get; set; }
}

/// <summary>The owner of the disk.</summary>
internal sealed class YandexUser
{
    [JsonPropertyName("uid")]
    public string? Uid { get; set; }

    [JsonPropertyName("login")]
    public string? Login { get; set; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }
}

/// <summary>The body of a failed request (the <c>Error</c> object).</summary>
internal sealed class YandexError
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>The error's identifier for programs, for example <c>DiskNotFoundError</c>.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>The JSON contract of the REST API, generated at compile time.</summary>
[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowReadingFromString, ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip)]
[JsonSerializable(typeof(YandexResource))]
[JsonSerializable(typeof(YandexLink))]
[JsonSerializable(typeof(YandexOperation))]
[JsonSerializable(typeof(YandexDiskInfo))]
[JsonSerializable(typeof(YandexError))]
internal sealed partial class YandexJsonContext : JsonSerializerContext
{
}
