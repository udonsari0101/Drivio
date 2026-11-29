using System.Text.Json;
using System.Text.Json.Serialization;

namespace Drivio.Providers.MailRuCloud.Api;

// The documents of the Mail.ru Cloud web API. The service publishes no API reference; the shapes below are the
// ones its web client exchanges, as recorded by report 11 §4.8 (envelope email / body / time / status; items with
// name, home, kind, type, size, hash, mtime, rev, grev, tree and a nested list; the user record with
// cloud.space.bytes_total / bytes_used / overquota and file_size_limit; a dispatcher record with server lists per
// role) and by the open-source rclone client (its api package). Members the provider does not use are ignored
// when reading, so additions on the service side do no harm.

/// <summary>A file or folder, a folder listing, or an entry of the trash.</summary>
internal sealed class MailRuItem
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The absolute path of the item.</summary>
    [JsonPropertyName("home")]
    public string? Home { get; set; }

    /// <summary><c>file</c> or <c>folder</c>.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    /// <summary><c>file</c> or <c>folder</c> (the web client sends both members with the same value).</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Modification time of a file in Unix seconds.</summary>
    [JsonPropertyName("mtime")]
    public long? Mtime { get; set; }

    /// <summary>The content digest (<see cref="MailRuHash"/>), 40 hexadecimal digits.</summary>
    [JsonPropertyName("hash")]
    public string? Hash { get; set; }

    /// <summary>Result of the service's malware scan, <c>pass</c> or <c>fail</c>.</summary>
    [JsonPropertyName("virus_scan")]
    public string? VirusScan { get; set; }

    /// <summary>The public link id of a published item.</summary>
    [JsonPropertyName("weblink")]
    public string? Weblink { get; set; }

    [JsonPropertyName("count")]
    public MailRuCount? Count { get; set; }

    [JsonPropertyName("tree")]
    public string? Tree { get; set; }

    [JsonPropertyName("grev")]
    public long? Grev { get; set; }

    [JsonPropertyName("rev")]
    public long? Rev { get; set; }

    /// <summary>Trash entries: when the item was deleted, in Unix seconds.</summary>
    [JsonPropertyName("deleted_at")]
    public long? DeletedAt { get; set; }

    /// <summary>Trash entries: the folder the item was deleted from.</summary>
    [JsonPropertyName("deleted_from")]
    public string? DeletedFrom { get; set; }

    /// <summary>Trash entries: who deleted the item (a number or a text, depending on the account).</summary>
    [JsonPropertyName("deleted_by")]
    public JsonElement? DeletedBy { get; set; }

    /// <summary>Folder listings and the trash: the entries.</summary>
    [JsonPropertyName("list")]
    public List<MailRuItem>? List { get; set; }
}

/// <summary>The number of folders and files in a folder.</summary>
internal sealed class MailRuCount
{
    [JsonPropertyName("folders")]
    public long? Folders { get; set; }

    [JsonPropertyName("files")]
    public long? Files { get; set; }
}

/// <summary>The signed-in account.</summary>
internal sealed class MailRuUser
{
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("login")]
    public string? Login { get; set; }

    [JsonPropertyName("domain")]
    public string? Domain { get; set; }

    [JsonPropertyName("account_type")]
    public string? AccountType { get; set; }

    [JsonPropertyName("cloud")]
    public MailRuCloudInfo? Cloud { get; set; }
}

/// <summary>The cloud part of the account record.</summary>
internal sealed class MailRuCloudInfo
{
    [JsonPropertyName("space")]
    public MailRuSpace? Space { get; set; }

    /// <summary>The largest file the account may store, in bytes.</summary>
    [JsonPropertyName("file_size_limit")]
    public long? FileSizeLimit { get; set; }
}

/// <summary>Space accounting.</summary>
internal sealed class MailRuSpace
{
    [JsonPropertyName("bytes_total")]
    public long? BytesTotal { get; set; }

    [JsonPropertyName("bytes_used")]
    public long? BytesUsed { get; set; }

    [JsonPropertyName("overquota")]
    public bool? Overquota { get; set; }
}

/// <summary>The answer of the CSRF token request of a web session.</summary>
internal sealed class MailRuCsrf
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }
}

/// <summary>An answer of the token endpoint: tokens, a second-step request, or an error.</summary>
internal sealed class MailRuTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public long? ExpiresIn { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("error_code")]
    public long? ErrorCode { get; set; }

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; set; }

    /// <summary>Present when the account wants a second step: the handle of the half-finished sign-in.</summary>
    [JsonPropertyName("tsa_token")]
    public string? TsaToken { get; set; }

    /// <summary>The length of the code of the second step.</summary>
    [JsonPropertyName("length")]
    public long? Length { get; set; }

    /// <summary>How long the second step stays open, in seconds.</summary>
    [JsonPropertyName("timeout")]
    public long? Timeout { get; set; }
}

/// <summary>What the provider keeps of a session in the drive's secrets (<c>ProviderSecretKeys.Session</c>).</summary>
internal sealed class MailRuStoredSession
{
    /// <summary><c>web</c> for a cookie session, <c>token</c> for a token session.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    /// <summary>The account the session belongs to.</summary>
    [JsonPropertyName("account")]
    public string? Account { get; set; }

    /// <summary>The CSRF token of a web session.</summary>
    [JsonPropertyName("csrf")]
    public string? Csrf { get; set; }
}

/// <summary>A cookie as kept in the drive's secrets (<c>ProviderSecretKeys.Cookies</c>).</summary>
internal sealed class MailRuStoredCookie
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("domain")]
    public string Domain { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = "/";

    [JsonPropertyName("expires")]
    public DateTimeOffset? Expires { get; set; }

    [JsonPropertyName("secure")]
    public bool Secure { get; set; }

    [JsonPropertyName("httpOnly")]
    public bool HttpOnly { get; set; }

    /// <summary>Whether the cookie was set without a Domain attribute (sent to its host only).</summary>
    [JsonPropertyName("hostOnly")]
    public bool HostOnly { get; set; }
}

/// <summary>The source-generated serialisation of the documents above.</summary>
[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowReadingFromString, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MailRuItem))]
[JsonSerializable(typeof(MailRuUser))]
[JsonSerializable(typeof(MailRuSpace))]
[JsonSerializable(typeof(MailRuCsrf))]
[JsonSerializable(typeof(MailRuTokenResponse))]
[JsonSerializable(typeof(MailRuStoredSession))]
[JsonSerializable(typeof(List<MailRuStoredCookie>))]
internal sealed partial class MailRuJson : JsonSerializerContext
{
}
