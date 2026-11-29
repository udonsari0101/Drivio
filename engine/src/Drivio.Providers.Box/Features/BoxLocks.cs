using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Drivio.Core.Storage;
using Drivio.Providers.Box.Api;
using Drivio.Providers.Box.Http;

namespace Drivio.Providers.Box.Features;

/// <summary>
/// File locks of the service: an exclusive lock with an optional expiry, held by the signed-in user. The lock
/// keeps other users from changing the file; the holder needs no token for its own changes, so the provider
/// presents nothing on later requests. The lock's id serves as the token.
/// </summary>
internal sealed class BoxLocks : IFileLockOperations
{
    private readonly BoxStorageProvider _provider;
    private readonly ConcurrentDictionary<string, byte> _owned = new(StringComparer.Ordinal);

    public BoxLocks(BoxStorageProvider provider) => _provider = provider;

    /// <inheritdoc />
    public LockSupport Support { get; } = new()
    {
        Exclusive = true,
        Shared = false,
        FolderLocks = false,
        Timeouts = true,
        MaxTimeout = null,
        ReadState = true,
        BreakLocks = false,
    };

    /// <inheritdoc />
    public async Task<LockState> GetLockStateAsync(ItemId item, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Type != BoxItemType.File)
        {
            return LockState.Unlocked;
        }

        BoxLock? current = await ReadLockAsync(connection, reference, cancellationToken).ConfigureAwait(false);
        return current is null ? LockState.Unlocked : new LockState([ToFileLock(current, item)]);
    }

    /// <inheritdoc />
    public async Task<FileLock> LockAsync(ItemId item, LockRequest? request, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        request ??= new LockRequest();
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Type != BoxItemType.File)
        {
            throw StorageException.NotSupported("locking a folder");
        }

        if (request.Scope != LockScope.Exclusive)
        {
            throw StorageException.NotSupported("shared locks");
        }

        BoxLock taken = await PutLockAsync(connection, reference, request.Timeout, "Locking a file", cancellationToken).ConfigureAwait(false);
        _owned[taken.Id!] = 0;
        return ToFileLock(taken, item);
    }

    /// <inheritdoc />
    public async Task<FileLock> RefreshLockAsync(ItemId item, string lockToken, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        ArgumentException.ThrowIfNullOrEmpty(lockToken);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Type != BoxItemType.File)
        {
            throw StorageException.NotSupported("locking a folder");
        }

        BoxLock? current = await ReadLockAsync(connection, reference, cancellationToken).ConfigureAwait(false);
        if (current is null || !string.Equals(current.Id, lockToken, StringComparison.Ordinal))
        {
            _owned.TryRemove(lockToken, out _);
            throw StorageException.Conflict(item, "the lock no longer exists");
        }

        BoxLock renewed = await PutLockAsync(connection, reference, timeout, "Refreshing a lock", cancellationToken).ConfigureAwait(false);
        if (!string.Equals(renewed.Id, lockToken, StringComparison.Ordinal) && _owned.TryRemove(lockToken, out _))
        {
            _owned[renewed.Id!] = 0;
        }

        return ToFileLock(renewed, item);
    }

    /// <inheritdoc />
    public async Task UnlockAsync(ItemId item, string lockToken, CancellationToken cancellationToken)
    {
        BoxRef reference = BoxIds.Parse(item, nameof(item));
        ArgumentException.ThrowIfNullOrEmpty(lockToken);
        BoxStorageProvider.Connection connection = _provider.Require();
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Type != BoxItemType.File)
        {
            return;
        }

        BoxResult<BoxItem> state = await _provider.TryGetBoxItemAsync(connection, reference, "lock", cancellationToken).ConfigureAwait(false);
        if (state.Error is { } readError)
        {
            if (BoxErrors.KindOf(readError) == StorageErrorKind.NotFound)
            {
                // The file is gone, and its lock with it.
                _owned.TryRemove(lockToken, out _);
                return;
            }

            throw BoxErrors.ToException(readError, "Reading the lock of a file", item);
        }

        BoxLock? current = Active(state.Value!.Lock);
        if (current is null || !string.Equals(current.Id, lockToken, StringComparison.Ordinal))
        {
            _owned.TryRemove(lockToken, out _);
            return;
        }

        await connection.Http.SendAsync(
            HttpMethod.Put,
            _provider.Endpoints.ApiUri(reference.Path + "?fields=lock"),
            new JsonObject { ["lock"] = null },
            BoxJsonContext.Default.BoxItem,
            "Unlocking a file",
            item,
            cancellationToken).ConfigureAwait(false);
        _owned.TryRemove(lockToken, out _);
    }

    private async Task<BoxLock> PutLockAsync(BoxStorageProvider.Connection connection, BoxRef reference, TimeSpan? timeout, string operation, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["access"] = "lock", ["is_download_prevented"] = false };
        if (timeout is { } lifetime && lifetime > TimeSpan.Zero)
        {
            body["expires_at"] = BoxMapper.FormatTime(_provider.Clock.GetUtcNow() + lifetime);
        }

        BoxItem updated = await connection.Http.SendAsync(
            HttpMethod.Put,
            _provider.Endpoints.ApiUri(reference.Path + "?fields=lock"),
            new JsonObject { ["lock"] = body },
            BoxJsonContext.Default.BoxItem,
            operation,
            reference.ToItemId(),
            cancellationToken).ConfigureAwait(false);
        return updated.Lock is { Id: { Length: > 0 } } taken
            ? taken
            : throw new StorageException(StorageErrorKind.Unknown, "The service answered the lock request without a lock.") { ItemId = reference.ToItemId() };
    }

    private async Task<BoxLock?> ReadLockAsync(BoxStorageProvider.Connection connection, BoxRef reference, CancellationToken cancellationToken)
    {
        BoxItem file = await _provider.GetBoxItemAsync(connection, reference, "lock", "Reading the lock of a file", cancellationToken).ConfigureAwait(false);
        return Active(file.Lock);
    }

    private BoxLock? Active(BoxLock? candidate) =>
        candidate is { Id: { Length: > 0 } } && (candidate.ExpiredAt is null || candidate.ExpiredAt > _provider.Clock.GetUtcNow()) ? candidate : null;

    private FileLock ToFileLock(BoxLock taken, ItemId item) => new()
    {
        Token = taken.Id!,
        Scope = LockScope.Exclusive,
        Owner = taken.CreatedBy?.Name ?? taken.CreatedBy?.Login,
        ExpiresUtc = taken.ExpiredAt?.ToUniversalTime(),
        RootId = item,
        IncludesDescendants = false,
        IsOwnedByCaller = _owned.ContainsKey(taken.Id!),
    };
}
