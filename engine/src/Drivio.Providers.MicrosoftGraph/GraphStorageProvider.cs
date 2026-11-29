using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.MicrosoftGraph;

/// <summary>What the root of a mount is.</summary>
internal enum GraphRootKind
{
    /// <summary>A folder of a drive: the drive's root ("my files") or a picked folder.</summary>
    Folder = 0,

    /// <summary>The virtual folder of the items shared with the account.</summary>
    SharedWithMe = 1,

    /// <summary>The virtual folder of the document libraries of a SharePoint site.</summary>
    SiteLibraries = 2,
}

/// <summary>A document library of a site and the id of its root folder.</summary>
/// <param name="Drive">The library's drive.</param>
/// <param name="Root">Its root folder.</param>
internal sealed record GraphLibrary(GraphDrive Drive, GraphRef Root)
{
    /// <summary>The handle of the library's root folder.</summary>
    public ItemId Id => Root.ToItemId();

    /// <summary>The name the library is shown with.</summary>
    public string Name => string.IsNullOrWhiteSpace(Drive.Name) ? Drive.Id : Drive.Name;
}

/// <summary>Everything one successful connect established.</summary>
internal sealed class GraphConnection
{
    public required GraphRootKind Kind { get; init; }

    /// <summary>The root folder for <see cref="GraphRootKind.Folder"/>.</summary>
    public GraphRef? Root { get; init; }

    /// <summary>The drive the mount is based in; <c>null</c> for a site (every library is a container of its own).</summary>
    public string? MainDriveId { get; init; }

    /// <summary>The account's own drive (also for shared-with-me mounts); <c>null</c> for a site.</summary>
    public GraphDrive? AccountDrive { get; init; }

    /// <summary>The drive of the root folder, when it could be read.</summary>
    public GraphDrive? RootDrive { get; init; }

    /// <summary>The mounted site.</summary>
    public GraphSite? Site { get; init; }

    /// <summary>The libraries of the mounted site.</summary>
    public IReadOnlyList<GraphLibrary> Libraries { get; init; } = [];

    /// <summary>Whether the account is a consumer account (personal OneDrive).</summary>
    public required bool Personal { get; init; }

    /// <summary>The handle of the root.</summary>
    public required ItemId RootId { get; init; }

    /// <summary>The connection's capabilities and limits.</summary>
    public required ProviderInfo Info { get; init; }

    /// <summary>The change feed; <c>null</c> without one.</summary>
    public GraphChangeFeed? Changes { get; init; }

    /// <summary>The top-level items of the last shared-with-me listing, so that they are reported under the virtual root.</summary>
    public ConcurrentDictionary<ItemId, byte> SharedTops { get; } = new();

    /// <summary>
    /// Shortcuts to items of other drives seen in this mount, by the handle of the item they lead to: renaming,
    /// moving and deleting such an item acts on the shortcut, never on the owner's item.
    /// </summary>
    public ConcurrentDictionary<ItemId, GraphShortcut> Shortcuts { get; } = new();
}

/// <summary>A shortcut in a drive that leads to an item of another drive.</summary>
/// <param name="Local">The shortcut item itself.</param>
/// <param name="Parent">The handle of the folder that holds the shortcut.</param>
/// <param name="Name">The shortcut's name.</param>
internal sealed record GraphShortcut(GraphRef Local, ItemId? Parent, string Name)
{
    /// <summary>The shortcut was deleted through this connection: its handle names nothing in the mount any more.</summary>
    public bool Removed { get; init; }
}

/// <summary>
/// The storage provider of OneDrive, OneDrive for work or school and SharePoint through Microsoft Graph v1.0:
/// id-addressed drive items with path lookups, resumable upload sessions, asynchronous server-side copy, the
/// recycle bin, versions, sharing links, thumbnails, check-out, and the delta query as change feed.
/// </summary>
/// <remarks>
/// <para>
/// Handles are <c>driveId/itemId</c> (see <see cref="GraphIds"/>) and survive renames and moves. One mount can
/// span several drives: a site's document libraries appear as folders of a virtual root, the items shared with
/// the account as children of another virtual root, and shared items added to the account's own drive lead
/// into the drive they come from.
/// </para>
/// <para>
/// The shared-items root still uses Graph's deprecated <c>sharedWithMe</c> listing. As of November 2026,
/// Microsoft documents its imminent empty-result behavior but no equivalent replacement that enumerates all
/// items shared with an account. Graph Search is indexed and does not preserve this listing's semantics.
/// Keep the existing route, warn when it is selected, and revisit it when Microsoft publishes a supported
/// replacement: https://learn.microsoft.com/graph/api/drive-sharedwithme.
/// </para>
/// <para>
/// Every member is safe for concurrent use. All requests share the connection pool of the drive's
/// <see cref="OAuthSession"/>, so the parallel ranged reads of the file-system layer reuse connections.
/// The provider does not retry on its own beyond what the protocol needs: a token refresh after 401 and short
/// <c>Retry-After</c> waits (both in the shared pipeline), and one fresh download address after the old one expired.
/// </para>
/// </remarks>
internal sealed partial class GraphStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly GraphTestHooks? _hooks;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly GraphEndpoints _endpoints;
    private readonly OAuthSession? _session;
    private readonly StorageException? _sessionError;
    private readonly GraphClient? _client;
    private readonly SharePointRestClient? _sharePointRest;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly ConcurrentDictionary<ItemId, DownloadAddress> _downloadAddresses = new();
    private readonly SemaphoreSlim _accountGate = new(1, 1);
    private GraphConnection? _connection;
    private ProviderInfo _info;
    private AccountInfo? _account;
    private int _disposed;

    public GraphStorageProvider(ProviderContext context, GraphTestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _hooks = hooks;
        _logger = context.CreateLogger(GraphConstants.LogCategory);
        _clock = context.Clock;
        _endpoints = GraphEndpoints.Resolve(context.Descriptor, hooks);
        try
        {
            _session = OAuthSession.Create(context, _endpoints.SignIn);
            _client = new GraphClient(_session, _endpoints.ApiBase, _clock, _logger);
            _sharePointRest = new SharePointRestClient(this);
        }
        catch (StorageException exception)
        {
            // An unusable proxy setting: reported by ConnectAsync, as the contract asks of a factory's Create.
            _sessionError = exception;
        }

        _info = new ProviderInfo
        {
            Family = GraphConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(),
            Names = Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.QuickXor],
        };
    }

    /// <summary>The naming rules of OneDrive and SharePoint, from the service's published restrictions.</summary>
    internal static NameRules Names { get; } = new()
    {
        MaxLength = GraphConstants.MaxNameLength,
        MaxPathLength = GraphConstants.MaxPathLength,
        ForbiddenChars = "\"*:<>?\\|",
        ForbidsControlChars = true,
        ReservedNames =
        [
            ".lock", "CON", "PRN", "AUX", "NUL",
            "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            "desktop.ini",
        ],
        ForbiddenPatterns = ["~$*", "*_vti_*"],
        AllowsLeadingOrTrailingSpaceOrDot = false,
    };

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public IChangeFeed? Changes => Volatile.Read(ref _connection)?.Changes;

    /// <summary>The logger, for the feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The test switches.</summary>
    internal GraphTestHooks? Hooks => _hooks;

    internal GraphEndpoints Endpoints => _endpoints;

    internal ProviderContext Context => _context;

    internal OAuthSession Session => _session ?? throw _sessionError!;

    internal SharePointRestClient SharePointRest => _sharePointRest ?? throw _sessionError!;

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal GraphConnection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The Microsoft Graph provider is not connected; call ConnectAsync first.");
    }

    /// <summary>The request client.</summary>
    internal GraphClient Client
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _client ?? throw _sessionError!;
        }
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_sessionError is not null)
        {
            throw _sessionError;
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _session!.ConnectAsync(cancellationToken).ConfigureAwait(false);
            GraphConnection connection = await ResolveRootAsync(cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _sharePointRest!.ResetTokensAsync(cancellationToken).ConfigureAwait(false);
            _downloadAddresses.Clear();
            Volatile.Write(ref _info, connection.Info);
            Volatile.Write(ref _connection, connection);
            GraphLog.Connected(
                _logger,
                _context.StorageKey,
                _endpoints.Cloud.Key,
                connection.Kind.ToString(),
                connection.RootDrive?.DriveType ?? connection.AccountDrive?.DriveType ?? "documentLibrary");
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
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _connection) is not { } connection)
        {
            return null;
        }

        ProviderCapabilities capabilities = connection.Info.Capabilities;
        object? feature = typeof(TFeature) switch
        {
            Type t when t == typeof(ITrashOperations) && capabilities.HasFlag(ProviderCapabilities.Trash) => new GraphTrashOperations(this, connection.Personal),
            Type t when t == typeof(IRevisionOperations) && capabilities.HasFlag(ProviderCapabilities.Revisions) => new GraphRevisionOperations(this),
            Type t when t == typeof(IShareLinkOperations) && (capabilities & (ProviderCapabilities.ShareLinks | ProviderCapabilities.WebLinks)) != 0 => new GraphShareLinkOperations(this, connection.Personal),
            Type t when t == typeof(IThumbnailSource) && capabilities.HasFlag(ProviderCapabilities.Thumbnails) => new GraphThumbnailSource(this),
            Type t when t == typeof(ICheckOutOperations) && capabilities.HasFlag(ProviderCapabilities.CheckOut) => new GraphCheckOutOperations(this),
            _ => null,
        };

        return feature as TFeature;
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        GraphConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (!connection.Info.Can(ProviderCapabilities.SpaceInfo))
        {
            return null;
        }

        string driveId = connection.Kind == GraphRootKind.SiteLibraries
            ? (connection.Libraries.Count > 0 ? connection.Libraries[0].Drive.Id : null) ?? throw StorageException.NotFound(GraphIds.SiteRoot)
            : connection.Root!.Value.DriveId;
        System.Text.Json.JsonElement drive = await Client.GetJsonAsync(
            Client.Resolve("drives/" + GraphPaths.Segment(driveId) + "?$select=id,driveType,quota"),
            "GET drive quota",
            null,
            GraphErrorContext.Item,
            cancellationToken).ConfigureAwait(false);
        return GraphJson.ReadDrive(drive).Quota;
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _account) is { } known)
        {
            return known;
        }

        await _accountGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _account) is { } again)
            {
                return again;
            }

            AccountInfo account = await ReadAccountAsync(Client, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _account, account);
            _context.Remember(FieldKeys.AccountName, account.DisplayName);
            return account;
        }
        finally
        {
            _accountGate.Release();
        }
    }

    /// <summary>Reads the signed-in account (<c>GET /me</c>).</summary>
    internal static async Task<AccountInfo> ReadAccountAsync(GraphClient client, CancellationToken cancellationToken)
    {
        var me = await client.GetJsonAsync(
            client.Resolve("me?$select=id,displayName,mail,userPrincipalName"),
            "GET me",
            null,
            GraphErrorContext.Connect,
            cancellationToken).ConfigureAwait(false);
        string? mail = me.GetString("mail");
        string? principal = me.GetString("userPrincipalName");
        string? email = mail ?? (principal is not null && principal.Contains('@', StringComparison.Ordinal) ? principal : null);
        return new AccountInfo
        {
            Id = me.GetString("id"),
            DisplayName = email ?? me.GetString("displayName") ?? principal ?? "Microsoft account",
            Email = email,
        };
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_session is null)
        {
            throw _sessionError!;
        }

        return _session.RefreshSessionAsync(force, cancellationToken);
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
            if (Interlocked.Exchange(ref _connection, null) is not null)
            {
                GraphLog.Disconnected(_logger, _context.StorageKey);
            }

            if (_session is not null)
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }

            _sharePointRest?.Dispose();

            _downloadAddresses.Clear();
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
        _accountGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // Connect

    private async Task<GraphConnection> ResolveRootAsync(CancellationToken cancellationToken)
    {
        GraphClient client = Client;
        if (_endpoints.MountsSite)
        {
            return await ResolveSiteAsync(client, cancellationToken).ConfigureAwait(false);
        }

        GraphDrive accountDrive = await ReadAccountDriveAsync(client, cancellationToken).ConfigureAwait(false);
        bool personal = accountDrive.IsPersonal;
        string location = _context.Preset.GetValue(PresetKeys.FixedSubKind)
            ?? _context.GetString(FieldKeys.Location)
            ?? _context.Descriptor.DefaultSubKind?.Key
            ?? SubKindKeys.MyFiles;

        if (string.Equals(location, SubKindKeys.Shared, StringComparison.Ordinal))
        {
            GraphLog.SharedWithMeDeprecated(_logger);
            return new GraphConnection
            {
                Kind = GraphRootKind.SharedWithMe,
                AccountDrive = accountDrive,
                Personal = personal,
                RootId = GraphIds.SharedRoot,
                Info = BuildInfo(GraphRootKind.SharedWithMe, personal),
            };
        }

        GraphRef root;
        GraphDrive? rootDrive = accountDrive;
        if (string.Equals(location, ChoiceValues.LocationFolder, StringComparison.Ordinal))
        {
            RemoteFolderLink link = _context.GetFolder(FieldKeys.Folder) ?? throw StorageException.MissingSetting(FieldKeys.Folder);
            if (!GraphIds.TryParse(new ItemId(link.Id), out GraphRef folder))
            {
                throw StorageException.InvalidConfiguration(FieldKeys.Folder, "the folder reference is not one of this service");
            }

            var item = await client.TryGetJsonAsync(Client.Resolve(folder.Path + "?$select=" + GraphConstants.ItemSelect), "GET folder", folder.ToItemId(), cancellationToken).ConfigureAwait(false);
            if (item is not { } found || GraphJson.IsDeleted(found))
            {
                throw new StorageException(StorageErrorKind.NotFound, "The folder the drive is rooted at no longer exists.") { ItemId = folder.ToItemId(), SettingKey = FieldKeys.Folder };
            }

            StorageItem read = GraphJson.ReadItem(found, folder.DriveId, folder.DriveId);
            if (!read.IsFolder)
            {
                throw StorageException.InvalidConfiguration(FieldKeys.Folder, "the item is not a folder");
            }

            root = GraphIds.Parse(read.Id);
            rootDrive = string.Equals(root.DriveId, accountDrive.Id, StringComparison.Ordinal) ? accountDrive : null;
        }
        else
        {
            var item = await client.GetJsonAsync(
                Client.Resolve("drives/" + GraphPaths.Segment(accountDrive.Id) + "/root?$select=" + GraphConstants.ItemSelect),
                "GET drive root",
                null,
                GraphErrorContext.Connect,
                cancellationToken).ConfigureAwait(false);
            root = new GraphRef(accountDrive.Id, item.GetString("id") ?? throw GraphJson.Malformed("drive root"));
        }

        return new GraphConnection
        {
            Kind = GraphRootKind.Folder,
            Root = root,
            MainDriveId = root.DriveId,
            AccountDrive = accountDrive,
            RootDrive = rootDrive,
            Personal = personal,
            RootId = root.ToItemId(),
            Info = BuildInfo(GraphRootKind.Folder, personal),
            Changes = new GraphChangeFeed(this, [root.DriveId]),
        };
    }

    private static async Task<GraphDrive> ReadAccountDriveAsync(GraphClient client, CancellationToken cancellationToken)
    {
        var drive = await client.GetJsonAsync(
            client.Resolve("me/drive?$select=id,driveType,name,owner,quota,webUrl"),
            "GET me/drive",
            null,
            GraphErrorContext.Connect,
            cancellationToken).ConfigureAwait(false);
        return GraphJson.ReadDrive(drive);
    }

    private async Task<GraphConnection> ResolveSiteAsync(GraphClient client, CancellationToken cancellationToken)
    {
        string siteId = _context.GetRequired(FieldKeys.Site);
        var siteJson = await client.TryGetJsonAsync(
            client.Resolve("sites/" + GraphPaths.Segment(siteId) + "?$select=id,displayName,name,webUrl"),
            "GET site",
            null,
            cancellationToken).ConfigureAwait(false);
        if (siteJson is not { } found)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The SharePoint site of the drive no longer exists or cannot be opened.") { SettingKey = FieldKeys.Site };
        }

        GraphSite site = GraphJson.ReadSite(found);
        var drives = new List<GraphDrive>();
        await foreach ((IReadOnlyList<System.Text.Json.JsonElement> values, Uri? _) in client.GetPagesAsync(
            client.Resolve("sites/" + GraphPaths.Segment(site.Id) + "/drives?$select=id,name,driveType,webUrl,quota,owner"),
            "GET site drives",
            null,
            cancellationToken).ConfigureAwait(false))
        {
            drives.AddRange(values.Select(GraphJson.ReadDrive));
        }

        var libraries = new GraphLibrary?[drives.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, drives.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                GraphDrive drive = drives[index];
                try
                {
                    var root = await client.GetJsonAsync(
                        client.Resolve("drives/" + GraphPaths.Segment(drive.Id) + "/root?$select=id"),
                        "GET library root",
                        null,
                        GraphErrorContext.Item,
                        token).ConfigureAwait(false);
                    libraries[index] = new GraphLibrary(drive, new GraphRef(drive.Id, root.GetString("id") ?? throw GraphJson.Malformed("library root")));
                }
                catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.AccessDenied)
                {
                    // A library the account may see in the list but not open is left out of the root.
                    GraphLog.LibraryUnavailable(_logger, exception.Kind);
                }
            }).ConfigureAwait(false);

        return new GraphConnection
        {
            Kind = GraphRootKind.SiteLibraries,
            Site = site,
            Libraries = [.. libraries.Where(library => library is not null).Select(library => library!)],
            Personal = false,
            RootId = GraphIds.SiteRoot,
            Info = BuildInfo(GraphRootKind.SiteLibraries, personal: false),
            Changes = new GraphChangeFeed(this, [.. libraries.Where(library => library is not null).Select(library => library!.Drive.Id)]),
        };
    }

    private ProviderInfo BuildInfo(GraphRootKind kind, bool personal)
    {
        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.Write
            | ProviderCapabilities.RealFolders
            | ProviderCapabilities.AtomicFileMove
            | ProviderCapabilities.AtomicFolderMove
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.ServerSideCopy
            | ProviderCapabilities.ServerSideFolderCopy
            | ProviderCapabilities.RecursiveDelete
            | ProviderCapabilities.UploadSessions
            | ProviderCapabilities.ResumableUpload
            | ProviderCapabilities.PersistentUploadSession
            | ProviderCapabilities.ConditionalWrite
            | ProviderCapabilities.SetModifiedTime
            | ProviderCapabilities.SetCreatedTime
            | ProviderCapabilities.ModifiedTimeOnUpload
            | ProviderCapabilities.ContentHash
            | ProviderCapabilities.AccountInfo
            | ProviderCapabilities.Trash
            | ProviderCapabilities.Revisions
            | ProviderCapabilities.ShareLinks
            | ProviderCapabilities.WebLinks
            | ProviderCapabilities.Thumbnails
            | ProviderCapabilities.StableIds;

        if (kind != GraphRootKind.SharedWithMe)
        {
            // The quota of the account's drive or of the site; the items shared by others count against theirs.
            capabilities |= ProviderCapabilities.SpaceInfo | ProviderCapabilities.ChangeFeed;
        }

        if (_endpoints.MountsSite)
        {
            capabilities |= ProviderCapabilities.CheckOut;
        }

        return new ProviderInfo
        {
            Family = GraphConstants.Family,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities,
            Limits = BuildLimits(),
            Names = Names,
            ChangeDetection = new ChangeDetectionHints
            {
                MinInterval = kind == GraphRootKind.SharedWithMe ? ChangeDetectionHints.Default.MinInterval : TimeSpan.FromSeconds(5),
                MaxInterval = TimeSpan.FromMinutes(5),
            },
            ContentHashAlgorithms = personal ? [HashAlgorithms.QuickXor, HashAlgorithms.Sha1, HashAlgorithms.Sha256] : [HashAlgorithms.QuickXor],
            ServerDescription = _endpoints.Cloud.DisplayName + (_endpoints.MountsSite ? ", SharePoint site" : personal ? ", personal OneDrive" : ", OneDrive for work or school"),
        };
    }

    private static ProviderLimits BuildLimits() => new()
    {
        MaxFileSize = GraphConstants.MaxFileSize,
        MaxSimpleUploadSize = GraphConstants.MaxSimpleUploadSize,
        MinPartSize = GraphConstants.FragmentAlignment,
        MaxPartSize = GraphConstants.MaxFragmentSize,
        PreferredPartSize = GraphConstants.PreferredFragmentSize,
        PartAlignment = GraphConstants.FragmentAlignment,
        MaxParts = null,
        MaxParallelParts = 1,
        UploadSessionLifetime = null,
        MaxListPageSize = GraphConstants.MaxPageSize,
        MaxConcurrency = GraphConstants.MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    /// <summary>A cached pre-authenticated download address.</summary>
    /// <param name="Address">The address.</param>
    /// <param name="Version">The item's eTag when the address was issued.</param>
    /// <param name="Size">The item's size when the address was issued.</param>
    /// <param name="IssuedAt">When it was obtained (timestamp of the clock).</param>
    private sealed record DownloadAddress(Uri Address, string? Version, long Size, long IssuedAt);
}
