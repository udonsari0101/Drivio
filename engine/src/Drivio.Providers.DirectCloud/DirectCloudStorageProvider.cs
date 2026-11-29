using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>What one successful connect produced.</summary>
internal sealed class DirectCloudConnection : IAsyncDisposable
{
    private int _disposed;

    public DirectCloudConnection(DirectCloudTransport transport, DirectCloudAuthenticator authenticator, DirectCloudApi api)
    {
        Transport = transport;
        Authenticator = authenticator;
        Api = api;
    }

    public DirectCloudTransport Transport { get; }

    public DirectCloudAuthenticator Authenticator { get; }

    public DirectCloudApi Api { get; }

    /// <summary>Signs out (discards the token) and releases the HTTP clients.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Authenticator.SignOutAsync().ConfigureAwait(false);
        Authenticator.Dispose();
        Transport.Dispose();
    }
}

/// <summary>
/// The storage provider of a DirectCloud account: the account's top level - the personal My Box and the
/// company's Shared Box, as the service lists them - as the root of one tree, over the service's REST
/// interface for third-party applications.
/// </summary>
/// <remarks>
/// <para>
/// Sign-in uses the company's API keys (service and service key), the company code and the user's id and
/// password; the access token is renewed by signing in again (see <see cref="DirectCloudAuthenticator"/>).
/// The API server is the one of the public documentation unless the catalogue entry names another.
/// </para>
/// <para>
/// Every member is safe for concurrent use; one connection pool serves the calls, content comes from the
/// short-lived download addresses the service hands out. Handles carry the service's folder nodes and do not
/// survive a move (<see cref="DirectCloudIds"/>). Failures are mapped from the service's answers
/// (<see cref="DirectCloudErrors"/>). The interface has no copy, no trash listing or restore, no versions, no
/// chunked upload and no way to set times; deletes go to the service's trash (<see cref="DirectCloudTrash"/>).
/// </para>
/// </remarks>
internal sealed partial class DirectCloudStorageProvider : IStorageProvider
{
    private const int MaxRememberedFolders = 50_000;

    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ItemId> _folderIds = new(StringComparer.Ordinal);
    private readonly DirectCloudDownloadLinks _links;
    private readonly DirectCloudShareLinks _shareLinks;
    private readonly DirectCloudTrash _trash;
    private DirectCloudConnection? _connection;
    private IReadOnlyList<DirectCloudFolder> _topLevel = [];
    private ProviderInfo _info;
    private int _disposed;

    public DirectCloudStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(DirectCloudConstants.LogCategory);
        _clock = context.Clock;
        _links = new DirectCloudDownloadLinks(_clock);
        _shareLinks = new DirectCloudShareLinks(this);
        _trash = new DirectCloudTrash(this);
        _info = new ProviderInfo
        {
            Family = DirectCloudConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = DirectCloudConstants.Limits,
            Names = DirectCloudConstants.Names,
            ChangeDetection = DirectCloudConstants.ChangeDetection,
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The number of sign-ins of the current connection (diagnostics and tests).</summary>
    internal int SignInCount => Volatile.Read(ref _connection)?.Authenticator.SignInCount ?? 0;

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal DirectCloudConnection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The DirectCloud provider is not connected; call ConnectAsync first.");
    }

    /// <summary>The API of the current connection.</summary>
    internal DirectCloudApi Api => RequireConnection().Api;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            DirectCloudConnection? connection = Volatile.Read(ref _connection);
            bool fresh = connection is null;
            if (connection is null)
            {
                DirectCloudSettings settings = DirectCloudSettings.Resolve(_context);
                DirectCloudTransport transport = DirectCloudTransport.Create(_context, settings, _logger);
                var authenticator = new DirectCloudAuthenticator(transport, _logger);
                connection = new DirectCloudConnection(transport, authenticator, new DirectCloudApi(transport, authenticator, _logger));
            }

            (IReadOnlyList<DirectCloudFolder> top, JsonElement answer) result;
            try
            {
                // Reading the top level signs in (when there is no usable token yet) and proves that the token works.
                result = await ReadTopLevelAsync(connection.Api, cancellationToken).ConfigureAwait(false);
            }
            catch when (fresh)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            ProviderInfo info = BuildInfo(connection.Transport, result.answer);
            Volatile.Write(ref _info, info);
            Volatile.Write(ref _connection, connection);
            DirectCloudLog.Connected(_logger, connection.Transport.Host, connection.Transport.Settings.Company, result.top.Count);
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

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return _shareLinks as TFeature;
        }

        return typeof(TFeature) == typeof(ITrashOperations) ? _trash as TFeature : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The quota of the personal My Box (the user's allocation). The Shared Box has quotas per folder and
    /// none for the account; an account without a My Box, or whose allocation is not set (the service then
    /// reports 0 for both values), reports nothing.
    /// </remarks>
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        DirectCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DirectCloudFolder> top = Volatile.Read(ref _topLevel);
        if (top.Count == 0)
        {
            (top, _) = await ReadTopLevelAsync(api, cancellationToken).ConfigureAwait(false);
        }

        DirectCloudFolder? personal = top.FirstOrDefault(folder => folder.IsPersonal);
        if (personal is null)
        {
            DirectCloudLog.NoPersonalBox(_logger);
            return null;
        }

        JsonElement answer = await api.GetAsync(
            DirectCloudConstants.FoldersQuotaPath + DirectCloudTransport.Segment(personal.Node),
            null,
            "quota",
            DirectCloudCallKind.Lookup,
            personal.Id,
            cancellationToken).ConfigureAwait(false);
        JsonElement body = DirectCloudJson.Body(answer);
        long? quota = DirectCloudJson.GetInt64(body, "quota");
        long? used = DirectCloudJson.GetInt64(body, "used");
        if (quota is not > 0)
        {
            return null;
        }

        long? usedBytes = used is >= 0 ? used : null;
        return new SpaceInfo(quota, usedBytes, usedBytes is { } inUse ? Math.Max(0, quota.Value - inUse) : null);
    }

    /// <inheritdoc />
    /// <remarks>The interface has no call that describes the user; the account is the one signed in with.</remarks>
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        DirectCloudConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        DirectCloudSettings settings = connection.Transport.Settings;
        return Task.FromResult<AccountInfo?>(new AccountInfo
        {
            Id = settings.UserId,
            DisplayName = settings.UserId,
            Email = settings.UserId.Contains('@', StringComparison.Ordinal) ? settings.UserId : null,
            Organization = settings.Company,
        });
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _connection) is not { } connection)
        {
            return;
        }

        if (force)
        {
            await connection.Authenticator.ForceRenewAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await connection.Authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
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
            DirectCloudConnection? connection = Interlocked.Exchange(ref _connection, null);
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                DirectCloudLog.Disconnected(_logger, connection.Transport.Host);
            }

            _links.Clear();
            _folderIds.Clear();
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // Shared helpers

    /// <summary>
    /// Reads the account's top level (the folder listing without a node): the system folders My Box and
    /// Shared Box as the service names them. Returns the answer too, for what it says about the account.
    /// </summary>
    internal async Task<(IReadOnlyList<DirectCloudFolder> Folders, JsonElement Answer)> ReadTopLevelAsync(DirectCloudApi api, CancellationToken cancellationToken)
    {
        JsonElement answer = await api.GetAsync(DirectCloudConstants.FoldersIndexPath, null, "top-level listing", DirectCloudCallKind.Lookup, DirectCloudIds.Root, cancellationToken)
            .ConfigureAwait(false);
        var folders = new List<DirectCloudFolder>();
        foreach (JsonElement entry in Lists(answer))
        {
            // The top level has no parent node: the handle of a system folder records an empty one.
            if (DirectCloudFolder.Read(entry, string.Empty) is { } folder)
            {
                DirectCloudFolder top = folder with { ParentNode = string.Empty };
                Remember(top);
                folders.Add(top);
            }
        }

        Volatile.Write(ref _topLevel, folders);
        return (folders, answer);
    }

    /// <summary>The entries of a listing answer (<c>lists</c>).</summary>
    internal static IEnumerable<JsonElement> Lists(JsonElement answer) =>
        DirectCloudJson.Find(answer, "lists") is { ValueKind: JsonValueKind.Array } lists ? lists.EnumerateArray() : [];

    /// <summary>Remembers the handle of a folder by its node, so that items found by handle can name their parent.</summary>
    internal void Remember(DirectCloudFolder folder)
    {
        if (_folderIds.Count >= MaxRememberedFolders)
        {
            _folderIds.Clear();
        }

        _folderIds[folder.Node] = folder.Id;
    }

    /// <summary>Forgets every folder at or below a node (it moved or was deleted).</summary>
    internal void ForgetBelow(string node)
    {
        foreach (string key in _folderIds.Keys)
        {
            if (DirectCloudIds.IsSameOrBelow(key, node))
            {
                _folderIds.TryRemove(key, out _);
            }
        }
    }

    /// <summary>The handle of the folder with this node, when the provider has seen it; the root for the top level.</summary>
    internal ItemId? ParentOf(string parentNode) =>
        parentNode.Length == 0 ? DirectCloudIds.Root : _folderIds.TryGetValue(parentNode, out ItemId id) ? id : null;

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the store would refuse the name.</summary>
    internal static void CheckName(string name, bool folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = DirectCloudConstants.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        if (folder && name.Length > DirectCloudConstants.MaxFolderNameLength)
        {
            throw StorageException.InvalidName(
                name,
                string.Create(CultureInfo.InvariantCulture, $"folder names must be shorter than {DirectCloudConstants.MaxFolderNameLength + 1} characters"));
        }
    }

    private ProviderInfo BuildInfo(DirectCloudTransport transport, JsonElement answer)
    {
        // The overview of the reference returns the account's settings with successful answers
        // ("operation_authority"); its largest upload, when present, is the largest file.
        long? maxUpload = DirectCloudJson.Get(answer, "operation_authority") is { ValueKind: JsonValueKind.Object } authority
            ? DirectCloudJson.GetInt64(authority, "max_upload_size")
            : null;
        return new ProviderInfo
        {
            Family = DirectCloudConstants.Family,
            StorageKey = _context.StorageKey,
            Capabilities = DirectCloudConstants.Capabilities,
            Limits = maxUpload is > 0 ? DirectCloudConstants.Limits with { MaxFileSize = maxUpload } : DirectCloudConstants.Limits,
            Names = DirectCloudConstants.Names,
            ChangeDetection = DirectCloudConstants.ChangeDetection,
            ServerDescription = "DirectCloud API at " + transport.Host,
        };
    }
}
