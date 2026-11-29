using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Features;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box;

/// <summary>
/// The storage provider of Box: the signed-in account's "All Files" folder through the Content API v2.
/// </summary>
/// <remarks>
/// <para>
/// Items are addressed by the service's ids (<see cref="BoxIds"/>), which survive renames and moves. Names are
/// unique per folder without regard to case; a lookup by name asks the service's upload pre-check, which
/// names the item that holds the name, so that it costs one request instead of a listing.
/// </para>
/// <para>
/// Every member is safe for concurrent use. All requests share the connection pools of one
/// <see cref="BoxHttp"/>; the access token is refreshed by the shared sign-in library (single flight, rotated
/// refresh tokens stored through the drive's secrets). The provider retries nothing on its own beyond what the
/// protocol asks for: a short <c>Retry-After</c> (inside the HTTP pipeline), a download or commit that the
/// service reports as "not ready yet", and one fresh token after a rejected one.
/// </para>
/// </remarks>
internal sealed partial class BoxStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly BoxEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly BoxChangeFeed _changes;
    private readonly BoxTrash _trash;
    private readonly BoxRevisions _revisions;
    private readonly BoxShareLinks _links;
    private readonly BoxLocks _locks;
    private readonly BoxThumbnails _thumbnails;
    private BoxHttp? _http;
    private Connection? _connection;
    private ProviderInfo _info;
    private int _disposed;
    private int _setTimesMode;

    public BoxStorageProvider(ProviderContext context, BoxEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        _context = context;
        _endpoints = endpoints;
        _logger = context.CreateLogger(BoxConstants.LogCategory);
        _clock = context.Clock;
        _changes = new BoxChangeFeed(this);
        _trash = new BoxTrash(this);
        _revisions = new BoxRevisions(this);
        _links = new BoxShareLinks(this);
        _locks = new BoxLocks(this);
        _thumbnails = new BoxThumbnails(this);
        _info = new ProviderInfo
        {
            Family = BoxConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(null),
            Names = Names,
            ChangeDetection = ChangeHints,
            ContentHashAlgorithms = [HashAlgorithms.Sha1],
        };
    }

    /// <summary>The naming rules of the service: up to 255 characters, no '/' or '\', no control characters, no leading or trailing spaces.</summary>
    internal static NameRules Names { get; } = new()
    {
        MaxLength = BoxConstants.MaxNameLength,
        ForbiddenChars = "\\",
        ForbidsControlChars = true,
        AllowsLeadingOrTrailingSpaceOrDot = false,
    };

    /// <summary>The change-detection advice: a cheap cursor feed with long poll.</summary>
    internal static ChangeDetectionHints ChangeHints { get; } = new()
    {
        MinInterval = TimeSpan.FromSeconds(2),
        MaxInterval = TimeSpan.FromMinutes(5),
        CheckOnFolderOpen = false,
        BackgroundRefresh = true,
        LongPollTimeout = TimeSpan.FromMinutes(5),
    };

    /// <summary>What every connection can do.</summary>
    internal const ProviderCapabilities Capabilities =
        ProviderCapabilities.RangedRead | ProviderCapabilities.Write | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove | ProviderCapabilities.AtomicFolderMove | ProviderCapabilities.EmptyFiles
        | ProviderCapabilities.PermanentDelete | ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ServerSideFolderCopy
        | ProviderCapabilities.RecursiveDelete | ProviderCapabilities.UploadSessions | ProviderCapabilities.ResumableUpload
        | ProviderCapabilities.ParallelParts | ProviderCapabilities.ConditionalWrite | ProviderCapabilities.SetModifiedTime
        | ProviderCapabilities.ModifiedTimeOnUpload | ProviderCapabilities.ContentHash | ProviderCapabilities.SpaceInfo
        | ProviderCapabilities.AccountInfo | ProviderCapabilities.Trash | ProviderCapabilities.Revisions
        | ProviderCapabilities.ShareLinks | ProviderCapabilities.WebLinks | ProviderCapabilities.Locking
        | ProviderCapabilities.Thumbnails | ProviderCapabilities.ChangeFeed | ProviderCapabilities.ChangeLongPoll
        | ProviderCapabilities.StableIds;

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public IChangeFeed? Changes => _changes;

    /// <summary>The provider's logger, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The drive's clock.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The service's addresses.</summary>
    internal BoxEndpoints Endpoints => _endpoints;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            BoxHttp http = _http ??= BoxHttp.Create(_context, _endpoints, _logger);
            await http.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            BoxUser user = await http.SendAsync(
                HttpMethod.Get,
                _endpoints.ApiUri("users/me?fields=" + BoxConstants.UserFields),
                null,
                BoxJsonContext.Default.BoxUser,
                "Reading the signed-in account",
                null,
                cancellationToken).ConfigureAwait(false);

            var connection = new Connection(http, user, new BoxMapper(_endpoints, _clock, user.Id));
            ProviderInfo info = new()
            {
                Family = BoxConstants.Family,
                StorageKey = _context.StorageKey,
                Capabilities = Capabilities,
                Limits = BuildLimits(user.MaxUploadSize is > 0 ? user.MaxUploadSize : null),
                Names = Names,
                ChangeDetection = ChangeHints,
                ContentHashAlgorithms = [HashAlgorithms.Sha1],
                ServerDescription = "Box Content API v2 at " + _endpoints.Api.Host,
            };

            Volatile.Write(ref _connection, connection);
            Volatile.Write(ref _info, info);
            BoxLog.Connected(_logger, user.Enterprise is not null, user.MaxUploadSize);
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
        if (Volatile.Read(ref _connection) is null)
        {
            return null;
        }

        IStorageFeature? feature = typeof(TFeature) switch
        {
            Type type when type == typeof(ITrashOperations) => _trash,
            Type type when type == typeof(IRevisionOperations) => _revisions,
            Type type when type == typeof(IShareLinkOperations) => _links,
            Type type when type == typeof(IFileLockOperations) => _locks,
            Type type when type == typeof(IThumbnailSource) => _thumbnails,
            _ => null,
        };
        return feature as TFeature;
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        Connection connection = Require();
        BoxUser user = await connection.Http.SendAsync(
            HttpMethod.Get,
            _endpoints.ApiUri("users/me?fields=space_amount,space_used"),
            null,
            BoxJsonContext.Default.BoxUser,
            "Reading the account's space",
            null,
            cancellationToken).ConfigureAwait(false);

        long? used = user.SpaceUsed is >= 0 ? user.SpaceUsed : null;
        long? total = user.SpaceAmount is > 0 and < BoxConstants.UnlimitedSpace ? user.SpaceAmount : null;
        long? free = total is { } capacity && used is { } inUse ? Math.Max(0, capacity - inUse) : null;
        return new SpaceInfo(total, used, free);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        Connection connection = Require();
        BoxUser user = await connection.Http.SendAsync(
            HttpMethod.Get,
            _endpoints.ApiUri("users/me?fields=" + BoxConstants.UserFields),
            null,
            BoxJsonContext.Default.BoxUser,
            "Reading the signed-in account",
            null,
            cancellationToken).ConfigureAwait(false);
        return ToAccount(user);
    }

    /// <summary>The account record of a user document.</summary>
    internal static AccountInfo ToAccount(BoxUser user) => new()
    {
        Id = user.Id,
        DisplayName = !string.IsNullOrWhiteSpace(user.Login) ? user.Login : user.Name ?? user.Id ?? "Box",
        Email = string.IsNullOrWhiteSpace(user.Login) ? null : user.Login,
        Organization = user.Enterprise?.Name,
    };

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _http) is { } http)
        {
            await http.Session.RefreshSessionAsync(force, cancellationToken).ConfigureAwait(false);
        }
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
            Volatile.Write(ref _connection, null);
            if (_http is { } http)
            {
                _http = null;
                await http.DisposeAsync().ConfigureAwait(false);
                BoxLog.Disconnected(_logger);
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // Shared helpers

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal Connection Require()
    {
        ThrowIfDisposed();
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The Box provider is not connected; call ConnectAsync first.");
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Reads an item; the failure is returned, not thrown.</summary>
    internal Task<BoxResult<BoxItem>> TryGetBoxItemAsync(Connection connection, BoxRef reference, string fields, CancellationToken cancellationToken) =>
        connection.Http.TrySendAsync(
            HttpMethod.Get,
            _endpoints.ApiUri(reference.Path + "?fields=" + fields),
            null,
            BoxJsonContext.Default.BoxItem,
            cancellationToken);

    /// <summary>Reads an item that must exist and be live.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> when it does not.</exception>
    internal async Task<BoxItem> GetBoxItemAsync(Connection connection, BoxRef reference, string fields, string operation, CancellationToken cancellationToken)
    {
        BoxResult<BoxItem> result = await TryGetBoxItemAsync(connection, reference, fields, cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            throw BoxErrors.ToException(error, operation, reference.ToItemId());
        }

        BoxItem item = result.Value!;
        if (!BoxMapper.IsActive(item))
        {
            throw StorageException.NotFound(reference.ToItemId());
        }

        return item;
    }

    private static ProviderLimits BuildLimits(long? maxUploadSize) => new()
    {
        MaxFileSize = maxUploadSize,
        MaxSimpleUploadSize = BoxConstants.MaxDirectUploadSize,
        MinPartSize = 1,
        MaxPartSize = null,
        PreferredPartSize = BoxConstants.TypicalPartSize,
        PartAlignment = 1,
        MaxParts = null,
        MaxParallelParts = BoxConstants.ParallelParts,
        UploadSessionLifetime = null,
        MaxListPageSize = BoxConstants.MaxPageSize,
        MaxConcurrency = BoxConstants.MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>What one successful connect established: the HTTP side, the signed-in user, the item mapper and the feature objects.</summary>
    internal sealed class Connection
    {
        public Connection(BoxHttp http, BoxUser user, BoxMapper mapper)
        {
            Http = http;
            User = user;
            Mapper = mapper;
        }

        public BoxHttp Http { get; }

        public BoxUser User { get; }

        public BoxMapper Mapper { get; }
    }
}
