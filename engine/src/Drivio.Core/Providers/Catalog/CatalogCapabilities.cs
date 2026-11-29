using C = Drivio.Core.Storage.ProviderCapabilities;

namespace Drivio.Core.Providers;

/// <summary>
/// The capability profile a typical connection of each provider family has, as far as the public
/// interface of each service tells in advance. Used for <see cref="ProviderDescriptor.TypicalCapabilities"/>;
/// the connected provider reports the real set.
/// </summary>
internal static class CatalogCapabilities
{
    /// <summary>What every writable store with real folders and single-call rename offers.</summary>
    private const C FileStore = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove
        | C.EmptyFiles | C.PermanentDelete;

    /// <summary>What every flat object store offers.</summary>
    private const C ObjectStore = C.RangedRead | C.Write | C.CaseSensitiveNames | C.EmptyFiles | C.PermanentDelete
        | C.ServerSideCopy | C.ContentHash;

    // The protocol families leave C.SpaceInfo out although many servers answer the query: capacity is
    // unknown often enough that their forms offer the capacity override. A connected server that does
    // report space says so in its own ProviderInfo.
    public const C WebDav = FileStore | C.CaseSensitiveNames | C.MoveOverwrite | C.ServerSideCopy | C.ServerSideFolderCopy
        | C.RecursiveDelete | C.UploadUnknownLength | C.ConditionalWrite | C.SetModifiedTime | C.Locking | C.AccountInfo;

    public const C Nextcloud = WebDav | C.UploadSessions | C.ParallelParts | C.ModifiedTimeOnUpload | C.ContentHash
        | C.RecursiveFolderVersion;

    public const C SasLsaf = WebDav | C.Revisions | C.CheckOut;

    public const C Sftp = FileStore | C.CaseSensitiveNames | C.MoveOverwrite | C.UploadUnknownLength | C.RandomWrite
        | C.Append | C.SetModifiedTime | C.ServerSideCopy | C.UnixPermissions | C.UploadSessions | C.ResumableUpload
        | C.ParallelParts | C.ModifiedTimeOnUpload | C.ServerSideFolderCopy;

    // Upload sessions on FTP are resumable transfers (REST / APPE) that most servers offer; the modified
    // time is set right after the upload (MFMT or SITE UTIME).
    public const C Ftp = FileStore | C.CaseSensitiveNames | C.UploadUnknownLength | C.Append | C.SetModifiedTime
        | C.UnixPermissions | C.UploadSessions | C.ResumableUpload | C.PersistentUploadSession | C.ModifiedTimeOnUpload
        | C.AccountInfo;

    // A kept modification time lives in object metadata, which listings do not return.
    public const C S3 = ObjectStore | C.UploadSessions | C.ResumableUpload | C.PersistentUploadSession | C.ParallelParts
        | C.Revisions | C.BulkOperations | C.ServerSideFolderCopy | C.UploadUnknownLength | C.ModifiedTimeOnUpload
        | C.SetModifiedTime | C.ModifiedTimeNotInListings | C.ShareLinks | C.ObjectRetention;

    public const C AmazonS3 = S3 | C.SpaceInfo;

    /// <summary>B2's native file API returns original modification metadata in listings.</summary>
    public const C BackblazeB2Native = (ObjectStore & ~C.ContentHash) | C.Revisions | C.ObjectRetention | C.ShareLinks
        | C.ModifiedTimeOnUpload | C.SetModifiedTime | C.UploadSessions | C.ResumableUpload | C.ParallelParts;

    // Like S3, a kept modification time lives in object metadata that listings do not return.
    public const C Swift = ObjectStore | C.BulkOperations | C.ModifiedTimeNotInListings | C.ServerSideFolderCopy
        | C.UploadUnknownLength | C.ModifiedTimeOnUpload | C.SetModifiedTime | C.SpaceInfo | C.AccountInfo;

    // What the Blob and the File service have in common; the connected provider adds what its service offers.
    public const C AzureStorage = ObjectStore | C.UploadSessions | C.ResumableUpload | C.ParallelParts | C.Revisions
        | C.SetModifiedTime | C.ModifiedTimeOnUpload | C.PersistentUploadSession | C.AccountInfo;

    public const C GoogleCloudStorage = ObjectStore | C.UploadSessions | C.ResumableUpload | C.PersistentUploadSession
        | C.Revisions | C.SpaceInfo | C.ConditionalWrite | C.AccountInfo | C.ServerSideFolderCopy | C.UploadUnknownLength
        | C.ModifiedTimeOnUpload | C.SetModifiedTime;

    public const C GoogleDrive = FileStore | C.CaseSensitiveNames | C.DuplicateNames | C.ServerSideCopy | C.UploadSessions
        | C.ResumableUpload | C.PersistentUploadSession | C.SetModifiedTime | C.ModifiedTimeOnUpload | C.ContentHash
        | C.SpaceInfo | C.AccountInfo | C.Trash | C.Revisions | C.ShareLinks | C.WebLinks | C.Thumbnails
        | C.NativeDocuments | C.CustomCommands | C.ChangeFeed | C.StableIds | C.RecursiveDelete;

    public const C MicrosoftGraph = FileStore | C.ServerSideCopy | C.ServerSideFolderCopy | C.RecursiveDelete
        | C.UploadSessions | C.ResumableUpload | C.PersistentUploadSession | C.ConditionalWrite | C.SetModifiedTime
        | C.ModifiedTimeOnUpload | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Trash | C.Revisions | C.ShareLinks
        | C.WebLinks | C.ChangeFeed | C.StableIds | C.SetCreatedTime | C.Thumbnails;

    public const C SharePoint = MicrosoftGraph | C.CheckOut;

    // Permanent delete is offered to team accounts only; a typical (personal) account deletes to the trash.
    public const C Dropbox = (FileStore & ~C.PermanentDelete) | C.ServerSideCopy | C.ServerSideFolderCopy | C.RecursiveDelete | C.UploadSessions
        | C.ResumableUpload | C.PersistentUploadSession | C.ConditionalWrite | C.ModifiedTimeOnUpload | C.ContentHash
        | C.SpaceInfo | C.AccountInfo | C.Revisions | C.ShareLinks | C.ChangeFeed | C.ChangeLongPoll | C.Thumbnails
        | C.NativeDocuments | C.UploadUnknownLength | C.Trash | C.BulkOperations;

    public const C Box = FileStore | C.ServerSideCopy | C.ServerSideFolderCopy | C.RecursiveDelete | C.UploadSessions
        | C.ResumableUpload | C.ParallelParts | C.ConditionalWrite | C.SetModifiedTime | C.ModifiedTimeOnUpload
        | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Trash | C.Revisions | C.ShareLinks | C.WebLinks | C.Locking
        | C.ChangeFeed | C.ChangeLongPoll | C.StableIds | C.Thumbnails;

    public const C PCloud = FileStore | C.ServerSideCopy | C.RecursiveDelete | C.UploadSessions | C.ResumableUpload
        | C.ModifiedTimeOnUpload | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Revisions | C.StableIds
        | C.CaseSensitiveNames | C.MoveOverwrite | C.ServerSideFolderCopy | C.PersistentUploadSession | C.Trash
        | C.ShareLinks | C.ChangeFeed | C.ChangeLongPoll;

    public const C YandexDisk = FileStore | C.CaseSensitiveNames | C.ServerSideCopy | C.ServerSideFolderCopy
        | C.RecursiveDelete | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Trash | C.ShareLinks | C.MoveOverwrite
        | C.Thumbnails;

    public const C Mega = FileStore | C.CaseSensitiveNames | C.DuplicateNames | C.RecursiveDelete | C.UploadSessions
        | C.SetModifiedTime | C.ModifiedTimeOnUpload | C.SpaceInfo | C.AccountInfo | C.Trash | C.ChangeFeed
        | C.ChangeLongPoll | C.StableIds | C.ClientSideEncryption | C.ResumableUpload | C.ShareLinks;

    // The web interface can only empty the whole trash, not purge one item, and takes no modification time.
    public const C MailRuCloud = (FileStore & ~C.PermanentDelete) | C.ServerSideCopy | C.RecursiveDelete
        | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Thumbnails | C.Trash | C.ShareLinks | C.WebLinks;

    public const C UlozTo = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.PermanentDelete
        | C.UploadSessions | C.ResumableUpload | C.ContentHash | C.Trash | C.StableIds | C.RecursiveDelete
        | C.ServerSideCopy | C.PersistentUploadSession | C.SpaceInfo | C.AccountInfo;

    // Deleted items go to the service's trash; its interface can neither list nor restore them.
    public const C Koofr = (FileStore & ~C.PermanentDelete) | C.ServerSideCopy | C.ServerSideFolderCopy | C.RecursiveDelete
        | C.ModifiedTimeOnUpload | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Revisions | C.ShareLinks | C.Trash;

    // The specification lists no version history for this family (STO-104); a connected provider that finds
    // file versions reports them itself.
    public const C Filen = FileStore | C.RecursiveDelete | C.UploadSessions | C.ParallelParts | C.ModifiedTimeOnUpload
        | C.SpaceInfo | C.AccountInfo | C.StableIds | C.ClientSideEncryption | C.ResumableUpload | C.SetModifiedTime
        | C.SetCreatedTime | C.Trash;

    public const C Premiumize = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove
        | C.PermanentDelete | C.RecursiveDelete | C.SpaceInfo | C.AccountInfo | C.StableIds;

    // A folder's node changes when it moves (no stable handles), and every delete lands in a trash the
    // interface can neither list nor restore (Trash without trash actions, no permanent delete).
    public const C DirectCloud = (FileStore & ~C.PermanentDelete) | C.RecursiveDelete | C.SpaceInfo | C.AccountInfo
        | C.ShareLinks | C.Trash;

    public const C OpenDrive = FileStore | C.RecursiveDelete | C.UploadSessions | C.ContentHash | C.SpaceInfo
        | C.AccountInfo | C.Trash | C.Revisions | C.FolderVersion | C.StableIds | C.ServerSideCopy | C.ServerSideFolderCopy
        | C.ResumableUpload | C.SetModifiedTime | C.ModifiedTimeOnUpload | C.ShareLinks | C.Thumbnails;

    // A folder delete leaves its content behind on the service: the provider removes the content itself.
    public const C SugarSync = FileStore | C.ServerSideCopy | C.SetModifiedTime | C.SpaceInfo
        | C.AccountInfo | C.Revisions | C.StableIds | C.Trash | C.ShareLinks | C.DuplicateNames | C.UploadUnknownLength;

    /// <summary>Kinds without a provider: nothing can be said.</summary>
    public const C Unknown = C.None;
}
