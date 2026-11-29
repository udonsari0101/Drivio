using Drivio.Providers.OAuth;

namespace Drivio.Providers.GoogleDrive;

/// <summary>The MIME types Google Drive gives its own item kinds.</summary>
internal static class DriveMimeTypes
{
    public const string GoogleAppsPrefix = "application/vnd.google-apps.";
    public const string Folder = "application/vnd.google-apps.folder";
    public const string Shortcut = "application/vnd.google-apps.shortcut";
    public const string Document = "application/vnd.google-apps.document";
    public const string Spreadsheet = "application/vnd.google-apps.spreadsheet";
    public const string Presentation = "application/vnd.google-apps.presentation";
    public const string Drawing = "application/vnd.google-apps.drawing";
    public const string Script = "application/vnd.google-apps.script";
    public const string OctetStream = "application/octet-stream";

    /// <summary>Whether the type is one of Drive's own types (folder, shortcut, native document).</summary>
    public static bool IsGoogleApps(string? mimeType) =>
        mimeType is not null && mimeType.StartsWith(GoogleAppsPrefix, StringComparison.Ordinal);

    /// <summary>Whether the type is a cloud-native document without a byte stream of its own.</summary>
    public static bool IsNativeDocument(string? mimeType) =>
        IsGoogleApps(mimeType) && mimeType is not Folder and not Shortcut;
}

/// <summary>Sizes and limits of the Drive API v3, from its public documentation.</summary>
internal static class DriveLimits
{
    /// <summary>The largest body of a simple or multipart upload ("5 MB or less").</summary>
    public const long SimpleUploadLimit = 5L << 20;

    /// <summary>Every chunk of a resumable upload except the last is a multiple of 256 KiB.</summary>
    public const long ChunkAlignment = 256L << 10;

    /// <summary>The chunk size used when the caller has no preference.</summary>
    public const long PreferredChunkSize = 8L << 20;

    /// <summary>The largest file Drive stores (5,120 GB), used until about.get names the account's own limit.</summary>
    public const long MaxFileSize = 5_497_558_138_880;

    /// <summary>A resumable session URI expires one week after its creation.</summary>
    public static readonly TimeSpan UploadSessionLifetime = TimeSpan.FromDays(7);

    /// <summary>Largest page of files.list, changes.list and revisions.list.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>Largest page of drives.list.</summary>
    public const int MaxDrivePageSize = 100;

    /// <summary>Items stay in the trash for 30 days before Drive deletes them for good.</summary>
    public static readonly TimeSpan TrashRetention = TimeSpan.FromDays(30);

    /// <summary>Simultaneous requests the provider asks the file-system layer to stay below.</summary>
    public const int MaxConcurrency = 8;

    /// <summary>The longest error body that is read for its message.</summary>
    public const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>The deepest folder chain walked when checking that a folder is not moved below itself.</summary>
    public const int MaxAncestorDepth = 256;
}

/// <summary>The partial-response field masks the provider asks for.</summary>
internal static class DriveFields
{
    /// <summary>Everything the provider maps from a file resource.</summary>
    public const string File =
        "id,name,mimeType,parents,size,modifiedTime,createdTime,md5Checksum,sha1Checksum,sha256Checksum,trashed,explicitlyTrashed,"
        + "shared,ownedByMe,owners(displayName,emailAddress),lastModifyingUser(displayName,emailAddress),"
        + "capabilities(canAddChildren,canCopy,canDelete,canDownload,canEdit,canListChildren,canMoveItemWithinDrive,canReadRevisions,canRename,canShare,canTrash,canUntrash),"
        + "shortcutDetails(targetId,targetMimeType,targetResourceKey),driveId,webViewLink,headRevisionId,version,hasThumbnail,resourceKey,"
        + "contentRestrictions(readOnly)";

    /// <summary>A trashed file, with who trashed it and when.</summary>
    public const string TrashedFile = File + ",trashedTime,trashingUser(displayName,emailAddress)";

    /// <summary>One page of files.list.</summary>
    public const string FileList = "nextPageToken,incompleteSearch,files(" + File + ")";

    /// <summary>One page of the trash.</summary>
    public const string TrashList = "nextPageToken,incompleteSearch,files(" + TrashedFile + ")";

    /// <summary>The parent chain of a folder.</summary>
    public const string Parents = "id,parents,trashed";

    /// <summary>The account, its quota and the export table.</summary>
    public const string About = "user(displayName,emailAddress,permissionId),storageQuota(limit,usage,usageInDrive,usageInDriveTrash),exportFormats,maxUploadSize";

    /// <summary>A shared drive.</summary>
    public const string SharedDrive = "id,name,createdTime,"
        + "capabilities(canAddChildren,canCopy,canDeleteChildren,canDownload,canEdit,canListChildren,canReadRevisions,canRename,canShare,canTrashChildren)";

    /// <summary>One page of drives.list.</summary>
    public const string SharedDriveList = "nextPageToken,drives(" + SharedDrive + ")";

    /// <summary>One page of changes.list.</summary>
    public const string ChangeList = "nextPageToken,newStartPageToken,changes(changeType,removed,fileId,driveId,time,file(" + File + "),drive(" + SharedDrive + "))";

    /// <summary>A revision.</summary>
    public const string Revision = "id,modifiedTime,keepForever,size,md5Checksum,mimeType,originalFilename,lastModifyingUser(displayName,emailAddress),exportLinks";

    /// <summary>One page of revisions.list.</summary>
    public const string RevisionList = "nextPageToken,revisions(" + Revision + ")";

    /// <summary>A permission, as far as share links are concerned.</summary>
    public const string Permission = "id,type,role,domain,allowFileDiscovery,expirationTime";

    /// <summary>One page of permissions.list.</summary>
    public const string PermissionList = "nextPageToken,permissions(" + Permission + ",permissionDetails(inherited))";
}

/// <summary>
/// Pauses of the exponential back-off the Drive API asks clients to apply to rate-limit answers (403
/// <c>rateLimitExceeded</c> / <c>userRateLimitExceeded</c>, 429) and to server errors of idempotent requests:
/// <c>min(base x 2^n + random jitter, maximum)</c>, a bounded number of times.
/// </summary>
internal sealed record DriveBackoff
{
    /// <summary>The documented algorithm: 1 s, 2 s, 4 s, 8 s, ... plus up to one second of jitter, at most 32 s, five attempts in all.</summary>
    public static DriveBackoff Default { get; } = new();

    /// <summary>How often a request is sent in all (the first try included).</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>The pause before the first retry, doubled for every further one.</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest pause; a service that asks for longer is reported to the caller instead.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(32);

    /// <summary>The largest random addition to each pause.</summary>
    public TimeSpan MaxJitter { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The pause before retry number <paramref name="attempt"/> (0 for the first retry).</summary>
    public TimeSpan GetDelay(int attempt, TimeSpan? retryAfter)
    {
        double factor = Math.Pow(2, Math.Min(attempt, 20));
        TimeSpan delay = TimeSpan.FromTicks((long)Math.Min(BaseDelay.Ticks * factor, MaxDelay.Ticks));
        if (MaxJitter > TimeSpan.Zero)
        {
            delay += TimeSpan.FromTicks(Random.Shared.NextInt64(MaxJitter.Ticks + 1));
        }

        if (delay > MaxDelay)
        {
            delay = MaxDelay;
        }

        return retryAfter is { } asked && asked > delay ? asked : delay;
    }
}

/// <summary>
/// Where the provider finds the service: the API and upload bases, the authorisation server, the back-off
/// and the transfer sizes. The public factory uses <see cref="Default"/>; tests point it at a local server.
/// </summary>
internal sealed record GoogleDriveEndpoints
{
    /// <summary>The public service.</summary>
    public static GoogleDriveEndpoints Default { get; } = new()
    {
        ApiBase = new Uri("https://www.googleapis.com/drive/v3/"),
        UploadBase = new Uri("https://www.googleapis.com/upload/drive/v3/"),
        WebBase = new Uri("https://drive.google.com/"),
        OAuth = OAuthServices.GoogleDrive,
    };

    /// <summary>Base of the metadata API, ending with '/'.</summary>
    public required Uri ApiBase { get; init; }

    /// <summary>Base of the media upload API, ending with '/'.</summary>
    public required Uri UploadBase { get; init; }

    /// <summary>The web interface, for addresses shown to the user.</summary>
    public required Uri WebBase { get; init; }

    /// <summary>The authorisation server.</summary>
    public required OAuthServiceDescription OAuth { get; init; }

    /// <summary>The back-off for rate limits and server errors.</summary>
    public DriveBackoff Backoff { get; init; } = DriveBackoff.Default;

    /// <summary>The chunk size of uploads the provider sends in a session itself.</summary>
    public long PreferredChunkSize { get; init; } = DriveLimits.PreferredChunkSize;

    /// <summary>Host-name suffixes that may receive the access token besides the API host (thumbnail and export addresses).</summary>
    public IReadOnlyList<string> TrustedHostSuffixes { get; init; } = [".google.com", ".googleapis.com", ".googleusercontent.com"];

    /// <summary>Whether a link may be fetched with the access token attached.</summary>
    public bool IsTrustedHost(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri)
        {
            return false;
        }

        if (string.Equals(address.Host, ApiBase.Host, StringComparison.OrdinalIgnoreCase)
            && address.Port == ApiBase.Port
            && string.Equals(address.Scheme, ApiBase.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string suffix in TrustedHostSuffixes)
        {
            if (address.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
