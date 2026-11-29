using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;
using Drivio.Providers.Premiumize.Api;

namespace Drivio.Providers.Premiumize;

/// <summary>
/// The storage provider of a Premiumize.me account: the account's cloud storage as one tree, addressed by the
/// service's folder and file ids, over its REST API.
/// </summary>
/// <remarks>
/// <para>
/// The access token comes from the shared sign-in library (browser consent with the user's own application
/// registration). Connect checks it with <c>account/info</c> and lists the root, which also tells the root's
/// own id (needed to move items into the root).
/// </para>
/// <para>
/// The service is mostly read-oriented and the provider reports exactly what its documented interface can do
/// (<see cref="PremiumizeConstants.BaseCapabilities"/>): ranged reads through the download links it hands out,
/// one-request uploads, folders, rename, move, permanent delete. Space is reported (used bytes only) when the
/// account answer carries it. New content always becomes a new file with a new id: an upload first lands under
/// a hidden work name and is then put in place, so that a replaced file is never lost half way and a failed
/// upload never shows under the target name.
/// </para>
/// <para>
/// Every member is safe for concurrent use. Names are compared without regard to case, as the service does.
/// Failures are mapped from the service's error envelope (<see cref="PremiumizeErrors"/>) and from HTTP.
/// </para>
/// </remarks>
internal sealed partial class PremiumizeStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<PremiumizeConnection> _retired = [];
    private readonly PremiumizeLinkCache _links;
    private PremiumizeConnection? _connection;
    private ProviderInfo _info;
    private int _disposed;

    public PremiumizeStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(PremiumizeConstants.LogCategory);
        _clock = context.Clock;
        _links = new PremiumizeLinkCache(_clock);
        _info = new ProviderInfo
        {
            Family = PremiumizeConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = PremiumizeConstants.Limits,
            Names = PremiumizeConstants.Names,
            ChangeDetection = PremiumizeConstants.ChangeDetection,
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The download links kept for ranged reads (tests).</summary>
    internal PremiumizeLinkCache Links => _links;

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal PremiumizeConnection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The Premiumize.me provider is not connected; call ConnectAsync first.");
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            PremiumizeConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            ProviderInfo info = BuildInfo(connection);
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
            PremiumizeLog.Connected(_logger, connection.Api.Endpoints.Site.Authority, connection.Account.SpaceUsed is not null);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Signs in with the stored token, reads the account and lists the root.</summary>
    private async Task<PremiumizeConnection> OpenAsync(CancellationToken cancellationToken)
    {
        PremiumizeEndpoints endpoints = PremiumizeEndpoints.For(_context);
        OAuthSession session = OAuthSession.Create(_context, endpoints.OAuth);
        HttpClient? upload = null;
        try
        {
            upload = ProviderHttp.CreateClient(_context, tokens: null, PremiumizeConnection.UploadOptions);
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var api = new PremiumizeApi(endpoints, session.Http, session.AnonymousHttp, upload, session.Tokens, _context.Timeouts.Request, _clock, _logger);
            PremiumizeAccount account = await api.GetAccountAsync(cancellationToken).ConfigureAwait(false);
            PremiumizeFolder root = await api.ListFolderAsync(string.Empty, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
            string? rootId = PremiumizeIds.IsValidId(root.FolderId) ? root.FolderId : null;
            if (rootId is null)
            {
                PremiumizeLog.RootIdUnknown(_logger);
            }

            var connection = new PremiumizeConnection(session, upload, api, account, rootId);
            upload = null;
            if (!string.Equals(_context.GetString(FieldKeys.AccountName), connection.AccountInfo.DisplayName, StringComparison.Ordinal))
            {
                _context.Remember(FieldKeys.AccountName, connection.AccountInfo.DisplayName);
            }

            return connection;
        }
        catch
        {
            upload?.Dispose();
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (!Info.Can(ProviderCapabilities.SpaceInfo))
        {
            return null;
        }

        // The service keeps no total; the bytes in use are reported "for information" and may disappear.
        PremiumizeAccount account = await connection.Api.GetAccountAsync(cancellationToken).ConfigureAwait(false);
        return account.SpaceUsed is { } used ? new SpaceInfo(null, used, null) : null;
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AccountInfo?>(connection.AccountInfo);
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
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
            PremiumizeConnection? connection;
            PremiumizeConnection[] retired;
            lock (_gate)
            {
                connection = _connection;
                _connection = null;
                retired = [.. _retired];
                _retired.Clear();
            }

            foreach (PremiumizeConnection old in retired)
            {
                await old.DisposeAsync().ConfigureAwait(false);
            }

            if (connection is not null)
            {
                PremiumizeLog.Disconnected(_logger, connection.Api.Endpoints.Site.Authority);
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

    private ProviderInfo BuildInfo(PremiumizeConnection connection) => new()
    {
        Family = PremiumizeConstants.Family,
        StorageKey = _context.StorageKey,
        Capabilities = PremiumizeConstants.BaseCapabilities
            | (connection.Account.SpaceUsed is not null ? ProviderCapabilities.SpaceInfo : ProviderCapabilities.None),
        Limits = PremiumizeConstants.Limits,
        Names = PremiumizeConstants.Names,
        ChangeDetection = PremiumizeConstants.ChangeDetection,
        ServerDescription = "Premiumize.me API at " + connection.Api.Endpoints.Site.Authority,
    };

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the service would refuse the name.</summary>
    internal static void CheckName(string name)
    {
        NameProblem problem = PremiumizeConstants.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        if (PremiumizeConstants.IsWorkFile(name))
        {
            throw StorageException.InvalidName(name, "the name is reserved for unfinished uploads");
        }
    }

    /// <summary>Splits a handle of this provider; fails as not found for handles it did not issue.</summary>
    internal static (bool IsFolder, string Id) ParseId(ItemId item) =>
        PremiumizeIds.TryParse(item, out bool isFolder, out string id) ? (isFolder, id) : throw StorageException.NotFound(item);

    /// <summary>The folder id of a handle that must name a folder (empty for the root).</summary>
    internal static string FolderId(ItemId item)
    {
        (bool isFolder, string id) = ParseId(item);
        return isFolder ? id : throw StorageException.WrongItemType(item, ItemKind.Folder);
    }

    /// <summary>The file id of a handle that must name a file.</summary>
    internal static string FileId(ItemId item)
    {
        (bool isFolder, string id) = ParseId(item);
        return isFolder ? throw StorageException.WrongItemType(item, ItemKind.File) : id;
    }

    /// <summary>Whether a folder id is the root's (empty, or the root's own id).</summary>
    internal static bool IsRoot(PremiumizeConnection connection, string? folderId) =>
        string.IsNullOrEmpty(folderId) || string.Equals(folderId, connection.RootId, StringComparison.Ordinal);

    /// <summary>The id to send for a folder: empty for the root, so that requests about the root leave the id out.</summary>
    internal static string Normalize(PremiumizeConnection connection, string? folderId) =>
        IsRoot(connection, folderId) ? string.Empty : folderId!;

    /// <summary>The handle of a folder the service named by id; the root's own id gives the root handle.</summary>
    internal static ItemId FolderHandle(PremiumizeConnection connection, string? folderId) =>
        IsRoot(connection, folderId) ? PremiumizeIds.Root : PremiumizeIds.Folder(folderId!);
}
