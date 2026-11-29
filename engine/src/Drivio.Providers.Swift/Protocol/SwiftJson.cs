using System.Text.Json.Serialization;

namespace Drivio.Providers.Swift.Protocol;

// ----------------------------------------------------------------------------------------------------------
// Keystone v2: POST {identity}/tokens

/// <summary>The body of a Keystone v2 token request with password credentials and a tenant id.</summary>
internal sealed class KeystoneTokenRequest
{
    [JsonPropertyName("auth")]
    public required KeystoneAuth Auth { get; init; }
}

internal sealed class KeystoneAuth
{
    [JsonPropertyName("tenantId")]
    public required string TenantId { get; init; }

    [JsonPropertyName("passwordCredentials")]
    public required KeystonePasswordCredentials PasswordCredentials { get; init; }
}

internal sealed class KeystonePasswordCredentials
{
    [JsonPropertyName("username")]
    public required string UserName { get; init; }

    [JsonPropertyName("password")]
    public required string Password { get; init; }
}

/// <summary>The body of a successful token response: <c>{"access": {...}}</c>.</summary>
internal sealed class KeystoneTokenResponse
{
    [JsonPropertyName("access")]
    public KeystoneAccess? Access { get; init; }
}

internal sealed class KeystoneAccess
{
    [JsonPropertyName("token")]
    public KeystoneTokenInfo? Token { get; init; }

    [JsonPropertyName("serviceCatalog")]
    public List<KeystoneService>? ServiceCatalog { get; init; }

    [JsonPropertyName("user")]
    public KeystoneUser? User { get; init; }
}

internal sealed class KeystoneTokenInfo
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("expires")]
    public string? Expires { get; init; }

    [JsonPropertyName("issued_at")]
    public string? IssuedAt { get; init; }

    [JsonPropertyName("tenant")]
    public KeystoneTenant? Tenant { get; init; }
}

internal sealed class KeystoneTenant
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

internal sealed class KeystoneService
{
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("endpoints")]
    public List<KeystoneEndpoint>? Endpoints { get; init; }
}

internal sealed class KeystoneEndpoint
{
    [JsonPropertyName("region")]
    public string? Region { get; init; }

    [JsonPropertyName("publicURL")]
    public string? PublicUrl { get; init; }
}

internal sealed class KeystoneUser
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("username")]
    public string? UserName { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

/// <summary>The body of a Keystone failure: <c>{"error": {"message", "code", "title"}}</c>.</summary>
internal sealed class KeystoneErrorResponse
{
    [JsonPropertyName("error")]
    public KeystoneError? Error { get; init; }
}

internal sealed class KeystoneError
{
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("code")]
    public int? Code { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }
}

// ----------------------------------------------------------------------------------------------------------
// Swift listings (format=json)

/// <summary>One entry of an account listing: a container.</summary>
internal sealed class SwiftContainerEntry
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("count")]
    public long? Count { get; init; }

    [JsonPropertyName("bytes")]
    public long? Bytes { get; init; }

    [JsonPropertyName("last_modified")]
    public string? LastModified { get; init; }
}

/// <summary>One entry of a container listing: an object, or a pseudo-folder (<c>subdir</c>) of a delimiter listing.</summary>
internal sealed class SwiftObjectEntry
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("subdir")]
    public string? Subdir { get; init; }

    [JsonPropertyName("hash")]
    public string? Hash { get; init; }

    [JsonPropertyName("bytes")]
    public long? Bytes { get; init; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; init; }

    [JsonPropertyName("last_modified")]
    public string? LastModified { get; init; }

    /// <summary>The entity tag of a static large object (quoted), listed by releases that know it.</summary>
    [JsonPropertyName("slo_etag")]
    public string? SloEtag { get; init; }
}

// ----------------------------------------------------------------------------------------------------------
// Static large objects

/// <summary>One segment of a manifest as it is sent: <c>PUT ?multipart-manifest=put</c>.</summary>
internal sealed class SloManifestEntry
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("etag")]
    public required string Etag { get; init; }

    [JsonPropertyName("size_bytes")]
    public required long SizeBytes { get; init; }
}

/// <summary>One segment of a manifest as it is stored: <c>GET ?multipart-manifest=get</c>.</summary>
internal sealed class SloStoredSegment
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("hash")]
    public string? Hash { get; init; }

    [JsonPropertyName("bytes")]
    public long? Bytes { get; init; }

    [JsonPropertyName("sub_slo")]
    public bool? SubSlo { get; init; }

    [JsonPropertyName("range")]
    public string? Range { get; init; }
}

/// <summary>The summary of a bulk delete or of a manifest delete.</summary>
internal sealed class SwiftBulkDeleteResponse
{
    [JsonPropertyName("Number Deleted")]
    public long? NumberDeleted { get; init; }

    [JsonPropertyName("Number Not Found")]
    public long? NumberNotFound { get; init; }

    [JsonPropertyName("Response Status")]
    public string? ResponseStatus { get; init; }

    [JsonPropertyName("Response Body")]
    public string? ResponseBody { get; init; }

    [JsonPropertyName("Errors")]
    public List<List<string>>? Errors { get; init; }
}

[JsonSerializable(typeof(KeystoneTokenRequest))]
[JsonSerializable(typeof(KeystoneTokenResponse))]
[JsonSerializable(typeof(KeystoneErrorResponse))]
[JsonSerializable(typeof(List<SwiftContainerEntry>))]
[JsonSerializable(typeof(List<SwiftObjectEntry>))]
[JsonSerializable(typeof(List<SloManifestEntry>))]
[JsonSerializable(typeof(List<SloStoredSegment>))]
[JsonSerializable(typeof(SwiftBulkDeleteResponse))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class SwiftJsonContext : JsonSerializerContext
{
}
