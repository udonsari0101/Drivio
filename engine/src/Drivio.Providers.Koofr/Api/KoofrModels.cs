using System.Text.Json.Serialization;

namespace Drivio.Providers.Koofr.Api;

// The JSON documents of the Koofr REST API v2, as the service's own client libraries describe them. Members the
// provider does not use are left out; the reader ignores them. Times are Unix milliseconds, space values of a
// mount are mebibytes.

/// <summary>The signed-in user (<c>GET /api/v2/user</c>).</summary>
internal sealed class KoofrUser
{
    public string? Id { get; set; }

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Email { get; set; }
}

/// <summary>The places of the account (<c>GET /api/v2/mounts</c>).</summary>
internal sealed class KoofrMountList
{
    public List<KoofrMount>? Mounts { get; set; }
}

/// <summary>One place ("mount"): the account's storage, a linked account, a shared folder.</summary>
internal sealed class KoofrMount
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Type { get; set; }

    public string? Origin { get; set; }

    public bool? Online { get; set; }

    public bool IsPrimary { get; set; }

    public bool IsShared { get; set; }

    public long? SpaceTotal { get; set; }

    public long? SpaceUsed { get; set; }

    public Dictionary<string, bool>? Permissions { get; set; }
}

/// <summary>One file or folder (<c>files/info</c>, entries of <c>files/list</c>, answer of <c>files/put</c>).</summary>
internal sealed class KoofrFile
{
    public string? Name { get; set; }

    public string? Type { get; set; }

    public long? Modified { get; set; }

    public long? Size { get; set; }

    public string? ContentType { get; set; }

    public string? Hash { get; set; }
}

/// <summary>A folder listing (<c>files/list</c>).</summary>
internal sealed class KoofrFileList
{
    public List<KoofrFile>? Files { get; set; }
}

/// <summary>The body of <c>files/folder</c> and <c>files/rename</c>.</summary>
internal sealed class KoofrNameBody
{
    public required string Name { get; set; }
}

/// <summary>The body of <c>files/copy</c> and <c>files/move</c>.</summary>
internal sealed class KoofrCopyMoveBody
{
    public required string ToMountId { get; set; }

    public required string ToPath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Modified { get; set; }
}

/// <summary>The answer of <c>files/copy</c> and <c>files/move</c>: the name the item got at the destination.</summary>
internal sealed class KoofrNameResult
{
    public string? Name { get; set; }
}

/// <summary>The earlier versions of a file (<c>files/versions</c>).</summary>
internal sealed class KoofrVersionList
{
    public List<KoofrVersion>? Versions { get; set; }
}

/// <summary>One earlier version of a file.</summary>
internal sealed class KoofrVersion
{
    public string? Id { get; set; }

    public string? Type { get; set; }

    public long? Modified { get; set; }

    public long? Size { get; set; }

    public string? ContentType { get; set; }
}

/// <summary>The answer of <c>files/versions/recover</c>: where the recovered content was written.</summary>
internal sealed class KoofrVersionRecover
{
    public string? NewPath { get; set; }
}

/// <summary><c>GET /api/v2/trash</c>, as described by Koofr's public Java SDK.</summary>
internal sealed class KoofrTrashList
{
    public List<KoofrTrashFile>? Files { get; set; }

    public long? RetentionDays { get; set; }
}

/// <summary>One deleted file. Koofr's trash response does not describe deleted folders.</summary>
internal sealed class KoofrTrashFile
{
    public string? MountId { get; set; }

    public string? Path { get; set; }

    public string? Name { get; set; }

    public long? Deleted { get; set; }

    public long? Size { get; set; }

    public string? ContentType { get; set; }

    public string? VersionId { get; set; }
}

/// <summary>The share links of a place (<c>GET /api/v2/mounts/{id}/links</c>).</summary>
internal sealed class KoofrLinkList
{
    public List<KoofrLink>? Links { get; set; }
}

/// <summary>One share link.</summary>
internal sealed class KoofrLink
{
    public string? Id { get; set; }

    public string? MountId { get; set; }

    public string? Name { get; set; }

    public string? Path { get; set; }

    public string? Url { get; set; }

    public string? ShortUrl { get; set; }

    public bool? HasPassword { get; set; }

    public long? ValidFrom { get; set; }

    public long? ValidTo { get; set; }
}

/// <summary>The body that creates a share link.</summary>
internal sealed class KoofrLinkCreate
{
    public required string Path { get; set; }
}

/// <summary>The body that sets a share link's password.</summary>
internal sealed class KoofrLinkPassword
{
    public required string Password { get; set; }

    /// <summary>Hides the password.</summary>
    public override string ToString() => "KoofrLinkPassword { Password = *** }";
}

/// <summary>The body that sets a share link's validity (Unix milliseconds; <c>null</c> for no limit).</summary>
internal sealed class KoofrLinkValidity
{
    public long? ValidFrom { get; set; }

    public long? ValidTo { get; set; }
}

/// <summary>The error document of the API.</summary>
internal sealed class KoofrErrorBody
{
    public KoofrErrorDetail? Error { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>The error itself.</summary>
internal sealed class KoofrErrorDetail
{
    public string? Code { get; set; }

    public string? Message { get; set; }
}

/// <summary>Compile-time JSON contract of the API documents.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(KoofrUser))]
[JsonSerializable(typeof(KoofrMountList))]
[JsonSerializable(typeof(KoofrMount))]
[JsonSerializable(typeof(KoofrFile))]
[JsonSerializable(typeof(KoofrFileList))]
[JsonSerializable(typeof(KoofrNameBody))]
[JsonSerializable(typeof(KoofrCopyMoveBody))]
[JsonSerializable(typeof(KoofrNameResult))]
[JsonSerializable(typeof(KoofrVersionList))]
[JsonSerializable(typeof(KoofrVersionRecover))]
[JsonSerializable(typeof(KoofrTrashList))]
[JsonSerializable(typeof(KoofrLinkList))]
[JsonSerializable(typeof(KoofrLink))]
[JsonSerializable(typeof(KoofrLinkCreate))]
[JsonSerializable(typeof(KoofrLinkPassword))]
[JsonSerializable(typeof(KoofrLinkValidity))]
[JsonSerializable(typeof(KoofrErrorBody))]
internal sealed partial class KoofrJson : JsonSerializerContext
{
}
