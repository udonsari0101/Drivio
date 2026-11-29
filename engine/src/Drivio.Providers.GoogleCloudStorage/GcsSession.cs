using Drivio.Providers.OAuth;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// One established connection: the sign-in session with its HTTP clients, the request sender and what was
/// learned about the bucket. Immutable apart from the sign-in session's own token state.
/// </summary>
internal sealed class GcsSession : IAsyncDisposable
{
    private int _disposed;

    public GcsSession(OAuthSession oauth, GcsClient client, string bucket, string? project, GcsBucket info, bool writable, long chunkSize, long simpleUploadLimit)
    {
        OAuth = oauth;
        Client = client;
        Bucket = bucket;
        Project = project;
        Info = info;
        Writable = writable;
        ChunkSize = chunkSize;
        SimpleUploadLimit = simpleUploadLimit;
        BucketPath = "b/" + GcsKeys.Escape(bucket);
    }

    /// <summary>The sign-in session: tokens and HTTP clients.</summary>
    public OAuthSession OAuth { get; }

    /// <summary>The request sender of this connection.</summary>
    public GcsClient Client { get; }

    /// <summary>The bucket the drive shows.</summary>
    public string Bucket { get; }

    /// <summary>The project picked in the form; <c>null</c> when none was stored.</summary>
    public string? Project { get; }

    /// <summary>The bucket as the service described it at connect.</summary>
    public GcsBucket Info { get; }

    /// <summary>Whether the granted permissions allow changes.</summary>
    public bool Writable { get; }

    /// <summary>The chunk size of resumable uploads (a multiple of 256 KiB).</summary>
    public long ChunkSize { get; }

    /// <summary>Content up to this size goes in one request.</summary>
    public long SimpleUploadLimit { get; }

    /// <summary>Whether the bucket has a hierarchical namespace: real folders and atomic renames.</summary>
    public bool Hierarchical => Info.HierarchicalNamespace?.Enabled == true;

    /// <summary>Whether object versioning is enabled: replaced and deleted objects stay as noncurrent generations.</summary>
    public bool Versioning => Info.Versioning?.Enabled == true;

    /// <summary>Whether requests are billed to the requester (the project is sent as <c>userProject</c>).</summary>
    public bool RequesterPays => Info.Billing?.RequesterPays == true;

    /// <summary>The escaped path of the bucket below the API base: <c>b/{bucket}</c>.</summary>
    public string BucketPath { get; }

    /// <summary>The path of an object below the API base: <c>b/{bucket}/o/{name}</c>.</summary>
    public string ObjectPath(string name) => BucketPath + "/o/" + GcsKeys.Escape(name);

    /// <summary>The path of the object collection: <c>b/{bucket}/o</c>.</summary>
    public string ObjectsPath => BucketPath + "/o";

    /// <summary>The path of the folder collection: <c>b/{bucket}/folders</c>.</summary>
    public string FoldersPath => BucketPath + "/folders";

    /// <summary>The path of a folder resource: <c>b/{bucket}/folders/{name}</c>.</summary>
    public string FolderPath(string name) => FoldersPath + "/" + GcsKeys.Escape(name);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await OAuth.DisposeAsync().ConfigureAwait(false);
        }
    }
}
