using Drivio.Core.Providers;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>
/// The numbers of the Microsoft Graph drive API that the provider plans with, taken from the service's public
/// documentation (upload sessions, simple upload, file size, naming rules).
/// </summary>
internal static class GraphConstants
{
    /// <summary>The family key, also the prefix of every log category of the provider.</summary>
    public const string Family = ProviderFamilies.MicrosoftGraph;

    /// <summary>Log category of the provider.</summary>
    public const string LogCategory = Family;

    /// <summary>Every fragment of an upload session except the last must be a multiple of 320 KiB.</summary>
    public const long FragmentAlignment = 320 * 1024;

    /// <summary>The largest fragment: the documentation asks for less than 60 MiB per request, so 191 units of 320 KiB.</summary>
    public const long MaxFragmentSize = 191 * FragmentAlignment;

    /// <summary>The fragment size the documentation calls optimal for stable connections: 10 MiB (32 units of 320 KiB).</summary>
    public const long PreferredFragmentSize = 32 * FragmentAlignment;

    /// <summary>
    /// The largest body sent in one simple upload. The service accepts up to 250 MB there, but recommends
    /// resumable sessions above 10 MiB and only a session can survive a dropped connection; above 4 MiB the
    /// file goes through a session, so that the virtual file system's large writes are resumable.
    /// </summary>
    public const long MaxSimpleUploadSize = 4L * 1024 * 1024;

    /// <summary>The largest file the service stores: 250 GB.</summary>
    public const long MaxFileSize = 250L * 1024 * 1024 * 1024;

    /// <summary>The largest page asked of a children listing.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>Requests the provider wants in flight at once; the service throttles bursts per user.</summary>
    public const int MaxConcurrency = 6;

    /// <summary>The longest decoded path the service accepts.</summary>
    public const int MaxPathLength = 400;

    /// <summary>The longest name the service accepts.</summary>
    public const int MaxNameLength = 255;

    /// <summary>How long a pre-authenticated download address is reused before it is asked for again.</summary>
    public static readonly TimeSpan DownloadUrlLifetime = TimeSpan.FromSeconds(60);

    /// <summary>The first pause between two status requests of an asynchronous copy.</summary>
    public static readonly TimeSpan CopyPollInitialDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest pause between two status requests of an asynchronous copy.</summary>
    public static readonly TimeSpan CopyPollMaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>Largest error body read for a message; the rest is discarded.</summary>
    public const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>Longest service message kept in a failure.</summary>
    public const int MaxProviderMessageLength = 300;

    /// <summary>The properties every item request selects (the pre-authenticated address is asked for separately).</summary>
    public const string ItemSelect =
        "id,name,size,eTag,cTag,file,folder,package,remoteItem,root,deleted,parentReference,fileSystemInfo,"
        + "createdDateTime,lastModifiedDateTime,webUrl,createdBy,lastModifiedBy,shared";

    /// <summary>The selection of an item request that also needs the check-out state.</summary>
    public const string ItemSelectWithPublication = ItemSelect + ",publication";

    /// <summary>The selection of a request for the pre-authenticated download address.</summary>
    public const string DownloadSelect = "id,eTag,size,file,folder,package,deleted,@microsoft.graph.downloadUrl";

    /// <summary>The thumbnail renditions the service offers by name, with the longest edge of each.</summary>
    public static readonly (string Name, int Edge)[] ThumbnailSizes = [("small", 96), ("medium", 176), ("large", 800)];
}
