using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.SasLsaf.Api;
using Drivio.Providers.SasLsaf.Composition;
using Drivio.Providers.SasLsaf.Configuration;
using Drivio.Providers.WebDav;

namespace Drivio.Providers.SasLsaf;

/// <summary>
/// The SAS Life Science Analytics Framework provider: the server's WebDAV interface for every file operation,
/// extended by its REST interface for what WebDAV cannot express - the versions of repository files (listed and
/// downloadable; the service offers no delete or roll back), check-out and check-in, and the check-out state of
/// items.
/// </summary>
/// <remarks>
/// <para>
/// <b>Composition.</b> File access is the WebDAV provider of <see cref="WebDavProviderFactory.CreateComposed"/>,
/// created for the area's collection (<c>/lsaf/webdav/repo/</c> or <c>/lsaf/webdav/work/</c> plus the
/// configured folder) with the drive's own settings, secrets, proxy, time limits, alternate addresses, prompt
/// channel and settings sink. Its item handles (paths below the drive's root) are this provider's handles. The
/// REST side signs in to the address the WebDAV side reached, with the same account and the same accepted
/// certificates (<see cref="IComposedWebDavProvider.Connection"/>).
/// </para>
/// <para>
/// <b>Areas.</b> The repository gets the REST features when the server offers the interface to the account;
/// otherwise the drive works as plain WebDAV and says so in <see cref="Info"/>. The workspace never has them.
/// </para>
/// <para>
/// <b>Check-out state.</b> Repository listings and file lookups carry <see cref="ItemFlags.Versioned"/>,
/// <see cref="ItemFlags.CheckedOut"/> and <see cref="ItemFlags.Locked"/>, and a file checked out by somebody
/// else lacks the write permissions, so the file system shows it read-only. A change the WebDAV side refuses
/// because of a check-out is reported as <see cref="StorageErrorKind.CheckedOut"/> naming the holder. The
/// details come from one extra request per listing (all pages of the folder's properties) or per file lookup,
/// sent in parallel with the WebDAV request; when they cannot be read the items come without them and a
/// warning is logged.
/// </para>
/// <para>Thread-safe for concurrent calls on all members; nothing blocks a thread on I/O.</para>
/// </remarks>
internal sealed partial class SasLsafStorageProvider : IStorageProvider, IRevisionOperations, ICheckOutOperations
{
    private static readonly TimeSpan SignOutLimit = TimeSpan.FromSeconds(5);

    private readonly ProviderContext _context;
    private readonly LsafSettings _settings;
    private readonly IComposedWebDavProvider _inner;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly List<LsafApiClient> _clients = [];

    private LsafApiClient? _api;
    private ProviderInfo _info;
    private int _disposed;
    private long _lastDetailsWarning = long.MinValue;

    /// <summary>Creates the provider and its WebDAV side; performs no I/O.</summary>
    /// <param name="context">The drive's context.</param>
    /// <param name="webDav">The factory of the WebDAV side.</param>
    public SasLsafStorageProvider(ProviderContext context, WebDavProviderFactory webDav)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(webDav);
        _context = context;
        _settings = LsafSettings.Resolve(context);
        _logger = context.CreateLogger(SasLsafLog.Category);
        _inner = webDav.CreateComposed(WebDavComposition.CreateContext(context), WebDavComposition.Options(_settings));
        _info = new ProviderInfo
        {
            Family = ProviderFamilies.SasLsaf,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = _inner.Info.Limits,
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The area the drive mounts.</summary>
    internal LsafArea Area => _settings.Area;

    /// <summary>The REST client in use, when the repository interface is available.</summary>
    private LsafApiClient? ActiveApi => Volatile.Read(ref _api);

    /// <inheritdoc />
    public IChangeFeed? Changes => _inner.Changes;

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (typeof(TFeature) == typeof(IRevisionOperations))
        {
            return ActiveApi is not null && Info.Can(ProviderCapabilities.Revisions) ? this as TFeature : null;
        }

        if (typeof(TFeature) == typeof(ICheckOutOperations))
        {
            return ActiveApi is not null && Info.Can(ProviderCapabilities.CheckOut) ? this as TFeature : null;
        }

        return _inner.GetFeature<TFeature>();
    }

    // ------------------------------------------------------------------------------------------ connect

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Enter(cancellationToken);
            LsafSettings.CheckArea(_context);
            await _inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
            ProviderInfo innerInfo = _inner.Info;
            WebDavConnectionView connection = _inner.Connection
                ?? throw new InvalidOperationException("The WebDAV side connected without reporting its connection.");
            LsafEndpoint endpoint = LsafEndpoint.From(connection.AddressIndex, connection.ServerUri);

            LsafApiClient? api = null;
            string state;
            if (_settings.Area == LsafArea.Workspace)
            {
                state = "not used in the workspace";
            }
            else if (_settings.Anonymous)
            {
                state = "not used without an account";
            }
            else
            {
                LsafApiClient client = ClientFor(endpoint, connection);
                try
                {
                    // A session from an earlier connect to the same address is kept: a refused token signs in
                    // again on its own, and RefreshSessionAsync(force) renews it on request.
                    if (!client.HasSession)
                    {
                        await client.LogOnAsync(cancellationToken).ConfigureAwait(false);
                    }
                    api = client;
                    state = "available";
                }
                catch (StorageException exception) when (exception.Kind is StorageErrorKind.NotFound or StorageErrorKind.NotSupported
                    or StorageErrorKind.AccessDenied or StorageErrorKind.AuthenticationRequired)
                {
                    // The server (or this account) has no repository interface: plain WebDAV, said in Info.
                    SasLsafLog.InterfaceUnavailable(_logger, endpoint.Display, exception.Kind.ToString(), exception.ProviderCode ?? "-");
                    state = "unavailable";
                }
            }

            Volatile.Write(ref _api, api);
            Volatile.Write(ref _info, BuildInfo(innerInfo, api is not null));
            SasLsafLog.Connected(_logger, endpoint.Display, endpoint.Index, _settings.Area.ToString(), state);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>The client of an address: the existing one, or a new one kept for disposal. Called under the connect gate.</summary>
    private LsafApiClient ClientFor(LsafEndpoint endpoint, WebDavConnectionView connection)
    {
        foreach (LsafApiClient existing in _clients)
        {
            if (existing.Endpoint == endpoint)
            {
                return existing;
            }
        }

        var client = new LsafApiClient(endpoint, _settings, IsTrusted, CurrentCredential, connection.Proxy, _logger);
        _clients.Add(client);
        return client;
    }

    /// <summary>Whether the WebDAV side trusts a server certificate (system trust, pinned or accepted thumbprint).</summary>
    private bool IsTrusted(X509Certificate? certificate, SslPolicyErrors errors) =>
        _inner.Connection is { } connection && connection.IsTrustedCertificate(certificate, errors);

    /// <summary>The account the REST side signs in with: the WebDAV side's account in force (typed into a prompt, else the drive's stored one).</summary>
    private NetworkCredential? CurrentCredential()
    {
        if (_inner.Connection?.GetCredential() is { } current)
        {
            return current;
        }

        string? password = _context.GetSecret(FieldKeys.Password);
        return _settings.UserName is { } user && password is not null ? new NetworkCredential(user, password) : null;
    }

    private ProviderInfo BuildInfo(ProviderInfo innerInfo, bool restAvailable)
    {
        ProviderCapabilities capabilities = innerInfo.Capabilities & ~WebDavComposition.RestCapabilities;
        if (restAvailable)
        {
            capabilities |= ProviderCapabilities.Revisions;
            if ((capabilities & ProviderCapabilities.Write) != 0)
            {
                capabilities |= ProviderCapabilities.CheckOut;
            }
        }

        string area = _settings.Area == LsafArea.Repository ? "repository" : "workspace";
        string server = innerInfo.ServerDescription is { Length: > 0 } description ? description : "WebDAV server";
        return innerInfo with
        {
            Family = ProviderFamilies.SasLsaf,
            StorageKey = _context.StorageKey,
            Capabilities = capabilities,
            ServerDescription = $"SAS LSAF {area} ({server}; repository interface {(restAvailable ? "available" : "not used")})",
        };
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        await _inner.RefreshSessionAsync(force, cancellationToken).ConfigureAwait(false);
        if (force && ActiveApi is { } api)
        {
            await api.LogOnAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------------------------------ disposal

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _api, null);
            foreach (LsafApiClient client in _clients)
            {
                if (client.HasSession)
                {
                    using var limit = new CancellationTokenSource(_settings.RequestTimeout < SignOutLimit ? _settings.RequestTimeout : SignOutLimit);
                    try
                    {
                        await client.LogOffAsync(limit.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is StorageException or OperationCanceledException or ObjectDisposedException)
                    {
                        // Signing out is a courtesy to the server; the session expires there on its own.
                        SasLsafLog.SignOutFailed(_logger, exception is StorageException storage ? storage.Kind.ToString() : exception.GetType().Name);
                    }
                }

                client.Dispose();
            }

            _clients.Clear();
        }
        finally
        {
            _connectGate.Release();
        }

        await _inner.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------ helpers

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

    /// <summary>The entry check of every member: not disposed, not cancelled before anything happened.</summary>
    private void Enter(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>The REST client for a feature member, or <see cref="StorageErrorKind.NotSupported"/>.</summary>
    private LsafApiClient RequireApi(ProviderCapabilities capability, string feature) =>
        ActiveApi is { } api && Info.Can(capability) ? api : throw StorageException.NotSupported(feature);

    /// <summary>The handle text of an <see cref="ItemId"/> of this provider (a path below the drive's root), checked for shape.</summary>
    /// <exception cref="ArgumentException">The handle was not issued by this provider.</exception>
    internal static string Handle(ItemId id, string paramName)
    {
        string value = id.Value;
        if (string.IsNullOrEmpty(value) || value[0] != '/' || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not a handle of this drive.", paramName);
        }

        foreach (string segment in value.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                throw new ArgumentException($"'{value}' is not a handle of this drive.", paramName);
            }
        }

        return value;
    }

    /// <summary>Folder handles end with '/', file handles do not (the WebDAV side's handle format).</summary>
    internal static bool IsFolderHandle(string handle) => handle.EndsWith('/');

    /// <summary>The handle of a child of a folder.</summary>
    internal static string ChildHandle(string folderHandle, string name) =>
        (folderHandle.EndsWith('/') ? folderHandle : folderHandle + "/") + name;

    /// <summary>The path of a handle inside the area, as the REST interface addresses it ("/" for the area's root).</summary>
    internal string RestPath(string handle)
    {
        string path = _settings.SubPath.TrimEnd('/') + (handle.Length > 1 ? handle.TrimEnd('/') : string.Empty);
        return path.Length == 0 ? "/" : path;
    }

    /// <summary>Whether an account name names the signed-in account.</summary>
    private bool IsCaller(string? account, LsafApiClient api)
    {
        if (string.IsNullOrWhiteSpace(account))
        {
            return false;
        }

        string? login = _inner.Connection?.GetCredential()?.UserName ?? _settings.UserName;
        return string.Equals(account, api.SignedInUser, StringComparison.OrdinalIgnoreCase)
            || string.Equals(account, login, StringComparison.OrdinalIgnoreCase);
    }
}
