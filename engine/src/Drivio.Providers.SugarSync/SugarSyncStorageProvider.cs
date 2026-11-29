using System.Collections.Frozen;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Auth;
using Drivio.Providers.SugarSync.Features;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync;

/// <summary>
/// The storage provider of SugarSync, through the service's XML REST API on <c>api.sugarsync.com</c>.
/// </summary>
/// <remarks>
/// <para>
/// The drive's top level has no resource of its own. It shows the account's sync folders - those of the
/// sync-folder collection and of every workspace (computer), the Magic Briefcase, the Web Archive and Mobile
/// Photos - and the folders other users shared with the account (<c>receivedShares</c>) that may be read,
/// marked read-only where the share does not allow writing. The "Deleted Files" folder is the trash and is not
/// shown. New folders at the top level become sync folders; files cannot be stored there.
/// </para>
/// <para>
/// Items are addressed by the paths of the service's resource addresses (<see cref="SugarSyncHandle"/>), which
/// survive renames and moves. A folder may hold several items of the same name; names are matched without
/// regard to case. The service deletes a folder without its content, so a recursive delete is done item by
/// item from the bottom up; an ordinary delete removes for good, and the trash is the "Deleted Files" folder.
/// </para>
/// <para>
/// Every member is safe for concurrent use. All requests share the connection pool of one
/// <see cref="SugarSyncHttp"/>; the access token is renewed by <see cref="SugarSyncAuthenticator"/>, one renewal
/// at a time. The provider retries nothing on its own beyond what the protocol asks for: a short
/// <c>Retry-After</c> (inside the HTTP pipeline) and one fresh access token after a rejected one.
/// </para>
/// </remarks>
internal sealed partial class SugarSyncStorageProvider : IStorageProvider
{
    /// <summary>What every connection can do.</summary>
    internal const ProviderCapabilities Capabilities =
        ProviderCapabilities.RangedRead | ProviderCapabilities.Write | ProviderCapabilities.DuplicateNames
        | ProviderCapabilities.RealFolders | ProviderCapabilities.AtomicFileMove | ProviderCapabilities.AtomicFolderMove
        | ProviderCapabilities.ServerSideCopy | ProviderCapabilities.EmptyFiles | ProviderCapabilities.UploadUnknownLength
        | ProviderCapabilities.SetModifiedTime | ProviderCapabilities.SpaceInfo | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.Trash | ProviderCapabilities.PermanentDelete | ProviderCapabilities.Revisions
        | ProviderCapabilities.ShareLinks | ProviderCapabilities.StableIds;

    private readonly ProviderContext _context;
    private readonly SugarSyncEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SugarSyncRevisions _revisions;
    private readonly SugarSyncShareLinks _links;
    private readonly SugarSyncTrash _trash;
    private SugarSyncHttp? _http;
    private SugarSyncAuthenticator? _authenticator;
    private Connection? _connection;
    private ProviderInfo _info;
    private int _disposed;
    private int _timeWarningLogged;

    public SugarSyncStorageProvider(ProviderContext context, SugarSyncEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        _context = context;
        _endpoints = endpoints;
        _logger = context.CreateLogger(SugarSyncConstants.LogCategory);
        _clock = context.Clock;
        _revisions = new SugarSyncRevisions(this);
        _links = new SugarSyncShareLinks(this);
        _trash = new SugarSyncTrash(this);
        _info = BuildInfo(context.StorageKey, context.Descriptor.TypicalCapabilities, null);
    }

    /// <summary>
    /// The naming rules: the service documents none beyond a non-empty display name; names with '/' or control
    /// characters are not sent, and names stay within 255 characters.
    /// </summary>
    internal static NameRules Names { get; } = new()
    {
        MaxLength = SugarSyncConstants.MaxNameLength,
        ForbidsControlChars = true,
        AllowsLeadingOrTrailingSpaceOrDot = true,
    };

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The provider's logger, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The drive's clock.</summary>
    internal TimeProvider Clock => _clock;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            SugarSyncRegistration registration = SugarSyncRegistration.From(_context);
            _ = _context.GetRequired(FieldKeys.UserName);
            SugarSyncHttp http = _http ??= SugarSyncHttp.Create(_context, _endpoints, _logger);
            SugarSyncAuthenticator authenticator = _authenticator ??= new SugarSyncAuthenticator(http, _context, registration, _logger);
            SugarSyncAccessToken token;
            authenticator.InteractivePrompt = _context.Prompt;
            try
            {
                token = await authenticator.EnsureSignedInAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                authenticator.InteractivePrompt = null;
            }

            var client = new SugarSyncClient(http, authenticator);
            SsUser user = await ReadUserAsync(client, token.UserPath, cancellationToken).ConfigureAwait(false);
            if (_endpoints.ToPath(user.SyncFolders) is null)
            {
                throw new StorageException(StorageErrorKind.Unknown, "Reading the signed-in account: the account names no sync-folder collection.");
            }

            var connection = new Connection(client, token.UserPath, user, _endpoints);
            TopLevel top = await ComposeTopLevelAsync(connection, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _connection, connection);
            Volatile.Write(ref _info, BuildInfo(_context.StorageKey, Capabilities, "SugarSync REST API at " + _endpoints.Api.Host));
            SugarSyncLog.Connected(_logger, top.OwnCount, top.ShareCount);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        _ = Require();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(RootItem);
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
            _ => null,
        };
        return feature as TFeature;
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        SsUser user = await ReadUserAsync(connection.Client, connection.UserPath, cancellationToken).ConfigureAwait(false);
        long? total = user.QuotaLimit is > 0 ? user.QuotaLimit : null;
        long? used = user.QuotaUsage is >= 0 ? user.QuotaUsage : null;
        long? free = total is { } capacity && used is { } inUse ? Math.Max(0, capacity - inUse) : null;
        return new SpaceInfo(total, used, free);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        Connection connection = Require();
        cancellationToken.ThrowIfCancellationRequested();
        SsUser user = await ReadUserAsync(connection.Client, connection.UserPath, cancellationToken).ConfigureAwait(false);
        return ToAccount(user, connection.UserPath);
    }

    /// <summary>The account record of a user resource.</summary>
    internal static AccountInfo ToAccount(SsUser user, string userPath)
    {
        string id = userPath[(userPath.LastIndexOf('/') + 1)..];
        string? name = user.UserName;
        return new AccountInfo
        {
            Id = id,
            DisplayName = name ?? user.Nickname ?? "SugarSync",
            Email = name is not null && name.Contains('@', StringComparison.Ordinal) ? name : null,
        };
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _authenticator) is not { } authenticator || Volatile.Read(ref _connection) is null)
        {
            return;
        }

        if (force)
        {
            await authenticator.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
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
            _authenticator?.Dispose();
            _authenticator = null;
            if (_http is { } http)
            {
                _http = null;
                await http.DisposeAsync().ConfigureAwait(false);
                SugarSyncLog.Disconnected(_logger);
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

    /// <summary>The top level of the drive.</summary>
    internal static StorageItem RootItem { get; } = new()
    {
        Id = SugarSyncHandle.RootId,
        Name = string.Empty,
        Kind = ItemKind.Folder,
        ParentId = null,
    };

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal Connection Require()
    {
        ThrowIfDisposed();
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The SugarSync provider is not connected; call ConnectAsync first.");
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Logs once per provider that the service did not apply a modification time.</summary>
    internal void WarnModifiedTimeNotApplied()
    {
        if (Interlocked.Exchange(ref _timeWarningLogged, 1) == 0)
        {
            SugarSyncLog.ModifiedTimeNotApplied(_logger);
        }
    }

    private static async Task<SsUser> ReadUserAsync(SugarSyncClient client, string userPath, CancellationToken cancellationToken)
    {
        const string Operation = "Reading the signed-in account";
        XDocument document = await client.GetXmlAsync(
            new SugarSyncRequest { Method = HttpMethod.Get, Uri = client.Endpoints.Resolve(userPath), Operation = Operation },
            cancellationToken).ConfigureAwait(false);
        return SugarSyncXml.ReadUser(document, Operation);
    }

    private static ProviderInfo BuildInfo(string storageKey, ProviderCapabilities capabilities, string? server) => new()
    {
        Family = SugarSyncConstants.Family,
        StorageKey = storageKey,
        Capabilities = capabilities,
        Limits = new ProviderLimits
        {
            MaxFileSize = null,
            MaxSimpleUploadSize = null,
            MaxListPageSize = SugarSyncConstants.MaxPageSize,
            MaxConcurrency = SugarSyncConstants.MaxConcurrency,
            MaxParallelParts = 1,
            TimestampResolution = TimeSpan.FromSeconds(1),
        },
        Names = Names,
        ChangeDetection = ChangeDetectionHints.Default,
        ContentHashAlgorithms = [],
        ServerDescription = server,
    };

    /// <summary>What one successful connect established.</summary>
    internal sealed class Connection
    {
        private TopLevel _topLevel = TopLevel.Empty;

        public Connection(SugarSyncClient client, string userPath, SsUser user, SugarSyncEndpoints endpoints)
        {
            Client = client;
            UserPath = userPath;
            User = user;
            Endpoints = endpoints;
            DeletedPath = endpoints.ToPath(user.Deleted);
            SyncFoldersContentsPath = endpoints.ToPath(user.SyncFolders)!;
            SyncFoldersPath = SyncFoldersContentsPath.EndsWith("/contents", StringComparison.Ordinal)
                ? SyncFoldersContentsPath[..^"/contents".Length]
                : SyncFoldersContentsPath;
            Children = new SugarSyncChildIndex(client.Clock, SugarSyncConstants.ChildIndexLifetime);
        }

        /// <summary>The short-lived copy of the children of recently written folders.</summary>
        public SugarSyncChildIndex Children { get; }

        public SugarSyncClient Client { get; }

        /// <summary>The path of the user resource.</summary>
        public string UserPath { get; }

        /// <summary>The user resource as read at connect.</summary>
        public SsUser User { get; }

        public SugarSyncEndpoints Endpoints { get; }

        /// <summary>The path of the "Deleted Files" folder; <c>null</c> when the account names none.</summary>
        public string? DeletedPath { get; }

        /// <summary>The listing of the sync-folder collection.</summary>
        public string SyncFoldersContentsPath { get; }

        /// <summary>The sync-folder collection itself, where new sync folders are created.</summary>
        public string SyncFoldersPath { get; }

        /// <summary>What the top level held when it was last composed.</summary>
        public TopLevel TopLevel
        {
            get => Volatile.Read(ref _topLevel);
            set => Volatile.Write(ref _topLevel, value);
        }

        /// <summary>The absolute address of a resource path, as the service expects it in a request body.</summary>
        public string Address(string path) => Endpoints.Resolve(path).AbsoluteUri;
    }

    /// <summary>The top level as last composed: the own sync folders and the received shares by path.</summary>
    internal sealed class TopLevel
    {
        public static TopLevel Empty { get; } = new([], FrozenDictionary<string, ShareMode>.Empty, FrozenSet<string>.Empty);

        public TopLevel(IReadOnlyList<StorageItem> items, FrozenDictionary<string, ShareMode> shares, FrozenSet<string> own)
        {
            Items = items;
            Shares = shares;
            Own = own;
        }

        /// <summary>The entries of the top level, in display order.</summary>
        public IReadOnlyList<StorageItem> Items { get; }

        /// <summary>The shared folders of the received shares, with their permission.</summary>
        public FrozenDictionary<string, ShareMode> Shares { get; }

        /// <summary>The paths of the own top-level folders.</summary>
        public FrozenSet<string> Own { get; }

        public int OwnCount => Own.Count;

        public int ShareCount => Shares.Count;

        /// <summary>The same top level with one more own folder (a sync folder that was just created).</summary>
        public TopLevel WithOwn(string path, StorageItem item) =>
            Own.Contains(path) ? this : new TopLevel([.. Items, item], Shares, Own.Append(path).ToFrozenSet(StringComparer.Ordinal));

        /// <summary>The same top level without an own folder (one that was just deleted).</summary>
        public TopLevel Without(string path) =>
            new([.. Items.Where(item => SugarSyncHandle.Parse(item.Id).Path != path)], Shares, Own.Where(own => own != path).ToFrozenSet(StringComparer.Ordinal));
    }
}
