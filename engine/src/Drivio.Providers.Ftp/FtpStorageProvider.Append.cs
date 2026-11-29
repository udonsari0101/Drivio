using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

/// <summary>
/// In-place changes as far as FTP has them: appending to an existing file with <c>APPE</c>
/// (<see cref="ProviderCapabilities.Append"/>). FTP cannot change bytes inside a file or its length, so
/// <see cref="ProviderCapabilities.RandomWrite"/> is absent and <see cref="WriteAtAsync"/> and
/// <see cref="SetLengthAsync"/> fail with <see cref="StorageErrorKind.NotSupported"/>.
/// </summary>
internal sealed partial class FtpStorageProvider : IRandomWriteOperations
{
    /// <inheritdoc />
    public Task<StorageItem> WriteAtAsync(ItemId file, long offset, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(content);
        return RefuseInPlaceAsync("writing inside a file", cancellationToken);
    }

    /// <inheritdoc />
    public Task<StorageItem> SetLengthAsync(ItemId file, long length, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return RefuseInPlaceAsync("changing the length of a file", cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sent with <c>APPE</c> on one control connection; the bytes go to the end of the file as the server sees
    /// it. Not atomic: a broken transfer may leave part of the bytes appended.
    /// </remarks>
    public async Task<StorageItem> AppendAsync(ItemId file, Stream content, long? length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(content);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        StoragePath relative = RelativePath(file);
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        if (relative.IsRoot)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        return await WithConnectionAsync(
            "Appending to a file",
            async (lease, token) =>
            {
                StorageItem existing = await StatAsync(lease, state, relative, token).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
                if (!existing.IsFile)
                {
                    throw StorageException.WrongItemType(file, ItemKind.File);
                }

                if (length is not 0)
                {
                    await StoreAsync(lease, state, ServerPath(state, relative), content, length, append: true, progress, 0, token).ConfigureAwait(false);
                }

                return await StatAsync(lease, state, relative, token).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            },
            cancellationToken,
            idempotent: false).ConfigureAwait(false);
    }

    private Task<StorageItem> RefuseInPlaceAsync(string what, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<StorageItem>(StorageException.NotSupported(what + " (FTP has no command for it)"));
    }
}
