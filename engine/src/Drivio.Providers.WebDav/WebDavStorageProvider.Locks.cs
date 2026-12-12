using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.WebDav.Http;
using Drivio.Providers.WebDav.Protocol;

namespace Drivio.Providers.WebDav;

/// <summary>
/// Class 2 locking (RFC 4918 LOCK / UNLOCK) as the provider's <see cref="IFileLockOperations"/>: the basis of
/// the per-drive file lock option. Tokens of locks taken here are presented automatically with later
/// requests; tokens are never logged.
/// </summary>
internal sealed partial class WebDavStorageProvider
{
    /// <summary>The largest timeout RFC 4918 lets a client ask for.</summary>
    private const long MaxLockSeconds = uint.MaxValue;

    /// <inheritdoc />
    public LockSupport Support
    {
        get
        {
            WebDavServerProfile? profile = Volatile.Read(ref _session)?.Profile;
            return new LockSupport
            {
                Exclusive = true,
                Shared = profile?.SharedLocks ?? false,
                FolderLocks = true,
                Timeouts = true,
                ReadState = true,
                BreakLocks = false,
            };
        }
    }

    /// <inheritdoc />
    public async Task<LockState> GetLockStateAsync(ItemId item, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(item, nameof(item));
        RequireLocking();
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        DavResponse response = await StatAsync(session, handle, [DavNames.ResourceType, DavNames.LockDiscovery], cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        IReadOnlyList<DavActiveLock> active = DavProperties.ParseActiveLocks(response.Get(DavNames.LockDiscovery), _hrefs, session.ServerPath(handle));
        if (active.Count == 0)
        {
            return LockState.Unlocked;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        var locks = new List<FileLock>(active.Count);
        foreach (DavActiveLock activeLock in active)
        {
            locks.Add(ToFileLock(session, activeLock, handle, now));
        }

        return new LockState(locks);
    }

    /// <inheritdoc />
    public async Task<FileLock> LockAsync(ItemId item, LockRequest? request, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(item, nameof(item));
        RequireLocking();
        request ??= new LockRequest();
        if (request.Scope == LockScope.Shared && !Support.Shared)
        {
            throw StorageException.NotSupported("Shared locks");
        }

        bool deep = DavPath.IsFolder(handle) && request.IncludeDescendants;
        string owner = string.IsNullOrWhiteSpace(request.Owner) ? _credentials.Current?.UserName ?? "Drivio" : request.Owner;
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        using HttpRequestMessage message = NewRequest(LockMethod, session.Url(handle));
        message.Headers.TryAddWithoutValidation("Depth", deep ? "infinity" : "0");
        if (FormatTimeout(request.Timeout) is { } lockTimeout)
        {
            message.Headers.TryAddWithoutValidation("Timeout", lockTimeout);
        }

        // Never create an empty resource by locking a name that does not exist (RFC 4918, 9.10.4).
        message.Headers.TryAddWithoutValidation("If-Match", "*");
        message.Content = XmlBody(DavXml.LockInfo(request.Scope, owner));
        using HttpResponseMessage response = await ExchangeAsync(session.Transport, message, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 200 or 201)
        {
            string? token = ReadLockToken(response);
            IReadOnlyList<DavActiveLock> active = await ReadLockBodyAsync(session, response, handle, cancellationToken).ConfigureAwait(false);
            DavActiveLock? granted = active.FirstOrDefault(candidate => token is null || string.Equals(candidate.Token, token, StringComparison.Ordinal))
                ?? active.FirstOrDefault();
            token ??= granted?.Token;
            if (string.IsNullOrEmpty(token))
            {
                throw StorageException.Transient("The server granted a lock without telling its token.");
            }

            DateTimeOffset now = _clock.GetUtcNow();
            DateTimeOffset? expires = granted?.Timeout is { } timeout ? now + timeout : request.Timeout is { } asked ? now + asked : null;
            _locks.Add(new HeldLock(token, handle, deep, request.Scope, granted?.Owner ?? owner, expires));
            WebDavLog.LockExchange(_logger, "LOCK", handle, "granted");
            return new FileLock
            {
                Token = token,
                Scope = request.Scope,
                Owner = granted?.Owner ?? owner,
                ExpiresUtc = expires,
                RootId = item,
                IncludesDescendants = deep,
                IsOwnedByCaller = true,
            };
        }

        WebDavLog.LockExchange(_logger, "LOCK", handle, status.ToString(CultureInfo.InvariantCulture));
        switch (status)
        {
            case 412 or 404 or 410 or 409:
                throw StorageException.NotFound(item);
            case 423:
                string? holder = null;
                try
                {
                    LockState state = await GetLockStateAsync(item, cancellationToken).ConfigureAwait(false);
                    holder = state.Locks.FirstOrDefault(candidate => !candidate.IsOwnedByCaller)?.Owner;
                }
                catch (StorageException exception) when (exception.Kind is not (StorageErrorKind.Offline or StorageErrorKind.AuthenticationRequired
                    or StorageErrorKind.InteractionRequired))
                {
                    WebDavLog.LockExchange(_logger, "LOCKDISCOVERY", handle, exception.Kind.ToString());
                }

                throw StorageException.Locked(item, holder);
            default:
                throw await FailureAsync(response, message, DavOperation.Lock, item, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<FileLock> RefreshLockAsync(ItemId item, string lockToken, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(item, nameof(item));
        ArgumentException.ThrowIfNullOrEmpty(lockToken);
        RequireLocking();
        string token = StripAngles(lockToken);
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        using HttpRequestMessage message = NewRequest(LockMethod, session.Url(handle));
        message.Headers.TryAddWithoutValidation("If", "(<" + token + ">)");
        if (FormatTimeout(timeout) is { } lockTimeout)
        {
            message.Headers.TryAddWithoutValidation("Timeout", lockTimeout);
        }
        using HttpResponseMessage response = await ExchangeAsync(session.Transport, message, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        WebDavLog.LockExchange(_logger, "REFRESH", handle, status.ToString(CultureInfo.InvariantCulture));
        if (status is 200 or 201)
        {
            IReadOnlyList<DavActiveLock> active = await ReadLockBodyAsync(session, response, handle, cancellationToken).ConfigureAwait(false);
            DavActiveLock? refreshed = active.FirstOrDefault(candidate => string.Equals(candidate.Token, token, StringComparison.Ordinal)) ?? active.FirstOrDefault();
            DateTimeOffset now = _clock.GetUtcNow();
            DateTimeOffset? expires = refreshed?.Timeout is { } granted ? now + granted : timeout is { } asked ? now + asked : null;
            HeldLock? held = _locks.Get(token);
            if (held is not null)
            {
                _locks.Add(held with { ExpiresUtc = expires });
            }

            return new FileLock
            {
                Token = token,
                Scope = refreshed?.Scope ?? held?.Scope ?? LockScope.Exclusive,
                Owner = refreshed?.Owner ?? held?.Owner,
                ExpiresUtc = expires,
                RootId = held is not null ? new ItemId(held.Handle) : item,
                IncludesDescendants = refreshed?.Deep ?? held?.Deep ?? false,
                IsOwnedByCaller = held is not null,
            };
        }

        if (status is 412 or 409 or 423 or 400)
        {
            _locks.Remove(token);
            throw new StorageException(StorageErrorKind.Conflict, "The lock no longer exists; a new one has to be taken.")
            {
                ItemId = item,
                ProviderCode = status.ToString(CultureInfo.InvariantCulture),
            };
        }

        if (status is 404 or 410)
        {
            _locks.Remove(token);
            throw StorageException.NotFound(item);
        }

        throw await FailureAsync(response, message, DavOperation.RefreshLock, item, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UnlockAsync(ItemId item, string lockToken, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string handle = DavPath.FromId(item, nameof(item));
        ArgumentException.ThrowIfNullOrEmpty(lockToken);
        RequireLocking();
        string token = StripAngles(lockToken);

        // A lock taken on a folder is released on the folder, whatever item the caller names.
        HeldLock? held = _locks.Get(token);
        string target = held?.Handle ?? handle;
        using SessionLease lease = AcquireSession();
        WebDavSession session = lease.Session;
        using HttpRequestMessage message = NewRequest(UnlockMethod, session.Url(target));
        message.Headers.TryAddWithoutValidation("Lock-Token", "<" + token + ">");
        using HttpResponseMessage response = await ExchangeAsync(session.Transport, message, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        WebDavLog.LockExchange(_logger, "UNLOCK", target, status.ToString(CultureInfo.InvariantCulture));
        if (response.IsSuccessStatusCode || status is 404 or 410 or 409 or 412)
        {
            // Released, or no longer there (expired, broken, or the item is gone).
            _locks.Remove(token);
            return;
        }

        if (status == 403)
        {
            throw StorageException.AccessDenied("releasing a lock held by somebody else", item);
        }

        throw await FailureAsync(response, message, DavOperation.Unlock, item, cancellationToken).ConfigureAwait(false);
    }

    private void RequireLocking()
    {
        if (!Info.Can(ProviderCapabilities.Locking))
        {
            throw StorageException.NotSupported("Locks");
        }
    }

    private FileLock ToFileLock(WebDavSession session, DavActiveLock activeLock, string handle, DateTimeOffset now)
    {
        ItemId root = new(handle);
        if (activeLock.LockRootPath is { } rootPath && rootPath.StartsWith(HrefDecoder.TrimTrailingSlash(session.RootPath), session.Profile.PathComparison))
        {
            string relative = rootPath.Length >= session.RootPath.Length ? rootPath[(session.RootPath.Length - 1)..] : "/";
            if (relative.Length == 0)
            {
                relative = DavPath.Root;
            }

            root = new ItemId(DavPath.SamePath(relative, handle, session.Profile.PathComparison) ? handle : DavPath.AsFolder(relative));
        }

        bool owned = activeLock.Token.Length > 0 && _locks.Contains(activeLock.Token);
        return new FileLock
        {
            Token = activeLock.Token,
            Scope = activeLock.Scope,
            Owner = activeLock.Owner,
            ExpiresUtc = activeLock.Timeout is { } timeout ? now + timeout : null,
            RootId = root,
            IncludesDescendants = activeLock.Deep,
            IsOwnedByCaller = owned,
        };
    }

    private async Task<IReadOnlyList<DavActiveLock>> ReadLockBodyAsync(WebDavSession session, HttpResponseMessage response, string handle, CancellationToken cancellationToken)
    {
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            XElement root = XElement.Parse(text, LoadOptions.None);
            return DavProperties.ParseActiveLocks(root, _hrefs, session.ServerPath(handle));
        }
        catch (XmlException)
        {
            // The token travels in the Lock-Token header; a garbled body only costs the expiry time.
            WebDavLog.LockExchange(_logger, "LOCK", handle, "unreadable body");
            return [];
        }
    }

    private static string? ReadLockToken(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Lock-Token", out IEnumerable<string>? values) && values.FirstOrDefault() is { Length: > 0 } value
            ? StripAngles(value)
            : null;

    private static string StripAngles(string token)
    {
        string trimmed = token.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '<' && trimmed[^1] == '>' ? trimmed[1..^1] : trimmed;
    }

    /// <summary>The Timeout header for a wanted lifetime; <c>null</c> (no header) asks for the server's default.</summary>
    private static string? FormatTimeout(TimeSpan? timeout)
    {
        if (timeout is not { } value)
        {
            return null;
        }

        if (value == Timeout.InfiniteTimeSpan || value >= TimeSpan.FromSeconds(MaxLockSeconds))
        {
            return "Infinite, Second-" + MaxLockSeconds.ToString(CultureInfo.InvariantCulture);
        }

        if (value <= TimeSpan.Zero)
        {
            return null;
        }

        long seconds = Math.Clamp((long)Math.Ceiling(value.TotalSeconds), 1, MaxLockSeconds);
        return "Second-" + seconds.ToString(CultureInfo.InvariantCulture);
    }
}
