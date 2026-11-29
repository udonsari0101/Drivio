using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;
using Drivio.Providers.OAuth;
using Drivio.Providers.OAuth.Http;
using C = Drivio.Core.Storage.ProviderCapabilities;

namespace Drivio.Providers.Koofr;

/// <summary>
/// The Koofr provider: the Koofr REST API v2, signed in through the browser (OAuth 2.0 with the user's
/// application registration). Items are addressed by place (Koofr "mount") and path.
/// </summary>
/// <remarks>
/// <para>
/// <b>Places.</b> A Koofr account spans several places: its own storage, linked Dropbox, Google Drive or
/// OneDrive accounts, folders shared with it. Without the <see cref="KoofrSettingKeys.Mount"/> setting the
/// drive's root is virtual and lists every place as a top-level folder (the account's own storage first);
/// nothing can be created next to them. With the setting the drive is rooted at that place.
/// </para>
/// <para>
/// <b>Semantics.</b> Names are matched without regard to case. Rename, move and copy are single server-side
/// calls, also between places; an upload is one streamed <c>multipart/form-data</c> request with a known
/// length (the API has no resumable upload), and the service keeps the given modification time. Deleting a
/// folder removes its content in the same call; deleted files can be listed from the service's trash, but its
/// public SDK offers no restore or bypass request, so <see cref="DeleteMode.Permanent"/> is not offered. Files carry an MD5 digest.
/// </para>
/// <para>
/// Thread-safe for concurrent calls on all members. Every request runs on the pooled connections of the OAuth
/// session's pipeline, which attaches and refreshes the token, honours <c>Retry-After</c>, the drive's proxy
/// and its time limits; nothing blocks a thread on I/O.
/// </para>
/// </remarks>
internal sealed partial class KoofrStorageProvider : IStorageProvider
{
    /// <summary>Largest page of a listing (the service delivers a folder in one answer; pages are cut locally).</summary>
    internal const int MaxListPageSize = 1000;

    /// <summary>Simultaneous requests the provider wants from its callers.</summary>
    internal const int MaxConcurrency = 8;

    /// <summary>How long the list of places is used for name lookups in the virtual root before it is fetched again.</summary>
    internal static readonly TimeSpan PlacesLifetime = TimeSpan.FromSeconds(30);

    /// <summary>What every connection offers, whether or not the account may write.</summary>
    internal const C BaseCapabilities = C.RangedRead | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove | C.EmptyFiles
        | C.ServerSideCopy | C.ServerSideFolderCopy | C.RecursiveDelete | C.ModifiedTimeOnUpload | C.ContentHash
        | C.AccountInfo | C.Revisions | C.ShareLinks | C.Trash;

    private const long Mebibyte = 1L << 20;

    private static readonly ProviderLimits DefaultLimits = ProviderLimits.Default with
    {
        MaxConcurrency = MaxConcurrency,
        MaxListPageSize = MaxListPageSize,
        TimestampResolution = TimeSpan.FromMilliseconds(1),
    };

    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _placesGate = new();
    private readonly StorageException? _setupFailure;
    private readonly OAuthSession? _session;
    private readonly HttpClient? _uploadHttp;
    private readonly KoofrApi? _api;
    private readonly KoofrRevisions _revisions;
    private readonly KoofrShareLinks _links;
    private readonly KoofrTrash _trash;

    private KoofrPlaces _places = KoofrPlaces.Empty;
    private Connection? _connection;
    private ProviderInfo _info;
    private int _disposed;
    private int _rangeIgnoredLogged;

    public KoofrStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(KoofrLog.Category);
        _clock = context.Clock;
        _info = new ProviderInfo
        {
            Family = ProviderFamilies.Koofr,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = DefaultLimits,
            ContentHashAlgorithms = (context.Descriptor.TypicalCapabilities & C.ContentHash) != 0 ? [HashAlgorithms.Md5] : [],
        };

        try
        {
            // No I/O: the endpoints, the token manager and the HTTP pipelines are only built here. A setting that
            // keeps them from being built surfaces in ConnectAsync, as the factory contract asks.
            KoofrEndpoints endpoints = KoofrEndpoints.For(context);
            _session = OAuthSession.Create(context, endpoints.OAuth);
            _uploadHttp = ProviderHttp.CreateClient(context, _session.Tokens, ProviderHttpOptions.Default with { RequestTimeout = Timeout.InfiniteTimeSpan });
            _api = new KoofrApi(_session.Http, _uploadHttp, endpoints, _logger, _clock, context.Timeouts.Request);
        }
        catch (StorageException exception)
        {
            _setupFailure = exception;
            _uploadHttp?.Dispose();
            _session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _uploadHttp = null;
            _session = null;
        }

        _revisions = new KoofrRevisions(this);
        _links = new KoofrShareLinks(this);
        _trash = new KoofrTrash(this);
    }

    /// <summary>What a connected provider knows about its connection.</summary>
    /// <param name="RootMountId">The place the drive is rooted at; <c>null</c> for the virtual root of all places.</param>
    /// <param name="Account">The signed-in account.</param>
    internal sealed record Connection(string? RootMountId, AccountInfo Account);

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The provider's logger.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The provider's clock.</summary>
    internal TimeProvider Clock => _clock;

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        ProviderInfo info = Info;
        if (typeof(TFeature) == typeof(IRevisionOperations))
        {
            return info.Can(C.Revisions) ? _revisions as TFeature : null;
        }

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return info.Can(C.ShareLinks) || info.Can(C.WebLinks) ? _links as TFeature : null;
        }

        if (typeof(TFeature) == typeof(ITrashOperations))
        {
            return info.Can(C.Trash) ? _trash as TFeature : null;
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------ connect

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (_setupFailure is not null)
        {
            throw _setupFailure;
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            KoofrApi api = _api!;

            // Fails at once without stored tokens; refreshes an expired access token first.
            await _session!.ConnectAsync(cancellationToken).ConfigureAwait(false);
            KoofrUser user = await api.GetUserAsync(cancellationToken).ConfigureAwait(false);
            KoofrPlaces places = await RefreshPlacesAsync(api, cancellationToken).ConfigureAwait(false);

            string? configured = _context.GetString(KoofrSettingKeys.Mount);
            KoofrPlace? rooted = null;
            if (configured is not null)
            {
                if (!places.ById.TryGetValue(configured, out rooted))
                {
                    throw new StorageException(StorageErrorKind.NotFound, "The Koofr place the drive is rooted at no longer exists or is no longer shared with the account.")
                    {
                        SettingKey = KoofrSettingKeys.Mount,
                    };
                }
            }

            AccountInfo account = ToAccount(user);
            _context.Remember(FieldKeys.AccountName, account.DisplayName);

            bool writable = rooted?.Writable ?? places.Ordered.Any(place => place.Writable);
            bool space = rooted is not null || places.Primary is not null;
            C capabilities = BaseCapabilities | (writable ? C.Write : C.None) | (space ? C.SpaceInfo : C.None);
            Volatile.Write(ref _info, Info with
            {
                Capabilities = capabilities,
                Limits = DefaultLimits,
                ContentHashAlgorithms = [HashAlgorithms.Md5],
                ServerDescription = "Koofr REST API v2 (" + api.Endpoints.Base.Host + ")",
            });
            Volatile.Write(ref _connection, new Connection(rooted?.Id, account));
            KoofrLog.Connected(_logger, api.Endpoints.Base.Host, places.Ordered.Count, rooted is null ? "all places" : "one place");
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (_setupFailure is not null)
        {
            throw _setupFailure;
        }

        await _session!.RefreshSessionAsync(force, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_session is not null)
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }

        _uploadHttp?.Dispose();
    }

    // ------------------------------------------------------------------------------------------ shared helpers

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>
    /// The entry check of every member after connect: not disposed, not cancelled before anything happened,
    /// connected.
    /// </summary>
    internal (KoofrApi Api, Connection Connection) Enter(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        Connection connection = Volatile.Read(ref _connection)
            ?? throw new InvalidOperationException("The Koofr provider is not connected; call ConnectAsync first.");
        return (_api!, connection);
    }

    /// <summary>Reads a handle this provider issued for this drive.</summary>
    /// <exception cref="ArgumentException">The handle is malformed or belongs to another root.</exception>
    internal static KoofrHandle Resolve(ItemId id, Connection connection, string parameterName)
    {
        if (!KoofrHandle.TryParse(id, out KoofrHandle handle))
        {
            throw new ArgumentException($"'{id}' is not a handle of a Koofr drive.", parameterName);
        }

        if (connection.RootMountId is { } root && !string.Equals(handle.MountId, root, StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{id}' does not belong to the place this drive is rooted at.", parameterName);
        }

        return handle;
    }

    /// <summary>Checks a name against the store's rules; throws <see cref="StorageErrorKind.InvalidName"/>.</summary>
    internal void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Info.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    /// <summary>Refuses a change inside a place the account may only read.</summary>
    internal static void EnsureWritable(KoofrPlace place)
    {
        if (!place.Writable)
        {
            throw StorageException.ReadOnly("the Koofr place only allows reading");
        }
    }

    /// <summary>The account as the drive shows it.</summary>
    internal static AccountInfo ToAccount(KoofrUser user)
    {
        string full = string.Join(' ', new[] { user.FirstName, user.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));
        string display = full.Length > 0 ? full : user.Email ?? user.Id ?? "Koofr";
        return new AccountInfo { Id = user.Id, DisplayName = display, Email = user.Email };
    }

    // ------------------------------------------------------------------------------------------ places

    /// <summary>The places as last fetched.</summary>
    internal KoofrPlaces Places => Volatile.Read(ref _places);

    /// <summary>Fetches the list of places and keeps it.</summary>
    internal async Task<KoofrPlaces> RefreshPlacesAsync(KoofrApi api, CancellationToken cancellationToken)
    {
        IReadOnlyList<KoofrMount> mounts = await api.GetMountsAsync(cancellationToken).ConfigureAwait(false);
        KoofrPlaces places = KoofrPlaces.From(mounts, _clock.GetUtcNow());
        lock (_placesGate)
        {
            _places = places;
        }

        return places;
    }

    /// <summary>The place with a mount id: from the kept list, or fetched when it is not known yet (or when <paramref name="fresh"/>). <c>null</c> when the service does not know it.</summary>
    internal async Task<KoofrPlace?> GetPlaceAsync(KoofrApi api, string mountId, bool fresh, CancellationToken cancellationToken)
    {
        if (!fresh && Places.ById.TryGetValue(mountId, out KoofrPlace? known))
        {
            return known;
        }

        KoofrMount? mount = await api.GetMountAsync(mountId, cancellationToken).ConfigureAwait(false);
        lock (_placesGate)
        {
            _places = mount is null ? _places.Without(mountId) : _places.With(mount, _clock.GetUtcNow());
            return mount is null ? null : _places.ById.GetValueOrDefault(mountId);
        }
    }

    /// <summary>The place an item lives in; fails as not found when the place is gone.</summary>
    internal async Task<KoofrPlace> RequirePlaceAsync(KoofrApi api, KoofrHandle handle, CancellationToken cancellationToken) =>
        await GetPlaceAsync(api, handle.MountId!, fresh: false, cancellationToken).ConfigureAwait(false)
        ?? throw StorageException.NotFound(handle.ToItemId());

    // ------------------------------------------------------------------------------------------ items

    /// <summary>The virtual root that lists the places.</summary>
    internal static StorageItem VirtualRootItem() => new()
    {
        Id = KoofrHandle.VirtualRoot.ToItemId(),
        Name = string.Empty,
        Kind = ItemKind.Folder,
        Permissions = ItemPermissions.Read | ItemPermissions.ListChildren,
    };

    /// <summary>The root folder of a place: a top-level folder of the virtual root, or the drive's root.</summary>
    internal static StorageItem PlaceItem(KoofrPlace place, Connection connection)
    {
        bool isDriveRoot = connection.RootMountId is not null;
        return new StorageItem
        {
            Id = KoofrHandle.MountRoot(place.Id).ToItemId(),
            ParentId = isDriveRoot ? null : KoofrHandle.VirtualRoot.ToItemId(),
            Name = isDriveRoot ? string.Empty : place.DisplayName,
            Kind = ItemKind.Folder,
            Flags = place.RootFlags,
            Permissions = place.Permissions,
            ContainerId = place.ContainerId,
        };
    }

    /// <summary>Whether a document describes a folder.</summary>
    internal static bool IsFolder(KoofrFile file) => string.Equals(file.Type, "dir", StringComparison.OrdinalIgnoreCase);

    /// <summary>The item of a file or folder document at a handle (which carries the stored spelling of the name).</summary>
    internal static StorageItem ToItem(KoofrHandle handle, KoofrFile file, KoofrPlace? place)
    {
        bool folder = IsFolder(file);
        string? md5 = folder ? null : NormalizeMd5(file.Hash);
        return new StorageItem
        {
            Id = handle.ToItemId(),
            ParentId = handle.Parent.ToItemId(),
            Name = handle.Name,
            Kind = folder ? ItemKind.Folder : ItemKind.File,
            Size = folder ? null : file.Size is >= 0 ? file.Size : null,
            ModifiedUtc = FromMilliseconds(file.Modified),
            Version = folder ? null : string.Create(CultureInfo.InvariantCulture, $"{file.Modified}:{file.Size}:{file.Hash}"),
            Hashes = md5 is null ? [] : [new ContentHash(HashAlgorithms.Md5, md5)],
            MimeType = folder || string.IsNullOrWhiteSpace(file.ContentType) ? null : file.ContentType,
            Flags = place?.ItemFlags ?? ItemFlags.None,
            Permissions = place?.Permissions,
            ContainerId = place?.ContainerId,
        };
    }

    /// <summary>A time in Unix milliseconds; <c>null</c> when missing or out of range.</summary>
    internal static DateTimeOffset? FromMilliseconds(long? milliseconds) =>
        milliseconds is { } value && value > 0 && value <= 253_402_300_799_999L ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;

    /// <summary>The MD5 digest in lower-case hexadecimal, or <c>null</c> when the value is not one.</summary>
    internal static string? NormalizeMd5(string? hash)
    {
        if (hash is not { Length: 32 })
        {
            return null;
        }

        foreach (char c in hash)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return null;
            }
        }

        return hash.ToLowerInvariant();
    }

    /// <summary>
    /// The current state of the item at a handle, or <c>null</c> when nothing lives there. Places come from the
    /// kept list (<paramref name="freshPlace"/> asks the service again).
    /// </summary>
    internal async Task<StorageItem?> StatAsync(KoofrApi api, Connection connection, KoofrHandle handle, CancellationToken cancellationToken, bool freshPlace = false)
    {
        if (handle.IsVirtualRoot)
        {
            return VirtualRootItem();
        }

        if (handle.IsMountRoot)
        {
            KoofrPlace? root = await GetPlaceAsync(api, handle.MountId!, freshPlace, cancellationToken).ConfigureAwait(false);
            return root is null ? null : PlaceItem(root, connection);
        }

        KoofrFile? file = await api.GetInfoAsync(handle.MountId!, handle.Path, cancellationToken).ConfigureAwait(false);
        if (file is null)
        {
            return null;
        }

        KoofrPlace? place = await GetPlaceAsync(api, handle.MountId!, fresh: false, cancellationToken).ConfigureAwait(false);
        string name = StoragePath.IsValidSegment(file.Name) ? file.Name : handle.Name;
        return ToItem(handle.Parent.Child(name), file, place);
    }

    /// <summary>Logs, once per connection, that the service ignored a byte range.</summary>
    private void NoteRangeIgnored()
    {
        if (Interlocked.Exchange(ref _rangeIgnoredLogged, 1) == 0)
        {
            KoofrLog.RangeIgnored(_logger);
        }
    }

    /// <summary>
    /// After a 401 for a request the pipeline could not repeat: refreshes the token (which fails as
    /// <see cref="StorageErrorKind.AuthenticationRequired"/> when the grant is gone) and reports the request for repetition.
    /// </summary>
    internal async Task<StorageException> TokenRejectedAsync(string operation, ItemId? item, CancellationToken cancellationToken)
    {
        await _session!.RefreshSessionAsync(force: true, cancellationToken).ConfigureAwait(false);
        KoofrLog.UploadTokenRefreshed(_logger);
        return new StorageException(StorageErrorKind.Transient, $"Koofr {operation} was refused with an access token that has since been replaced; the request has to be repeated.")
        {
            ProviderCode = "401",
            ItemId = item,
        };
    }
}
