using System.Buffers;
using Drivio.Core.FileSystem;
using Drivio.Core.Storage;
using Drivio.Vfs.Common;
using Drivio.Vfs.Content;
using Drivio.Vfs.Metadata;

namespace Drivio.Vfs.Volume;

/// <summary>Materializes native documents whose providers can only stream a whole export.</summary>
internal sealed partial class VfsVolume
{
    private async Task<(NativeExportFile File, StorageItem Source, ExportFormat Format)> ExportNativeDocumentAsync(
        VfsNode node, CancellationToken cancellationToken)
    {
        StorageItem source;
        ExportFormat format;
        lock (_tree)
        {
            source = node.Remote ?? throw new VfsException(VfsStatus.FileDeleted, "The native document is no longer available.");
            format = SelectNativeExport(source) ?? throw new VfsException(VfsStatus.FileNotAvailable, "The native document has no usable export format.");
        }

        string path = Path.Combine(_locations.LocalDirectory, "export-" + Guid.NewGuid().ToString("N") + ".dat");
        FileStream? output = null;
        byte[]? buffer = null;
        try
        {
            output = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.RandomAccess,
                BufferSize = 0,
            });
            var options = new ReadOptions { IfVersion = source.Version, ExportMimeType = format.MimeType, Sequential = true };
            await using Stream input = await CallAsync(
                (provider, ct) => provider.OpenReadAsync(source.Id, 0, null, options, ct),
                StorageContext.Read, cancellationToken, retries: 0).ConfigureAwait(false);
            buffer = ArrayPool<byte>.Shared.Rent(TransferChunkBytes);
            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, TransferChunkBytes), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                await _downloadBucket.AcquireAsync(read, cancellationToken).ConfigureAwait(false);
                if (!_disk.TryReserve(read))
                    throw new VfsException(VfsStatus.DiskFull, "The cache disk has no room for the exported document.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            StorageItem? current = await CallAsync(
                (provider, ct) => provider.TryGetItemAsync(source.Id, ct).AsTask(),
                StorageContext.Handle, cancellationToken, retries: 0).ConfigureAwait(false);
            if (current is null)
                throw new VfsException(VfsStatus.FileDeleted, "The native document disappeared during export.");
            if (!IsSameRemoteContent(source, current, ignoreTime: false)
                || current.Kind != ItemKind.NativeDocument
                || SelectNativeExport(current) != format)
            {
                throw new VfsException(VfsStatus.FileInvalid, "The native document changed during export.");
            }

            var file = new NativeExportFile(path, output);
            output = null;
            return (file, source, format);
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
            if (output is not null)
            {
                await output.DisposeAsync().ConfigureAwait(false);
                AtomicFile.TryDelete(path);
                _disk.Check();
            }
        }
    }
}
