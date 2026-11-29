using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>Which part of the account a connection shows.</summary>
internal enum DriveRootKind
{
    /// <summary>The account's own drive ("My Drive").</summary>
    MyDrive = 0,

    /// <summary>The synthetic folder of everything shared with the account.</summary>
    SharedWithMe = 1,

    /// <summary>The synthetic folder with one folder per shared drive.</summary>
    SharedDrives = 2,

    /// <summary>One folder (a picked folder, a pasted link, a computer, or one shared drive).</summary>
    Folder = 3,
}

/// <summary>The root of a connection.</summary>
/// <param name="Kind">What the root is.</param>
/// <param name="Id">Its handle.</param>
/// <param name="FileId">The Drive id of a real root folder; <c>null</c> for the synthetic roots.</param>
/// <param name="DriveId">The shared drive the root lies in; <c>null</c> for My Drive and the synthetic roots.</param>
/// <param name="Description">What the root is, for the log: never a name or an id.</param>
internal sealed record DriveRoot(DriveRootKind Kind, ItemId Id, string? FileId, string? DriveId, string Description);

/// <summary>What one successful connect established.</summary>
internal sealed record DriveConnection(DriveRoot Root, DriveExportCatalog Exports, bool Business, bool ReadOnlyScope, string? AccountEmail);

/// <summary>
/// The Google Drive provider: Drive API v3 over the OAuth session of <see cref="Drivio.Providers.OAuth"/>.
/// One instance is one connection of one drive; it mounts My Drive, the items shared with the account, the
/// shared drives (each as a top-level folder), or one folder. Items are addressed by their stable Drive ids
/// (see <see cref="DriveHandle"/>); names may repeat within a folder.
/// </summary>
internal sealed partial class GoogleDriveStorageProvider : IStorageProvider
{
    /// <summary>
    /// What every connection reports (read-only credentials drop <see cref="ProviderCapabilities.Write"/>).
    /// <see cref="ProviderCapabilities.RecursiveDelete"/>: Drive trashes or deletes a folder together with
    /// everything below it in one call (files.update with trashed, files.delete).
    /// </summary>
    internal const ProviderCapabilities Capabilities =
        ProviderCapabilities.RangedRead | ProviderCapabilities.Write | ProviderCapabilities.RealFolders
        | ProviderCapabilities.AtomicFileMove | ProviderCapabilities.AtomicFolderMove | ProviderCapabilities.EmptyFiles
        | ProviderCapabilities.PermanentDelete | ProviderCapabilities.CaseSensitiveNames | ProviderCapabilities.DuplicateNames
        | ProviderCapabilities.ServerSideCopy | ProviderCapabilities.UploadSessions | ProviderCapabilities.ResumableUpload
        | ProviderCapabilities.PersistentUploadSession | ProviderCapabilities.SetModifiedTime | ProviderCapabilities.ModifiedTimeOnUpload
        | ProviderCapabilities.ContentHash | ProviderCapabilities.SpaceInfo | ProviderCapabilities.AccountInfo
        | ProviderCapabilities.Trash | ProviderCapabilities.Revisions | ProviderCapabilities.ShareLinks | ProviderCapabilities.WebLinks
        | ProviderCapabilities.Thumbnails | ProviderCapabilities.NativeDocuments | ProviderCapabilities.CustomCommands
        | ProviderCapabilities.ChangeFeed | ProviderCapabilities.StableIds | ProviderCapabilities.RecursiveDelete;

    /// <summary>The digests Drive reports for binary files.</summary>
    internal static readonly IReadOnlyList<string> HashAlgorithmNames = [HashAlgorithms.Md5, HashAlgorithms.Sha1, HashAlgorithms.Sha256];

    private const string FullScope = "https://www.googleapis.com/auth/drive";

    private readonly ProviderContext _context;
    private readonly GoogleDriveEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly DriveApi? _api;
    private readonly StorageException? _createFailure;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _deleted = new(StringComparer.Ordinal);
    private readonly GoogleDriveChangeFeed _changes;
    private readonly GoogleDriveTrash _trash;
    private readonly GoogleDriveRevisions _revisions;
    private readonly GoogleDriveShareLinks _shareLinks;
    private readonly GoogleDriveThumbnails _thumbnails;
    private readonly GoogleDriveCommands _commands;
    private volatile ProviderInfo _info;
    private volatile DriveConnection? _connection;
    private int _disposed;

    public GoogleDriveStorageProvider(ProviderContext context, GoogleDriveEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        _context = context;
        _endpoints = endpoints;
        _logger = context.CreateLogger(ProviderFamilies.GoogleDrive);
        try
        {
            _api = DriveApi.Create(context, endpoints);
        }
        catch (StorageException exception)
        {
            // Creating a provider performs no validation; the problem is reported by ConnectAsync.
            _createFailure = exception;
        }

        // Before connect: the family's typical profile (the catalogue's), as IStorageProvider.Info says.
        _info = BuildInfo(context, null, readOnlyScope: false) with { Capabilities = context.Descriptor.TypicalCapabilities };
        _changes = new GoogleDriveChangeFeed(this);
        _trash = new GoogleDriveTrash(this);
        _revisions = new GoogleDriveRevisions(this);
        _shareLinks = new GoogleDriveShareLinks(this);
        _thumbnails = new GoogleDriveThumbnails(this);
        _commands = new GoogleDriveCommands(this);
    }

    /// <inheritdoc />
    public ProviderInfo Info => _info;

    /// <inheritdoc />
    public IChangeFeed? Changes => _changes;

    internal ProviderContext Context => _context;

    internal GoogleDriveEndpoints Endpoints => _endpoints;

    internal ILogger Logger => _logger;

    /// <summary>The API client; valid after a successful connect.</summary>
    internal DriveApi Api
    {
        get
        {
            ThrowIfDisposed();
            return _api ?? throw CopyOf(_createFailure!);
        }
    }

    /// <summary>The state of the connection; throws when <see cref="ConnectAsync"/> has not succeeded.</summary>
    internal DriveConnection Connection
    {
        get
        {
            ThrowIfDisposed();
            return _connection ?? throw new InvalidOperationException("The provider is not connected; call ConnectAsync first.");
        }
    }

    internal DriveRoot Root => Connection.Root;

    /// <summary>The state of the connection, or <c>null</c> before the first successful connect.</summary>
    internal DriveConnection? ConnectionOrNull => _connection;

    internal DriveExportCatalog Exports => _connection?.Exports ?? DriveExportCatalog.Default;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (_createFailure is not null)
        {
            throw CopyOf(_createFailure);
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            OAuthToken token = await _api!.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            DriveAbout about = await _api.GetAboutAsync(cancellationToken).ConfigureAwait(false);
            DriveRoot root = await ResolveRootAsync(cancellationToken).ConfigureAwait(false);

            bool business = string.Equals(_context.Preset.GetValue(PresetKeys.AccountType), "business", StringComparison.Ordinal);
            bool readOnlyScope = IsReadOnlyScope(token.Scope);
            _connection = new DriveConnection(root, new DriveExportCatalog(about.ExportFormats), business, readOnlyScope, about.User?.EmailAddress);
            _info = BuildInfo(_context, about, readOnlyScope);

            if ((about.User?.EmailAddress ?? about.User?.DisplayName) is { Length: > 0 } accountName)
            {
                _context.Remember(FieldKeys.AccountName, accountName);
            }

            GoogleDriveLog.Connected(_logger, _context.StorageKey, root.Description, business ? "business" : "personal", readOnlyScope);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        DriveRoot root = connection.Root;
        if (root.FileId is null)
        {
            return VirtualRootItem(root);
        }

        DriveFile? file = await Api.TryGetFileAsync(root.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the drive is rooted at no longer exists.") { ItemId = root.Id };
        }

        return RootItem(file);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        DriveAbout about = await Api.GetAboutAsync(cancellationToken).ConfigureAwait(false);
        if (about.StorageQuota is not { } quota)
        {
            return SpaceInfo.Unknown;
        }

        long? free = quota.Limit is { } limit && quota.Usage is { } used ? Math.Max(0, limit - used) : null;
        return new SpaceInfo(quota.Limit, quota.Usage, free, quota.UsageInDriveTrash);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        DriveAbout about = await Api.GetAboutAsync(cancellationToken).ConfigureAwait(false);
        return ToAccount(about.User, connection.Business);
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return _api is null ? Task.CompletedTask : _api.Session.RefreshSessionAsync(force, cancellationToken);
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        Type type = typeof(TFeature);
        object? feature =
            type == typeof(ITrashOperations) ? _trash
            : type == typeof(IRevisionOperations) ? _revisions
            : type == typeof(IShareLinkOperations) ? _shareLinks
            : type == typeof(IThumbnailSource) ? _thumbnails
            : type == typeof(ICustomCommands) ? _commands
            : null;
        return feature as TFeature;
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
            if (_api is not null)
            {
                await _api.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
        if (_connection is not null)
        {
            GoogleDriveLog.Disconnected(_logger, _context.StorageKey);
        }
    }

    // ------------------------------------------------------------------------------------------ helpers

    internal static AccountInfo? ToAccount(DriveUser? user, bool business)
    {
        if (user is null || (user.DisplayName is null && user.EmailAddress is null))
        {
            return null;
        }

        string? email = user.EmailAddress;
        int at = email?.IndexOf('@', StringComparison.Ordinal) ?? -1;
        string? organization = business && email is not null && at > 0 ? email[(at + 1)..] : null;
        return new AccountInfo
        {
            Id = user.PermissionId,
            DisplayName = email ?? user.DisplayName!,
            Email = email,
            Organization = organization,
        };
    }

    internal static bool IsReadOnlyScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return false;
        }

        string[] scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return !scopes.Contains(FullScope, StringComparer.Ordinal)
            && !scopes.Contains(FullScope + ".file", StringComparer.Ordinal)
            && scopes.Any(candidate => candidate.StartsWith(FullScope + ".readonly", StringComparison.Ordinal));
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Records that this connection deleted or trashed a file, so that its content is no longer served.</summary>
    internal void MarkDeleted(string fileId) => _deleted[fileId] = 0;

    /// <summary>Forgets a deletion (a restore or new content).</summary>
    internal void MarkAlive(string fileId) => _deleted.TryRemove(fileId, out _);

    internal bool IsDeleted(string fileId) => _deleted.ContainsKey(fileId);

    /// <summary>Maps a file resource of this connection: shared drives under the synthetic root get it as parent.</summary>
    internal StorageItem Map(DriveFile file, ItemId? parent = null)
    {
        if (!file.IsTrashed && file.Id is { } id && !_deleted.IsEmpty)
        {
            // Seen alive again (restored elsewhere): its content is served again.
            MarkAlive(id);
        }

        DriveConnection? connection = _connection;
        if (connection is not null)
        {
            DriveRoot root = connection.Root;
            if (root.FileId is not null && string.Equals(file.Id, root.FileId, StringComparison.Ordinal))
            {
                return RootItem(file);
            }

            if (parent is null && root.Kind == DriveRootKind.SharedDrives && file.DriveId is not null
                && string.Equals(file.Id, file.DriveId, StringComparison.Ordinal))
            {
                parent = DriveHandle.SharedDrivesRoot;
            }
        }

        return DriveItemMapper.ToItem(file, parent, Exports);
    }

    internal StorageItem RootItem(DriveFile file) => DriveItemMapper.ToItem(file, null, Exports) with { ParentId = null, Id = DriveHandle.ForFile(file.Id!) };

    internal static StorageItem VirtualRootItem(DriveRoot root) => new()
    {
        Id = root.Id,
        Name = string.Empty,
        Kind = ItemKind.Folder,
        Flags = root.Kind == DriveRootKind.SharedWithMe ? ItemFlags.SharedWithMe : ItemFlags.Shared,
        Permissions = ItemPermissions.Read | ItemPermissions.ListChildren,
        MimeType = DriveMimeTypes.Folder,
    };

    private static StorageException CopyOf(StorageException exception) =>
        new(exception.Kind, exception.Message, exception)
        {
            SettingKey = exception.SettingKey,
            ProviderCode = exception.ProviderCode,
            ProviderMessage = exception.ProviderMessage,
        };

    private static ProviderInfo BuildInfo(ProviderContext context, DriveAbout? about, bool readOnlyScope)
    {
        ProviderCapabilities capabilities = Capabilities;
        if (readOnlyScope)
        {
            capabilities &= ~ProviderCapabilities.Write;
        }

        return new ProviderInfo
        {
            Family = ProviderFamilies.GoogleDrive,
            StorageKey = context.StorageKey,
            Capabilities = capabilities,
            ContentHashAlgorithms = HashAlgorithmNames,
            Limits = new ProviderLimits
            {
                MaxFileSize = about?.MaxUploadSize is > 0 and long max ? max : DriveLimits.MaxFileSize,
                MaxSimpleUploadSize = DriveLimits.SimpleUploadLimit,
                MinPartSize = DriveLimits.ChunkAlignment,
                PartAlignment = DriveLimits.ChunkAlignment,
                PreferredPartSize = DriveLimits.PreferredChunkSize,
                MaxParallelParts = 1,
                UploadSessionLifetime = DriveLimits.UploadSessionLifetime,
                MaxListPageSize = DriveLimits.MaxPageSize,
                MaxConcurrency = DriveLimits.MaxConcurrency,
                TimestampResolution = TimeSpan.FromMilliseconds(1),
            },
            Names = NameRules.Default,
            ChangeDetection = new ChangeDetectionHints
            {
                MinInterval = TimeSpan.FromSeconds(5),
                MaxInterval = TimeSpan.FromMinutes(2),
                CheckOnFolderOpen = false,
                BackgroundRefresh = true,
            },
        };
    }

    /// <summary>
    /// Finds the part of the account the drive mounts: the fixed sub-kind of a legacy entry, else the location
    /// choice, and for "folder" the picked folder (also for computers and pasted links).
    /// </summary>
    private async Task<DriveRoot> ResolveRootAsync(CancellationToken cancellationToken)
    {
        DriveLocation location = DriveLocation.Resolve(_context);
        if (location.Folder is { } folder)
        {
            return await ResolveFolderRootAsync(folder, cancellationToken).ConfigureAwait(false);
        }

        if (location.SharedDriveId is { } driveId)
        {
            return await ResolveFolderRootAsync(new RemoteFolderLink { Id = driveId, Name = string.Empty, ContainerId = driveId, Source = SubKindKeys.SharedDrives }, cancellationToken).ConfigureAwait(false);
        }

        switch (location.SubKind)
        {
            case SubKindKeys.MyDrive:
                DriveFile root = await _api!.GetFileAsync("root", DriveFields.File, cancellationToken).ConfigureAwait(false);
                _api.RememberDrive(root.Id!, null);
                return new DriveRoot(DriveRootKind.MyDrive, DriveHandle.ForFile(root.Id!), root.Id, null, "my drive");
            case SubKindKeys.SharedWithMe:
                return new DriveRoot(DriveRootKind.SharedWithMe, DriveHandle.SharedWithMeRoot, null, null, "shared with me");
            case SubKindKeys.SharedDrives:
                return new DriveRoot(DriveRootKind.SharedDrives, DriveHandle.SharedDrivesRoot, null, null, "shared drives");
            default:
                throw StorageException.InvalidConfiguration(FieldKeys.Location, "the location is not one this storage offers");
        }
    }

    private async Task<DriveRoot> ResolveFolderRootAsync(RemoteFolderLink folder, CancellationToken cancellationToken)
    {
        if (!DriveHandle.IsValidFileId(folder.Id))
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Folder, "the folder reference is not a Drive folder id");
        }

        if (DriveLinks.TryGetResourceKey(folder.WebUrl) is { } key)
        {
            _api!.AddResourceKey(folder.Id, key);
        }

        DriveFile? file = await _api!.TryGetFileAsync(folder.Id, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null || file.IsTrashed)
        {
            throw new StorageException(StorageErrorKind.NotFound, "The folder the drive is rooted at does not exist or cannot be opened with this account.")
            {
                ItemId = DriveHandle.ForFile(folder.Id),
                SettingKey = FieldKeys.Folder,
            };
        }

        if (file.IsShortcut && file.ShortcutDetails is { TargetId: { } target, TargetMimeType: DriveMimeTypes.Folder })
        {
            file = await _api.TryGetFileAsync(target, DriveFields.File, cancellationToken).ConfigureAwait(false)
                ?? throw new StorageException(StorageErrorKind.NotFound, "The shortcut the drive is rooted at points to a folder that no longer exists.") { SettingKey = FieldKeys.Folder };
        }

        if (!file.IsFolder)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Folder, "the item is not a folder");
        }

        string description = file.DriveId is not null && string.Equals(file.Id, file.DriveId, StringComparison.Ordinal)
            ? "one shared drive"
            : "a folder (" + (folder.Source ?? "link") + ")";
        return new DriveRoot(DriveRootKind.Folder, DriveHandle.ForFile(file.Id!), file.Id, file.DriveId, description);
    }
}

/// <summary>The part of the account a drive's settings name.</summary>
/// <param name="SubKind">The sub-kind key.</param>
/// <param name="Folder">The folder to mount, for folder locations.</param>
/// <param name="SharedDriveId">One shared drive picked through <see cref="GoogleDriveFieldKeys.SharedDrive"/>.</param>
internal sealed record DriveLocation(string SubKind, RemoteFolderLink? Folder, string? SharedDriveId)
{
    public static DriveLocation Resolve(ProviderContext context)
    {
        ProviderDescriptor descriptor = context.Descriptor;
        if (context.Preset.GetValue(PresetKeys.FixedSubKind) is { Length: > 0 } fixedSubKind)
        {
            // Legacy kinds have no form fields; a folder stored with such a drive still names its root.
            RemoteFolderLink? legacyFolder = descriptor.GetField(FieldKeys.Folder) is null ? context.GetFolder(FieldKeys.Folder) : null;
            return new DriveLocation(fixedSubKind, legacyFolder, SharedDrive(context, fixedSubKind));
        }

        string? location = context.GetString(FieldKeys.Location);
        if (string.Equals(location, ChoiceValues.LocationFolder, StringComparison.Ordinal))
        {
            RemoteFolderLink folder = context.GetFolder(FieldKeys.Folder) ?? throw StorageException.MissingSetting(FieldKeys.Folder);
            return new DriveLocation(folder.Source ?? SubKindKeys.SharedLink, folder, null);
        }

        string subKind = location ?? descriptor.DefaultSubKind?.Key ?? SubKindKeys.MyDrive;
        if (descriptor.SubKinds.Count > 0 && descriptor.GetSubKind(subKind) is null)
        {
            throw StorageException.InvalidConfiguration(FieldKeys.Location, "the location is not one this storage offers");
        }

        if (subKind is SubKindKeys.Computers or SubKindKeys.SharedLink)
        {
            // Reached only through a pasted link: the folder field names the folder.
            RemoteFolderLink folder = context.GetFolder(FieldKeys.Folder) ?? throw StorageException.MissingSetting(FieldKeys.Folder);
            return new DriveLocation(subKind, folder, null);
        }

        return new DriveLocation(subKind, null, SharedDrive(context, subKind));
    }

    private static string? SharedDrive(ProviderContext context, string subKind) =>
        string.Equals(subKind, SubKindKeys.SharedDrives, StringComparison.Ordinal) && context.GetString(GoogleDriveFieldKeys.SharedDrive) is { } driveId
            ? driveId
            : null;
}
