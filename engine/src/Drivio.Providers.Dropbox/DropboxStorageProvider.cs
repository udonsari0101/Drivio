using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Dropbox.Api;
using Drivio.Providers.Dropbox.Features;
using Drivio.Providers.OAuth;

namespace Drivio.Providers.Dropbox;

/// <summary>
/// The storage provider of Dropbox: a personal account, the member folder of a team member, or - for the
/// team entry of the catalogue - the team space with the team folders next to the member folder (the root
/// namespace of the account, addressed through <c>Dropbox-API-Path-Root</c>).
/// </summary>
/// <remarks>
/// <para>
/// Items are addressed by their lower-case path (<see cref="DropboxPaths"/>). The provider is safe for
/// concurrent use; one connection pool serves calls and downloads, so the parallel ranged reads of the file
/// system reuse connections.
/// </para>
/// <para>
/// The service creates missing parent folders on every write. The contract wants a missing parent reported,
/// so the provider checks a parent it has not seen recently before writing into it
/// (<see cref="DropboxConstants.KnownFolderLifetime"/>).
/// </para>
/// </remarks>
internal sealed partial class DropboxStorageProvider : IStorageProvider
{
    private const int MaxKnownFolders = 20_000;

    private readonly ProviderContext _context;
    private readonly DropboxEndpoints _endpoints;
    private readonly DropboxTuning _tuning;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private DropboxApi? _api;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _knownFolders = new(StringComparer.Ordinal);
    private readonly DropboxChangeFeed _changes;
    private ProviderInfo _info;
    private DropboxAccount? _account;
    private DropboxFeatures? _features;
    private int _disposed;

    public DropboxStorageProvider(ProviderContext context, DropboxEndpoints endpoints, DropboxTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(tuning);
        _context = context;
        _endpoints = endpoints;
        _tuning = tuning;
        _logger = context.CreateLogger(DropboxConstants.LogCategory);
        _clock = context.Clock;
        _changes = new DropboxChangeFeed(this);
        _info = new ProviderInfo
        {
            Family = DropboxConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(),
            Names = DropboxPaths.Names,
            ChangeDetection = Hints,
            ContentHashAlgorithms = [DropboxConstants.HashAlgorithm],
        };
    }

    /// <summary>The change-detection recommendation: the cursor feed is cheap and has long poll.</summary>
    private static ChangeDetectionHints Hints { get; } = new()
    {
        MinInterval = TimeSpan.FromSeconds(2),
        MaxInterval = TimeSpan.FromMinutes(5),
        LongPollTimeout = TimeSpan.FromSeconds(90),
    };

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public IChangeFeed? Changes => Info.Can(ProviderCapabilities.ChangeFeed) ? _changes : null;

    /// <summary>The API of the connection, for the provider and its feature objects; exists after the first connect.</summary>
    internal DropboxApi Api => Volatile.Read(ref _api) ?? throw new InvalidOperationException("The Dropbox provider is not connected; call ConnectAsync first.");

    /// <summary>The logger, for the feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock, for the feature objects.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The transfer sizes.</summary>
    internal DropboxTuning Tuning => _tuning;

    /// <summary>The account of the last successful connect.</summary>
    internal DropboxAccount? Account => Volatile.Read(ref _account);

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            // Built at the first connect, not by the factory: a proxy the HTTP stack cannot use is reported here.
            DropboxApi api = Volatile.Read(ref _api) ?? CreateApi();
            OAuthToken token = await api.Session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            JsonElement document = await api.CallAsync("users/get_current_account", null, "Reading the account", null, cancellationToken).ConfigureAwait(false);
            DropboxAccount account = DropboxAccount.Read(document);
            bool teamSpace = UsesTeamSpace(account.Root);
            api.PathRoot = teamSpace ? PathRootFor(account.Root.RootNamespaceId) : null;

            DropboxScopes scopes = DropboxScopes.From(token.Scope);
            ProviderInfo info = BuildInfo(account, teamSpace, scopes);
            var features = new DropboxFeatures(this, info, account, scopes);
            Volatile.Write(ref _account, account);
            Volatile.Write(ref _features, features);
            Volatile.Write(ref _info, info);
            DropboxLog.Connected(_logger, teamSpace ? "team space" : "member space", account.AccountType, account.IsTeamMember, info.Can(ProviderCapabilities.Write));
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(DropboxItems.Root);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement usage = await Api.CallAsync("users/get_space_usage", null, "Reading the space usage", null, cancellationToken).ConfigureAwait(false);
        return ReadSpace(usage, UsesTeamSpace(Account?.Root));
    }

    /// <inheritdoc />
    public async Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        RequireConnected();
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement document = await Api.CallAsync("users/get_current_account", null, "Reading the account", null, cancellationToken).ConfigureAwait(false);
        return DropboxAccount.Read(document).ToAccountInfo();
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return Volatile.Read(ref _api) is { } api ? api.Session.RefreshSessionAsync(force, cancellationToken) : Task.CompletedTask;
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature =>
        Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _features) is { } features ? features.Get<TFeature>() : null;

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
            if (Interlocked.Exchange(ref _api, null) is { } api)
            {
                await api.DisposeAsync().ConfigureAwait(false);
            }

            if (Volatile.Read(ref _features) is not null)
            {
                DropboxLog.Disconnected(_logger);
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // State

    /// <summary>Fails when the provider was disposed.</summary>
    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Fails when the provider was disposed or never connected.</summary>
    internal void RequireConnected()
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _features) is null)
        {
            throw new InvalidOperationException("The Dropbox provider is not connected; call ConnectAsync first.");
        }
    }

    /// <summary>Fails with <see cref="StorageErrorKind.ReadOnly"/> when the connection may not change anything.</summary>
    internal void RequireWritable()
    {
        RequireConnected();
        if (!Info.Can(ProviderCapabilities.Write))
        {
            throw StorageException.ReadOnly("the sign-in of this drive does not include the permission to change files");
        }
    }

    /// <summary>Whether the drive mounts the team space: the team entry of the catalogue and an account that has one.</summary>
    private bool UsesTeamSpace(DropboxRoot? root) =>
        root is { HasTeamSpace: true }
        && string.Equals(_context.Preset.GetValue(PresetKeys.TeamSpace), "true", StringComparison.OrdinalIgnoreCase);

    private static string PathRootFor(string rootNamespaceId) =>
        System.Text.Encoding.UTF8.GetString(DropboxJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString(".tag", "root");
            writer.WriteString("root", rootNamespaceId);
            writer.WriteEndObject();
        }));

    /// <summary>The service rejected the root namespace: follow the root it reports now (an account moved to a team space, or left one).</summary>
    private async Task<bool> OnRootRejectedAsync(JsonElement? reported, CancellationToken cancellationToken)
    {
        DropboxRoot? root = DropboxRoot.Read(reported);
        if (root is null)
        {
            JsonElement document = await Api.CallAsync("users/get_current_account", null, "Reading the account", null, cancellationToken).ConfigureAwait(false);
            root = DropboxAccount.Read(document).Root;
        }

        if (Volatile.Read(ref _account) is { } account)
        {
            Volatile.Write(ref _account, account with { Root = root });
        }

        Api.PathRoot = UsesTeamSpace(root) ? PathRootFor(root.RootNamespaceId) : null;
        return true;
    }

    private DropboxApi CreateApi()
    {
        var api = new DropboxApi(_context, _endpoints, _logger) { RootRejected = OnRootRejectedAsync };
        Volatile.Write(ref _api, api);
        return api;
    }

    // ------------------------------------------------------------------------------------------------------
    // Known folders

    /// <summary>Remembers that a folder exists.</summary>
    internal void RememberFolder(string pathLower)
    {
        if (pathLower.Length == 0)
        {
            return;
        }

        if (_knownFolders.Count >= MaxKnownFolders)
        {
            _knownFolders.Clear();
        }

        _knownFolders[pathLower] = _clock.GetTimestamp();
    }

    /// <summary>Forgets a path and everything below it (deleted or moved).</summary>
    internal void ForgetFolders(string path)
    {
        if (path.Length == 0)
        {
            _knownFolders.Clear();
            return;
        }

        foreach (string key in _knownFolders.Keys)
        {
            if (DropboxPaths.IsSameOrBelow(path, key))
            {
                _knownFolders.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Remembers the folders of a listing or result.</summary>
    internal void Observe(StorageItem item)
    {
        if (item.IsFolder)
        {
            RememberFolder(DropboxPaths.ToApi(item.Id));
        }

        if (item.ParentId is { } parent)
        {
            RememberFolder(DropboxPaths.ToApi(parent));
        }
    }

    /// <summary>
    /// Makes sure a folder exists before something is written into it: the service would create it instead
    /// of failing. Folders seen within <see cref="DropboxConstants.KnownFolderLifetime"/> count as existing.
    /// </summary>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/> or <see cref="StorageErrorKind.WrongItemType"/>.</exception>
    internal async Task EnsureFolderAsync(ItemId folder, CancellationToken cancellationToken)
    {
        string path = DropboxPaths.ToApi(folder);
        if (path.Length == 0)
        {
            return;
        }

        if (_knownFolders.TryGetValue(path, out long seen) && _clock.GetElapsedTime(seen) < DropboxConstants.KnownFolderLifetime)
        {
            return;
        }

        StorageItem? item = await GetMetadataAsync(path, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            DropboxLog.ParentMissing(_logger, path);
            throw StorageException.NotFound(folder);
        }

        if (!item.IsFolder)
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }
    }

    // ------------------------------------------------------------------------------------------------------
    // Info

    private ProviderInfo BuildInfo(DropboxAccount account, bool teamSpace, DropboxScopes scopes)
    {
        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.RealFolders
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.ContentHash
            | ProviderCapabilities.SpaceInfo
            | ProviderCapabilities.AccountInfo
            | ProviderCapabilities.Revisions
            | ProviderCapabilities.Thumbnails
            | ProviderCapabilities.NativeDocuments
            | ProviderCapabilities.ChangeFeed
            | ProviderCapabilities.ChangeLongPoll;

        if (scopes.CanWrite)
        {
            capabilities |= ProviderCapabilities.Write
                | ProviderCapabilities.AtomicFileMove
                | ProviderCapabilities.AtomicFolderMove
                | ProviderCapabilities.ServerSideCopy
                | ProviderCapabilities.ServerSideFolderCopy
                | ProviderCapabilities.RecursiveDelete
                | ProviderCapabilities.UploadUnknownLength
                | ProviderCapabilities.UploadSessions
                | ProviderCapabilities.ResumableUpload
                | ProviderCapabilities.PersistentUploadSession
                | ProviderCapabilities.ConditionalWrite
                | ProviderCapabilities.ModifiedTimeOnUpload
                | ProviderCapabilities.Trash
                | ProviderCapabilities.BulkOperations;

            // Deleting past the deleted-files area is a feature of team accounts.
            if (account.IsTeamMember && scopes.CanPermanentlyDelete)
            {
                capabilities |= ProviderCapabilities.PermanentDelete;
            }
        }

        if (scopes.CanReadSharing)
        {
            capabilities |= ProviderCapabilities.ShareLinks;
        }

        return new ProviderInfo
        {
            Family = DropboxConstants.Family,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities,
            Limits = BuildLimits(),
            Names = DropboxPaths.Names,
            ChangeDetection = Hints,
            ContentHashAlgorithms = [DropboxConstants.HashAlgorithm],
            ServerDescription = teamSpace ? "Dropbox HTTP API v2, team space" : account.IsTeamMember ? "Dropbox HTTP API v2, member folder" : "Dropbox HTTP API v2",
        };
    }

    private ProviderLimits BuildLimits() => new()
    {
        MaxFileSize = DropboxConstants.MaxFileSize,
        MaxSimpleUploadSize = _tuning.MaxRequestBody,
        MinPartSize = 1,
        MaxPartSize = _tuning.MaxRequestBody,
        PreferredPartSize = Math.Min(_tuning.PreferredPartSize, _tuning.MaxRequestBody),
        PartAlignment = 1,
        MaxParts = null,
        MaxParallelParts = 1,
        UploadSessionLifetime = DropboxConstants.UploadSessionLifetime,
        MaxListPageSize = DropboxConstants.MaxListLimit,
        MaxConcurrency = DropboxConstants.MaxConcurrency,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    private static SpaceInfo ReadSpace(JsonElement usage, bool teamSpace)
    {
        long? used = DropboxJson.Int64(usage, "used");
        if (DropboxJson.Child(usage, "allocation") is not { } allocation)
        {
            return new SpaceInfo(null, used, null);
        }

        switch (DropboxJson.Tag(allocation))
        {
            case "individual":
            {
                long? total = DropboxJson.Int64(allocation, "allocated");
                return new SpaceInfo(total, used, Free(total, used));
            }

            case "team":
            {
                long? teamTotal = DropboxJson.Int64(allocation, "allocated");
                long? teamUsed = DropboxJson.Int64(allocation, "used");
                long? memberLimit = DropboxJson.Int64(allocation, "user_within_team_space_allocated");
                if (!teamSpace && memberLimit is > 0)
                {
                    // The member has a limit of their own inside the team's space.
                    long? memberUsed = DropboxJson.Int64(allocation, "user_within_team_space_used_cached") ?? used;
                    long? free = Free(memberLimit, memberUsed);
                    if (Free(teamTotal, teamUsed) is { } teamFree && free is { } own)
                    {
                        free = Math.Min(own, teamFree);
                    }

                    return new SpaceInfo(memberLimit, memberUsed, free);
                }

                return new SpaceInfo(teamTotal, teamUsed ?? used, Free(teamTotal, teamUsed ?? used));
            }

            default:
                return new SpaceInfo(null, used, null);
        }
    }

    private static long? Free(long? total, long? used) =>
        total is { } t && used is { } u ? Math.Max(0, t - u) : null;
}

/// <summary>What the token of a drive may do, from the scopes the service granted (all, when it did not say).</summary>
internal sealed record DropboxScopes(bool CanWrite, bool CanReadSharing, bool CanWriteSharing, bool CanPermanentlyDelete)
{
    /// <summary>Reads the granted scopes; a token without scope list is a token of an app with full access.</summary>
    public static DropboxScopes From(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return new DropboxScopes(true, true, true, true);
        }

        var granted = new HashSet<string>(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        return new DropboxScopes(
            granted.Contains(DropboxConstants.WriteScope),
            granted.Contains("sharing.read") || granted.Contains("sharing.write"),
            granted.Contains("sharing.write"),
            granted.Contains("files.permanent_delete"));
    }
}
