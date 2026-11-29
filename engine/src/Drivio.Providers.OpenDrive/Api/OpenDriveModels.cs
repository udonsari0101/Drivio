using System.Text.Json;

namespace Drivio.Providers.OpenDrive.Api;

/// <summary>A session of the service: the answer of <c>session/login.json</c> and <c>session/info.json</c> (API guide 8.1, 8.3).</summary>
/// <param name="SessionId">The session id. Confidential: it authorises every call.</param>
/// <param name="UserName">The user name or e-mail address.</param>
/// <param name="FirstName">First name.</param>
/// <param name="LastName">Last name.</param>
/// <param name="UserId">The service's id of the user.</param>
/// <param name="AccountType">1 personal, 2 business.</param>
/// <param name="TwoFactorPending">Two-step verification is still pending for this session (<c>Active2FA</c>).</param>
/// <param name="TwoFactorEnabled">The account has two-step verification (<c>Enable2FA</c>).</param>
/// <param name="VersionsKept">How many versions of one file the account keeps (<c>FVersioning</c>); 0 when it keeps none.</param>
/// <param name="UploadSpeedLimit">Upload speed limit in bytes per second; 0 for none.</param>
internal sealed record OdSession(
    string SessionId,
    string? UserName,
    string? FirstName,
    string? LastName,
    string? UserId,
    int AccountType,
    bool TwoFactorPending,
    bool TwoFactorEnabled,
    int VersionsKept,
    long UploadSpeedLimit)
{
    public static OdSession Parse(JsonElement json, string? knownSessionId = null)
    {
        string id = json.NonEmpty("SessionID") ?? knownSessionId
            ?? throw new JsonException("The session has no SessionID.");
        return new OdSession(
            id,
            json.NonEmpty("UserName"),
            json.NonEmpty("UserFirstName"),
            json.NonEmpty("UserLastName"),
            json.NonEmpty("UserID"),
            (int)(json.Int64("AccType") ?? 1),
            json.Flag("Active2FA"),
            json.Flag("Enable2FA"),
            (int)Math.Clamp(json.Int64("FVersioning") ?? 0, 0, int.MaxValue),
            Math.Max(0, json.Int64("UploadSpeedLimit") ?? 0));
    }

    /// <summary>Names the user only; the session id is confidential.</summary>
    public override string ToString() => $"OdSession {{ UserId = {UserId}, TwoFactorPending = {TwoFactorPending} }}";
}

/// <summary>A folder as the listing, the folder calls and the trash describe it (API guide 5.4, 5.6, 5.8, 5.10).</summary>
internal sealed record OdFolder(
    string Id,
    string Name,
    long? Created,
    long? Modified,
    long? DirUpdateTime,
    int Access,
    long? Trashed,
    string? Link,
    int? ChildFolders,
    long? Size,
    string? ParentId)
{
    public static OdFolder Parse(JsonElement json) => new(
        json.NonEmpty("FolderID") ?? throw new JsonException("A folder has no FolderID."),
        json.Text("Name") ?? string.Empty,
        json.Int64("DateCreated"),
        json.Int64("DateModified"),
        json.Int64("DirUpdateTime"),
        (int)(json.Int64("Access") ?? 0),
        json.Int64("DateTrashed"),
        json.NonEmpty("Link"),
        json.Int64("ChildFolders") is { } children ? (int)children : null,
        json.Int64("Size"),
        json.NonEmpty("ParentID"));
}

/// <summary>A file as the listing and the file calls describe it (API guide 4.4, 5.6, 12.2).</summary>
internal sealed record OdFile(
    string Id,
    string Name,
    long? Size,
    long? Modified,
    string? Version,
    string? Hash,
    long GroupId,
    int Access,
    long? Trashed,
    string? Link,
    string? DownloadLink,
    string? FolderId,
    string? Owner,
    string? ThumbLink)
{
    public static OdFile Parse(JsonElement json) => new(
        json.NonEmpty("FileId") ?? json.NonEmpty("FileID") ?? throw new JsonException("A file has no FileId."),
        json.Text("Name") ?? string.Empty,
        json.Int64("Size"),
        json.Int64("DateModified"),
        json.NonEmpty("Version"),
        json.NonEmpty("FileHash"),
        json.Int64("GroupID") ?? 0,
        (int)(json.Int64("Access") ?? 0),
        json.Int64("DateTrashed"),
        json.NonEmpty("Link"),
        json.NonEmpty("DownloadLink"),
        json.NonEmpty("FolderID") ?? json.NonEmpty("ParentID"),
        json.NonEmpty("OwnerName"),
        json.NonEmpty("ThumbLink"));
}

/// <summary>One answer of <c>folder/list.json</c> (API guide 5.6).</summary>
internal sealed record OdFolderPage(
    long DirUpdateTime,
    int ResponseType,
    string? Name,
    string? ParentFolderId,
    int TotalFiles,
    int TotalFolders,
    IReadOnlyList<OdFolder> Folders,
    IReadOnlyList<OdFile> Files)
{
    /// <summary>The number of entries this answer carries.</summary>
    public int Count => Folders.Count + Files.Count;

    public static OdFolderPage Parse(JsonElement json) => new(
        json.Int64("DirUpdateTime") ?? 0,
        (int)(json.Int64("ResponseType") ?? 1),
        json.Text("Name"),
        json.NonEmpty("ParentFolderID"),
        (int)(json.Int64("TotalFiles") ?? -1),
        (int)(json.Int64("TotalFolders") ?? -1),
        [.. json.Items("Folders").Select(OdFolder.Parse)],
        [.. json.Items("Files").Select(OdFile.Parse)]);
}

/// <summary>What <c>upload/create_file.json</c> and <c>upload/open_file_upload.json</c> answer about the upload (API guide 12.3, 12.4).</summary>
/// <param name="TempLocation">Where the data goes; <c>null</c> when <paramref name="RequireHashOnly"/> made it unnecessary.</param>
/// <param name="RequireHash">The MD5 of the file must be sent when the upload is closed.</param>
/// <param name="RequireHashOnly">A file with the same MD5 and size exists: the upload can be closed without data.</param>
/// <param name="SpeedLimit">Upload speed limit of the account in bytes per second; 0 for none.</param>
internal sealed record OdUploadTicket(string? TempLocation, bool RequireHash, bool RequireHashOnly, long SpeedLimit)
{
    public static OdUploadTicket Parse(JsonElement json) => new(
        json.NonEmpty("TempLocation"),
        json.Flag("RequireHash"),
        json.Flag("RequireHashOnly"),
        Math.Max(0, json.Int64("SpeedLimit") ?? 0));

    /// <summary>Hides the upload location.</summary>
    public override string ToString() => $"OdUploadTicket {{ RequireHash = {RequireHash}, RequireHashOnly = {RequireHashOnly}, SpeedLimit = {SpeedLimit} }}";
}

/// <summary>The account as <c>users/info.json</c> describes it (API guide 13.1).</summary>
internal sealed record OdUser(
    string? UserId,
    string? UserName,
    string? FirstName,
    string? LastName,
    string? Email,
    string? CompanyName,
    int AccountType,
    long? MaxStorage,
    long? StorageUsed,
    long? MaxFileSize,
    int VersionsKept)
{
    public static OdUser Parse(JsonElement json) => new(
        json.NonEmpty("UserID"),
        json.NonEmpty("UserName"),
        json.NonEmpty("UserFirstName"),
        json.NonEmpty("UserLastName"),
        json.NonEmpty("Email"),
        json.NonEmpty("CompanyName"),
        (int)(json.Int64("AccType") ?? 1),
        json.Int64("MaxStorage"),
        json.Int64("StorageUsed"),
        json.Int64("MaxFileSize"),
        (int)Math.Clamp(json.Int64("FVersioning") ?? 0, 0, int.MaxValue));
}

/// <summary>One version of a file as <c>file/fileversions.json</c> lists it (API guide 4.3).</summary>
internal sealed record OdVersion(
    string FileId,
    string? Version,
    string? Name,
    long? Size,
    long? Modified,
    long? Uploaded,
    string? Owner,
    long? DeletedAt)
{
    public static OdVersion Parse(string key, JsonElement json) => new(
        json.NonEmpty("FileId") ?? json.NonEmpty("ID") ?? key,
        json.NonEmpty("Version"),
        json.Text("Name"),
        json.Int64("Size"),
        json.Int64("DateModified"),
        json.Int64("DateUploaded"),
        json.NonEmpty("Owner"),
        json.Int64("DeletedAt"));

    /// <summary>Reads the answer: an object keyed by file id, newest first, or <c>[]</c> when there is nothing.</summary>
    public static IReadOnlyList<OdVersion> ParseList(JsonElement json)
    {
        var versions = new List<OdVersion>();
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in json.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        versions.Add(Parse(property.Name, property.Value));
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement entry in json.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object && entry.NonEmpty("FileId") is { } id)
                    {
                        versions.Add(Parse(id, entry));
                    }
                }

                break;
        }

        return versions;
    }
}

/// <summary>An expiring link of a file or folder (API guide 4.1, 4.2, 5.2, 5.3).</summary>
/// <param name="Url">The link: the download link of a file, the link of a folder.</param>
/// <param name="Date">The expiry date (YYYY-MM-DD) as the service names it; <c>null</c> when unknown.</param>
/// <param name="Counter">Uses so far.</param>
/// <param name="CounterMax">Most uses.</param>
/// <param name="CounterEnforced">Whether the maximum is enforced.</param>
internal sealed record OdExpiringLink(string Url, string? Date, long Counter, long CounterMax, bool CounterEnforced)
{
    /// <summary>Reads the answer; <c>null</c> for <c>[]</c> (no link) or an answer without a link.</summary>
    public static OdExpiringLink? Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? url = json.NonEmpty("DownloadLink") ?? json.NonEmpty("Link");
        return url is null
            ? null
            : new OdExpiringLink(
                url,
                json.NonEmpty("ExpiringDate"),
                json.Int64("Counter") ?? 0,
                json.Int64("CounterMax") ?? 0,
                json.Flag("CounterEnable"));
    }
}
