using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drivio.Providers.Filen.Api;

// The request and answer shapes of the Filen API v3 as the service's public SDK and API documentation define
// them. Answers carry more members than listed here; unknown members are ignored when reading.

// ------------------------------------------------------------------------------------------------ requests

/// <summary><c>POST /v3/auth/info</c>.</summary>
internal sealed record AuthInfoRequest([property: JsonPropertyName("email")] string Email);

/// <summary><c>POST /v3/login</c>. <c>twoFactorCode</c> is "XXXXXX" for accounts without a second factor.</summary>
internal sealed record LoginRequest(
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("password")] string Password,
    [property: JsonPropertyName("twoFactorCode")] string TwoFactorCode,
    [property: JsonPropertyName("authVersion")] int AuthVersion)
{
    /// <summary>Hides the derived password and the code.</summary>
    public override string ToString() => "LoginRequest { (hidden) }";
}

/// <summary><c>POST /v3/user/masterKeys</c>: the current master key, encrypted with itself.</summary>
internal sealed record MasterKeysRequest([property: JsonPropertyName("masterKeys")] string MasterKeys);

/// <summary><c>POST /v3/user/dek</c>: the new data encryption key, encrypted with the key-encryption key.</summary>
internal sealed record SetDekRequest([property: JsonPropertyName("dek")] string Dek);

/// <summary><c>POST /v3/user/keyPair/set</c>.</summary>
internal sealed record SetKeyPairRequest(
    [property: JsonPropertyName("publicKey")] string PublicKey,
    [property: JsonPropertyName("privateKey")] string PrivateKey);

/// <summary>Requests that name one item: <c>/v3/file</c>, <c>/v3/dir</c>, trash, restore, permanent delete, present, versions.</summary>
internal sealed record UuidRequest([property: JsonPropertyName("uuid")] string Uuid);

/// <summary><c>POST /v3/dir/content</c>. <c>foldersOnly</c> is only sent when true.</summary>
internal sealed record DirContentRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("foldersOnly"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FoldersOnly);

/// <summary><c>POST /v3/file/exists</c> and <c>/v3/dir/exists</c>.</summary>
internal sealed record ExistsRequest(
    [property: JsonPropertyName("parent")] string Parent,
    [property: JsonPropertyName("nameHashed")] string NameHashed);

/// <summary><c>POST /v3/dir/create</c>: the folder's own uuid, its name metadata and hash, the parent.</summary>
internal sealed record DirCreateRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("nameHashed")] string NameHashed,
    [property: JsonPropertyName("parent")] string Parent);

/// <summary><c>POST /v3/item/share</c>: RSA-encrypted metadata for one recipient.</summary>
internal sealed record ShareOutRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("parent")] string Parent,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("metadata")] string Metadata)
{
    public override string ToString() => $"ShareOutRequest {{ Uuid = {Uuid}, Type = {Type} }}";
}

/// <summary><c>POST /v3/dir/rename</c>.</summary>
internal sealed record DirRenameRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("nameHashed")] string NameHashed);

/// <summary><c>POST /v3/file/rename</c> and <c>/v3/file/metadata</c>.</summary>
internal sealed record FileMetadataRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("nameHashed")] string NameHashed,
    [property: JsonPropertyName("metadata")] string Metadata);

/// <summary><c>POST /v3/file/move</c> and <c>/v3/dir/move</c>.</summary>
internal sealed record MoveRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("to")] string To);

/// <summary><c>POST /v3/upload/done</c>.</summary>
internal sealed record UploadDoneRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("nameHashed")] string NameHashed,
    [property: JsonPropertyName("size")] string Size,
    [property: JsonPropertyName("chunks")] int Chunks,
    [property: JsonPropertyName("mime")] string Mime,
    [property: JsonPropertyName("rm")] string Rm,
    [property: JsonPropertyName("metadata")] string Metadata,
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("uploadKey")] string UploadKey);

/// <summary><c>POST /v3/upload/empty</c>.</summary>
internal sealed record UploadEmptyRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("nameHashed")] string NameHashed,
    [property: JsonPropertyName("size")] string Size,
    [property: JsonPropertyName("parent")] string Parent,
    [property: JsonPropertyName("mime")] string Mime,
    [property: JsonPropertyName("metadata")] string Metadata,
    [property: JsonPropertyName("version")] int Version);

/// <summary><c>POST /v3/file/version/restore</c>: the version to make current, and the current file.</summary>
internal sealed record VersionRestoreRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("current")] string Current);

/// <summary>The empty body of <c>POST /v3/trash/empty</c>.</summary>
internal sealed record EmptyRequest;

// ------------------------------------------------------------------------------------------------ answers

/// <summary>The data of <c>/v3/auth/info</c>.</summary>
internal sealed record AuthInfoResponse
{
    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("authVersion")] public int AuthVersion { get; init; }

    [JsonPropertyName("salt")] public string? Salt { get; init; }

    [JsonPropertyName("id")] public long Id { get; init; }
}

/// <summary>The data of <c>/v3/login</c>.</summary>
internal sealed record LoginResponse
{
    [JsonPropertyName("apiKey")] public string? ApiKey { get; init; }

    /// <summary>Hides the key.</summary>
    public override string ToString() => "LoginResponse { (hidden) }";
}

/// <summary>The data of <c>/v3/user/masterKeys</c>.</summary>
internal sealed record MasterKeysResponse
{
    [JsonPropertyName("keys")] public string? Keys { get; init; }
}

/// <summary>The data of <c>GET /v3/user/dek</c>.</summary>
internal sealed record DekResponse
{
    [JsonPropertyName("dek")] public string? Dek { get; init; }
}

/// <summary>The data of <c>GET /v3/user/keyPair/info</c>.</summary>
internal sealed record KeyPairResponse
{
    [JsonPropertyName("publicKey")] public string? PublicKey { get; init; }

    [JsonPropertyName("privateKey")] public string? PrivateKey { get; init; }
}

/// <summary>The data of <c>GET /v3/user/baseFolder</c> and of <c>/v3/dir/create</c>.</summary>
internal sealed record UuidResponse
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }
}

/// <summary>The data of <c>GET /v3/user/info</c>.</summary>
internal sealed record UserInfoResponse
{
    [JsonPropertyName("id")] public long Id { get; init; }

    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("maxStorage")] public long MaxStorage { get; init; }

    [JsonPropertyName("storageUsed")] public long StorageUsed { get; init; }

    [JsonPropertyName("baseFolderUUID")] public string? BaseFolderUuid { get; init; }
}

/// <summary>The data of <c>/v3/dir/content</c>.</summary>
internal sealed record DirContentResponse
{
    [JsonPropertyName("uploads")] public IReadOnlyList<DirContentFile>? Uploads { get; init; }

    [JsonPropertyName("folders")] public IReadOnlyList<DirContentFolder>? Folders { get; init; }
}

/// <summary>Items another account shared with this account, returned by <c>/v3/shared/in</c>.</summary>
internal sealed record SharedInResponse
{
    [JsonPropertyName("uploads")] public IReadOnlyList<SharedInFile>? Uploads { get; init; }

    [JsonPropertyName("folders")] public IReadOnlyList<SharedInFolder>? Folders { get; init; }
}

/// <summary><c>POST /v3/dir/shared</c>: recipients of a folder owned by this account.</summary>
internal sealed record DirSharedResponse
{
    [JsonPropertyName("sharing"), JsonConverter(typeof(LenientBooleanConverter))] public bool Sharing { get; init; }

    [JsonPropertyName("users")] public IReadOnlyList<DirSharedUser>? Users { get; init; }
}

internal sealed record DirSharedUser
{
    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("publicKey")] public string? PublicKey { get; init; }
}

/// <summary><c>POST /v3/shared/out</c>: enough to reconcile an ambiguous share reply.</summary>
internal sealed record SharedOutResponse
{
    [JsonPropertyName("uploads")] public IReadOnlyList<SharedOutItem>? Uploads { get; init; }

    [JsonPropertyName("folders")] public IReadOnlyList<SharedOutItem>? Folders { get; init; }
}

internal sealed record SharedOutItem
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }

    [JsonPropertyName("receiverEmail")] public string? ReceiverEmail { get; init; }
}

internal sealed record SharedOutListRequest(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("receiverId")] int ReceiverId);

/// <summary>Only identifiers and recipient addresses are stored; content keys and encrypted metadata are rebuilt.</summary>
internal sealed record PendingShareOut(
    string Uuid, string Parent, string Type, string[] Remaining, string OwnerId, string OwnerEmail);

internal sealed record SharedInFolder
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }
    [JsonPropertyName("parent")] public string? Parent { get; init; }
    [JsonPropertyName("metadata")] public string? Metadata { get; init; }
    [JsonPropertyName("sharerEmail")] public string? SharerEmail { get; init; }
    [JsonPropertyName("writeAccess")] public int WriteAccess { get; init; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; init; }
}

internal sealed record SharedInFile
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }
    [JsonPropertyName("parent")] public string? Parent { get; init; }
    [JsonPropertyName("metadata")] public string? Metadata { get; init; }
    [JsonPropertyName("sharerEmail")] public string? SharerEmail { get; init; }
    [JsonPropertyName("writeAccess")] public int WriteAccess { get; init; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; init; }
    [JsonPropertyName("bucket")] public string? Bucket { get; init; }
    [JsonPropertyName("region")] public string? Region { get; init; }
    [JsonPropertyName("chunks")] public int Chunks { get; init; }
    [JsonPropertyName("size")] public long Size { get; init; }
    [JsonPropertyName("version")] public int Version { get; init; }
}

/// <summary>A file of <c>/v3/dir/content</c> (and a version of <c>/v3/file/versions</c>).</summary>
internal sealed record DirContentFile
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }

    [JsonPropertyName("stableUUID")] public string? StableUuid { get; init; }

    [JsonPropertyName("metadata")] public string? Metadata { get; init; }

    [JsonPropertyName("timestamp")] public long Timestamp { get; init; }

    [JsonPropertyName("chunks")] public int Chunks { get; init; }

    [JsonPropertyName("size")] public long Size { get; init; }

    [JsonPropertyName("bucket")] public string? Bucket { get; init; }

    [JsonPropertyName("region")] public string? Region { get; init; }

    [JsonPropertyName("parent")] public string? Parent { get; init; }

    [JsonPropertyName("version")] public int Version { get; init; }
}

/// <summary>A folder of <c>/v3/dir/content</c>.</summary>
internal sealed record DirContentFolder
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }

    [JsonPropertyName("name")] public string? Name { get; init; }

    [JsonPropertyName("parent")] public string? Parent { get; init; }

    [JsonPropertyName("timestamp")] public long Timestamp { get; init; }
}

/// <summary>The data of <c>/v3/file</c>.</summary>
internal sealed record FileInfoResponse
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }

    [JsonPropertyName("stableUUID")] public string? StableUuid { get; init; }

    [JsonPropertyName("region")] public string? Region { get; init; }

    [JsonPropertyName("bucket")] public string? Bucket { get; init; }

    [JsonPropertyName("nameHashed")] public string? NameHashed { get; init; }

    [JsonPropertyName("metadata")] public string? Metadata { get; init; }

    [JsonPropertyName("size")] public long Size { get; init; }

    [JsonPropertyName("parent")] public string? Parent { get; init; }

    [JsonPropertyName("versioned"), JsonConverter(typeof(LenientBooleanConverter))] public bool Versioned { get; init; }

    [JsonPropertyName("trash"), JsonConverter(typeof(LenientBooleanConverter))] public bool Trash { get; init; }

    [JsonPropertyName("version")] public int Version { get; init; }

    [JsonPropertyName("timestamp")] public long? Timestamp { get; init; }
}

/// <summary>The data of <c>/v3/dir</c>.</summary>
internal sealed record DirInfoResponse
{
    [JsonPropertyName("uuid")] public string? Uuid { get; init; }

    [JsonPropertyName("nameEncrypted")] public string? NameEncrypted { get; init; }

    [JsonPropertyName("nameHashed")] public string? NameHashed { get; init; }

    [JsonPropertyName("parent")] public string? Parent { get; init; }

    [JsonPropertyName("trash"), JsonConverter(typeof(LenientBooleanConverter))] public bool Trash { get; init; }

    [JsonPropertyName("timestamp")] public long? Timestamp { get; init; }
}

/// <summary>The data of <c>/v3/file/exists</c> and <c>/v3/dir/exists</c>.</summary>
internal sealed record ExistsResponse
{
    [JsonPropertyName("exists"), JsonConverter(typeof(LenientBooleanConverter))] public bool Exists { get; init; }

    [JsonPropertyName("uuid")] public string? Uuid { get; init; }
}

/// <summary>The data of <c>/v3/file/present</c> and <c>/v3/dir/present</c>.</summary>
internal sealed record PresentResponse
{
    [JsonPropertyName("present"), JsonConverter(typeof(LenientBooleanConverter))] public bool Present { get; init; }

    [JsonPropertyName("versioned"), JsonConverter(typeof(LenientBooleanConverter))] public bool Versioned { get; init; }

    [JsonPropertyName("trash"), JsonConverter(typeof(LenientBooleanConverter))] public bool Trash { get; init; }
}

/// <summary>The data of an ingest chunk upload: where the service keeps the file's chunks.</summary>
internal sealed record UploadChunkResponse
{
    [JsonPropertyName("bucket")] public string? Bucket { get; init; }

    [JsonPropertyName("region")] public string? Region { get; init; }
}

/// <summary>The data of <c>/v3/upload/done</c> and <c>/v3/upload/empty</c>.</summary>
internal sealed record UploadDoneResponse
{
    [JsonPropertyName("chunks")] public int Chunks { get; init; }

    [JsonPropertyName("size")] public long Size { get; init; }
}

/// <summary>The data of <c>/v3/file/versions</c>.</summary>
internal sealed record FileVersionsResponse
{
    [JsonPropertyName("versions")] public IReadOnlyList<DirContentFile>? Versions { get; init; }
}

// ------------------------------------------------------------------------------------------------ decrypted metadata

/// <summary>
/// The decrypted metadata of a file. Times are Unix milliseconds as the service's SDK writes them (the API
/// documentation says seconds; readers accept both).
/// </summary>
internal sealed record FilenFileMetadata
{
    [JsonPropertyName("name")] public string? Name { get; init; }

    [JsonPropertyName("size")] public long Size { get; init; }

    [JsonPropertyName("mime")] public string? Mime { get; init; }

    [JsonPropertyName("key")] public string? Key { get; init; }

    [JsonPropertyName("lastModified")] public long? LastModified { get; init; }

    [JsonPropertyName("creation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Creation { get; init; }

    [JsonPropertyName("hash"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Hash { get; init; }

    /// <summary>Hides the key.</summary>
    public override string ToString() => $"FilenFileMetadata {{ Size = {Size}, Mime = {Mime} }}";
}

/// <summary>The decrypted name metadata of a folder.</summary>
internal sealed record FilenFolderMetadata
{
    [JsonPropertyName("name")] public string? Name { get; init; }
}

/// <summary>The persisted sign-in session, kept in the drive's secrets under the session key. Confidential.</summary>
internal sealed record FilenSessionData
{
    [JsonPropertyName("v")] public int FormatVersion { get; init; } = 1;

    [JsonPropertyName("email")] public string? Email { get; init; }

    [JsonPropertyName("authVersion")] public int AuthVersion { get; init; }

    [JsonPropertyName("apiKey")] public string? ApiKey { get; init; }

    /// <summary>The key new metadata is written with (master key or data encryption key).</summary>
    [JsonPropertyName("currentKey")] public string? CurrentKey { get; init; }

    /// <summary>Every other key that may open older metadata, newest first.</summary>
    [JsonPropertyName("keys")] public IReadOnlyList<string>? Keys { get; init; }

    [JsonPropertyName("privateKey")] public string? PrivateKey { get; init; }

    [JsonPropertyName("baseFolder")] public string? BaseFolder { get; init; }

    [JsonPropertyName("userId")] public long UserId { get; init; }

    /// <summary>Hides every secret.</summary>
    public override string ToString() => $"FilenSessionData {{ AuthVersion = {AuthVersion} }}";
}

/// <summary>The source-generated serialisation of every shape above.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never, NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(AuthInfoRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(MasterKeysRequest))]
[JsonSerializable(typeof(SetDekRequest))]
[JsonSerializable(typeof(SetKeyPairRequest))]
[JsonSerializable(typeof(UuidRequest))]
[JsonSerializable(typeof(DirContentRequest))]
[JsonSerializable(typeof(ExistsRequest))]
[JsonSerializable(typeof(DirCreateRequest))]
[JsonSerializable(typeof(ShareOutRequest))]
[JsonSerializable(typeof(SharedOutListRequest))]
[JsonSerializable(typeof(DirRenameRequest))]
[JsonSerializable(typeof(FileMetadataRequest))]
[JsonSerializable(typeof(MoveRequest))]
[JsonSerializable(typeof(UploadDoneRequest))]
[JsonSerializable(typeof(UploadEmptyRequest))]
[JsonSerializable(typeof(VersionRestoreRequest))]
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(AuthInfoResponse))]
[JsonSerializable(typeof(LoginResponse))]
[JsonSerializable(typeof(MasterKeysResponse))]
[JsonSerializable(typeof(DekResponse))]
[JsonSerializable(typeof(KeyPairResponse))]
[JsonSerializable(typeof(UuidResponse))]
[JsonSerializable(typeof(UserInfoResponse))]
[JsonSerializable(typeof(DirContentResponse))]
[JsonSerializable(typeof(SharedInResponse))]
[JsonSerializable(typeof(DirSharedResponse))]
[JsonSerializable(typeof(SharedOutResponse))]
[JsonSerializable(typeof(PendingShareOut[]))]
[JsonSerializable(typeof(FileInfoResponse))]
[JsonSerializable(typeof(DirInfoResponse))]
[JsonSerializable(typeof(ExistsResponse))]
[JsonSerializable(typeof(PresentResponse))]
[JsonSerializable(typeof(UploadChunkResponse))]
[JsonSerializable(typeof(UploadDoneResponse))]
[JsonSerializable(typeof(FileVersionsResponse))]
[JsonSerializable(typeof(FilenFileMetadata))]
[JsonSerializable(typeof(FilenFolderMetadata))]
[JsonSerializable(typeof(FilenSessionData))]
internal sealed partial class FilenJsonContext : JsonSerializerContext;

/// <summary>Reads a flag sent as <c>true</c> / <c>false</c>, as 0 / 1, or as text of either; writes <c>true</c> / <c>false</c>.</summary>
internal sealed class LenientBooleanConverter : JsonConverter<bool>
{
    /// <inheritdoc />
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False or JsonTokenType.Null => false,
        JsonTokenType.Number => reader.TryGetInt64(out long number) && number != 0,
        JsonTokenType.String => reader.GetString() is { } text && (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase)),
        _ => throw new JsonException("A flag is neither a boolean nor a number."),
    };

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBooleanValue(value);
    }
}
