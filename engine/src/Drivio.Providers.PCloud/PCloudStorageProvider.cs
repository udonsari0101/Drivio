using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.PCloud;

/// <summary>
/// The storage provider of a pCloud account: the whole account as one tree, addressed by the service's
/// folder and file ids, over its HTTP JSON interface.
/// </summary>
/// <remarks>
/// <para>
/// The account lives in one data centre (United States or Europe). The API host is learned at sign-in and
/// stored with the drive; when it is missing, connect asks each data centre of the catalogue entry with the
/// token and keeps the one that accepts it. The access token comes from the shared sign-in library; it does
/// not expire and the service issues no refresh token, so a token the service rejects means "sign in again".
/// </para>
/// <para>
/// Every member is safe for concurrent use. One connection pool serves the API calls; content is fetched
/// from the content servers a download link names, without the token. Handles are stable across rename and
/// move. Failures are mapped from the service's result codes (<see cref="PCloudErrors"/>).
/// </para>
/// </remarks>
internal sealed partial class PCloudStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly OAuthServiceDescription _service;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<PCloudConnection> _retired = [];
    private readonly PCloudLinkCache _links;
    private readonly PCloudTrash _trash;
    private readonly PCloudRevisions _revisions;
    private readonly PCloudShareLinks _shareLinks;
    private readonly PCloudChangeFeed _changes;
    private PCloudConnection? _connection;
    private ProviderInfo _info;
    private int _disposed;

    public PCloudStorageProvider(ProviderContext context, OAuthServiceDescription service)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(service);
        _context = context;
        _service = service;
        _logger = context.CreateLogger(PCloudConstants.LogCategory);
        _clock = context.Clock;
        _links = new PCloudLinkCache(_clock);
        _trash = new PCloudTrash(this);
        _revisions = new PCloudRevisions(this);
        _shareLinks = new PCloudShareLinks(this);
        _changes = new PCloudChangeFeed(this);
        _info = new ProviderInfo
        {
            Family = PCloudConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = PCloudConstants.Limits,
            Names = PCloudConstants.Names,
            ChangeDetection = PCloudConstants.ChangeDetection,
            ContentHashAlgorithms = [HashAlgorithms.ServiceSpecific],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public IChangeFeed? Changes => Volatile.Read(ref _connection) is null ? null : _changes;

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock of the provider.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The drive's context.</summary>
    internal ProviderContext Context => _context;

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal PCloudConnection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The pCloud provider is not connected; call ConnectAsync first.");
    }

    /// <summary>The API of the current connection.</summary>
    internal PCloudApi Api => RequireConnection().Api;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            PCloudConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            ProviderInfo info = BuildInfo(connection.Region);
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    // Disposed while connecting: the new connection is not handed out.
                    _retired.Add(connection);
                }
                else
                {
                    if (_connection is { } previous)
                    {
                        // Calls in flight keep using the old connection; it is released with the provider.
                        _retired.Add(previous);
                    }

                    Volatile.Write(ref _info, info);
                    Volatile.Write(ref _connection, connection);
                }
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            PCloudLog.Connected(_logger, connection.Region.Authority, connection.Region.Code);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>
    /// Signs in with the stored token and finds the account's data centre: the stored API host first, then
    /// every other data centre of the catalogue entry. A data centre that does not know the token says so
    /// with a sign-in failure; any other failure ends the search at once.
    /// </summary>
    private async Task<PCloudConnection> OpenAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<PCloudRegion> regions = PCloudRegions.FromPreset(_context.Preset);
        string? stored = _context.GetString(FieldKeys.ApiHost);
        if (stored is not null && PCloudRegions.Match(regions, stored) is null)
        {
            PCloudLog.UnknownStoredHost(_logger);
        }

        IReadOnlyList<PCloudRegion> order = PCloudRegions.Order(regions, stored);
        OAuthSession session = OAuthSession.Create(_context, _service);
        HttpClient? upload = null;
        try
        {
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            upload = PCloudConnection.CreateUploadClient(_context, session);
            TimeSpan requestTimeout = _context.Timeouts.Request;
            StorageException? rejected = null;
            for (int index = 0; index < order.Count; index++)
            {
                PCloudRegion region = order[index];
                var api = new PCloudApi(region, session.Http, upload, session.AnonymousHttp, requestTimeout, _clock, _logger);
                JsonElement user;
                try
                {
                    user = await api.CallAsync("userinfo", null, cancellationToken).ConfigureAwait(false);
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired)
                {
                    PCloudLog.RegionRejected(_logger, region.Code, exception.ProviderCode);
                    rejected = exception;
                    continue;
                }

                AccountInfo account = ReadAccount(user);
                if (PCloudRegions.Match(regions, stored) != region)
                {
                    PCloudLog.RegionFound(_logger, region.Code, region.Authority);
                    _context.Remember(FieldKeys.ApiHost, region.Authority);
                }

                if (!string.Equals(_context.GetString(FieldKeys.AccountName), account.DisplayName, StringComparison.Ordinal))
                {
                    _context.Remember(FieldKeys.AccountName, account.DisplayName);
                }

                PCloudConnection connection = PCloudConnection.Create(_context, session, upload, api, account);
                upload = null;
                return connection;
            }

            throw rejected ?? StorageException.AuthenticationRequired();
        }
        catch
        {
            upload?.Dispose();
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The account of a <c>userinfo</c> answer.</summary>
    internal static AccountInfo ReadAccount(JsonElement user)
    {
        string? email = PCloudJson.GetString(user, "email");
        string? id = PCloudJson.GetString(user, "userid");
        return new AccountInfo
        {
            Id = id,
            DisplayName = email ?? id ?? "pCloud",
            Email = email,
        };
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (Volatile.Read(ref _connection) is null)
        {
            return null;
        }

        if (typeof(TFeature) == typeof(ITrashOperations))
        {
            return _trash as TFeature;
        }

        if (typeof(TFeature) == typeof(IRevisionOperations))
        {
            return _revisions as TFeature;
        }

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return _shareLinks as TFeature;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement user = await api.CallAsync("userinfo", null, cancellationToken).ConfigureAwait(false);
        long? quota = PCloudJson.GetInt64(user, "quota");
        long? used = PCloudJson.GetInt64(user, "usedquota");
        long? free = quota is { } total && used is { } inUse ? Math.Max(0, total - inUse) : null;
        return new SpaceInfo(quota, used, free);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        PCloudConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AccountInfo?>(connection.Account);
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        // The service's tokens do not expire and come without a refresh token: the session refreshes nothing,
        // but a stored token that was replaced (a new sign-in) is picked up here.
        return Volatile.Read(ref _connection) is { } connection
            ? connection.Session.RefreshSessionAsync(force, cancellationToken)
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
            PCloudConnection? connection;
            PCloudConnection[] retired;
            lock (_gate)
            {
                connection = _connection;
                _connection = null;
                retired = [.. _retired];
                _retired.Clear();
            }

            foreach (PCloudConnection old in retired)
            {
                await old.DisposeAsync().ConfigureAwait(false);
            }

            if (connection is not null)
            {
                PCloudLog.Disconnected(_logger, connection.Region.Authority);
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            _links.Clear();
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    private ProviderInfo BuildInfo(PCloudRegion region) => new()
    {
        Family = PCloudConstants.Family,
        StorageKey = _context.StorageKey,
        Capabilities = PCloudConstants.Capabilities,
        Limits = PCloudConstants.Limits,
        Names = PCloudConstants.Names,
        ChangeDetection = PCloudConstants.ChangeDetection,
        ContentHashAlgorithms = region.DigestAlgorithms,
        ServerDescription = "pCloud API at " + region.Describe(),
    };

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the service would refuse the name.</summary>
    internal void CheckName(string name)
    {
        NameProblem problem = PCloudConstants.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        if (PCloudConstants.IsSessionFile(name))
        {
            throw StorageException.InvalidName(name, "the name is reserved for upload sessions");
        }
    }

    /// <summary>Splits a handle of this provider; fails as not found for handles it did not issue.</summary>
    internal static (bool IsFolder, long Id) ParseId(ItemId item)
    {
        if (!PCloudIds.TryParse(item.Value, out bool isFolder, out long id))
        {
            throw StorageException.NotFound(item);
        }

        return (isFolder, id);
    }

    /// <summary>The folder id of a handle that must name a folder.</summary>
    internal static long FolderId(ItemId item)
    {
        (bool isFolder, long id) = ParseId(item);
        return isFolder ? id : throw StorageException.WrongItemType(item, ItemKind.Folder);
    }

    /// <summary>The file id of a handle that must name a file.</summary>
    internal static long FileId(ItemId item)
    {
        (bool isFolder, long id) = ParseId(item);
        return isFolder ? throw StorageException.WrongItemType(item, ItemKind.File) : id;
    }
}
