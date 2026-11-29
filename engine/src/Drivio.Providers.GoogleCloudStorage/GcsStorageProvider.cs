using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.GoogleCloudStorage;

/// <summary>
/// The storage provider of Google Cloud Storage: one bucket as a tree of folders, through the Cloud Storage JSON
/// API v1. In a flat bucket folders are name prefixes kept alive by zero-byte marker objects and a rename is a
/// server-side rewrite followed by a delete; in a bucket with hierarchical namespace folders are real and both
/// files and folders are renamed in one operation.
/// </summary>
/// <remarks>
/// <para>
/// Handles are paths (see <see cref="GcsKeys"/>), so they do not survive a move. Every member is safe for
/// concurrent use; one pooled HTTP transport serves all of them, so the parallel ranged reads of the file-system
/// layer reuse connections.
/// </para>
/// <para>
/// Sign-in, token refresh and the authorised HTTP pipeline come from <see cref="OAuthSession"/>. Besides the
/// pipeline's own behaviour (one refresh after a 401, short <c>Retry-After</c> waits) the provider follows the
/// service's retry guidance: requests that may be repeated are sent again with exponential back-off after 408,
/// 429 and 5xx, a few times, before the failure is reported with its retry hint.
/// </para>
/// </remarks>
internal sealed partial class GcsStorageProvider : IStorageProvider
{
    private static readonly HashSet<string> WriteScopes = new(StringComparer.Ordinal)
    {
        "https://www.googleapis.com/auth/devstorage.read_write",
        "https://www.googleapis.com/auth/devstorage.full_control",
        "https://www.googleapis.com/auth/cloud-platform",
    };

    private readonly ProviderContext _context;
    private readonly GcsTestHooks? _hooks;
    private readonly GcsEndpoints _endpoints;
    private readonly OAuthServiceDescription _service;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _sessionGate = new();
    private readonly List<GcsSession> _retiredSessions = [];
    private GcsSession? _session;
    private ProviderInfo _info;
    private GcsRevisionOperations? _revisions;
    private GcsSpaceReader? _space;
    private GcsAccountReader? _account;
    private int _disposed;

    public GcsStorageProvider(ProviderContext context, GcsTestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _hooks = hooks;
        _endpoints = hooks?.Endpoints ?? GcsEndpoints.Default;
        _service = hooks?.Service ?? GcsSignIn.Service;
        _logger = context.CreateLogger(GcsConstants.LogCategory);
        _clock = context.Clock;
        _info = new ProviderInfo
        {
            Family = GcsConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(ChunkSize),
            Names = GcsKeys.Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.Md5, HashAlgorithms.Crc32C],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock of the provider.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The chunk size of resumable uploads.</summary>
    private long ChunkSize => _hooks?.ChunkSize ?? GcsConstants.DefaultChunkSize;

    /// <summary>The session of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal GcsSession RequireSession()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _session) ?? throw new InvalidOperationException("The Google Cloud Storage provider is not connected; call ConnectAsync first.");
    }

    /// <summary>The session, refusing changes when the granted permissions do not allow them.</summary>
    internal GcsSession RequireWritableSession()
    {
        GcsSession session = RequireSession();
        return session.Writable ? session : throw StorageException.ReadOnly("the sign-in grants read access only");
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            string bucket = _context.GetRequired(FieldKeys.Bucket);
            if (!GcsNames.IsValidBucketName(bucket))
            {
                throw StorageException.InvalidConfiguration(FieldKeys.Bucket, "the text is not a bucket name of the service");
            }

            string? project = _context.GetString(FieldKeys.Project);
            OAuthSession oauth = OAuthSession.Create(_context, _service);
            GcsSession session;
            try
            {
                OAuthToken token = await oauth.ConnectAsync(cancellationToken).ConfigureAwait(false);
                GcsBucket info = await ReadBucketAsync(oauth, bucket, project, cancellationToken).ConfigureAwait(false);
                bool requesterPays = info.Billing?.RequesterPays == true;
                if (requesterPays && project is null)
                {
                    throw StorageException.InvalidConfiguration(FieldKeys.Project, "the bucket bills its requests to the requester; pick the project to bill");
                }

                var client = new GcsClient(oauth.Http, _endpoints, requesterPays ? project : null, _logger, _clock, _hooks?.RetryDelays);
                session = new GcsSession(
                    oauth,
                    client,
                    bucket,
                    project,
                    info,
                    IsWritable(token),
                    ChunkSize,
                    _hooks?.SimpleUploadLimit ?? GcsConstants.SimpleUploadLimit);
            }
            catch
            {
                await oauth.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            ProviderInfo providerInfo = BuildInfo(session);
            List<GcsSession> toDispose = [];
            lock (_sessionGate)
            {
                if (_session is { } previous)
                {
                    // Streams and upload sessions opened earlier may still use the previous connection.
                    _retiredSessions.Add(previous);
                    while (_retiredSessions.Count > 2)
                    {
                        toDispose.Add(_retiredSessions[0]);
                        _retiredSessions.RemoveAt(0);
                    }
                }

                _revisions = session.Versioning ? new GcsRevisionOperations(this, session.Writable) : null;
                _space = new GcsSpaceReader(session, _clock, _logger);
                _account = new GcsAccountReader(session.OAuth.Http, _endpoints, _logger);
                Volatile.Write(ref _info, providerInfo);
                Volatile.Write(ref _session, session);
            }

            foreach (GcsSession old in toDispose)
            {
                await old.DisposeAsync().ConfigureAwait(false);
            }

            GcsLog.Connected(
                _logger,
                bucket,
                session.Info.Location ?? "unknown",
                session.Info.StorageClass ?? "unknown",
                session.Versioning,
                session.Hierarchical,
                session.RequesterPays);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (Volatile.Read(ref _session) is null || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        return typeof(TFeature) == typeof(IRevisionOperations) ? _revisions as TFeature : null;
    }

    /// <inheritdoc />
    public Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        return _space!.ReadAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        return _account!.ReadAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _session) is { } session
            ? session.OAuth.RefreshSessionAsync(force, cancellationToken)
            : Task.CompletedTask;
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
            GcsSession? session;
            GcsSession[] retired;
            lock (_sessionGate)
            {
                session = _session;
                _session = null;
                retired = [.. _retiredSessions];
                _retiredSessions.Clear();
            }

            foreach (GcsSession old in retired)
            {
                await old.DisposeAsync().ConfigureAwait(false);
            }

            if (session is not null)
            {
                GcsLog.Disconnected(_logger, session.Bucket);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // Connect

    /// <summary>Reads the bucket; a requester-pays bucket is asked again with the project as billing project.</summary>
    private async Task<GcsBucket> ReadBucketAsync(OAuthSession oauth, string bucket, string? project, CancellationToken cancellationToken)
    {
        var client = new GcsClient(oauth.Http, _endpoints, null, _logger, _clock, _hooks?.RetryDelays);
        try
        {
            return await GetBucketAsync(client, bucket, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (GcsErrors.GetReason(exception) is "userProjectMissing" or "required")
        {
            if (project is null)
            {
                throw new StorageException(
                    StorageErrorKind.InvalidConfiguration,
                    "The bucket bills its requests to the requester; pick the project to bill.",
                    exception)
                {
                    SettingKey = FieldKeys.Project,
                    ProviderCode = exception.ProviderCode,
                    ProviderMessage = exception.ProviderMessage,
                };
            }

            var billed = new GcsClient(oauth.Http, _endpoints, project, _logger, _clock, _hooks?.RetryDelays);
            return await GetBucketAsync(billed, bucket, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<GcsBucket> GetBucketAsync(GcsClient client, string bucket, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, client.Api("b/" + GcsKeys.Escape(bucket))),
                GcsJsonContext.Default.GcsBucket,
                new GcsRequest { Operation = "Reading the bucket", Context = GcsErrorContext.Bucket, Idempotent = true },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The bucket does not exist.", exception)
            {
                ProviderCode = exception.ProviderCode,
                ProviderMessage = exception.ProviderMessage,
                SettingKey = FieldKeys.Bucket,
            };
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.InvalidConfiguration && exception.SettingKey is null)
        {
            throw new StorageException(StorageErrorKind.InvalidConfiguration, "The service does not accept the bucket name.", exception)
            {
                ProviderCode = exception.ProviderCode,
                ProviderMessage = exception.ProviderMessage,
                SettingKey = FieldKeys.Bucket,
            };
        }
    }

    /// <summary>Whether the granted permissions allow changes: decided by the scopes when the service reported them.</summary>
    private bool IsWritable(OAuthToken token)
    {
        if (token.Scope is not { Length: > 0 } scope)
        {
            return !_context.ReadOnly;
        }

        foreach (string granted in scope.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (WriteScopes.Contains(granted))
            {
                return true;
            }
        }

        return false;
    }

    // ------------------------------------------------------------------------------------------------------
    // Info

    private ProviderInfo BuildInfo(GcsSession session)
    {
        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.CaseSensitiveNames
            | ProviderCapabilities.ContentHash
            | ProviderCapabilities.SpaceInfo
            | ProviderCapabilities.AccountInfo;

        if (session.Writable)
        {
            capabilities |= ProviderCapabilities.Write
                | ProviderCapabilities.EmptyFiles
                | ProviderCapabilities.PermanentDelete
                | ProviderCapabilities.ServerSideCopy
                | ProviderCapabilities.ServerSideFolderCopy
                | ProviderCapabilities.UploadUnknownLength
                | ProviderCapabilities.UploadSessions
                | ProviderCapabilities.ResumableUpload
                | ProviderCapabilities.PersistentUploadSession
                | ProviderCapabilities.ConditionalWrite
                | ProviderCapabilities.ModifiedTimeOnUpload
                | ProviderCapabilities.SetModifiedTime;

            if (session.Hierarchical)
            {
                capabilities |= ProviderCapabilities.RealFolders
                    | ProviderCapabilities.AtomicFileMove
                    | ProviderCapabilities.AtomicFolderMove
                    | ProviderCapabilities.MoveOverwrite;
            }
        }
        else if (session.Hierarchical)
        {
            capabilities |= ProviderCapabilities.RealFolders;
        }

        if (session.Versioning)
        {
            capabilities |= ProviderCapabilities.Revisions;
        }

        string location = session.Info.Location ?? "unknown location";
        return new ProviderInfo
        {
            Family = GcsConstants.Family,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities,
            Limits = BuildLimits(session.ChunkSize),
            Names = GcsKeys.Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.Md5, HashAlgorithms.Crc32C],
            ServerDescription = $"Google Cloud Storage bucket {session.Bucket} ({location}, {session.Info.StorageClass ?? "default class"}"
                + (session.Hierarchical ? ", hierarchical namespace" : string.Empty)
                + (session.Versioning ? ", versioning" : string.Empty) + ")",
        };
    }

    private static ProviderLimits BuildLimits(long chunkSize) => new()
    {
        MaxFileSize = GcsConstants.MaxObjectSize,
        MaxSimpleUploadSize = null,
        MinPartSize = GcsConstants.ChunkAlignment,
        MaxPartSize = null,
        PreferredPartSize = chunkSize,
        PartAlignment = GcsConstants.ChunkAlignment,
        MaxParts = null,
        MaxParallelParts = 1,
        UploadSessionLifetime = GcsConstants.SessionLifetime,
        MaxListPageSize = GcsConstants.MaxListResults,
        MaxConcurrency = GcsConstants.MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    private static StorageItem RootItem() => StorageItem.Folder(GcsKeys.RootId, string.Empty);

    private DateTimeOffset Now() => TruncateToSeconds(_clock.GetUtcNow());

    internal static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
}
