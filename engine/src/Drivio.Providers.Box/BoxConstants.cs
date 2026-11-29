using Drivio.Core.Providers;

namespace Drivio.Providers.Box;

/// <summary>Fixed values of the Box Content API, taken from its public developer documentation, and the provider's own choices.</summary>
internal static class BoxConstants
{
    /// <summary>The family key; logger categories start with it.</summary>
    public const string Family = ProviderFamilies.Box;

    /// <summary>The logger category of the provider.</summary>
    public const string LogCategory = Family;

    /// <summary>The id of the root folder ("All Files") of every account.</summary>
    public const string RootFolderId = "0";

    /// <summary>The id the service uses for the trash in path collections of trashed items.</summary>
    public const string TrashFolderId = "1";

    /// <summary>
    /// The largest body the provider sends in one direct upload. The service recommends chunked uploads above
    /// 50 MB; the provider switches to an upload session above this size.
    /// </summary>
    public const long MaxDirectUploadSize = 50_000_000;

    /// <summary>
    /// The smallest file the chunked upload API accepts ("file_size_too_small" below it). Smaller sessions are
    /// collected on this computer and sent as one direct upload.
    /// </summary>
    public const long MinChunkedUploadSize = 20_000_000;

    /// <summary>The part size the service usually dictates for an upload session; the session's own value always wins.</summary>
    public const long TypicalPartSize = 8L << 20;

    /// <summary>How many parts of one session the provider lets callers send at once.</summary>
    public const int ParallelParts = 4;

    /// <summary>Largest page of a folder, trash or parts listing.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>Largest page of the event stream.</summary>
    public const int MaxEventPage = 500;

    /// <summary>Simultaneous requests the provider wants from all callers together.</summary>
    public const int MaxConcurrency = 8;

    /// <summary>The longest name the service accepts.</summary>
    public const int MaxNameLength = 255;

    /// <summary>The account quota the service reports for "unlimited".</summary>
    public const long UnlimitedSpace = 999_999_999_999_999;

    /// <summary>The largest edge of a thumbnail the thumbnail endpoint renders.</summary>
    public const int MaxThumbnailSize = 320;

    /// <summary>How often a commit that the service answered with "still processing" is repeated.</summary>
    public const int MaxCommitAttempts = 60;

    /// <summary>How often a download that the service answered with "not ready yet" is repeated.</summary>
    public const int MaxDownloadNotReadyAttempts = 3;

    /// <summary>The longest wait for a "not ready" or "processing" answer that is waited out inside a call.</summary>
    public static readonly TimeSpan MaxInternalRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>How many alternative names a "keep both" conflict rule tries.</summary>
    public const int MaxRenameAttempts = 100;

    /// <summary>The longest service message kept as <c>ProviderMessage</c>.</summary>
    public const int MaxProviderMessageLength = 300;

    /// <summary>The longest error body that is read.</summary>
    public const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>The chunk size of local copies (hashing, spooling).</summary>
    public const int CopyBufferSize = 256 * 1024;

    /// <summary>The fields of a file, folder or web link the provider asks for in every item request.</summary>
    public const string ItemFields =
        "type,id,etag,sequence_id,name,size,parent,content_created_at,content_modified_at,created_at,modified_at,"
        + "sha1,file_version,item_status,permissions,shared_link,lock,owned_by,has_collaborations,version_number,url,trashed_at";

    /// <summary>The fields of an item in the trash.</summary>
    public const string TrashFields =
        "type,id,etag,sequence_id,name,size,parent,path_collection,content_created_at,content_modified_at,created_at,modified_at,"
        + "sha1,file_version,item_status,owned_by,url,trashed_at,purged_at";

    /// <summary>The fields of the signed-in user.</summary>
    public const string UserFields = "id,name,login,space_amount,space_used,max_upload_size,enterprise";

    /// <summary>The fields of a file version.</summary>
    public const string VersionFields = "id,sha1,name,size,created_at,modified_at,modified_by,trashed_at,purged_at,uploader_display_name,version_number";
}
