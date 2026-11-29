using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

/// <summary>One bucket mounted through B2's Native API, with path handles and native file-version identifiers.</summary>
internal sealed partial class B2NativeStorageProvider : IStorageProvider
{
    internal static readonly ItemId RootId = new("/");
    private const long MaxSimpleSize = 5_000_000_000;
    private const long MaxPartSize = 5_000_000_000;
    private const long MaxFileSize = 10_000_000_000_000;
    private readonly ProviderContext _context;
    private readonly B2NativeClient _client;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private ProviderInfo _info;
    private string? _bucketId;
    private string? _bucketName;
    private string _rootPrefix = string.Empty;
    private int _canWrite;
    private int _namedBucket;
    private int _canShare;
    private int _disposed;

    private const ProviderCapabilities WriteCapabilities = ProviderCapabilities.Write | ProviderCapabilities.EmptyFiles
        | ProviderCapabilities.PermanentDelete | ProviderCapabilities.ServerSideCopy
        | ProviderCapabilities.SetModifiedTime | ProviderCapabilities.ModifiedTimeOnUpload
        | ProviderCapabilities.UploadSessions | ProviderCapabilities.ResumableUpload
        | ProviderCapabilities.ParallelParts;

    public B2NativeStorageProvider(ProviderContext context, Uri? authorizationEndpoint)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _client = new B2NativeClient(context, authorizationEndpoint);
        _info = BuildInfo(context.Descriptor.TypicalCapabilities, 5_000_000, 100_000_000);
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    internal B2NativeClient Client
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _ = BucketId;
            return _client;
        }
    }

    internal string BucketId => Volatile.Read(ref _bucketId)
        ?? throw new InvalidOperationException("The B2 drive is not connected.");

    internal string BucketName => Volatile.Read(ref _bucketName)
        ?? throw new InvalidOperationException("The B2 drive is not connected.");

    internal string RootPrefix => _rootPrefix;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string requested = _context.GetRequired(FieldKeys.Bucket);
            B2Session session = await _client.AuthorizeAsync(force: true, cancellationToken).ConfigureAwait(false);
            string[] required = ["listFiles", "readFiles"];
            if (required.Any(capability => !session.AllowedCapabilities.Contains(capability)))
            {
                throw new StorageException(StorageErrorKind.NotSupported,
                    "This B2 Native drive needs listFiles and readFiles key capabilities.");
            }

            if (session.NamePrefix is { Length: > 0 } restricted && !restricted.EndsWith("/", StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorKind.NotSupported,
                    "A restricted file-name prefix must end with '/' to be mounted as a folder.");
            }

            B2Bucket? bucket = session.AllowedBuckets?.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, requested, StringComparison.Ordinal)
                || string.Equals(candidate.Id, requested, StringComparison.Ordinal));
            if (bucket is null)
            {
                B2BucketList buckets = await _client.CallAsync<B2BucketList>("b2_list_buckets",
                    new { accountId = session.AccountId, bucketName = requested }, cancellationToken).ConfigureAwait(false);
                bucket = buckets.Buckets.FirstOrDefault(candidate => string.Equals(candidate.Name, requested, StringComparison.Ordinal)
                    || string.Equals(candidate.Id, requested, StringComparison.Ordinal));
            }

            if (bucket is null)
            {
                throw new StorageException(StorageErrorKind.NotFound, "The configured bucket was not found.");
            }

            _rootPrefix = session.NamePrefix ?? string.Empty;
            Volatile.Write(ref _bucketId, bucket.Id);
            Volatile.Write(ref _bucketName, bucket.Name ?? bucket.Id);
            Volatile.Write(ref _namedBucket, bucket.Name is null ? 0 : 1);
            Volatile.Write(ref _canWrite, CanModify(session) ? 1 : 0);
            Volatile.Write(ref _canShare, CanShare(session) ? 1 : 0);
            Volatile.Write(ref _info, BuildInfo(EffectiveCapabilities(session),
                session.MinimumPartSize, session.RecommendedPartSize));
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>() where TFeature : class, IStorageFeature
    {
        if (Volatile.Read(ref _bucketId) is null)
        {
            return null;
        }

        if (typeof(TFeature) == typeof(IRevisionOperations))
        {
            return new B2NativeRevisions(this) as TFeature;
        }

        if (typeof(TFeature) == typeof(IObjectRetentionOperations))
        {
            return new B2NativeObjectRetention(this) as TFeature;
        }

        return typeof(TFeature) == typeof(IShareLinkOperations) && Volatile.Read(ref _canShare) != 0
            ? new B2S3ShareLinks(this, _context) as TFeature : null;
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        _ = Client;
        B2Session session = await _client.AuthorizeAsync(force, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _canWrite, CanModify(session) ? 1 : 0);
        Volatile.Write(ref _canShare, CanShare(session) ? 1 : 0);
        Volatile.Write(ref _info, BuildInfo(EffectiveCapabilities(session),
            session.MinimumPartSize, session.RecommendedPartSize));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        _client.Dispose();
        _connectGate.Release();
        _connectGate.Dispose();
    }

    private static ProviderInfo BuildInfo(ProviderCapabilities capabilities, long minimumPartSize, long recommendedPartSize) => new()
    {
        Family = ProviderFamilies.BackblazeB2,
        StorageKey = StorageKeys.BackblazeB2Native,
        Capabilities = capabilities,
        Limits = new ProviderLimits
        {
            MaxFileSize = MaxFileSize,
            MaxSimpleUploadSize = MaxSimpleSize,
            MinPartSize = Math.Max(5_000_000, minimumPartSize),
            MaxPartSize = MaxPartSize,
            PreferredPartSize = Math.Clamp(recommendedPartSize, Math.Max(5_000_000, minimumPartSize), MaxPartSize),
            MaxParts = 10_000,
            MaxParallelParts = 4,
            MaxConcurrency = 16,
            MaxListPageSize = 1000,
            TimestampResolution = TimeSpan.FromMilliseconds(1),
        },
        Names = NameRules.Default,
        ChangeDetection = ChangeDetectionHints.Default,
        // Native large files report no whole-file SHA1, so this is not a drive-wide guarantee.
        ContentHashAlgorithms = [],
    };

    internal string Key(ItemId id) => _rootPrefix + id.Value.TrimStart('/');

    internal bool CanWrite => Volatile.Read(ref _canWrite) != 0;

    internal void EnsureWritable()
    {
        if (!CanWrite)
        {
            throw new StorageException(StorageErrorKind.AccessDenied,
                "The B2 application key does not permit writes and deletions.");
        }
    }

    private static bool CanModify(B2Session session) =>
        session.AllowedCapabilities.Contains("writeFiles") && session.AllowedCapabilities.Contains("deleteFiles");

    private bool CanShare(B2Session session) =>
        Volatile.Read(ref _namedBucket) != 0
        && !string.Equals(_context.GetRequired(FieldKeys.AccessKeyId), session.AccountId, StringComparison.Ordinal)
        && session.S3ApiUrl is { } endpoint && B2S3ShareLinks.TryRegion(endpoint, out _);

    private ProviderCapabilities EffectiveCapabilities(B2Session session)
    {
        ProviderCapabilities capabilities = _context.Descriptor.TypicalCapabilities;
        if (!CanModify(session))
        {
            capabilities &= ~WriteCapabilities;
        }

        if (!CanShare(session))
        {
            capabilities &= ~ProviderCapabilities.ShareLinks;
        }

        return capabilities;
    }

    internal static ItemId Child(ItemId parent, string name, bool folder = false)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('/') || name is "." or "..")
        {
            throw new StorageException(StorageErrorKind.InvalidName, "The file name is not valid for this bucket.");
        }

        string prefix = parent == RootId ? "/" : parent.Value.TrimEnd('/') + "/";
        return new ItemId(prefix + name + (folder ? "/" : string.Empty));
    }

    internal ItemId FromKey(string key, bool folder) => new("/" + key[_rootPrefix.Length..].TrimStart('/') + (folder && !key.EndsWith('/') ? "/" : string.Empty));
}
