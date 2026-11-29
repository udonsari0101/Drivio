using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using FluentFTP;
using FluentFTP.Exceptions;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

internal sealed partial class FtpStorageProvider
{
    private const int CopyBufferSize = 128 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath relative = RelativePath(file);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        if (offset > 0 && !state.Features.Restart)
        {
            throw StorageException.NotSupported("reading from an offset (the server does not support REST)");
        }

        if (length == 0)
        {
            StorageItem? item = await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false);
            return item switch
            {
                null => throw StorageException.NotFound(file),
                { IsFolder: true } => throw StorageException.WrongItemType(file, ItemKind.File),
                _ => new MemoryStream([], writable: false),
            };
        }

        for (int attempt = 0; ; attempt++)
        {
            FtpLease lease = await RentAsync(state, "Opening a file", cancellationToken).ConfigureAwait(false);
            bool handedOver = false;
            try
            {
                StoragePath path = ServerPath(state, relative);
                bool compressed = await EnsureModeAsync(lease, state, compressed: offset == 0, cancellationToken).ConfigureAwait(false);
                Stream data;
                try
                {
                    data = await lease.Client.OpenRead(Command(path), FtpDataType.Binary, offset, -1L, cancellationToken).ConfigureAwait(false);
                }
                catch (FtpCommandException refused)
                {
                    StorageItem? item = await StatAsync(lease, state, relative, cancellationToken).ConfigureAwait(false);
                    lease.MarkReusable();
                    return item switch
                    {
                        null => throw StorageException.NotFound(file, refused),
                        { IsFolder: true } => throw StorageException.WrongItemType(file, ItemKind.File),
                        { Size: { } size } when offset >= size => new MemoryStream([], writable: false),
                        _ => throw FtpErrors.Map(refused, "Opening a file"),
                    };
                }

                handedOver = true;
                return new FtpReadStream(lease, data, compressed, length, state.Settings.RequestTimeout, state.Pool, state.Builder, _logger);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lease.MarkBroken();
                throw;
            }
            catch (StorageException exception) when (exception.InnerException is null or FtpCommandException)
            {
                lease.MarkReusable();
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                lease.MarkBroken();
                if (attempt == 0 && lease.FromIdle && IsDeadConnection(exception))
                {
                    FtpLog.StaleConnection(_logger, exception);
                    continue;
                }

                throw FtpErrors.Map(exception, "Opening a file");
            }
            finally
            {
                if (!handedOver)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        ConnectedState state = RequireConnected();
        ProviderInfo info = Info;

        StoragePath? leftover = null;
        try
        {
            return await WithConnectionAsync(
                "Uploading a file",
                async (lease, token) =>
                {
                    UploadPlacement placement = await PlaceUploadAsync(lease, state, info, target, options.Conflict, token).ConfigureAwait(false);
                    StoragePath parentPath = ServerPath(state, placement.Target.Parent);
                    StoragePath targetPath = ServerPath(state, placement.Target);
                    StoragePath temporary = parentPath.Child(TemporaryName("tmp"));

                    long sent;
                    bool direct = false;
                    leftover = temporary;
                    try
                    {
                        sent = await StoreAsync(lease, state, temporary, content, length, append: false, progress, 0, token).ConfigureAwait(false);
                    }
                    catch (StorageException refused) when (IsRefusedBeforeData(refused))
                    {
                        // The server will not take the temporary name (hidden names forbidden, upload-only
                        // folders without rename): write the target itself. Nothing was read from the content yet.
                        FtpLog.DirectUploadFallback(_logger, parentPath.Value);
                        leftover = placement.Existed ? null : targetPath;
                        direct = true;
                        sent = await StoreAsync(lease, state, targetPath, content, length, append: false, progress, 0, token).ConfigureAwait(false);
                    }

                    if (!direct)
                    {
                        await RenameOverAsync(lease, temporary, targetPath, replace: true, token).ConfigureAwait(false);
                    }

                    leftover = null;
                    await ApplyTimesAsync(lease, state, targetPath, options.ModifiedUtc, options.CreatedUtc, token).ConfigureAwait(false);
                    StorageItem stored = await StatAsync(lease, state, placement.Target, token).ConfigureAwait(false)
                        ?? StorageItem.File(placement.Target.ToItemId(), placement.Target.Name, sent, placement.Target.Parent.ToItemId());
                    if (stored.Size is { } size && size != sent)
                    {
                        throw StorageException.Integrity(
                            string.Create(CultureInfo.InvariantCulture, $"{sent} bytes were sent, the server stored {size}"),
                            stored.Id);
                    }

                    return stored with { Name = placement.Target.Name };
                },
                cancellationToken,
                idempotent: false).ConfigureAwait(false);
        }
        catch (Exception) when (leftover is { } partial)
        {
            await DeleteQuietlyAsync(state, partial).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Where an upload lands, after the conflict rule was applied.</summary>
    private sealed record UploadPlacement(StoragePath Target, bool Existed);

    /// <summary>
    /// Resolves an upload target: the existing file to replace, or a new child of an existing folder with the
    /// conflict rule applied (fail, replace a file, or pick a free name).
    /// </summary>
    private async Task<UploadPlacement> PlaceUploadAsync(FtpLease lease, ConnectedState state, ProviderInfo info, UploadTarget target, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existingId)
        {
            StoragePath existing = RelativePath(existingId);
            StorageItem? item = await StatAsync(lease, state, existing, cancellationToken).ConfigureAwait(false);
            return item switch
            {
                null => throw StorageException.NotFound(existingId),
                { IsFolder: true } => throw StorageException.WrongItemType(existingId, ItemKind.File),
                _ => new UploadPlacement(existing, Existed: true),
            };
        }

        ItemId parentId = target.Parent!.Value;
        string name = target.Name!;
        ValidateNewName(state, name, info);
        StoragePath parent = RelativePath(parentId);
        StorageItem? folder = await StatAsync(lease, state, parent, cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            throw StorageException.NotFound(parentId);
        }

        if (!folder.IsFolder)
        {
            throw StorageException.WrongItemType(parentId, ItemKind.Folder);
        }

        StoragePath child = parent.Child(name);
        StorageItem? taken = await StatAsync(lease, state, child, cancellationToken).ConfigureAwait(false);
        if (taken is null)
        {
            return new UploadPlacement(child, Existed: false);
        }

        return conflict switch
        {
            ConflictPolicy.Fail => throw StorageException.AlreadyExists(parentId, name),
            ConflictPolicy.Replace when taken.IsFolder => throw StorageException.WrongItemType(taken.Id, ItemKind.File),
            ConflictPolicy.Replace => new UploadPlacement(child, Existed: true),
            _ => new UploadPlacement(await FreeNameAsync(lease, state, parent, name, cancellationToken).ConfigureAwait(false), Existed: false),
        };
    }

    /// <summary>The first of "name (2).ext", "name (3).ext", ... that is not taken in the folder.</summary>
    private async Task<StoragePath> FreeNameAsync(FtpLease lease, ConnectedState state, StoragePath parent, string name, CancellationToken cancellationToken)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        if (stem.Length == 0)
        {
            stem = name;
            extension = string.Empty;
        }

        for (int number = 2; number < 10_000; number++)
        {
            StoragePath candidate = parent.Child(string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}"));
            if (await StatAsync(lease, state, candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent.ToItemId(), name);
    }

    /// <summary>A hidden name for a file that is being uploaded, unique to this upload.</summary>
    private static string TemporaryName(string kind) =>
        string.Create(CultureInfo.InvariantCulture, $".drivio-{Guid.NewGuid():N}.{kind}");

    /// <summary>Whether a failed transfer was refused by the server before any content was read.</summary>
    private static bool IsRefusedBeforeData(StorageException exception) =>
        exception.Data.Contains(RefusedBeforeDataKey) && exception.Kind is StorageErrorKind.AccessDenied or StorageErrorKind.InvalidName or StorageErrorKind.NotSupported;

    private const string RefusedBeforeDataKey = "ftp.refusedBeforeData";

    /// <summary>
    /// Sends content to a server file with <c>STOR</c> (or <c>APPE</c>), compressed with <c>MODE Z</c> where
    /// wanted, and reads the server's closing reply. Exactly <paramref name="length"/> bytes are sent when it
    /// is given; the content ending early is an integrity failure.
    /// </summary>
    /// <returns>The number of bytes sent.</returns>
    private async Task<long> StoreAsync(
        FtpLease lease,
        ConnectedState state,
        StoragePath path,
        Stream content,
        long? length,
        bool append,
        IProgress<long>? progress,
        long progressBase,
        CancellationToken cancellationToken)
    {
        bool compressed = await EnsureModeAsync(lease, state, compressed: true, cancellationToken).ConfigureAwait(false);
        Stream data;
        try
        {
            data = append
                ? await lease.Client.OpenAppend(Command(path), FtpDataType.Binary, -1L, cancellationToken).ConfigureAwait(false)
                : await lease.Client.OpenWrite(Command(path), FtpDataType.Binary, -1L, cancellationToken).ConfigureAwait(false);
        }
        catch (FtpCommandException refused)
        {
            StorageException mapped = FtpErrors.Map(refused, append ? "Appending to a file" : "Storing a file");
            mapped.Data[RefusedBeforeDataKey] = true;
            throw mapped;
        }

        long sent = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        Stream sink = compressed ? new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true) : data;
        bool completed = false;
        try
        {
            long lastReport = 0;
            long reportedAt = Environment.TickCount64;
            while (length is null || sent < length)
            {
                int wanted = length is { } total ? (int)Math.Min(buffer.Length, total - sent) : buffer.Length;
                int read = await content.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(state.Settings.RequestTimeout);
                    try
                    {
                        await sink.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException("The server stopped accepting data.", exception);
                    }
                }

                sent += read;
                if (progress is not null && Environment.TickCount64 - reportedAt >= ProgressInterval.TotalMilliseconds)
                {
                    progress.Report(progressBase + sent);
                    lastReport = sent;
                    reportedAt = Environment.TickCount64;
                }
            }

            if (length is { } expected && sent < expected)
            {
                throw StorageException.Integrity(string.Create(CultureInfo.InvariantCulture, $"the content ended after {sent} of {expected} bytes"));
            }

            if (!ReferenceEquals(sink, data))
            {
                await sink.DisposeAsync().ConfigureAwait(false);
            }

            await data.DisposeAsync().ConfigureAwait(false);
            completed = true;
            using var closing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            closing.CancelAfter(state.Settings.RequestTimeout);
            FtpReply reply = await lease.Client.GetReply(closing.Token).ConfigureAwait(false);
            if (!reply.Success)
            {
                throw FtpErrors.FromReply(reply, append ? "Appending to a file" : "Storing a file");
            }

            await SettleAsync(lease.Client, cancellationToken).ConfigureAwait(false);
            if (progress is not null && lastReport != sent)
            {
                progress.Report(progressBase + sent);
            }

            return sent;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!completed)
            {
                // The transfer is unfinished: the control connection is not reused, and the data connection
                // is closed without waiting for the server.
                lease.MarkBroken();
                await state.Builder.CloseQuietlyAsync(lease.Client).ConfigureAwait(false);
                await DisposeQuietlyAsync(sink, data).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Waits until the server takes commands again after a transfer. Some servers send the closing reply of a
    /// transfer before they finish it and refuse the next command for a moment ("503 parallel commands").
    /// <c>TYPE I</c> - harmless, the session is binary anyway, and unlike <c>NOOP</c> not accepted during a
    /// transfer - is repeated until it is accepted, so that the next real command is not refused.
    /// </summary>
    internal static async Task SettleAsync(AsyncFtpClient client, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            FtpReply reply = await client.Execute("TYPE I", cancellationToken).ConfigureAwait(false);
            if (reply.Success || FtpErrors.ParseCode(reply.Code) != 503)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DisposeQuietlyAsync(Stream sink, Stream data)
    {
        try
        {
            if (!ReferenceEquals(sink, data))
            {
                await sink.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(_logger, exception);
        }

        try
        {
            await data.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.CloseFailed(_logger, exception);
        }
    }

    /// <summary>
    /// Renames <paramref name="source"/> to <paramref name="target"/>. With <paramref name="replace"/> an
    /// existing target is replaced: in one step where the server overwrites on rename, otherwise by deleting
    /// the target first.
    /// </summary>
    private static async Task RenameOverAsync(FtpLease lease, StoragePath source, StoragePath target, bool replace, CancellationToken cancellationToken)
    {
        await LeaveFolderAsync(lease, source, cancellationToken).ConfigureAwait(false);
        try
        {
            await RenameAsync(lease, source, target, cancellationToken).ConfigureAwait(false);
        }
        catch (FtpCommandException first) when (replace)
        {
            FtpReply dele = await lease.Client.Execute("DELE " + Command(target), cancellationToken).ConfigureAwait(false);
            if (!dele.Success)
            {
                throw FtpErrors.Map(first, "Renaming over an existing file");
            }

            await RenameAsync(lease, source, target, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>RNFR</c> and <c>RNTO</c>. A "bad sequence" answer (503) means the server lost the pair - some servers
    /// refuse a command for a moment after a transfer - and the pair is sent again after a short pause.
    /// </summary>
    private static async Task RenameAsync(FtpLease lease, StoragePath source, StoragePath target, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await lease.Client.Rename(Command(source), Command(target), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (FtpCommandException refused) when (FtpErrors.ParseCode(refused.CompletionCode) == 503 && attempt < 10)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Sets the modification and creation time where the server can; failures are logged, not reported.</summary>
    private async Task ApplyTimesAsync(FtpLease lease, ConnectedState state, StoragePath path, DateTimeOffset? modified, DateTimeOffset? created, CancellationToken cancellationToken)
    {
        try
        {
            if (modified is { } m && state.Features.CanSetModifiedTime)
            {
                await SetModifiedAsync(lease, state, path, m, cancellationToken).ConfigureAwait(false);
            }

            if (created is { } c && state.Features.CanSetCreatedTime)
            {
                await SetCreatedAsync(lease, path, c, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (StorageException exception)
        {
            FtpLog.SetTimesFailed(_logger, path.Value, exception);
        }
    }

    /// <summary>Deletes a leftover file on a connection of its own, ignoring the caller's cancellation; failures are logged.</summary>
    private async Task DeleteQuietlyAsync(ConnectedState state, StoragePath path)
    {
        using var timeout = new CancellationTokenSource(CleanupTimeout);
        try
        {
            FtpLease lease = await state.Pool.RentAsync(timeout.Token).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                FtpReply reply = await lease.Client.Execute("DELE " + Command(path), timeout.Token).ConfigureAwait(false);
                lease.MarkReusable();
                if (!reply.Success && FtpErrors.ParseCode(reply.Code) != 550)
                {
                    FtpLog.TemporaryCleanupFailed(_logger, path.Value, FtpErrors.FromReply(reply, "Removing a temporary upload"));
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            FtpLog.TemporaryCleanupFailed(_logger, path.Value, exception);
        }
    }
}
