using Drivio.Core.Storage;

namespace Drivio.Testing.Storage;

public sealed partial class InMemoryStorageProvider
{
    /// <summary>
    /// In-place writes over the store (<see cref="IRandomWriteOperations"/>): offered when the personality
    /// reports <see cref="InMemoryPersonality.RandomWrite"/> or <see cref="InMemoryPersonality.Append"/>, each
    /// member gated by its own flag. Writes go through the same checks as an upload (read-only store, locks,
    /// check-out, permissions, quota) and count as content changes (new version, change feed entry).
    /// </summary>
    private sealed class InMemoryRandomWrite(InMemoryStorageProvider owner) : IRandomWriteOperations
    {
        public async Task<StorageItem> WriteAtAsync(ItemId file, long offset, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(content);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            await owner.EnterAsync(StorageOperation.Upload, cancellationToken).ConfigureAwait(false);
            Require(owner._personality.RandomWrite, nameof(WriteAtAsync));
            byte[] bytes = await owner.ReadContentAsync(content, length, null, null, progress, cancellationToken).ConfigureAwait(false);
            return Change(file, current =>
            {
                long end = Math.Max(current.LongLength, offset + bytes.LongLength);
                var next = new byte[end];
                current.CopyTo(next, 0);
                bytes.CopyTo(next, offset);
                return next;
            });
        }

        public async Task<StorageItem> AppendAsync(ItemId file, Stream content, long? length, IProgress<long>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(content);
            if (length is < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }

            await owner.EnterAsync(StorageOperation.Upload, cancellationToken).ConfigureAwait(false);
            Require(owner._personality.Append, nameof(AppendAsync));
            byte[] bytes = await owner.ReadContentAsync(content, length, null, null, progress, cancellationToken).ConfigureAwait(false);
            return Change(file, current => [.. current, .. bytes]);
        }

        public async Task<StorageItem> SetLengthAsync(ItemId file, long length, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            await owner.EnterAsync(StorageOperation.Upload, cancellationToken).ConfigureAwait(false);
            Require(owner._personality.RandomWrite, nameof(SetLengthAsync));
            return Change(file, current =>
            {
                var next = new byte[length];
                Array.Copy(current, next, Math.Min(current.LongLength, length));
                return next;
            });
        }

        private static void Require(bool offered, string operation)
        {
            if (!offered)
            {
                throw StorageException.NotSupported(operation);
            }
        }

        private StorageItem Change(ItemId file, Func<byte[], byte[]> change)
        {
            lock (owner.Gate)
            {
                owner.EnsureStoreWritable();
                MemNode node = owner._store.Resolve(file) ?? throw StorageException.NotFound(file);
                if (node.IsFolder)
                {
                    throw StorageException.WrongItemType(file, ItemKind.File);
                }

                EnsureAllowed(node, ItemPermissions.Write, "write to a file");
                owner.EnsureUnlocked(node, file, contentChange: true);
                byte[] next = change(node.Content);
                if (owner._personality.Limits.MaxFileSize is { } maxFile && next.LongLength > maxFile)
                {
                    throw StorageException.TooLarge(next.LongLength, maxFile);
                }

                owner._store.EnsureRoom(Math.Max(0, next.LongLength - node.Content.LongLength));
                owner._store.SetContent(node, next, owner._store.Now());
                owner._store.RecordChange(ChangeKind.Upserted, node);
                return owner.Item(node);
            }
        }
    }
}
