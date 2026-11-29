using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Features;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

/// <summary>
/// The storage provider of OpenDrive accounts, through the service's REST API v1: the account's whole tree
/// from the root folder, files and folders addressed by the service's ids (stable across rename and move),
/// sign-in with user name and password plus the two-step verification code where the account has one.
/// </summary>
/// <remarks>
/// <para>
/// Every member is safe for concurrent use; one pooled HTTP client serves all of them, so the parallel ranged
/// reads of the file system reuse connections. The provider does not retry on its own, except where the
/// protocol asks for it: a session the service forgot is replaced by a new sign-in once and the call repeated,
/// an upload chunk the service refuses as too large is sent again in the size the service names, and a chunk
/// the service already has is skipped.
/// </para>
/// <para>
/// Features: the trash (list, restore, delete for good, empty), the versions of files when the account keeps
/// them (list, download, delete - the version history has no roll-back, as the checklist row states), share
/// links (the item's public access and its expiring link) and thumbnails.
/// </para>
/// </remarks>
internal sealed partial class OpenDriveStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly OpenDriveEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private OpenDriveTransport? _transport;
    private OpenDriveAuthenticator? _authenticator;
    private OpenDriveApi? _api;
    private OpenDriveTrash? _trash;
    private OpenDriveRevisions? _revisions;
    private OpenDriveShareLinks? _links;
    private OpenDriveThumbnails? _thumbnails;
    private ProviderInfo _info;
    private int _chunkLimit;
    private int _disposed;

    public OpenDriveStorageProvider(ProviderContext context, OpenDriveEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        _context = context;
        _endpoints = endpoints;
        _logger = context.CreateLogger(OpenDriveConstants.LogCategory);
        _clock = context.Clock;
        _info = BuildInfo(context.Descriptor.TypicalCapabilities, maxFileSize: null);
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock of the provider.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The API of the current connection.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal OpenDriveApi Api
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return Volatile.Read(ref _api) ?? throw new InvalidOperationException("The OpenDrive provider is not connected; call ConnectAsync first.");
        }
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
            OpenDriveSettings settings = OpenDriveSettings.Resolve(_context);
            _transport ??= OpenDriveTransport.Create(settings);
            _authenticator ??= new OpenDriveAuthenticator(_transport, _endpoints, settings, _context.Secrets, _context.Prompt, _clock, _logger);
            var api = new OpenDriveApi(new OpenDriveClient(_transport, _endpoints, _authenticator, _logger));

            OdSession session = await _authenticator.SignInAsync(useSaved: true, cancellationToken).ConfigureAwait(false);
            OdUser user = await api.UserInfoAsync(cancellationToken).ConfigureAwait(false);
            int versions = Math.Max(session.VersionsKept, user.VersionsKept);

            ProviderCapabilities capabilities = OpenDriveConstants.BaseCapabilities;
            if (versions > 0)
            {
                capabilities |= ProviderCapabilities.Revisions;
            }

            long? maxFileSize = user.MaxFileSize is > 0 and < long.MaxValue >> 20 ? user.MaxFileSize.Value << 20 : null;
            Volatile.Write(ref _trash, new OpenDriveTrash(this));
            Volatile.Write(ref _revisions, versions > 0 ? new OpenDriveRevisions(this) : null);
            Volatile.Write(ref _links, new OpenDriveShareLinks(this));
            Volatile.Write(ref _thumbnails, new OpenDriveThumbnails(this));
            Volatile.Write(ref _info, BuildInfo(capabilities, maxFileSize));
            Volatile.Write(ref _api, api);
            OpenDriveLog.Connected(_logger, _authenticator.Persisted, versions);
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
        if (Volatile.Read(ref _api) is null || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        return typeof(TFeature) switch
        {
            Type type when type == typeof(ITrashOperations) => Volatile.Read(ref _trash) as TFeature,
            Type type when type == typeof(IRevisionOperations) => Volatile.Read(ref _revisions) as TFeature,
            Type type when type == typeof(IShareLinkOperations) => Volatile.Read(ref _links) as TFeature,
            Type type when type == typeof(IThumbnailSource) => Volatile.Read(ref _thumbnails) as TFeature,
            _ => null,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Asks the service whether the session still exists (a forced refresh always asks; otherwise only when
    /// the session has not answered for a while) and signs in again when it does not.
    /// </remarks>
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _api) is null || _authenticator is not { } authenticator)
        {
            return;
        }

        await authenticator.KeepAliveAsync(force, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        OdUser user = await Api.UserInfoAsync(cancellationToken).ConfigureAwait(false);
        return ToAccount(user, _authenticator?.Current);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>StorageUsed</c> is in bytes (API guide 13.1). The guide gives no unit for <c>MaxStorage</c>; it is
    /// read as mebibytes, as the service's other clients read it.
    /// </remarks>
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        OdUser user = await Api.UserInfoAsync(cancellationToken).ConfigureAwait(false);
        long? total = user.MaxStorage is > 0 and < long.MaxValue >> 20 ? user.MaxStorage.Value << 20 : null;
        long? used = user.StorageUsed is >= 0 ? user.StorageUsed : null;
        long? free = total is { } capacity && used is { } inUse ? Math.Max(0, capacity - inUse) : null;
        return new SpaceInfo(total, used, free);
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
            if (_authenticator is { } authenticator)
            {
                using var limit = new CancellationTokenSource(OpenDriveConstants.CleanupTimeout);
                await authenticator.SignOutAsync(limit.Token).ConfigureAwait(false);
                authenticator.Dispose();
            }

            if (Interlocked.Exchange(ref _api, null) is not null)
            {
                OpenDriveLog.Disconnected(_logger);
            }

            _transport?.Dispose();
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    /// <summary>The account for display.</summary>
    internal static AccountInfo ToAccount(OdUser user, OdSession? session)
    {
        string? email = user.Email ?? (user.UserName is { } name && name.Contains('@', StringComparison.Ordinal) ? name : null);
        string? fullName = string.Join(' ', new[] { user.FirstName, user.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        string display = email ?? user.UserName ?? session?.UserName ?? (fullName.Length > 0 ? fullName : null) ?? user.UserId ?? "OpenDrive";
        return new AccountInfo
        {
            Id = user.UserId ?? session?.UserId,
            DisplayName = display,
            Email = email,
            Organization = user.AccountType == 2 ? user.CompanyName : null,
        };
    }

    // ------------------------------------------------------------------------------------------------------
    // Info and limits

    /// <summary>The chunk size for an upload of an account with the given upload speed limit (bytes per second, 0 for none).</summary>
    internal int ChunkSizeFor(long speedLimit)
    {
        long size = OpenDriveConstants.DefaultChunkSize;
        if (speedLimit > 0)
        {
            // Each chunk request must finish within 900 seconds including the delay the limit adds (API guide 12.5).
            long bySpeed = speedLimit * OpenDriveConstants.ChunkRequestSeconds * 8 / 10;
            bySpeed = bySpeed / OpenDriveConstants.ChunkAlignment * OpenDriveConstants.ChunkAlignment;
            size = Math.Min(size, Math.Max(OpenDriveConstants.MinChunkSize, bySpeed));
        }

        int learned = Volatile.Read(ref _chunkLimit);
        if (learned > 0)
        {
            size = Math.Min(size, learned);
        }

        return (int)Math.Max(1, size);
    }

    /// <summary>Remembers the largest chunk the service accepts, for the rest of the connection.</summary>
    internal void LearnChunkLimit(int limit)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _chunkLimit);
            if (current != 0 && current <= limit)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _chunkLimit, limit, current) != current);
    }

    private ProviderInfo BuildInfo(ProviderCapabilities capabilities, long? maxFileSize) => new()
    {
        Family = OpenDriveConstants.Family,
        StorageKey = _context.StorageKey,
        Capabilities = capabilities,
        Limits = new ProviderLimits
        {
            MaxFileSize = maxFileSize,
            MaxSimpleUploadSize = null,
            MinPartSize = 1,
            MaxPartSize = null,
            PreferredPartSize = OpenDriveConstants.DefaultChunkSize,
            PartAlignment = 1,
            MaxParts = null,
            MaxParallelParts = 1,
            UploadSessionLifetime = OpenDriveConstants.UploadIdleLifetime,
            MaxListPageSize = OpenDriveConstants.ListPageSize,
            MaxConcurrency = OpenDriveConstants.MaxConcurrency,
            TimestampResolution = TimeSpan.FromSeconds(1),
        },
        Names = OpenDriveConstants.Names,
        ChangeDetection = ChangeDetectionHints.Default,
        ContentHashAlgorithms = [HashAlgorithms.Md5],
        ServerDescription = "OpenDrive REST API v1",
    };
}
