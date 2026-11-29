using System.Text.Json;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;

namespace Drivio.Providers.UlozTo;

/// <summary>What one successful connect produced: the API with its user session, and the account's fixed facts.</summary>
/// <param name="Api">The API.</param>
/// <param name="Login">The account's full login (from the sign-in answer), used in user addresses.</param>
/// <param name="RootSlug">The slug of the account's root folder.</param>
/// <param name="Account">The signed-in account.</param>
internal sealed record UlozToConnection(UlozToApi Api, string Login, string RootSlug, AccountInfo Account)
{
    /// <summary>The path prefix of the account: <c>user/{login}</c>.</summary>
    public string UserPath => "user/" + UlozToApi.Segment(Login);
}

/// <summary>
/// The storage provider of a Uloz.to account: the whole account as one tree, addressed by the service's
/// folder and file slugs, over its REST API.
/// </summary>
/// <remarks>
/// <para>
/// Sign-in: the account's login and its application login token (the secret the form asks for; the service
/// issues it in the account's settings and accepts it instead of the password) open a user session through
/// <c>POST /v6/auth/token</c>. Every request also carries the application's API key (<c>X-Auth-Token</c>),
/// which comes from the user's application registration in <see cref="ProviderContext.Application"/> - nothing
/// is embedded. The session expires after the interval the service announces (or earlier); it is renewed
/// before it runs out and once after the service refused it.
/// </para>
/// <para>
/// Every member is safe for concurrent use. One connection pool serves the API, the upload service and the
/// content servers. Handles are stable across rename and move. Failures are mapped from the service's
/// documented error codes (<see cref="UlozToErrors"/>).
/// </para>
/// </remarks>
internal sealed partial class UlozToStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly UlozToEndpoints _endpoints;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<UlozToConnection> _retired = [];
    private readonly UlozToLinkCache _links;
    private readonly UlozToTrash _trash;
    private UlozToConnection? _connection;
    private UlozToCredentials? _prompted;
    private ProviderInfo _info;
    private int _disposed;

    public UlozToStorageProvider(ProviderContext context, UlozToEndpoints endpoints)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoints);
        _context = context;
        _endpoints = endpoints;
        _logger = context.CreateLogger(UlozToConstants.LogCategory);
        _clock = context.Clock;
        _links = new UlozToLinkCache(_clock);
        _trash = new UlozToTrash(this);
        _info = new ProviderInfo
        {
            Family = UlozToConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = UlozToConstants.Limits,
            Names = UlozToConstants.Names,
            ContentHashAlgorithms = [HashAlgorithms.Md5],
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <summary>The logger, for the feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The download links and digests known so far.</summary>
    internal UlozToLinkCache Links => _links;

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal UlozToConnection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The Uloz.to provider is not connected; call ConnectAsync first.");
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
            UlozToConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _retired.Add(connection);
                }
                else
                {
                    if (_connection is { } previous)
                    {
                        // Calls in flight keep using the old connection; it is released with the provider.
                        _retired.Add(previous);
                    }

                    Volatile.Write(ref _info, BuildInfo());
                    Volatile.Write(ref _connection, connection);
                }
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            UlozToLog.Connected(_logger, _endpoints.Host);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Signs in (asking for credentials where the drive has none or the service refused them) and reads the root folder.</summary>
    private async Task<UlozToConnection> OpenAsync(CancellationToken cancellationToken)
    {
        string apiKey = ResolveApiKey();
        UlozToCredentials credentials = await ResolveCredentialsAsync(cancellationToken).ConfigureAwait(false);
        var api = new UlozToApi(_context, _endpoints, apiKey, credentials, _logger);
        try
        {
            UlozToUserSession session = await SignInAsync(api, credentials, cancellationToken).ConfigureAwait(false);
            var account = new AccountInfo
            {
                Id = session.UserId,
                DisplayName = session.Login,
                Email = api.Credentials.Login.Contains('@', StringComparison.Ordinal) ? api.Credentials.Login : null,
            };
            var connection = new UlozToConnection(api, session.Login, session.RootFolderSlug, account);

            // The root must be readable with the session: this also proves the user token works for user addresses.
            if (await GetFolderAsync(connection, session.RootFolderSlug, cancellationToken).ConfigureAwait(false) is not { IsTrashed: false })
            {
                throw new StorageException(StorageErrorKind.NotFound, "The account's root folder cannot be read.");
            }

            if (!string.Equals(_context.GetString(FieldKeys.AccountName), session.Login, StringComparison.Ordinal))
            {
                _context.Remember(FieldKeys.AccountName, session.Login);
            }

            return connection;
        }
        catch
        {
            await api.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The application's API key from the user's application registration.</summary>
    private string ResolveApiKey()
    {
        if (_context.Application is { } registration)
        {
            if (registration.Get(UlozToConstants.ApiKeyField) is { } key)
            {
                return key;
            }

            foreach (string field in UlozToConstants.ApiKeyFallbackFields)
            {
                if (registration.Get(field) is { } fallback)
                {
                    return fallback;
                }
            }
        }

        throw UlozToErrors.ApiKeyMissing();
    }

    /// <summary>The credentials of the drive; a prompt when none are stored and a prompt channel exists.</summary>
    private async Task<UlozToCredentials> ResolveCredentialsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _prompted) is { } prompted)
        {
            // Credentials typed into a prompt for this provider stay in force over the stored ones.
            return prompted;
        }

        string? login = _context.GetString(FieldKeys.UserName);
        string? token = _context.GetSecret(FieldKeys.AppToken);
        if (login is not null && token is not null)
        {
            return new UlozToCredentials(login, token);
        }

        if (_context.Prompt is null)
        {
            if (login is null)
            {
                throw StorageException.MissingSetting(FieldKeys.UserName);
            }

            throw new StorageException(StorageErrorKind.AuthenticationRequired, "No application login token is stored for this drive.")
            {
                SettingKey = FieldKeys.AppToken,
            };
        }

        return await PromptCredentialsAsync(login, attempt: 1, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the session; when the service refuses the credentials and a prompt channel exists, asks again.</summary>
    private async Task<UlozToUserSession> SignInAsync(UlozToApi api, UlozToCredentials credentials, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await api.SignInAsync(credentials, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AuthenticationRequired)
            {
                UlozToLog.CredentialsRejected(_logger, attempt);
                if (_context.Prompt is null || attempt >= UlozToConstants.MaxCredentialPrompts)
                {
                    throw new StorageException(StorageErrorKind.AuthenticationRequired, "The service refused the login or the application login token.", exception)
                    {
                        SettingKey = FieldKeys.AppToken,
                        ProviderCode = exception.ProviderCode,
                        ProviderMessage = exception.ProviderMessage,
                    };
                }

                credentials = await PromptCredentialsAsync(credentials.Login, attempt + 1, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<UlozToCredentials> PromptCredentialsAsync(string? login, int attempt, CancellationToken cancellationToken)
    {
        IUserPrompt prompt = _context.Prompt ?? throw StorageException.InteractionRequired("sign-in credentials");
        var request = new UserPromptRequest
        {
            Kind = UserPromptKind.Credentials,
            Subject = "Uloz.to",
            Attempt = attempt,
            AllowRemember = true,
            Fields =
            [
                new UserPromptField { Key = FieldKeys.UserName, LabelKey = ProviderStringKeys.Fields.UserName, InitialValue = login },
                new UserPromptField
                {
                    Key = FieldKeys.AppToken,
                    Kind = ProviderFieldKind.Password,
                    LabelKey = ProviderStringKeys.Fields.AppToken,
                    IsSecret = true,
                },
            ],
        };

        UserPromptResponse answer = await prompt.PromptAsync(request, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.AuthenticationCanceled();
        string newLogin = answer.Get(FieldKeys.UserName) ?? login ?? throw StorageException.MissingSetting(FieldKeys.UserName);
        string newToken = answer.Get(FieldKeys.AppToken) ?? throw new StorageException(StorageErrorKind.AuthenticationRequired, "No application login token was entered.")
        {
            SettingKey = FieldKeys.AppToken,
        };
        var credentials = new UlozToCredentials(newLogin.Trim(), newToken);
        Volatile.Write(ref _prompted, credentials);
        if (answer.Remember)
        {
            _context.Secrets.Set(FieldKeys.AppToken, newToken);
            if (!string.Equals(newLogin, _context.GetString(FieldKeys.UserName), StringComparison.Ordinal))
            {
                _context.Remember(FieldKeys.UserName, newLogin);
            }
        }

        return credentials;
    }

    /// <inheritdoc />
    public async ValueTask<StorageItem> GetRootAsync(CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        UlozToFolder? root = await GetFolderAsync(connection, connection.RootSlug, cancellationToken).ConfigureAwait(false);
        if (root is null || root.IsTrashed)
        {
            throw StorageException.NotFound(UlozToIds.Folder(connection.RootSlug));
        }

        return root.ToItem(connection.RootSlug);
    }

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (Volatile.Read(ref _connection) is null)
        {
            return null;
        }

        return typeof(TFeature) == typeof(ITrashOperations) ? _trash as TFeature : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The service publishes no capacity of the account; the used space is the recursive size of the root
    /// folder (<c>folder-sizes</c>). Total and free space stay unknown.
    /// </remarks>
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement? answer = await connection.Api.SendAsync(
            new UlozToRequest(HttpMethod.Get, $"v6/{connection.UserPath}/folder/{UlozToApi.Segment(connection.RootSlug)}/folder-sizes", "GET folder sizes")
            {
                Query = [UlozToApi.Q("recursive", "true")],
                Item = UlozToIds.Folder(connection.RootSlug),
            },
            cancellationToken).ConfigureAwait(false);
        if (answer is not { } sizes || UlozToJson.GetObject(sizes, connection.RootSlug) is not { } root)
        {
            return null;
        }

        long? used = (UlozToJson.GetObject(root, "recursive") is { } recursive ? UlozToJson.GetInt64(recursive, "files_size") : null)
            ?? (UlozToJson.GetObject(root, "direct") is { } direct ? UlozToJson.GetInt64(direct, "files_size") : null);
        return used is { } bytes ? new SpaceInfo(null, Math.Max(0, bytes), null) : null;
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        UlozToConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AccountInfo?>(connection.Account);
    }

    /// <inheritdoc />
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _connection) is { } connection)
        {
            await connection.Api.GetSessionAsync(force, null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>The service has no sign-out call; the user session simply expires.</remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            UlozToConnection? connection;
            UlozToConnection[] retired;
            lock (_gate)
            {
                connection = _connection;
                _connection = null;
                retired = [.. _retired];
                _retired.Clear();
            }

            foreach (UlozToConnection old in retired)
            {
                await old.Api.DisposeAsync().ConfigureAwait(false);
            }

            if (connection is not null)
            {
                UlozToLog.Disconnected(_logger, _endpoints.Host);
                await connection.Api.DisposeAsync().ConfigureAwait(false);
            }

            _links.Clear();
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    private ProviderInfo BuildInfo() => new()
    {
        Family = UlozToConstants.Family,
        StorageKey = _context.StorageKey,
        Capabilities = UlozToConstants.Capabilities,
        Limits = UlozToConstants.Limits,
        Names = UlozToConstants.Names,
        ContentHashAlgorithms = [HashAlgorithms.Md5],
        ServerDescription = "Uloz.to API at " + _endpoints.Host,
    };

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the service would refuse the name.</summary>
    internal static void CheckName(string name)
    {
        NameProblem problem = UlozToConstants.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    /// <summary>Splits a handle of this provider; fails as not found for handles it did not issue.</summary>
    internal static (bool IsFolder, string Slug) ParseId(ItemId item)
    {
        if (!UlozToIds.TryParse(item, out bool isFolder, out string slug))
        {
            throw StorageException.NotFound(item);
        }

        return (isFolder, slug);
    }

    /// <summary>The slug of a handle that must name a folder.</summary>
    internal static string FolderSlug(ItemId item)
    {
        (bool isFolder, string slug) = ParseId(item);
        return isFolder ? slug : throw StorageException.WrongItemType(item, ItemKind.Folder);
    }

    /// <summary>The slug of a handle that must name a file.</summary>
    internal static string FileSlug(ItemId item)
    {
        (bool isFolder, string slug) = ParseId(item);
        return isFolder ? throw StorageException.WrongItemType(item, ItemKind.File) : slug;
    }
}
