using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Swift.Http;
using Drivio.Providers.Swift.Keystone;
using Drivio.Providers.Swift.Protocol;

namespace Drivio.Providers.Swift;

/// <summary>
/// The storage provider of OpenStack Swift object stores signed in through Keystone v2 (NHN Cloud): one
/// container as a tree of folders, where folders are name prefixes kept alive by zero-byte marker objects
/// when empty, and large files are static large objects whose segments live in the container's
/// <c>_segments</c> companion.
/// </summary>
/// <remarks>
/// <para>
/// Handles are paths (see <see cref="SwiftPaths"/>), so they do not survive a move. Every member is safe for
/// concurrent use; one pooled HTTP client serves all of them, so the parallel ranged reads of the file system
/// reuse connections.
/// </para>
/// <para>
/// The provider does not retry on its own, except where the protocol asks for it: a token the store rejects
/// is renewed once and the request repeated, and a sign-in that fails for a passing reason is tried once
/// more (section 15).
/// </para>
/// </remarks>
internal sealed partial class SwiftStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private SwiftTransport? _transport;
    private SwiftAuthenticator? _authenticator;
    private SwiftSession? _session;
    private SwiftBulkOperations? _bulk;
    private ProviderInfo _info;
    private int _disposed;

    public SwiftStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(SwiftConstants.LogCategory);
        _clock = context.Clock;
        _info = new ProviderInfo
        {
            Family = SwiftConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(SwiftServerInfo.Unknown, SwiftConstants.DefaultSegmentSize, SwiftConstants.DefaultParallelParts),
            Names = NameRules.Default with
            {
                MaxLength = SwiftConstants.DefaultMaxObjectNameBytes,
                MaxUtf8Bytes = SwiftConstants.DefaultMaxObjectNameBytes,
                MaxPathLength = SwiftConstants.DefaultMaxObjectNameBytes,
            },
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.Md5],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock of the provider.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The session of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal SwiftSession RequireSession()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _session) ?? throw new InvalidOperationException("The Swift provider is not connected; call ConnectAsync first.");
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
            SwiftSettings settings = SwiftSettings.Resolve(_context, requireContainer: true);
            _transport ??= SwiftTransport.Create(settings);
            _authenticator ??= new SwiftAuthenticator(_transport, settings, _clock, _logger);

            KeystoneToken token = await _authenticator.SignInAsync(cancellationToken).ConfigureAwait(false);
            SwiftEndpoint endpoint = await ResolveEndpointAsync(settings, token, cancellationToken).ConfigureAwait(false);
            SwiftServerInfo info = await ReadServerInfoAsync(_transport, endpoint, _logger, cancellationToken).ConfigureAwait(false);
            var session = new SwiftSession(_transport, _authenticator, settings, endpoint, info, _logger);
            ProviderInfo providerInfo = BuildInfo(session);

            Volatile.Write(ref _bulk, new SwiftBulkOperations(this));
            Volatile.Write(ref _info, providerInfo);
            Volatile.Write(ref _session, session);
            SwiftLog.Connected(
                _logger,
                settings.StorageKey,
                endpoint.Host,
                endpoint.Region.Length == 0 ? "-" : endpoint.Region,
                session.Container,
                info.StaticLargeObjects ? "static" : "none",
                info.BulkDelete switch { true => "yes", false => "no", null => "untried" });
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
        if (Volatile.Read(ref _session) is null)
        {
            return null;
        }

        return typeof(TFeature) == typeof(IBulkOperations) ? Volatile.Read(ref _bulk) as TFeature : null;
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        SwiftAuthenticator? authenticator = _authenticator;
        if (authenticator is null || Volatile.Read(ref _session) is null)
        {
            return;
        }

        if (force)
        {
            await authenticator.SignInAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await authenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        SwiftSession session = RequireSession();
        cancellationToken.ThrowIfCancellationRequested();
        KeystoneToken? token = _authenticator?.Current;
        string name = token?.UserName ?? session.Settings.UserName;
        return Task.FromResult<AccountInfo?>(new AccountInfo
        {
            Id = token?.UserId,
            DisplayName = name,
            Email = name.Contains('@', StringComparison.Ordinal) ? name : null,
            Organization = token?.TenantName ?? token?.TenantId,
        });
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
            SwiftSession? session = Interlocked.Exchange(ref _session, null);
            if (session is not null)
            {
                SwiftLog.Disconnected(_logger, session.Endpoint.Host);
            }

            _authenticator?.Dispose();
            _transport?.Dispose();
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------
    // Connect

    /// <summary>
    /// Chooses the object-store endpoint of the service catalogue: the region stored with the drive, the only
    /// object store, or - with several regions and none stored - the region whose store has the container.
    /// </summary>
    private async Task<SwiftEndpoint> ResolveEndpointAsync(SwiftSettings settings, KeystoneToken token, CancellationToken cancellationToken)
    {
        IReadOnlyList<SwiftEndpoint> stores = token.ObjectStores;
        if (stores.Count == 0)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "The service catalogue of the account offers no object store.");
        }

        SwiftEndpoint? stored = null;
        if (settings.Region is { } region)
        {
            stored = stores.FirstOrDefault(store => string.Equals(store.Region, region, StringComparison.OrdinalIgnoreCase));
            if (stored is null)
            {
                SwiftLog.StoredRegionUnknown(_logger, region);
            }
        }

        if (stored is null && stores.Count == 1)
        {
            stored = stores[0];
        }

        if (stored is not null)
        {
            if (await ContainerExistsAsync(settings, stored, cancellationToken).ConfigureAwait(false))
            {
                Learn(settings, stored);
                return stored;
            }

            if (stores.Count == 1)
            {
                throw ContainerMissing(settings);
            }
        }

        // Several regions and the container's region unknown (or the container left the stored region):
        // every other region is asked, in catalogue order.
        SwiftEndpoint[] candidates = [.. stores.Where(store => store != stored)];
        var found = new bool[candidates.Length];
        var failures = new Exception?[candidates.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, candidates.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (index, cancel) =>
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(SwiftConstants.RegionProbeTimeout);
                try
                {
                    found[index] = await ContainerExistsAsync(settings, candidates[index], limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failures[index] = exception;
                    SwiftLog.RegionProbeFailed(_logger, candidates[index].Region, exception);
                }
                catch (StorageException exception) when (!exception.Kind.RequiresUserAction())
                {
                    failures[index] = exception;
                    SwiftLog.RegionProbeFailed(_logger, candidates[index].Region, exception);
                }
            }).ConfigureAwait(false);

        for (int index = 0; index < candidates.Length; index++)
        {
            if (found[index])
            {
                SwiftLog.RegionDiscovered(_logger, candidates[index].Region);
                Learn(settings, candidates[index]);
                return candidates[index];
            }
        }

        Exception? failure = failures.FirstOrDefault(exception => exception is not null);
        if (failure is not null && failures.All(exception => exception is not null))
        {
            throw failure as StorageException ?? StorageException.Timeout("Looking for the container", failure);
        }

        throw ContainerMissing(settings);
    }

    private async Task<bool> ContainerExistsAsync(SwiftSettings settings, SwiftEndpoint endpoint, CancellationToken cancellationToken)
    {
        var probe = new SwiftSession(_transport!, _authenticator!, settings, endpoint, SwiftServerInfo.Unknown, _logger);
        int status = await probe.SendAndCloseAsync(
            new SwiftRequest
            {
                Method = HttpMethod.Head,
                Path = SwiftPaths.ContainerPath(probe.Container),
                Operation = "Reading the container",
                ErrorContext = SwiftErrorContext.Container,
                Accept = [404],
            },
            cancellationToken).ConfigureAwait(false);
        return status != 404;
    }

    private void Learn(SwiftSettings settings, SwiftEndpoint endpoint)
    {
        if (endpoint.Region.Length > 0 && !string.Equals(settings.Region, endpoint.Region, StringComparison.Ordinal))
        {
            _context.Remember(FieldKeys.Region, endpoint.Region);
        }
    }

    private static StorageException ContainerMissing(SwiftSettings settings) =>
        new(StorageErrorKind.NotFound, $"The container '{settings.Container}' does not exist in any region of the account.")
        {
            SettingKey = FieldKeys.Container,
        };

    /// <summary>
    /// Reads the cluster's discovery document (<c>/info</c> next to the <c>v1</c> path of the storage URL);
    /// the documented defaults when the cluster publishes none.
    /// </summary>
    internal static async Task<SwiftServerInfo> ReadServerInfoAsync(SwiftTransport transport, SwiftEndpoint endpoint, ILogger logger, CancellationToken cancellationToken)
    {
        Uri address = InfoUri(endpoint.StorageUrl);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SwiftConstants.InfoTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.ParseAdd("application/json");
            using HttpResponseMessage response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                SwiftLog.InfoUnavailable(logger, null);
                return SwiftServerInfo.Unknown;
            }

            string json = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            return SwiftServerInfo.Parse(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            SwiftLog.InfoUnavailable(logger, exception);
            return SwiftServerInfo.Unknown;
        }
    }

    /// <summary>The address of the discovery document of a storage URL.</summary>
    internal static Uri InfoUri(Uri storageUrl)
    {
        string path = storageUrl.AbsolutePath;
        int version = path.LastIndexOf("/v1/", StringComparison.OrdinalIgnoreCase);
        if (version < 0 && path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            version = path.Length - 3;
        }

        string basePath = version < 0 ? "/" : path[..(version + 1)];
        return new Uri(storageUrl.GetLeftPart(UriPartial.Authority) + basePath + "info");
    }

    // ------------------------------------------------------------------------------------------------------
    // Info

    private ProviderInfo BuildInfo(SwiftSession session)
    {
        SwiftServerInfo info = session.Info;
        ProviderCapabilities capabilities =
            ProviderCapabilities.RangedRead
            | ProviderCapabilities.Write
            | ProviderCapabilities.CaseSensitiveNames
            | ProviderCapabilities.EmptyFiles
            | ProviderCapabilities.PermanentDelete
            | ProviderCapabilities.ServerSideCopy
            | ProviderCapabilities.ServerSideFolderCopy
            | ProviderCapabilities.ContentHash
            | ProviderCapabilities.UploadUnknownLength
            | ProviderCapabilities.ModifiedTimeOnUpload
            | ProviderCapabilities.SetModifiedTime
            | ProviderCapabilities.SpaceInfo
            | ProviderCapabilities.AccountInfo
            | ProviderCapabilities.BulkOperations

            // A kept modification time lives in the object's metadata (X-Object-Meta-Mtime), which a HEAD
            // returns and a container listing does not: listings carry the server's last_modified.
            | ProviderCapabilities.ModifiedTimeNotInListings;

        if (info.StaticLargeObjects)
        {
            capabilities |= ProviderCapabilities.UploadSessions
                | ProviderCapabilities.ResumableUpload
                | ProviderCapabilities.PersistentUploadSession
                | ProviderCapabilities.ParallelParts;
        }

        return new ProviderInfo
        {
            Family = SwiftConstants.Family,
            StorageKey = session.Settings.StorageKey,
            Capabilities = capabilities,
            Limits = BuildLimits(info, session.Settings.SegmentSize, session.Settings.ParallelParts),
            Names = session.Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = [HashAlgorithms.Md5],
            ServerDescription = string.Create(
                CultureInfo.InvariantCulture,
                $"OpenStack Swift at {session.Endpoint.Host}{(session.Endpoint.Region.Length == 0 ? string.Empty : " (region " + session.Endpoint.Region + ")")}"),
        };
    }

    private static ProviderLimits BuildLimits(SwiftServerInfo info, long segmentSize, int parallelParts)
    {
        long maxSegment = info.MaxFileSize;
        long minSegment = Math.Max(1, info.MinSegmentSize);
        bool large = info.StaticLargeObjects;
        return new ProviderLimits
        {
            MaxFileSize = large ? SaturatingMultiply(maxSegment, info.MaxManifestSegments) : info.MaxFileSize,
            MaxSimpleUploadSize = info.MaxFileSize,
            MinPartSize = large ? minSegment : 1,
            MaxPartSize = maxSegment,
            PreferredPartSize = large ? Math.Clamp(segmentSize, minSegment, maxSegment) : null,
            PartAlignment = 1,
            MaxParts = large ? info.MaxManifestSegments : null,
            MaxParallelParts = large ? Math.Clamp(parallelParts, 1, SwiftConstants.MaxParallelParts) : 1,
            UploadSessionLifetime = null,
            MaxListPageSize = Math.Max(1, info.ListingLimit),
            MaxConcurrency = SwiftConstants.MaxConcurrency,
            TimestampResolution = TimeSpan.FromSeconds(1),
        };
    }

    private static long SaturatingMultiply(long value, long factor) => value > long.MaxValue / Math.Max(1, factor) ? long.MaxValue : value * factor;

    private static StorageItem RootItem() => StorageItem.Folder(SwiftPaths.RootId, string.Empty);

    private DateTimeOffset Now() => SwiftMetadata.TruncateToSeconds(_clock.GetUtcNow());
}
