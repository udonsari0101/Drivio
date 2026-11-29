using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage;

/// <summary>
/// What the Blob and the File provider share: settings, the HTTP client with Shared Key signing, the connect
/// gate, the provider info, account information and disposal.
/// </summary>
/// <remarks>
/// The client is created at the first successful settings resolution and reused by every later connect: the
/// settings of a provider instance never change, so a reconnect only probes the service again. Every member
/// is safe for concurrent use.
/// </remarks>
internal abstract class AzureStorageProviderBase : IStorageProvider
{
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private AzureClient? _client;
    private AzurePaths? _paths;
    private ProviderInfo _info;
    private int _connected;
    private int _disposed;

    protected AzureStorageProviderBase(ProviderContext context, AzureTestHooks? hooks, AzureServiceKind kind)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
        Hooks = hooks;
        Kind = kind;
        Logger = context.CreateLogger(AzureConstants.LogCategory);
        Clock = context.Clock;
        _info = new ProviderInfo
        {
            Family = AzureConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = BuildLimits(),
            Names = new AzurePaths(null, kind).Names,
            ChangeDetection = ChangeDetectionHints.Default,
            ContentHashAlgorithms = context.Descriptor.TypicalCapabilities.HasFlag(ProviderCapabilities.ContentHash) ? [HashAlgorithms.Md5] : [],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The service the provider mounts.</summary>
    public AzureServiceKind Kind { get; }

    internal ProviderContext Context { get; }

    internal AzureTestHooks? Hooks { get; }

    internal ILogger Logger { get; }

    internal TimeProvider Clock { get; }

    /// <summary>The handles of the connection.</summary>
    internal AzurePaths Paths => Volatile.Read(ref _paths) ?? throw new InvalidOperationException("The provider is not connected.");

    /// <summary>Requests sent so far, for tests.</summary>
    internal long RequestCount => Volatile.Read(ref _client)?.RequestCount ?? 0;

    /// <summary>The client of a connected provider.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal AzureClient RequireClient()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _connected) == 0)
        {
            throw new InvalidOperationException("The Azure Storage provider is not connected; call ConnectAsync first.");
        }

        return Volatile.Read(ref _client)!;
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            AzureClient? client = Volatile.Read(ref _client);
            if (client is null)
            {
                AzureSettings settings = AzureSettings.Resolve(Context);
                if (settings.Kind != Kind)
                {
                    throw StorageException.InvalidConfiguration(FieldKeys.AzureKind, "the storage type changed after the provider was created");
                }

                client = new AzureClient(settings, Hooks, Logger, Clock);
                Volatile.Write(ref _paths, new AzurePaths(settings.Container, settings.Kind));
                Volatile.Write(ref _client, client);
            }

            ProviderInfo info = await ProbeAsync(client, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _info, info);
            Volatile.Write(ref _connected, 1);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Verifies credentials and the configured container or share, detects what the account offers, and returns the final info.</summary>
    protected abstract Task<ProviderInfo> ProbeAsync(AzureClient client, CancellationToken cancellationToken);

    /// <summary>The limits of the service before and after connect.</summary>
    protected abstract ProviderLimits BuildLimits();

    /// <inheritdoc />
    public ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(StorageItem.Folder(AzurePaths.RootId, string.Empty));
    }

    /// <inheritdoc />
    public abstract ValueTask<StorageItem?> TryGetItemAsync(ItemId id, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask<StorageItem?> TryGetChildAsync(ItemId folder, string name, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract IAsyncEnumerable<ItemPage> ListChildrenAsync(ItemId folder, ListOptions? options, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<StorageItem> UploadAsync(UploadTarget target, Stream content, long? length, UploadOptions? options, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken);

    /// <inheritdoc />
    public virtual Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<SpaceInfo?>(null);
    }

    /// <inheritdoc />
    /// <remarks>The storage account is the account a drive signs in with: its name is shown.</remarks>
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AccountInfo?>(new AccountInfo { Id = client.Settings.Account, DisplayName = client.Settings.Account });
    }

    /// <inheritdoc />
    public Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        // An account key does not expire and there is no session to keep alive.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public virtual TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature => null;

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
            AzureClient? client = Interlocked.Exchange(ref _client, null);
            if (client is not null)
            {
                if (Volatile.Read(ref _connected) != 0)
                {
                    AzureLog.Disconnected(Logger, client.Settings.Host);
                }

                client.Dispose();
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------------------------------------------
    // Shared helpers

    /// <summary>The current time, UTC.</summary>
    protected DateTimeOffset Now() => Clock.GetUtcNow();

    /// <summary>Whether the provider was disposed.</summary>
    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Checks an ItemId argument.</summary>
    protected static void CheckId(ItemId id, string paramName) => AzurePaths.Validate(id, paramName);

    /// <summary>Runs a cleanup step that must not fail the operation it follows; a failure is logged.</summary>
    protected async Task CleanupAsync(Func<CancellationToken, Task> step)
    {
        using var limit = new CancellationTokenSource(AzureConstants.CleanupTimeout);
        try
        {
            await step(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            AzureLog.CleanupFailed(Logger, exception);
        }
    }

    /// <summary>
    /// Waits for a pending server-side copy to finish by looking at the destination's copy status, with
    /// growing pauses. Fails when the copy failed or was aborted.
    /// </summary>
    /// <param name="client">The client.</param>
    /// <param name="head">Reads the destination's properties.</param>
    /// <param name="copyId">The id of the copy to wait for.</param>
    /// <param name="item">The destination, for failures.</param>
    /// <param name="cancellationToken">Cancels waiting; the service may still finish the copy.</param>
    /// <returns>The destination's headers once the copy succeeded.</returns>
    protected async Task<AzureHeaders> WaitForCopyAsync(AzureClient client, Func<CancellationToken, Task<AzureHeaders>> head, string? copyId, ItemId item, CancellationToken cancellationToken)
    {
        TimeSpan pause = Hooks?.CopyPollFirst ?? AzureConstants.CopyPollFirst;
        while (true)
        {
            await Task.Delay(pause, Clock, cancellationToken).ConfigureAwait(false);
            AzureHeaders headers = await head(cancellationToken).ConfigureAwait(false);
            string? status = headers["x-ms-copy-status"];
            string? id = headers["x-ms-copy-id"];
            if (copyId is not null && id is not null && !string.Equals(copyId, id, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorKind.Conflict, "Another copy replaced the destination while the copy was running.") { ItemId = item };
            }

            switch (status)
            {
                case null or "success":
                    return headers;
                case "pending":
                    AzureLog.CopyPending(Logger, status, headers["x-ms-copy-progress"] ?? "?");
                    pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, AzureConstants.CopyPollMaximum.Ticks));
                    break;
                case "aborted":
                    throw new StorageException(StorageErrorKind.Conflict, "The server-side copy was aborted.") { ItemId = item, ProviderCode = "aborted" };
                default:
                    throw new StorageException(StorageErrorKind.Transient, "The server-side copy failed.")
                    {
                        ItemId = item,
                        ProviderCode = status,
                        ProviderMessage = headers["x-ms-copy-status-description"],
                    };
            }
        }
    }

    /// <summary>The info of the connection, from the service's capabilities.</summary>
    protected ProviderInfo CreateInfo(AzureClient client, ProviderCapabilities capabilities, string serviceName) => new()
    {
        Family = AzureConstants.Family,
        StorageKey = Context.StorageKey,
        Capabilities = capabilities,
        Limits = BuildLimits(),
        Names = Paths.Names,
        ChangeDetection = ChangeDetectionHints.Default,
        ContentHashAlgorithms = capabilities.HasFlag(ProviderCapabilities.ContentHash) ? [HashAlgorithms.Md5] : [],
        ServerDescription = string.IsNullOrEmpty(client.ServerHeader)
            ? $"Azure {serviceName} service at {client.Settings.Host}"
            : $"Azure {serviceName} service at {client.Settings.Host} ({client.ServerHeader})",
    };
}
