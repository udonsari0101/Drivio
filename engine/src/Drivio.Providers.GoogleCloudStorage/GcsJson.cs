using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drivio.Providers.GoogleCloudStorage;

// The resources of the Cloud Storage JSON API v1, the Resource Manager v1 project list, the Monitoring v3 time
// series list and the OpenID Connect user-info answer, as far as this provider reads or writes them. The
// services write 64-bit numbers as JSON strings; the serializer reads both forms.

/// <summary>An object resource (<c>storage#object</c>).</summary>
internal sealed class GcsObject
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("bucket")]
    public string? Bucket { get; set; }

    [JsonPropertyName("generation")]
    public long? Generation { get; set; }

    [JsonPropertyName("metageneration")]
    public long? Metageneration { get; set; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("contentEncoding")]
    public string? ContentEncoding { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("md5Hash")]
    public string? Md5Hash { get; set; }

    [JsonPropertyName("crc32c")]
    public string? Crc32C { get; set; }

    [JsonPropertyName("etag")]
    public string? ETag { get; set; }

    [JsonPropertyName("storageClass")]
    public string? StorageClass { get; set; }

    [JsonPropertyName("timeCreated")]
    public DateTimeOffset? TimeCreated { get; set; }

    [JsonPropertyName("updated")]
    public DateTimeOffset? Updated { get; set; }

    [JsonPropertyName("timeDeleted")]
    public DateTimeOffset? TimeDeleted { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string?>? Metadata { get; set; }

    [JsonPropertyName("componentCount")]
    public int? ComponentCount { get; set; }
}

/// <summary>The metadata sent with new content (multipart upload, resumable upload start, rewrite).</summary>
internal sealed class GcsObjectWrite
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string?>? Metadata { get; set; }

    [JsonPropertyName("crc32c")]
    public string? Crc32C { get; set; }

    [JsonPropertyName("md5Hash")]
    public string? Md5Hash { get; set; }
}

/// <summary>A metadata patch; a <c>null</c> value removes the entry.</summary>
internal sealed class GcsObjectPatch
{
    [JsonPropertyName("metadata")]
    public Dictionary<string, string?>? Metadata { get; set; }
}

/// <summary>One page of <c>objects.list</c> (<c>storage#objects</c>).</summary>
internal sealed class GcsObjectList
{
    [JsonPropertyName("items")]
    public List<GcsObject>? Items { get; set; }

    [JsonPropertyName("prefixes")]
    public List<string>? Prefixes { get; set; }

    [JsonPropertyName("nextPageToken")]
    public string? NextPageToken { get; set; }
}

/// <summary>A bucket resource (<c>storage#bucket</c>).</summary>
internal sealed class GcsBucket
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("projectNumber")]
    public long? ProjectNumber { get; set; }

    [JsonPropertyName("location")]
    public string? Location { get; set; }

    [JsonPropertyName("locationType")]
    public string? LocationType { get; set; }

    [JsonPropertyName("storageClass")]
    public string? StorageClass { get; set; }

    [JsonPropertyName("versioning")]
    public GcsSwitch? Versioning { get; set; }

    [JsonPropertyName("hierarchicalNamespace")]
    public GcsSwitch? HierarchicalNamespace { get; set; }

    [JsonPropertyName("billing")]
    public GcsBilling? Billing { get; set; }

    [JsonPropertyName("timeCreated")]
    public DateTimeOffset? TimeCreated { get; set; }
}

/// <summary>A setting of the form <c>{ "enabled": true }</c>.</summary>
internal sealed class GcsSwitch
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

/// <summary>The billing settings of a bucket.</summary>
internal sealed class GcsBilling
{
    [JsonPropertyName("requesterPays")]
    public bool RequesterPays { get; set; }
}

/// <summary>One page of <c>buckets.list</c>.</summary>
internal sealed class GcsBucketList
{
    [JsonPropertyName("items")]
    public List<GcsBucket>? Items { get; set; }

    [JsonPropertyName("nextPageToken")]
    public string? NextPageToken { get; set; }
}

/// <summary>A folder resource of a bucket with hierarchical namespace (<c>storage#folder</c>).</summary>
internal sealed class GcsFolder
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("bucket")]
    public string? Bucket { get; set; }

    [JsonPropertyName("metageneration")]
    public long? Metageneration { get; set; }

    [JsonPropertyName("createTime")]
    public DateTimeOffset? CreateTime { get; set; }

    [JsonPropertyName("updateTime")]
    public DateTimeOffset? UpdateTime { get; set; }
}

/// <summary>The body of <c>folders.insert</c>.</summary>
internal sealed class GcsFolderInsert
{
    [JsonPropertyName("name")]
    public required string Name { get; set; }
}

/// <summary>One page of <c>folders.list</c>.</summary>
internal sealed class GcsFolderList
{
    [JsonPropertyName("items")]
    public List<GcsFolder>? Items { get; set; }

    [JsonPropertyName("nextPageToken")]
    public string? NextPageToken { get; set; }
}

/// <summary>A long-running operation (<c>storage#operation</c>), here of a folder rename.</summary>
internal sealed class GcsOperation
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("done")]
    public bool Done { get; set; }

    [JsonPropertyName("error")]
    public GcsStatus? Error { get; set; }

    [JsonPropertyName("metadata")]
    public JsonElement? Metadata { get; set; }
}

/// <summary>The status of a failed operation.</summary>
internal sealed class GcsStatus
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>The answer of one <c>objects.rewrite</c> call (<c>storage#rewriteResponse</c>).</summary>
internal sealed class GcsRewriteResponse
{
    [JsonPropertyName("totalBytesRewritten")]
    public long? TotalBytesRewritten { get; set; }

    [JsonPropertyName("objectSize")]
    public long? ObjectSize { get; set; }

    [JsonPropertyName("done")]
    public bool Done { get; set; }

    [JsonPropertyName("rewriteToken")]
    public string? RewriteToken { get; set; }

    [JsonPropertyName("resource")]
    public GcsObject? Resource { get; set; }
}

/// <summary>The error envelope of the Google APIs.</summary>
internal sealed class GcsErrorEnvelope
{
    [JsonPropertyName("error")]
    public GcsErrorBody? Error { get; set; }
}

/// <summary>The error member of <see cref="GcsErrorEnvelope"/>.</summary>
internal sealed class GcsErrorBody
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("errors")]
    public List<GcsErrorItem>? Errors { get; set; }
}

/// <summary>One entry of <see cref="GcsErrorBody.Errors"/>.</summary>
internal sealed class GcsErrorItem
{
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("domain")]
    public string? Domain { get; set; }
}

/// <summary>One page of the Resource Manager v1 <c>projects.list</c>.</summary>
internal sealed class GcsProjectList
{
    [JsonPropertyName("projects")]
    public List<GcsProject>? Projects { get; set; }

    [JsonPropertyName("nextPageToken")]
    public string? NextPageToken { get; set; }
}

/// <summary>A cloud project.</summary>
internal sealed class GcsProject
{
    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("projectNumber")]
    public long? ProjectNumber { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("lifecycleState")]
    public string? LifecycleState { get; set; }
}

/// <summary>One page of the Monitoring v3 <c>projects.timeSeries.list</c>.</summary>
internal sealed class GcsTimeSeriesList
{
    [JsonPropertyName("timeSeries")]
    public List<GcsTimeSeries>? TimeSeries { get; set; }

    [JsonPropertyName("nextPageToken")]
    public string? NextPageToken { get; set; }
}

/// <summary>One time series.</summary>
internal sealed class GcsTimeSeries
{
    [JsonPropertyName("metric")]
    public GcsMetric? Metric { get; set; }

    [JsonPropertyName("resource")]
    public GcsMetric? Resource { get; set; }

    [JsonPropertyName("points")]
    public List<GcsPoint>? Points { get; set; }
}

/// <summary>The metric or monitored resource of a time series.</summary>
internal sealed class GcsMetric
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("labels")]
    public Dictionary<string, string>? Labels { get; set; }
}

/// <summary>One point of a time series.</summary>
internal sealed class GcsPoint
{
    [JsonPropertyName("interval")]
    public GcsInterval? Interval { get; set; }

    [JsonPropertyName("value")]
    public GcsTypedValue? Value { get; set; }
}

/// <summary>The time interval of a point.</summary>
internal sealed class GcsInterval
{
    [JsonPropertyName("startTime")]
    public DateTimeOffset? StartTime { get; set; }

    [JsonPropertyName("endTime")]
    public DateTimeOffset? EndTime { get; set; }
}

/// <summary>The value of a point.</summary>
internal sealed class GcsTypedValue
{
    [JsonPropertyName("doubleValue")]
    public double? DoubleValue { get; set; }

    [JsonPropertyName("int64Value")]
    public long? Int64Value { get; set; }
}

/// <summary>The OpenID Connect user-info answer.</summary>
internal sealed class GcsUserInfo
{
    [JsonPropertyName("sub")]
    public string? Subject { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>The source-generated serialisation of the resources above.</summary>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(GcsObject))]
[JsonSerializable(typeof(GcsObjectWrite))]
[JsonSerializable(typeof(GcsObjectPatch))]
[JsonSerializable(typeof(GcsObjectList))]
[JsonSerializable(typeof(GcsBucket))]
[JsonSerializable(typeof(GcsBucketList))]
[JsonSerializable(typeof(GcsFolder))]
[JsonSerializable(typeof(GcsFolderInsert))]
[JsonSerializable(typeof(GcsFolderList))]
[JsonSerializable(typeof(GcsOperation))]
[JsonSerializable(typeof(GcsRewriteResponse))]
[JsonSerializable(typeof(GcsErrorEnvelope))]
[JsonSerializable(typeof(GcsProjectList))]
[JsonSerializable(typeof(GcsTimeSeriesList))]
[JsonSerializable(typeof(GcsUserInfo))]
internal sealed partial class GcsJsonContext : JsonSerializerContext
{
}
