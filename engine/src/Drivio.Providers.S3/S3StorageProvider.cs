using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.S3;

/// <summary>
/// The storage provider of Amazon S3 and every S3-compatible object store: one bucket (optionally below a
/// root prefix) as a tree of folders, where folders are key prefixes and empty folders are kept by zero-byte
/// marker objects.
/// </summary>
/// <remarks>
/// <para>
/// Handles are paths (see <see cref="S3Keys"/>), so they do not survive a move. Every member is safe for
/// concurrent use; one client instance with a pooled connection handler serves all of them, so the parallel
/// ranged reads of the file-system layer reuse connections.
/// </para>
/// <para>
/// The provider does not retry on its own, except where the protocol asks for it: once after the server
/// rejected the clock of this computer (the client library has corrected its clock from that answer) and
/// once after the service named another region for the bucket.
/// </para>
/// </remarks>
internal sealed partial class S3StorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly S3TestHooks? _hooks;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly S3Caller _caller;
    private readonly S3MultipartJournal _multipart;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _sessionGate = new();
    private readonly List<S3Session> _retiredSessions = [];
    private S3Session? _session;
    private ProviderInfo _info;
    private S3RevisionOperations? _revisions;
    private S3BulkOperations? _bulk;
    private S3ShareLinks? _links;
    private S3ObjectRetention? _retention;
    private int _disposed;

    public S3StorageProvider(ProviderContext context, S3TestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _hooks = hooks;
        _logger = context.CreateLogger(S3Constants.LogCategory);
        _clock = context.Clock;
        _caller = new S3Caller(context, _logger, () => Volatile.Read(ref _disposed) != 0);
        _multipart = new S3MultipartJournal(context.DriveId, context.Secrets, _clock, _logger);
        _info = new ProviderInfo
        {
            Family = S3Constants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(S3Constants.DefaultPartSize, S3Constants.DefaultParallelParts,
                hooks?.MinPartSize ?? S3Constants.MinPartSize, context.StorageKey == StorageKeys.BackblazeB2),
            Names = new S3Keys(string.Empty).Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.Md5],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock of the provider.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The session of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal S3Session RequireSession()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _session) ?? throw new InvalidOperationException("The S3 provider is not connected; call ConnectAsync first.");
    }

    /// <summary>Requests sent by the current session, for tests.</summary>
    internal long RequestCount => Volatile.Read(ref _session)?.Transport.RequestCount ?? 0;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            S3Settings settings = S3Settings.Resolve(_context, requireBucket: true);
            S3Session session = await S3Connector.OpenAsync(_caller, settings, _hooks, cancellationToken).ConfigureAwait(false);
            try
            {
                ProviderInfo info = BuildInfo(session);
                var revisions = session.Versioned ? new S3RevisionOperations(this) : null;
                var bulk = new S3BulkOperations(this);
                var links = new S3ShareLinks(this);
                var retention = new S3ObjectRetention(this);
                lock (_sessionGate)
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                    if (_session is { } previous)
                    {
                        _retiredSessions.Add(previous);
                        while (_retiredSessions.Count > 2)
                        {
                            _retiredSessions[0].Dispose();
                            _retiredSessions.RemoveAt(0);
                        }
                    }

                    _revisions = revisions;
                    _bulk = bulk;
                    _links = links;
                    _retention = retention;
                    Volatile.Write(ref _info, info);
                    Volatile.Write(ref _session, session);
                }

                await _multipart.CleanupAsync(this, session).ConfigureAwait(false);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    internal void TrackMultipart(S3Session session, ItemId item, string uploadId) =>
        _multipart.Track(session, session.Keys.ToKey(item), uploadId, open: true);

    internal void OpenMultipart(S3Session session, ItemId item, string uploadId) =>
        _multipart.Open(session, session.Keys.ToKey(item), uploadId);

    internal void TouchMultipart(S3Session session, ItemId item, string uploadId) =>
        _multipart.Touch(session, session.Keys.ToKey(item), uploadId);

    internal void CloseMultipart(S3Session session, ItemId item, string uploadId) =>
        _multipart.Close(session, session.Keys.ToKey(item), uploadId);

    internal void ForgetMultipart(S3Session session, ItemId item, string uploadId) =>
        _multipart.Forget(session, session.Keys.ToKey(item), uploadId);

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (Volatile.Read(ref _session) is null)
        {
            return null;
        }

        if (typeof(TFeature) == typeof(IRevisionOperations))
        {
            return _revisions as TFeature;
        }

        if (typeof(TFeature) == typeof(IBulkOperations))
        {
            return _bulk as TFeature;
        }

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return _links as TFeature;
        }

        if (typeof(TFeature) == typeof(IObjectRetentionOperations))
        {
            return _retention as TFeature;
        }

        return null;
    }

    /// <inheritdoc />
    public Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        S3Session session = RequireSession();
        if (!Info.Can(ProviderCapabilities.SpaceInfo))
        {
            return Task.FromResult<SpaceInfo?>(null);
        }

        return S3SpaceReader.ReadAsync(session, _hooks, _logger, _clock, cancellationToken);
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        // Key pairs do not expire and there is no session to keep alive.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            S3Session? session;
            S3Session[] retired;
            lock (_sessionGate)
            {
                session = _session;
                _session = null;
                retired = [.. _retiredSessions];
                _retiredSessions.Clear();
            }

            foreach (S3Session old in retired)
            {
                old.Dispose();
            }

            if (session is not null)
            {
                S3Log.Disconnected(_logger, session.Target.DisplayHost(null));
                session.Dispose();
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // Requests

    /// <summary>Runs one request of the client library; see <see cref="S3Caller.CallAsync{T}"/>.</summary>
    internal Task<T> CallAsync<T>(
        S3Session session,
        string operation,
        Func<AmazonS3Client, RequestWatch, Task<T>> call,
        CancellationToken cancellationToken,
        ItemId? item = null,
        S3ErrorContext errorContext = S3ErrorContext.Item,
        bool repeatable = true) =>
        _caller.CallAsync(session, operation, call, cancellationToken, item, errorContext, repeatable);

    // ------------------------------------------------------------------------------------------------------
    // Info

    private ProviderInfo BuildInfo(S3Session session)
    {
        S3Settings settings = session.Settings;
        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.Write
            | ProviderCapabilities.CaseSensitiveNames
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.ServerSideCopy
            | ProviderCapabilities.ServerSideFolderCopy
            | ProviderCapabilities.ContentHash
            | ProviderCapabilities.UploadUnknownLength
            | ProviderCapabilities.UploadSessions
            | ProviderCapabilities.ResumableUpload
            | ProviderCapabilities.PersistentUploadSession
            | ProviderCapabilities.ParallelParts
            | ProviderCapabilities.ModifiedTimeOnUpload
            | ProviderCapabilities.SetModifiedTime
            | ProviderCapabilities.BulkOperations
            | ProviderCapabilities.ShareLinks
            | ProviderCapabilities.ObjectRetention

            // A kept modification time lives in the object's metadata, which a HEAD returns and a listing
            // (ListObjectsV2) does not: listings carry the server's LastModified.
            | ProviderCapabilities.ModifiedTimeNotInListings;

        if (session.Versioned)
        {
            capabilities |= ProviderCapabilities.Revisions;
        }

        if (settings.DirectoryBucket)
        {
            // Directory buckets rename an object in one request.
            capabilities |= ProviderCapabilities.AtomicFileMove;
        }

        if (S3SpaceReader.IsAvailable(settings))
        {
            capabilities |= ProviderCapabilities.SpaceInfo;
        }

        bool userEndpoint = settings.HasUserEndpoint;
        S3Target target = session.Target;
        return new ProviderInfo
        {
            Family = S3Constants.Family,
            StorageKey = settings.StorageKey,
            Capabilities = capabilities,
            Limits = BuildLimits(settings.PartSize, settings.ParallelParts, session.MinPartSize, session.IsBackblazeB2),
            Names = session.Keys.Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.Md5],
            ServerDescription = DescribeServer(session),
            AddressIndex = userEndpoint ? 0 : null,
            Address = userEndpoint && target.ServiceUrl is { } url ? url.Host + ":" + url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
        };
    }

    private static ProviderLimits BuildLimits(long partSize, int parallelParts, long minPartSize, bool isBackblazeB2) => new()
    {
        MaxFileSize = S3Constants.MaxObjectSize,
        MaxSimpleUploadSize = null,
        MinPartSize = minPartSize,
        MaxPartSize = S3Constants.MaxPartSize,
        PreferredPartSize = Math.Clamp(partSize, minPartSize, S3Constants.MaxPartSize),
        PartAlignment = 1,
        MaxParts = S3Constants.MaxParts,
        MaxParallelParts = Math.Clamp(parallelParts, 1, S3Constants.MaxParallelParts),
        UploadSessionLifetime = null,
        MaxListPageSize = S3Constants.MaxKeysPerRequest,
        MaxConcurrency = S3Constants.MaxConcurrency,
        TimestampResolution = isBackblazeB2 ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromSeconds(1),
    };

    private static string DescribeServer(S3Session session)
    {
        string host = session.Target.DisplayHost(session.Bucket);
        string? server = session.Transport.ServerHeader;
        return string.IsNullOrEmpty(server) ? host : $"{server} at {host}";
    }

    private StorageItem RootItem() => StorageItem.Folder(S3Keys.RootId, string.Empty);

    private DateTimeOffset Now() => TruncateToSeconds(_clock.GetUtcNow());

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    /// <summary>A time of the client library as UTC (it reports some times in local time).</summary>
    internal static DateTimeOffset? ToUtc(DateTime? value)
    {
        if (value is not { } time || time == default)
        {
            return null;
        }

        return time.Kind switch
        {
            DateTimeKind.Local => new DateTimeOffset(time.ToUniversalTime(), TimeSpan.Zero),
            _ => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc), TimeSpan.Zero),
        };
    }
}
