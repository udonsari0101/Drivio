using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth;
using Drivio.Providers.YandexDisk.Api;
using C = Drivio.Core.Storage.ProviderCapabilities;

namespace Drivio.Providers.YandexDisk;

/// <summary>
/// The Yandex Disk provider over the service's REST API (version 1). Items are addressed by their path on the
/// disk (<c>disk:/folder/file</c>); the drive shows the whole disk of the signed-in account.
/// </summary>
/// <remarks>
/// <para>
/// Sign-in is the shared browser flow of <see cref="OAuthSignIn"/>; at run time the shared token manager keeps the
/// access token valid and the shared pipeline attaches it in the scheme the service documents. Transfers go
/// through addresses the API hands out: a download address (ranged reads, reused for a short while) and an
/// upload address that takes the whole file in one request. Copies, moves and deletes of non-empty folders run
/// asynchronously on the server; the provider waits for their operation. Trash, share links (publishing) and
/// the previews the service renders for images are feature interfaces.
/// </para>
/// <para>
/// Thread-safe for concurrent calls on all members; nothing blocks a thread on I/O. Failures are mapped by
/// <see cref="YandexErrors"/>.
/// </para>
/// </remarks>
internal sealed partial class YandexDiskStorageProvider : IStorageProvider
{
    /// <summary>Largest page of a listing.</summary>
    internal const int MaxListPageSize = 1000;

    /// <summary>Simultaneous requests the provider wants from its callers.</summary>
    internal const int MaxConcurrency = 6;

    /// <summary>Longest name the service accepts.</summary>
    internal const int MaxNameLength = 255;

    /// <summary>Longest path the service accepts.</summary>
    internal const int MaxPathLength = 32_760;

    /// <summary>
    /// What a connected drive can do: the catalogue's typical profile, plus a replacing move in one request and
    /// the previews the service renders for images.
    /// </summary>
    internal const C ConnectedCapabilities = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove
        | C.EmptyFiles | C.PermanentDelete | C.CaseSensitiveNames | C.MoveOverwrite | C.ServerSideCopy | C.ServerSideFolderCopy
        | C.RecursiveDelete | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Trash | C.ShareLinks | C.Thumbnails;

    /// <summary>The fields of an item the provider reads.</summary>
    internal const string ItemFields = "name,path,type,size,created,modified,md5,sha256,mime_type,resource_id,revision,public_url,preview";

    private static readonly NameRules Names = new()
    {
        MaxLength = MaxNameLength,
        MaxPathLength = MaxPathLength,
    };

    private readonly ProviderContext _context;
    private readonly YandexDiskOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DownloadLinkCache _links;
    private readonly YandexDiskTrash _trash;
    private readonly YandexDiskShareLinks _shareLinks;
    private readonly YandexDiskThumbnails _thumbnails;

    private OAuthSession? _session;
    private YandexDiskApi? _api;
    private ProviderInfo _info;
    private AccountInfo? _account;

    /// <summary>The account name stored with the drive by this instance (used only under the connect gate).</summary>
    private string? _rememberedAccount;
    private int _rangeIgnoredLogged;
    private int _disposed;

    public YandexDiskStorageProvider(ProviderContext context, YandexDiskOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        _context = context;
        _options = options;
        _logger = context.CreateLogger(YandexDiskLog.Category);
        _clock = context.Clock;
        _links = new DownloadLinkCache(_clock, options.DownloadLinkLifetime);
        _trash = new YandexDiskTrash(this);
        _shareLinks = new YandexDiskShareLinks(this);
        _thumbnails = new YandexDiskThumbnails(this);
        _info = new ProviderInfo
        {
            Family = ProviderFamilies.YandexDisk,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = Limits(null),
            Names = Names,
            ContentHashAlgorithms = [HashAlgorithms.Sha256, HashAlgorithms.Md5],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    internal ILogger Logger => _logger;

    internal YandexDiskOptions Options => _options;

    internal DownloadLinkCache Links => _links;

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (typeof(TFeature) == typeof(ITrashOperations))
        {
            return Info.Can(C.Trash) ? _trash as TFeature : null;
        }

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return Info.Can(C.ShareLinks) ? _shareLinks as TFeature : null;
        }

        if (typeof(TFeature) == typeof(IThumbnailSource))
        {
            return Info.Can(C.Thumbnails) ? _thumbnails as TFeature : null;
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------ connect

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            YandexDiskApi? api = _api;
            OAuthSession? session = _session;
            if (api is null || session is null)
            {
                session = OAuthSession.Create(_context, _options.OAuth);
                api = new YandexDiskApi(_context, session, _options, _logger);

                Volatile.Write(ref _session, session);
                Volatile.Write(ref _api, api);
            }

            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            YandexDiskInfo disk = await api.GetJsonAsync(
                HttpMethod.Get,
                api.DiskEndpoint(),
                YandexJsonContext.Default.YandexDiskInfo,
                YandexOperationKind.Disk,
                null,
                cancellationToken).ConfigureAwait(false);

            AccountInfo? account = ToAccount(disk.User);
            Volatile.Write(ref _account, account);
            string? known = _rememberedAccount ?? _context.GetString(FieldKeys.AccountName);
            if (account is not null && !string.Equals(known, account.DisplayName, StringComparison.Ordinal))
            {
                // Shown on the drive card; stored with the drive, never logged.
                _context.Remember(FieldKeys.AccountName, account.DisplayName);
                _rememberedAccount = account.DisplayName;
            }

            long? maxFileSize = disk.MaxFileSize is > 0 ? disk.MaxFileSize : null;
            Volatile.Write(ref _info, Info with
            {
                Capabilities = ConnectedCapabilities,
                Limits = Limits(maxFileSize),
            });
            YandexDiskLog.Connected(_logger, disk.TotalSpace is not null, maxFileSize);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        OAuthSession session = Volatile.Read(ref _session) ?? throw NotConnected();
        await session.RefreshSessionAsync(force, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        YandexDiskApi api = Api;
        YandexDiskInfo disk = await api.GetJsonAsync(
            HttpMethod.Get,
            api.DiskEndpoint(("fields", "total_space,used_space,trash_size")),
            YandexJsonContext.Default.YandexDiskInfo,
            YandexOperationKind.Disk,
            null,
            cancellationToken).ConfigureAwait(false);

        long? total = disk.TotalSpace is >= 0 ? disk.TotalSpace : null;
        long? used = disk.UsedSpace is >= 0 ? disk.UsedSpace : null;
        long? trash = disk.TrashSize is >= 0 ? disk.TrashSize : null;
        if (total is null && used is null)
        {
            return null;
        }

        // The trash counts against the quota and is part of the used space.
        long? free = total is { } t && used is { } u ? Math.Max(0, t - u) : null;
        return new SpaceInfo(total, used, free, trash);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        if (Volatile.Read(ref _account) is { } known)
        {
            return known;
        }

        YandexDiskApi api = Api;
        YandexDiskInfo disk = await api.GetJsonAsync(
            HttpMethod.Get,
            api.DiskEndpoint(("fields", "user")),
            YandexJsonContext.Default.YandexDiskInfo,
            YandexOperationKind.Disk,
            null,
            cancellationToken).ConfigureAwait(false);
        AccountInfo? account = ToAccount(disk.User);
        Volatile.Write(ref _account, account);
        return account;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _links.Clear();
            Interlocked.Exchange(ref _api, null);
            OAuthSession? session = Interlocked.Exchange(ref _session, null);
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _lifetime.Dispose();
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>The API of the current connection.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">The provider was never connected.</exception>
    internal YandexDiskApi Api
    {
        get
        {
            ThrowIfDisposed();
            return Volatile.Read(ref _api) ?? throw NotConnected();
        }
    }

    /// <summary>The entry check of every member: not disposed, not cancelled before anything happened.</summary>
    internal void Enter(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

    private static InvalidOperationException NotConnected() =>
        new("The Yandex Disk provider is not connected; call ConnectAsync first.");

    private static ProviderLimits Limits(long? maxFileSize) => ProviderLimits.Default with
    {
        MaxFileSize = maxFileSize,
        MaxConcurrency = MaxConcurrency,
        MaxListPageSize = MaxListPageSize,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    private static AccountInfo? ToAccount(YandexUser? user)
    {
        string? name = user?.DisplayName is { Length: > 0 } display ? display : user?.Login;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new AccountInfo { Id = string.IsNullOrEmpty(user!.Uid) ? null : user.Uid, DisplayName = name.Trim() };
    }

    /// <summary>Checks a new name against the store's rules, and the path it gives against the path limit.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.InvalidName"/>.</exception>
    internal static void CheckName(string name, string parentPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        if (YandexPath.ToDisplay(parentPath).Length + 1 + name.Length > MaxPathLength)
        {
            throw StorageException.InvalidName(name, NameProblem.TooLong.ToString());
        }
    }

    /// <summary>Turns a resource of the disk into an item.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.Transient"/> for a resource without a usable path or type.</exception>
    internal static StorageItem ToItem(YandexResource resource, YandexOperationKind operation)
    {
        string path = YandexPath.Normalize(resource.Path) ?? throw YandexErrors.Malformed(operation);
        if (resource.Type is not ("dir" or "file") || !path.StartsWith(YandexPath.DiskRoot, StringComparison.Ordinal))
        {
            throw YandexErrors.Malformed(operation);
        }

        bool folder = resource.IsFolder;
        bool root = path == YandexPath.DiskRoot;
        IReadOnlyList<ContentHash> hashes = folder ? [] : Hashes(resource);
        string? contentVersion = folder ? null : (resource.Sha256 is { } sha && IsHex(sha, 64) ? "sha256:" + sha.ToLowerInvariant()
            : resource.Md5 is { } md5 && IsHex(md5, 32) ? "md5:" + md5.ToLowerInvariant() : null);

        return new StorageItem
        {
            Id = new ItemId(path),
            ParentId = root ? null : new ItemId(YandexPath.Parent(path)),
            Name = root ? string.Empty : (resource.Name is { Length: > 0 } name ? name : YandexPath.Name(path)),
            Kind = folder ? ItemKind.Folder : ItemKind.File,
            Size = folder ? null : resource.Size,
            ModifiedUtc = resource.Modified?.ToUniversalTime(),
            CreatedUtc = resource.Created?.ToUniversalTime(),
            Version = Version(resource, folder),
            ContentVersion = contentVersion,
            Hashes = hashes,
            MimeType = folder ? null : resource.MimeType,
            Flags = (resource.PublicUrl is { Length: > 0 } ? ItemFlags.Shared : ItemFlags.None)
                | (!folder && resource.Preview is { Length: > 0 } ? ItemFlags.HasThumbnail : ItemFlags.None),
        };
    }

    private static string? Version(YandexResource resource, bool folder)
    {
        if (resource.Revision is { } revision)
        {
            return "r" + revision.ToString(CultureInfo.InvariantCulture);
        }

        // Without the revision counter: what changes with every change the listing can see.
        string modified = resource.Modified?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "-";
        return folder
            ? "m" + modified
            : string.Create(CultureInfo.InvariantCulture, $"m{modified}:{resource.Size}:{resource.Sha256 ?? resource.Md5}");
    }

    private static IReadOnlyList<ContentHash> Hashes(YandexResource resource)
    {
        var hashes = new List<ContentHash>(2);
        if (resource.Sha256 is { } sha && IsHex(sha, 64))
        {
            hashes.Add(new ContentHash(HashAlgorithms.Sha256, sha.ToLowerInvariant()));
        }

        if (resource.Md5 is { } md5 && IsHex(md5, 32))
        {
            hashes.Add(new ContentHash(HashAlgorithms.Md5, md5.ToLowerInvariant()));
        }

        return hashes;
    }

    private static bool IsHex(string value, int length) => value.Length == length && value.All(char.IsAsciiHexDigit);
}
