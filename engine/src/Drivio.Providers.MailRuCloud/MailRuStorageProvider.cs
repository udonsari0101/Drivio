using System.Globalization;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;
using Drivio.Providers.MailRuCloud.Auth;
using Drivio.Providers.OAuth.Http;
using C = Drivio.Core.Storage.ProviderCapabilities;

namespace Drivio.Providers.MailRuCloud;

/// <summary>
/// The Mail.ru Cloud provider: the service's web API, signed in with the account's e-mail address and password
/// (second step through the prompt channel). Items are addressed by path from the account's root.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is documented and what is inferred.</b> Mail.ru publishes no developer documentation for its cloud
/// storage. The public sources are: the host names (report 11 §4.8: <c>cloud.mail.ru</c>, <c>auth.mail.ru</c>,
/// <c>o2.mail.ru</c>), the service's help pages (application passwords for third-party programs when two-step
/// verification is on; a trash that keeps deleted items; public links; a per-file size limit on free accounts),
/// and the documentation and source of the open-source rclone client (the content digest
/// <see cref="MailRuHash"/> with its test vectors, case-insensitive names, the characters names may not contain,
/// one-second modification times, the token endpoint and the envelope and item shapes). Everything else - the
/// web sign-in sequence, the exact methods and parameters of the web API v2, its error codes, the dispatcher
/// roles and the thumbnail presets - follows the behaviour of the service's own web client and is marked
/// <i>inferred</i> in the code. Inferred behaviour never fails silently: an answer outside the expected shapes
/// becomes a <see cref="StorageException"/> with the service's code in <see cref="StorageException.ProviderCode"/>.
/// </para>
/// <para>
/// <b>Semantics.</b> Names are matched without regard to case. Renaming and moving are server-side calls (a
/// move to another folder under another name is a move followed by a rename, with a temporary name when the
/// old name is taken at the destination); files are copied on the server (folders are not: the copy of a folder
/// is not offered). Content is uploaded in one request to the upload server the dispatcher names and then added
/// to the folder by its digest; content of at most 20 bytes needs no upload at all, and content the service
/// already has is added by its digest without being sent. Deleting moves items into the trash, which can be
/// listed, restored and emptied; the service offers no way to delete an item for good on its own. Files carry
/// the service's digest. Modification times are the service's own (the web API takes none with an upload).
/// </para>
/// <para>
/// Thread-safe for concurrent calls on all members. Requests run on pooled connections of the shared provider
/// HTTP pipeline (the drive's proxy and time limits, <c>Retry-After</c>); nothing blocks a thread on I/O.
/// </para>
/// </remarks>
internal sealed partial class MailRuStorageProvider : IStorageProvider
{
    /// <summary>The native page of a listing.</summary>
    internal const int NativePageSize = 500;

    /// <summary>Largest page of a listing the provider asks for.</summary>
    internal const int MaxListPageSize = 1000;

    /// <summary>Simultaneous requests the provider wants from its callers.</summary>
    internal const int MaxConcurrency = 4;

    /// <summary>What every connection offers.</summary>
    internal const C BaseCapabilities = C.RangedRead | C.Write | C.RealFolders | C.AtomicFileMove | C.AtomicFolderMove | C.EmptyFiles
        | C.ServerSideCopy | C.RecursiveDelete | C.ContentHash | C.SpaceInfo | C.AccountInfo | C.Trash | C.ShareLinks | C.WebLinks
        | C.Thumbnails;

    /// <summary>The naming rules: no <c>" * : &lt; &gt; ? \ |</c> (rclone's documented encoding for the service), at most 255 characters (inferred).</summary>
    internal static readonly NameRules Names = new()
    {
        MaxLength = 255,
        ForbiddenChars = "\"*:<>?\\|",
    };

    private static readonly ProviderLimits DefaultLimits = ProviderLimits.Default with
    {
        MaxConcurrency = MaxConcurrency,
        MaxListPageSize = MaxListPageSize,
        TimestampResolution = TimeSpan.FromSeconds(1),
    };

    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly StorageException? _setupFailure;
    private readonly SocketsHttpHandler? _transport;
    private readonly HttpClient? _http;
    private readonly HttpClient? _uploadHttp;
    private readonly MailRuApi? _api;
    private readonly MailRuTrash _trash;
    private readonly MailRuShareLinks _links;
    private readonly MailRuThumbnails _thumbnails;

    private Connection? _connection;
    private ProviderInfo _info;
    private int _disposed;
    private int _rangeIgnoredLogged;
    private int _sessionEstablished;

    public MailRuStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(MailRuLog.Category);
        _clock = context.Clock;
        // Until a connect succeeded, the family's typical profile (the contract of ProviderInfo).
        _info = new ProviderInfo
        {
            Family = ProviderFamilies.MailRuCloud,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = DefaultLimits,
            Names = Names,
            ContentHashAlgorithms = (context.Descriptor.TypicalCapabilities & C.ContentHash) != 0 ? [HashAlgorithms.ServiceSpecific] : [],
        };

        try
        {
            // No I/O: endpoints, pipelines and the session are only built here. A setting that keeps them from
            // being built surfaces in ConnectAsync, as the factory contract asks.
            MailRuEndpoints endpoints = MailRuEndpoints.For(context);
            ProviderHttpOptions options = ProviderHttpOptions.Default with { AllowAutoRedirect = false };
            _transport = ProviderHttp.CreateTransport(context, options);
            var jar = new MailRuCookieJar();
            _http = ProviderHttp.CreateClient(context, new MailRuCookieHandler(jar, ProviderHttp.CreatePipeline(context, _transport, null, options)));
            _uploadHttp = ProviderHttp.CreateClient(
                context,
                new MailRuCookieHandler(jar, ProviderHttp.CreatePipeline(context, _transport, null, options with { RequestTimeout = Timeout.InfiniteTimeSpan })));
            MailRuSession session = CreateSession(context, _http, jar, endpoints, _logger);
            _api = new MailRuApi(_http, _uploadHttp, session, endpoints, _logger, _clock, context.Timeouts.Request, context.Prompt);
        }
        catch (StorageException exception)
        {
            _setupFailure = exception;
            _uploadHttp?.Dispose();
            _http?.Dispose();
            _transport?.Dispose();
            _uploadHttp = null;
            _http = null;
            _transport = null;
        }

        _trash = new MailRuTrash(this);
        _links = new MailRuShareLinks(this);
        _thumbnails = new MailRuThumbnails(this);
    }

    /// <summary>What a connected provider knows about its connection.</summary>
    /// <param name="Account">The signed-in account.</param>
    /// <param name="MaxFileSize">The largest file the account may store; <c>null</c> when the service did not say.</param>
    internal sealed record Connection(AccountInfo Account, long? MaxFileSize);

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The provider's logger.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The provider's clock.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>
    /// Creates the session a context asks for: a token session when the user entered the optional application
    /// registration of the service (<see cref="ApplicationKeys.MailRu"/>) with a client id - the only sign-in
    /// the service opens to application passwords - and the web session otherwise. A registration of another
    /// service, or one without a client id, is ignored: the registration is optional and never required.
    /// </summary>
    internal static MailRuSession CreateSession(ProviderContext context, HttpClient http, MailRuCookieJar jar, MailRuEndpoints endpoints, ILogger logger) =>
        UsableRegistration(context.Application) is { ClientId: { } clientId } registration
            ? new MailRuTokenSession(context, http, endpoints, logger, clientId, registration.ClientSecret)
            : new MailRuWebSession(context, http, jar, endpoints, logger);

    /// <summary>The registration when it is the service's own (<see cref="ApplicationKeys.MailRu"/>) and names a client id; <c>null</c> otherwise.</summary>
    internal static ProviderApplicationSettings? UsableRegistration(ProviderApplicationSettings? application) =>
        application is { ClientId: not null } && string.Equals(application.Key, ApplicationKeys.MailRu, StringComparison.Ordinal)
            ? application
            : null;

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        ProviderInfo info = Info;
        if (typeof(TFeature) == typeof(ITrashOperations))
        {
            return info.Can(C.Trash) ? _trash as TFeature : null;
        }

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return info.Can(C.ShareLinks) || info.Can(C.WebLinks) ? _links as TFeature : null;
        }

        if (typeof(TFeature) == typeof(IThumbnailSource))
        {
            return info.Can(C.Thumbnails) ? _thumbnails as TFeature : null;
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------ connect

    /// <inheritdoc />
    public Task ConnectAsync(CancellationToken cancellationToken) => ConnectCoreAsync(_context.Prompt, fresh: false, cancellationToken);

    /// <summary>
    /// The sign-in of <see cref="MailRuCloudProviderFactory.AuthorizeAsync"/>: signs in afresh (ignoring a stored
    /// session), stores the session and returns the account. A failure of reading the account that may pass does
    /// not undo the sign-in; the account is then named by the e-mail address it signed in with.
    /// </summary>
    internal async Task<AccountInfo> SignInAsync(IUserPrompt prompt, CancellationToken cancellationToken)
    {
        try
        {
            return await ConnectCoreAsync(prompt, fresh: true, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.IsTransient && Volatile.Read(ref _sessionEstablished) != 0 && Volatile.Read(ref _connection) is null)
        {
            MailRuLog.AccountAfterSignInFailed(_logger, exception.Kind);
            string login = _api!.Session.Account;
            return new AccountInfo { Id = login, DisplayName = login, Email = login };
        }
    }

    private async Task<AccountInfo> ConnectCoreAsync(IUserPrompt? prompt, bool fresh, CancellationToken cancellationToken)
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
            MailRuApi api = _api!;
            Volatile.Write(ref _sessionEstablished, 0);
            await api.Session.EstablishAsync(prompt, fresh, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _sessionEstablished, 1);
            MailRuUser user = await api.GetUserAsync(cancellationToken).ConfigureAwait(false);
            AccountInfo account = ToAccount(user, api.Session.Account);
            _context.Remember(FieldKeys.AccountName, account.DisplayName);

            long? limit = user.Cloud?.FileSizeLimit is > 0 ? user.Cloud.FileSizeLimit : null;
            Volatile.Write(ref _info, Info with
            {
                Capabilities = BaseCapabilities,
                Limits = DefaultLimits with { MaxFileSize = limit },
                Names = Names,
                ContentHashAlgorithms = [HashAlgorithms.ServiceSpecific],
                ServerDescription = "Mail.ru Cloud web API (" + api.Endpoints.Cloud.Host + ", " + api.Session.Kind + " session)",
            });
            Volatile.Write(ref _connection, new Connection(account, limit));
            MailRuLog.Connected(_logger, api.Endpoints.Cloud.Host, api.Session.Kind);
            return account;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = Enter(cancellationToken);
        await api.Session.RefreshAsync(force, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        (_, Connection connection) = Enter(cancellationToken);
        return Task.FromResult<AccountInfo?>(connection.Account);
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        (MailRuApi api, _) = Enter(cancellationToken);
        MailRuSpace space = await api.GetSpaceAsync(cancellationToken).ConfigureAwait(false);
        long? total = space.BytesTotal is >= 0 ? space.BytesTotal : null;
        long? used = space.BytesUsed is >= 0 ? space.BytesUsed : null;
        long? free = space.Overquota is true ? 0 : total is { } t && used is { } u ? Math.Max(0, t - u) : null;
        return new SpaceInfo(total, used, free);
    }

    /// <summary>
    /// Releases the connections. The service session is not signed out: it is stored with the drive and resumed by
    /// the next connection, which spares the user a new second-step code.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _uploadHttp?.Dispose();
            _http?.Dispose();
            _transport?.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------------------------------ shared helpers

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>The entry check of every member after connect: not disposed, not cancelled, connected.</summary>
    internal (MailRuApi Api, Connection Connection) Enter(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        Connection connection = Volatile.Read(ref _connection)
            ?? throw new InvalidOperationException("The Mail.ru Cloud provider is not connected; call ConnectAsync first.");
        return (_api!, connection);
    }

    /// <summary>Checks a name against the store's rules; throws <see cref="StorageErrorKind.InvalidName"/>.</summary>
    internal static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        NameProblem problem = Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    /// <summary>The account as the drive shows it.</summary>
    internal static AccountInfo ToAccount(MailRuUser user, string login)
    {
        string email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email.Trim() : login;
        return new AccountInfo { Id = email, DisplayName = email, Email = email };
    }

    /// <summary>The root folder of the drive.</summary>
    internal static StorageItem RootItem() => new()
    {
        Id = MailRuPath.ToId(MailRuPath.Root),
        Name = string.Empty,
        Kind = ItemKind.Folder,
    };

    /// <summary>Whether a document describes a folder.</summary>
    internal static bool IsFolder(MailRuItem item) =>
        string.Equals(item.Kind ?? item.Type, "folder", StringComparison.OrdinalIgnoreCase)
        || string.Equals(item.Type, "folder", StringComparison.OrdinalIgnoreCase);

    /// <summary>The item of a document. <paramref name="fallbackPath"/> is used when the document carries no usable path.</summary>
    internal StorageItem ToItem(MailRuItem item, string fallbackPath)
    {
        string path = MailRuPath.Normalize(item.Home) ?? fallbackPath;
        bool folder = IsFolder(item);
        string? hash = folder || !MailRuHash.IsValid(item.Hash) ? null : item.Hash!.ToLowerInvariant();
        long? size = folder ? null : item.Size is >= 0 ? item.Size : null;
        ItemFlags flags = ItemFlags.None;
        if (!string.IsNullOrEmpty(item.Weblink))
        {
            flags |= ItemFlags.Shared;
        }

        if (string.Equals(item.VirusScan, "fail", StringComparison.OrdinalIgnoreCase))
        {
            flags |= ItemFlags.Restricted;
        }

        return new StorageItem
        {
            Id = MailRuPath.ToId(path),
            ParentId = MailRuPath.Parent(path) is { } parent ? MailRuPath.ToId(parent) : null,
            Name = MailRuPath.Name(path),
            Kind = folder ? ItemKind.Folder : ItemKind.File,
            Size = size,
            ModifiedUtc = folder ? null : FromSeconds(item.Mtime),
            Version = hash is null ? null : string.Create(CultureInfo.InvariantCulture, $"{hash}:{size}"),
            Hashes = hash is null ? [] : [new ContentHash(HashAlgorithms.ServiceSpecific, hash)],
            Flags = flags,
            WebUrl = _api?.Endpoints.WebAddress(path),
            ChildCount = folder && item.Count is { } count ? (int)Math.Min(int.MaxValue, (count.Folders ?? 0) + (count.Files ?? 0)) : null,
        };
    }

    /// <summary>A time in Unix seconds; <c>null</c> when missing or out of range.</summary>
    internal static DateTimeOffset? FromSeconds(long? seconds) =>
        seconds is { } value && value > 0 && value <= 253_402_300_799L ? DateTimeOffset.FromUnixTimeSeconds(value) : null;

    /// <summary>Logs, once per connection, that a content server ignored a byte range.</summary>
    private void NoteRangeIgnored()
    {
        if (Interlocked.Exchange(ref _rangeIgnoredLogged, 1) == 0)
        {
            MailRuLog.RangeIgnored(_logger);
        }
    }
}
