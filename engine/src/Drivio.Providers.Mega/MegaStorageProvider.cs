using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Drivio.Core.Providers;
using Drivio.Core.Storage;
using Drivio.Providers.Mega.Api;
using Drivio.Providers.Mega.Session;
using Drivio.Providers.Mega.Tree;

namespace Drivio.Providers.Mega;

/// <summary>
/// The storage provider of a MEGA account: the account's cloud drive, addressed by the service's node
/// handles, over its JSON command interface, with all content and names encrypted and decrypted here.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not the pinned client library.</b> MegaApiClient 1.10.5 (netstandard2.0, Newtonsoft.Json) signs in
/// (both account versions, two-factor code), lists the tree, uploads, moves, renames and deletes, but it
/// cannot read a byte range (its download always decrypts from the start), cannot update a file's
/// modification time, has no access to the action-packet stream, no server-held wait, no public-link
/// removal and no rubbish-bin restore, and it performs its network I/O synchronously on pool threads
/// with its own web client (the drive's proxy and time limits could not apply). The provider therefore
/// implements the command interface and the client-side cryptography itself (<see cref="Crypto"/>).
/// </para>
/// <para>
/// <b>Model.</b> The service hands out the whole tree at sign-in; the provider keeps it
/// (<see cref="MegaTree"/>) and answers lookups and listings from it. The copy follows the provider's own
/// commands at once and other clients' changes through the action-packet stream, which is also the change
/// feed (<see cref="MegaChangeFeed"/>); <see cref="ListOptions.Refresh"/> catches up with the stream first.
/// Handles are stable across rename and move; several children may share a name; names are compared exactly.
/// New content always creates a new node (the service keeps the replaced one as an earlier version).
/// </para>
/// <para>
/// <b>Sessions.</b> The session is stored with the drive and resumed by the next connect; the password is
/// only needed when no stored session is accepted (<see cref="MegaSignIn"/>). Disposal keeps the session on
/// the service for that reason, unless the drive no longer stores it.
/// </para>
/// <para>Every member is safe for concurrent use.</para>
/// </remarks>
internal sealed partial class MegaStorageProvider : IStorageProvider
{
    private readonly ProviderContext _context;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<MegaConnection> _retired = [];
    private readonly MegaChangeFeed _changes;
    private readonly MegaTrash _trash;
    private readonly MegaShareLinks _links;
    private MegaConnection? _connection;
    private ProviderInfo _info;
    private int _disposed;

    public MegaStorageProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.CreateLogger(MegaConstants.LogCategory);
        _clock = context.Clock;
        _changes = new MegaChangeFeed(this);
        _trash = new MegaTrash(this);
        _links = new MegaShareLinks(this);
        _info = new ProviderInfo
        {
            Family = MegaConstants.Family,
            StorageKey = context.StorageKey,
            Capabilities = context.Descriptor.TypicalCapabilities,
            Limits = MegaConstants.Limits,
            Names = MegaConstants.Names,
            ChangeDetection = MegaConstants.ChangeDetection,
        };
    }

    /// <inheritdoc />
    public ProviderInfo Info => Volatile.Read(ref _info);

    /// <inheritdoc />
    public IChangeFeed? Changes => Volatile.Read(ref _connection) is null ? null : _changes;

    /// <summary>The logger of the provider, for its feature objects.</summary>
    internal ILogger Logger => _logger;

    /// <summary>The clock of the provider.</summary>
    internal TimeProvider Clock => _clock;

    /// <summary>The drive's context.</summary>
    internal ProviderContext Context => _context;

    /// <summary>The address of the command interface of this drive.</summary>
    internal static Uri ApiEndpoint(ProviderContext context) =>
        context.Preset.GetValue(PresetKeys.ApiEndpoint) is { Length: > 0 } configured && Uri.TryCreate(configured, UriKind.Absolute, out Uri? uri)
            ? uri
            : MegaConstants.DefaultApiEndpoint;

    /// <summary>The connection of the last successful connect.</summary>
    /// <exception cref="ObjectDisposedException">The provider was disposed.</exception>
    /// <exception cref="InvalidOperationException">No connect succeeded yet.</exception>
    internal MegaConnection RequireConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("The MEGA provider is not connected; call ConnectAsync first.");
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
            MegaConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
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

                    Volatile.Write(ref _info, BuildInfo(connection));
                    Volatile.Write(ref _connection, connection);
                }
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            MegaLog.Connected(_logger, connection.Api.Host, connection.Tree.Count, connection.How == MegaSignInKind.Resumed ? "resumed" : "new");
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Signs in (resuming the stored session where possible) and fetches the tree.</summary>
    private async Task<MegaConnection> OpenAsync(CancellationToken cancellationToken)
    {
        MegaHttp http = MegaHttp.Create(_context);
        try
        {
            var api = new MegaApi(http, ApiEndpoint(_context), _clock, _logger);
            (MegaSession session, MegaSignInKind how) = await MegaSignIn.SignInAsync(api, _context, _context.Prompt, useStoredSession: true, _logger, cancellationToken).ConfigureAwait(false);
            var tree = new MegaTree(session, _logger);
            await FetchTreeAsync(api, tree, cancellationToken).ConfigureAwait(false);
            return new MegaConnection(http, api, session, tree, how);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>Fetches the whole tree (<c>f</c>) into the copy.</summary>
    internal static Task FetchTreeAsync(MegaApi api, MegaTree tree, CancellationToken cancellationToken) =>
        api.CommandAsync(
            new JsonObject { ["a"] = "f", ["c"] = 1, ["r"] = 1 },
            MegaErrorContext.Item,
            result =>
            {
                tree.Load(result);
                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public TFeature? GetFeature<TFeature>()
        where TFeature : class, IStorageFeature
    {
        if (Volatile.Read(ref _connection) is null)
        {
            return null;
        }

        if (typeof(TFeature) == typeof(ITrashOperations))
        {
            return _trash as TFeature;
        }

        if (typeof(TFeature) == typeof(IShareLinkOperations))
        {
            return _links as TFeature;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        string rubbish = connection.Tree.RubbishHandle;
        return await connection.Api.CommandAsync(
            new JsonObject { ["a"] = "uq", ["strg"] = 1, ["xfer"] = 1 },
            MegaErrorContext.Item,
            result =>
            {
                long? total = MegaJson.GetInt64(result, "mstrg");
                long? used = MegaJson.GetInt64(result, "cstrg");
                long? trash = null;
                if (MegaJson.Get(result, "cstrgn") is { ValueKind: JsonValueKind.Object } perRoot
                    && rubbish.Length > 0
                    && perRoot.TryGetProperty(rubbish, out JsonElement counts)
                    && counts.ValueKind == JsonValueKind.Array && counts.GetArrayLength() > 0
                    && counts[0].TryGetInt64(out long bytes))
                {
                    trash = bytes;
                }

                long? free = total is { } capacity && used is { } inUse ? Math.Max(0, capacity - inUse) : null;
                return new SpaceInfo(total, used, free, trash);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<AccountInfo?> GetAccountAsync(CancellationToken cancellationToken)
    {
        MegaConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AccountInfo?>(new AccountInfo
        {
            Id = connection.Session.UserHandle,
            DisplayName = connection.Session.Email.Length > 0 ? connection.Session.Email : "MEGA",
            Email = connection.Session.Email.Length > 0 ? connection.Session.Email : null,
        });
    }

    /// <inheritdoc />
    /// <remarks>Sessions of the service do not expire with time; a forced refresh asks the service whether the session is still accepted.</remarks>
    public async Task RefreshSessionAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (force && Volatile.Read(ref _connection) is { } connection)
        {
            await MegaSignIn.ReadUserAsync(connection.Api, cancellationToken).ConfigureAwait(false);
        }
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
            MegaConnection? connection;
            MegaConnection[] retired;
            lock (_gate)
            {
                connection = _connection;
                _connection = null;
                retired = [.. _retired];
                _retired.Clear();
            }

            foreach (MegaConnection old in retired)
            {
                old.Dispose();
            }

            if (connection is not null)
            {
                await EndUnstoredSessionAsync(connection).ConfigureAwait(false);
                MegaLog.Disconnected(_logger, connection.Api.Host);
                connection.Dispose();
            }
        }
        finally
        {
            _connectGate.Release();
        }

        _connectGate.Dispose();
    }

    /// <summary>
    /// Ends the session on the service when the drive no longer keeps it (the stored session was removed or
    /// replaced): a session nobody can resume would otherwise linger until the service expires it.
    /// </summary>
    private async Task EndUnstoredSessionAsync(MegaConnection connection)
    {
        if (MegaSession.TryParseStored(_context.GetSecret(ProviderSecretKeys.Session), out MegaSession.StoredSession? stored)
            && string.Equals(stored.SessionId, connection.Session.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10), _clock);
            await connection.Api.CommandAsync(new JsonObject { ["a"] = "sml" }, MegaErrorContext.Item, limit.Token).ConfigureAwait(false);
            MegaLog.LoggedOut(_logger);
        }
        catch (StorageException exception)
        {
            MegaLog.LogoutFailed(_logger, exception.Kind, exception);
        }
        catch (OperationCanceledException exception)
        {
            MegaLog.LogoutFailed(_logger, StorageErrorKind.Timeout, exception);
        }
    }

    private ProviderInfo BuildInfo(MegaConnection connection) => new()
    {
        Family = MegaConstants.Family,
        StorageKey = _context.StorageKey,
        Capabilities = MegaConstants.Capabilities,
        Limits = MegaConstants.Limits,
        Names = MegaConstants.Names,
        ChangeDetection = MegaConstants.ChangeDetection,
        ServerDescription = "MEGA command interface at " + connection.Api.Host,
    };

    /// <summary>Fails with <see cref="StorageErrorKind.InvalidName"/> when the service would refuse the name.</summary>
    internal static void CheckName(string name)
    {
        NameProblem problem = MegaConstants.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }
}
