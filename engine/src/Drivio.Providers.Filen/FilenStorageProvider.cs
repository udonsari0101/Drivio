using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Filen.Api;
using Drivio.Providers.Filen.Crypto;
using Drivio.Providers.OAuth.Http;
using C = Drivio.Core.Storage.ProviderCapabilities;

namespace Drivio.Providers.Filen;

/// <summary>
/// The Filen provider: the Filen API v3 with client-side encryption, signed in with e-mail address, password
/// and an optional two-factor code.
/// </summary>
/// <remarks>
/// <para>
/// <b>Addressing.</b> Items are addressed by uuid (<see cref="FilenHandle"/>); a uuid survives rename and move.
/// The drive's root is the account's base folder. Names, sizes and times live only in encrypted metadata, so
/// every listing and lookup is decrypted here; the service finds an item by name only through a hash of the
/// lower-cased name, which makes names case-insensitive.
/// </para>
/// <para>
/// <b>Content.</b> A file is uploaded as encrypted 1 MiB chunks to an ingest host and becomes visible with
/// <c>/v3/upload/done</c>; new content always gets a new uuid, and the file it replaces becomes an earlier
/// version on the service (where the service keeps versions) or is moved to the trash. Reads download the
/// chunks that cover the requested range from an egest host and decrypt them.
/// </para>
/// <para>
/// <b>Deletion.</b> The ordinary delete moves to the service's trash; permanent delete bypasses it. The trash can
/// be listed, restored from, purged item by item and emptied (<see cref="ITrashOperations"/>); versions can be
/// listed and read, and earlier versions can be restored or permanently deleted (<see cref="IRevisionOperations"/>).
/// </para>
/// <para>
/// Thread-safe for concurrent calls on all members. Every request runs on the pooled connections of the shared
/// provider HTTP pipeline (the drive's proxy and time limits, <c>Retry-After</c>); nothing blocks a thread on I/O.
/// </para>
/// </remarks>
internal sealed partial class FilenStorageProvider : IStorageProvider
{
    /// <summary>Largest page of a listing (the service delivers a folder in one answer; pages are cut locally).</summary>
    internal const int MaxListPageSize = 1000;

    /// <summary>Simultaneous requests the provider wants from its callers.</summary>
    internal const int MaxConcurrency = 8;

    /// <summary>Chunks one one-shot upload keeps in flight.</summary>
    internal const int UploadChunksInFlight = 4;

    /// <summary>Parts of one upload session that may be sent at once.</summary>
    internal const int MaxParallelParts = 4;

    /// <summary>Above this a caller uses an upload session (parallel parts, retry of single parts).</summary>
    internal const long MaxSimpleUploadSize = 32L << 20;

    /// <summary>The part size the provider recommends: eight chunks.</summary>
    internal const long PreferredPartSize = 8L * FilenCrypto.ChunkSize;

    /// <summary>What a connected provider offers.</summary>
    internal const C ConnectedCapabilities = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove
        | C.EmptyFiles | C.PermanentDelete | C.RecursiveDelete | C.UploadSessions | C.ResumableUpload | C.ParallelParts
        | C.ModifiedTimeOnUpload | C.SetModifiedTime | C.SetCreatedTime | C.SpaceInfo | C.AccountInfo | C.StableIds
        | C.ClientSideEncryption | C.Trash | C.Revisions;

    /// <summary>The limits of every connection.</summary>
    internal static readonly ProviderLimits Limits = ProviderLimits.Default with
    {
        MaxConcurrency = MaxConcurrency,
        MaxListPageSize = MaxListPageSize,
        TimestampResolution = TimeSpan.FromMilliseconds(1),
        MinPartSize = FilenCrypto.ChunkSize,
        PartAlignment = FilenCrypto.ChunkSize,
        PreferredPartSize = PreferredPartSize,
        MaxParallelParts = MaxParallelParts,
        MaxSimpleUploadSize = MaxSimpleUploadSize,
    };

    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly StorageException? _setupFailure;
    private readonly HttpClient? _http;
    private readonly FilenApi? _api;
    private readonly FilenTrash _trash;
    private readonly FilenRevisions _revisions;

    private Connection? _connection;
    private ProviderInfo _info;
    private int _disposed;

    public FilenStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(FilenLog.Category);
        _info = new ProviderInfo
        {
            Family = ProviderFamilies.Filen,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = Limits,
        };

        try
        {
            // No I/O: the endpoints and the HTTP pipeline are only built here. A setting that keeps them from being
            // built surfaces in ConnectAsync, as the factory contract asks.
            FilenEndpoints endpoints = FilenEndpoints.For(context);
            _http = ProviderHttp.CreateClient(context);
            _api = new FilenApi(_http, endpoints, _logger, context.Clock);
            LoadPendingShareOut();
        }
        catch (StorageException exception)
        {
            _setupFailure = exception;
            _http?.Dispose();
            _http = null;
        }

        _trash = new FilenTrash(this);
        _revisions = new FilenRevisions(this);
    }

    /// <summary>What a connected provider knows about its connection.</summary>
    /// <param name="Session">The signed-in session (keys, root).</param>
    /// <param name="Account">The signed-in account.</param>
    internal sealed record Connection(FilenSession Session, AccountInfo Account)
    {
        /// <summary>The account's keys.</summary>
        public FilenKeyring Keyring => Session.Keyring;

        /// <summary>The uuid of the drive's root.</summary>
        public string Root => Session.BaseFolder;
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The provider's logger.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The drive's clock.</summary>
    internal TimeProvider Clock => _context.Clock;

    /// <summary>Whether this drive was configured to reject writes.</summary>
    internal bool IsReadOnly => _context.ReadOnly;

    /// <summary>The wire protocol (after a successful construction).</summary>
    internal FilenApi Api => _api ?? throw _setupFailure!;

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        ProviderInfo info = Info;
        if (typeof(TFeature) == typeof(ITrashOperations))
        {
            return info.Can(C.Trash) ? _trash as TFeature : null;
        }

        if (typeof(TFeature) == typeof(IRevisionOperations))
        {
            return info.Can(C.Revisions) ? _revisions as TFeature : null;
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
            FilenApi api = Api;
            string? previousApiKey = api.ApiKey;
            string email = _context.GetRequired(FieldKeys.UserName);
            try
            {
                FilenSession? session = FilenSignIn.Load(_context.Secrets);
                if (session is not null && !string.Equals(session.Email, email, StringComparison.OrdinalIgnoreCase))
                {
                    // Keep the former account's stored session if recovery rejects this account.
                    session = null;
                }

                UserInfoResponse? user = null;
                string origin = "stored session";
                if (session is not null)
                {
                    api.ApiKey = session.ApiKey;
                    try
                    {
                        user = await GetUserAsync(api, cancellationToken).ConfigureAwait(false);
                    }
                    catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired)
                    {
                        FilenLog.SessionRefused(_logger, exception.Kind);
                        FilenSignIn.Clear(_context.Secrets);
                        api.ApiKey = null;
                        session = null;
                    }
                }

                bool newSignIn = session is null;
                if (newSignIn)
                {
                    origin = "new sign-in";
                    string password = _context.GetSecret(FieldKeys.Password)
                        ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, "No password is stored for the Filen account.") { SettingKey = FieldKeys.Password };
                    session = await FilenSignIn.SignInAsync(api, email, password, _context.Prompt, _logger, cancellationToken).ConfigureAwait(false);
                    user = await GetUserAsync(api, cancellationToken).ConfigureAwait(false);
                }

                if (user!.Id <= 0 || string.IsNullOrWhiteSpace(user.Email))
                {
                    throw new StorageException(StorageErrorKind.Integrity,
                        "The service did not confirm the account identity required for safe share recovery.");
                }

                AccountInfo account = ToAccount(user, session!);
                var connection = new Connection(session!, account);
                await RecoverPendingShareOutAsync(connection, cancellationToken).ConfigureAwait(false);
                if (newSignIn)
                {
                    FilenSignIn.Save(_context.Secrets, session!);
                }

                Volatile.Write(ref _info, Info with
                {
                    Capabilities = ConnectedCapabilities,
                    Limits = Limits,
                    ServerDescription = "Filen API v3 (" + api.Endpoints.Gateway.Current.Host + ", authentication version "
                        + session!.Keyring.AuthVersion.ToString(CultureInfo.InvariantCulture) + ")",
                });
                _sharedEntries.Clear();
                Volatile.Write(ref _connection, connection);
                _context.Remember(FieldKeys.AccountName, account.DisplayName);
                FilenLog.Connected(_logger, session!.Keyring.AuthVersion, origin);
            }
            catch
            {
                api.ApiKey = previousApiKey;
                throw;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>An API key of the service does not expire; a forced refresh checks that it is still accepted.</remarks>
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (_setupFailure is not null)
        {
            throw _setupFailure;
        }

        if (force && Volatile.Read(ref _connection) is not null)
        {
            await GetUserAsync(Api, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The session stays valid on the service and stored with the drive, so that the next connection needs
    /// neither the password derivation nor a second factor; nothing is signed out.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // The connect gate is left to the collector: a connect that is still running releases it.
            _http?.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------------------------------ account and space

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        UserInfoResponse user = await GetUserAsync(Api, cancellationToken).ConfigureAwait(false);
        long? total = user.MaxStorage > 0 ? user.MaxStorage : null;
        long used = Math.Max(0, user.StorageUsed);
        return new SpaceInfo(total, used, total is { } max ? Math.Max(0, max - used) : null);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        Connection connection = Enter(cancellationToken);
        return Task.FromResult<AccountInfo?>(connection.Account);
    }

    internal static Task<UserInfoResponse> GetUserAsync(FilenApi api, CancellationToken cancellationToken) =>
        api.GetAsync("/v3/user/info", FilenJsonContext.Default.UserInfoResponse, cancellationToken);

    internal static AccountInfo ToAccount(UserInfoResponse user, FilenSession session)
    {
        string email = string.IsNullOrWhiteSpace(user.Email) ? session.Email : user.Email.Trim();
        long id = user.Id != 0 ? user.Id : session.UserId;
        return new AccountInfo
        {
            Id = id != 0 ? id.ToString(CultureInfo.InvariantCulture) : null,
            DisplayName = email,
            Email = email,
        };
    }

    // ------------------------------------------------------------------------------------------ shared helpers

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>
    /// The entry check of every member after connect: not disposed, not cancelled before anything happened,
    /// connected.
    /// </summary>
    internal Connection Enter(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Volatile.Read(ref _connection)
            ?? throw new InvalidOperationException("The Filen provider is not connected; call ConnectAsync first.");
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

    /// <summary>The uuid of a folder handle; a file handle fails as a wrong item type.</summary>
    internal static string RequireFolder(ItemId id, string parameterName)
    {
        (string uuid, bool isFolder) = FilenHandle.Parse(id, parameterName);
        return isFolder ? uuid : throw StorageException.WrongItemType(id, ItemKind.Folder);
    }
}
