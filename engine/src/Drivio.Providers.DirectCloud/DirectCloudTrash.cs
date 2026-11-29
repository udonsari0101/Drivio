using Drivio.Core.Storage;

namespace Drivio.Providers.DirectCloud;

/// <summary>
/// The service's trash as the documented interface shows it: every delete lands there and stays recoverable
/// in the service's own web interface, but the interface for third-party applications has no call to list,
/// restore, purge or empty it. <see cref="SupportedActions"/> is therefore <see cref="TrashActions.None"/>,
/// as <see cref="ProviderCapabilities.Trash"/> documents for such a store, and every member fails with
/// <see cref="StorageErrorKind.NotSupported"/>.
/// </summary>
/// <remarks>Stateless and thread-safe.</remarks>
internal sealed class DirectCloudTrash : ITrashOperations
{
    private readonly DirectCloudStorageProvider _provider;

    public DirectCloudTrash(DirectCloudStorageProvider provider)
    {
        _provider = provider;
    }

    /// <inheritdoc />
    public TrashActions SupportedActions => TrashActions.None;

    /// <inheritdoc />
    public IAsyncEnumerable<TrashPage> ListTrashAsync(TrashListOptions? options, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        throw StorageException.NotSupported(nameof(ListTrashAsync));
    }

    /// <inheritdoc />
    public Task<StorageItem> RestoreAsync(ItemId trashedItem, RestoreOptions? options, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return Task.FromException<StorageItem>(StorageException.NotSupported(nameof(RestoreAsync)));
    }

    /// <inheritdoc />
    public Task DeleteFromTrashAsync(ItemId trashedItem, CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return Task.FromException(StorageException.NotSupported(nameof(DeleteFromTrashAsync)));
    }

    /// <inheritdoc />
    public Task EmptyTrashAsync(CancellationToken cancellationToken)
    {
        Check(cancellationToken);
        return Task.FromException(StorageException.NotSupported(nameof(EmptyTrashAsync)));
    }

    private void Check(CancellationToken cancellationToken)
    {
        // Same order as the provider's members: a disposed or unconnected provider first, then cancellation.
        _ = _provider.RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
    }
}
