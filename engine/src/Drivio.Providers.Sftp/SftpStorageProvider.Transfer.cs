using System.Globalization;
using System.Runtime.ExceptionServices;
using Drivio.Core.Storage;
using Drivio.Providers.Sftp.Internal;
using Renci.SshNet.Sftp;
using OpenFlags = Drivio.Providers.Sftp.Internal.SftpRawSession.OpenFlags;

namespace Drivio.Providers.Sftp;

public sealed partial class SftpStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// The stream reads through one SFTP file handle with read-ahead and keeps its pooled connection until it
    /// is disposed. <see cref="ReadOptions.IfVersion"/> is ignored: SFTP items carry no version token.
    /// Pipes, sockets and devices are refused as <see cref="StorageErrorKind.ContentUnavailable"/>.
    /// </remarks>
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        string path = RemotePath.ToServer(state.Root, file);
        for (int attempt = 0; ; attempt++)
        {
            SftpLease lease = await AcquireAsync(state, "Opening a file", cancellationToken).ConfigureAwait(false);
            try
            {
                SftpFileAttributes attributes = await RequireFileAsync(lease.Connection, state, path, file, cancellationToken).ConfigureAwait(false);
                if ((attributes.Size >= 0 && offset >= attributes.Size) || length == 0)
                {
                    lease.Dispose();
                    return new MemoryStream([], writable: false);
                }

                SftpFileStream stream = await lease.Connection.Client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
                if (offset > 0)
                {
                    try
                    {
                        stream.Seek(offset, SeekOrigin.Begin);
                    }
                    catch
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }

                return new SftpReadStream(stream, lease, file, length);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                lease.Dispose();
                throw;
            }
            catch (StorageException)
            {
                lease.Dispose();
                throw;
            }
            catch (Exception exception) when (!IsCallerError(exception))
            {
                bool lost = SftpErrors.IsConnectionLoss(exception) || !lease.Connection.IsUsable;
                if (lost)
                {
                    lease.MarkBroken();
                }

                lease.Dispose();
                if (lost && attempt == 0)
                {
                    SftpLog.RetryingAfterConnectionLoss(_logger, "Opening a file");
                    continue;
                }

                throw SftpErrors.Map(exception, "Opening a file", file);
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The content goes to a temporary name in the target folder with several write requests in flight, gets
    /// its modification time and (when it replaces a file) the permissions of the file it replaces, and is then
    /// renamed over the target in one step. A failed or cancelled upload leaves the target as it was. A
    /// symbolic link as target is written through in place, so that the link stays a link.
    /// </remarks>
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (options.AllowPartialNewFile && (target.IsReplace || options.Conflict != ConflictPolicy.Fail))
        {
            throw new ArgumentException("A partial upload must have an exclusive new name.", nameof(options));
        }
        ItemId? subject = target.Existing ?? target.Parent;
        SftpLease lease = await AcquireAsync(state, "Uploading a file", cancellationToken).ConfigureAwait(false);
        try
        {
            UploadDestination destination = await ResolveDestinationAsync(lease.Connection, state, target, options.Conflict, cancellationToken).ConfigureAwait(false);
            if (destination.InPlace)
            {
                return await WriteInPlaceAsync(lease.Connection, state, destination, content, length, progress, cancellationToken).ConfigureAwait(false);
            }

            if (options.AllowPartialNewFile)
            {
                // The speed test records the destination before any transfer. EXCL prevents replacing a file
                // another client may have created after the destination lookup.
                byte[] probe = await OpenNewFileAsync(lease.Connection, destination, destination.Path, cancellationToken).ConfigureAwait(false);
                bool probeOpen = true;
                try
                {
                    await SftpWriter.WriteAsync(lease.Connection.Raw, probe, 0, content, length, progress, _clock, cancellationToken).ConfigureAwait(false);
                    SftpFileAttributes attributes = await lease.Connection.Raw.FStatAsync(probe, cancellationToken).ConfigureAwait(false);
                    await lease.Connection.Raw.CloseAsync(probe, cancellationToken).ConfigureAwait(false);
                    probeOpen = false;
                    return ToItem(destination.Id, destination.Name, destination.ParentId, attributes, null);
                }
                finally
                {
                    if (probeOpen)
                    {
                        await CloseQuietlyAsync(lease.Connection, probe).ConfigureAwait(false);
                    }
                }
            }

            string temporary = RemotePath.Child(destination.ParentPath, RemotePath.TemporaryName("part"));
            byte[] handle = await OpenNewFileAsync(lease.Connection, destination, temporary, cancellationToken).ConfigureAwait(false);
            bool open = true;
            bool committed = false;
            try
            {
                await SftpWriter.WriteAsync(lease.Connection.Raw, handle, 0, content, length, progress, _clock, cancellationToken).ConfigureAwait(false);
                SftpFileAttributes attributes = await lease.Connection.Raw.FStatAsync(handle, cancellationToken).ConfigureAwait(false);
                open = false;
                await lease.Connection.Raw.CloseAsync(handle, cancellationToken).ConfigureAwait(false);
                attributes = await FinishAttributesAsync(lease.Connection, temporary, attributes, options.ModifiedUtc, destination.Existing, cancellationToken).ConfigureAwait(false);
                await RenameIntoPlaceAsync(lease.Connection, state, temporary, destination.Path, destination.Overwrite, destination.Id, cancellationToken).ConfigureAwait(false);
                committed = true;
                return ToItem(destination.Id, destination.Name, destination.ParentId, attributes, null);
            }
            finally
            {
                if (!committed)
                {
                    await DiscardTemporaryAsync(lease.Connection, open ? handle : null, temporary).ConfigureAwait(false);
                }
            }
        }
        catch (SourceStreamException source)
        {
            // The caller's stream failed: that is the caller's failure, reported as it was raised.
            ExceptionDispatchInfo.Throw(source.InnerException!);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!IsCallerError(exception))
        {
            if (SftpErrors.IsConnectionLoss(exception))
            {
                lease.MarkBroken();
            }

            throw SftpErrors.Map(exception, "Uploading a file", subject);
        }
        finally
        {
            lease.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------ writing in place

    /// <summary>
    /// Rewrites <paramref name="length"/> bytes of an existing file in place, starting at
    /// <paramref name="offset"/>, without sending the rest of the file (<see cref="ProviderCapabilities.RandomWrite"/>).
    /// The file grows when the range ends after its end. Not atomic: a failure may leave part of the range written.
    /// </summary>
    /// <param name="file">Handle of an existing file (or of a link to one).</param>
    /// <param name="offset">First byte to write; not negative.</param>
    /// <param name="content">The bytes, read from the stream's current position; not disposed.</param>
    /// <param name="length">Number of bytes to write; not negative.</param>
    /// <param name="progress">Receives the cumulative number of bytes acknowledged; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The file as the server reports it afterwards.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotFound"/>, <see cref="StorageErrorKind.WrongItemType"/>,
    /// <see cref="StorageErrorKind.Integrity"/> (the content ended early), or a connection-level kind.
    /// </exception>
    public Task<StorageItem> WriteAtAsync(ItemId file, long offset, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(content);
        return WriteExistingAsync(file, offset, append: false, content, length, progress, cancellationToken);
    }

    /// <summary>
    /// Appends bytes to the end of an existing file without sending the rest of it
    /// (<see cref="ProviderCapabilities.Append"/>).
    /// </summary>
    /// <param name="file">Handle of an existing file (or of a link to one).</param>
    /// <param name="content">The bytes, read from the stream's current position; not disposed.</param>
    /// <param name="length">Number of bytes; <c>null</c> to read the stream to its end.</param>
    /// <param name="progress">Receives the cumulative number of bytes acknowledged; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The file as the server reports it afterwards.</returns>
    /// <exception cref="StorageException">As for <see cref="WriteAtAsync"/>.</exception>
    public Task<StorageItem> AppendAsync(ItemId file, Stream content, long? length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        return WriteExistingAsync(file, 0, append: true, content, length, progress, cancellationToken);
    }

    /// <summary>
    /// Truncates or extends an existing file to <paramref name="length"/> bytes on the server (bytes added at
    /// the end read as zeros).
    /// </summary>
    /// <param name="file">Handle of an existing file (or of a link to one).</param>
    /// <param name="length">The new length; not negative.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The file as the server reports it afterwards.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/>, <see cref="StorageErrorKind.WrongItemType"/>, or a connection-level kind.</exception>
    public async Task<StorageItem> SetLengthAsync(ItemId file, long length, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        string path = RemotePath.ToServer(state.Root, file);
        return await RunAsync(
            "Changing the length of a file",
            file,
            idempotent: true,
            async (lease, ct) =>
            {
                SftpFileAttributes attributes = await RequireFileAsync(lease.Connection, state, path, file, ct).ConfigureAwait(false);
                attributes.Size = length;
                SftpRawSession raw = lease.Connection.Raw;
                await Blocking.RunAsync(() => raw.SetStat(path, attributes), ct).ConfigureAwait(false);
                return await StatAsync(lease.Connection, state, file, ct).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<StorageItem> WriteExistingAsync(ItemId file, long offset, bool append, Stream content, long? length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        string path = RemotePath.ToServer(state.Root, file);
        SftpLease lease = await AcquireAsync(state, "Writing into a file", cancellationToken).ConfigureAwait(false);
        try
        {
            await RequireFileAsync(lease.Connection, state, path, file, cancellationToken).ConfigureAwait(false);
            SftpRawSession raw = lease.Connection.Raw;
            byte[] handle = await raw.OpenAsync(path, append ? OpenFlags.Write | OpenFlags.Append : OpenFlags.Write, cancellationToken).ConfigureAwait(false);
            try
            {
                long start = offset;
                if (append)
                {
                    SftpFileAttributes current = await raw.FStatAsync(handle, cancellationToken).ConfigureAwait(false);
                    start = Math.Max(0, current.Size);
                }

                await SftpWriter.WriteAsync(raw, handle, start, content, length, progress, _clock, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await CloseQuietlyAsync(lease.Connection, handle).ConfigureAwait(false);
            }

            return await StatAsync(lease.Connection, state, file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
        }
        catch (SourceStreamException source)
        {
            ExceptionDispatchInfo.Throw(source.InnerException!);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!IsCallerError(exception))
        {
            if (SftpErrors.IsConnectionLoss(exception))
            {
                lease.MarkBroken();
            }

            throw SftpErrors.Map(exception, "Writing into a file", file);
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async Task<StorageItem> WriteInPlaceAsync(
        SftpConnection connection,
        ConnectedState state,
        UploadDestination destination,
        Stream content,
        long? length,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        // The server opens the link's target; truncating and writing it keeps the link a link.
        SftpRawSession raw = connection.Raw;
        byte[] handle = await raw.OpenAsync(destination.Path, OpenFlags.Write | OpenFlags.Truncate, cancellationToken).ConfigureAwait(false);
        try
        {
            await SftpWriter.WriteAsync(raw, handle, 0, content, length, progress, _clock, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await CloseQuietlyAsync(connection, handle).ConfigureAwait(false);
        }

        return await StatAsync(connection, state, destination.Id, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(destination.Id);
    }

    // ------------------------------------------------------------------------------------ shared upload steps

    /// <summary>The attributes of an existing file; a link is followed. Fails for folders, special files and missing items.</summary>
    private async Task<SftpFileAttributes> RequireFileAsync(SftpConnection connection, ConnectedState state, string path, ItemId file, CancellationToken cancellationToken)
    {
        SftpFileAttributes attributes = await TryLStatAsync(connection, path, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(file);
        if (attributes.IsSymbolicLink)
        {
            ResolvedLink link = await ResolveLinkAsync(connection, state, path, cancellationToken).ConfigureAwait(false)
                ?? throw new StorageException(StorageErrorKind.NotFound, "The symbolic link points to nothing.") { ItemId = file };
            attributes = link.Attributes;
        }

        if (attributes.IsDirectory)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (!attributes.IsRegularFile && (Mode(attributes) & 0xFFF) != 0)
        {
            throw StorageException.ContentUnavailable(file, "it is a pipe, socket or device, not a regular file");
        }

        return attributes;
    }

    /// <summary>Where an upload goes, after the conflict rule was applied.</summary>
    private sealed record UploadDestination(
        string ParentPath,
        string Path,
        string Name,
        ItemId Id,
        ItemId ParentId,
        SftpFileAttributes? Existing,
        bool InPlace,
        bool Overwrite);

    private async Task<UploadDestination> ResolveDestinationAsync(
        SftpConnection connection,
        ConnectedState state,
        UploadTarget target,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            string path = RemotePath.ToServer(state.Root, existing);
            SftpFileAttributes attributes = await TryLStatAsync(connection, path, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existing);
            bool inPlace = false;
            if (attributes.IsSymbolicLink && await ResolveLinkAsync(connection, state, path, cancellationToken).ConfigureAwait(false) is { } link)
            {
                attributes = link.Attributes;
                inPlace = true;
            }

            if (attributes.IsDirectory)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            StoragePath storagePath = existing.ToPath();
            return new UploadDestination(RemotePath.Parent(path), path, storagePath.Name, existing, storagePath.Parent.ToItemId(), attributes, inPlace, Overwrite: true);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        CheckName(name);
        string parentPath = RemotePath.ToServer(state.Root, parent);
        string finalPath = RemotePath.Child(parentPath, name);
        SftpFileAttributes? current = await TryLStatAsync(connection, finalPath, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return new UploadDestination(parentPath, finalPath, name, ChildId(parent, name), parent, null, InPlace: false, Overwrite: false);
        }

        switch (conflict)
        {
            case ConflictPolicy.Fail:
                throw StorageException.AlreadyExists(parent, name);
            case ConflictPolicy.Rename:
                string free = await FindFreeNameAsync(connection, parentPath, name, isFolder: false, parent, cancellationToken).ConfigureAwait(false);
                return new UploadDestination(parentPath, RemotePath.Child(parentPath, free), free, ChildId(parent, free), parent, null, InPlace: false, Overwrite: false);
            default:
                bool inPlace = false;
                SftpFileAttributes effective = current;
                if (current.IsSymbolicLink && await ResolveLinkAsync(connection, state, finalPath, cancellationToken).ConfigureAwait(false) is { } link)
                {
                    effective = link.Attributes;
                    inPlace = true;
                }

                if (effective.IsDirectory)
                {
                    throw StorageException.WrongItemType(ChildId(parent, name), ItemKind.File);
                }

                return new UploadDestination(parentPath, finalPath, name, ChildId(parent, name), parent, effective, inPlace, Overwrite: true);
        }
    }

    private void CheckName(string name)
    {
        if (!StoragePath.IsValidSegment(name))
        {
            throw StorageException.InvalidName(name, "a name cannot be empty, '.', '..' or contain '/'");
        }

        if (RemotePath.IsTemporaryName(name))
        {
            throw StorageException.InvalidName(name, "the name is reserved for files being uploaded");
        }

        NameProblem problem = _info.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }

        if (_state is { } state)
        {
            try
            {
                _ = state.Settings.Encoding.GetByteCount(name);
            }
            catch (System.Text.EncoderFallbackException exception)
            {
                throw new StorageException(StorageErrorKind.InvalidName, "The name cannot be written in the drive's file-name encoding.", exception);
            }
        }
    }

    private static async Task<string> FindFreeNameAsync(SftpConnection connection, string parentPath, string name, bool isFolder, ItemId parent, CancellationToken cancellationToken)
    {
        foreach (string candidate in RemotePath.AlternativeNames(name, isFolder))
        {
            if (await TryLStatAsync(connection, RemotePath.Child(parentPath, candidate), cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    /// <summary>Creates the temporary file; a missing or wrong parent is reported as such.</summary>
    private async Task<byte[]> OpenNewFileAsync(SftpConnection connection, UploadDestination destination, string temporary, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.Raw.OpenAsync(temporary, OpenFlags.Write | OpenFlags.Create | OpenFlags.Exclusive, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.StatusOf(exception) is StatusCode.NoSuchFile or StatusCode.Failure)
        {
            SftpFileAttributes? parent = await TryLStatAsync(connection, destination.ParentPath, cancellationToken).ConfigureAwait(false);
            if (parent is null)
            {
                throw StorageException.NotFound(destination.ParentId, exception);
            }

            if (!parent.IsDirectory && !parent.IsSymbolicLink)
            {
                throw StorageException.WrongItemType(destination.ParentId, ItemKind.Folder);
            }

            throw;
        }
    }

    /// <summary>
    /// Gives a freshly written file its modification time and, when it replaces a file, that file's permission
    /// bits. The permissions are carried over on a best-effort basis; the time is part of the upload.
    /// </summary>
    private async Task<SftpFileAttributes> FinishAttributesAsync(
        SftpConnection connection,
        string path,
        SftpFileAttributes attributes,
        DateTimeOffset? modifiedUtc,
        SftpFileAttributes? replaced,
        CancellationToken cancellationToken)
    {
        int replacedMode = replaced is null ? 0 : Mode(replaced) & 0x1FF;
        bool copyMode = replacedMode != 0 && replacedMode != (Mode(attributes) & 0x1FF);
        if (modifiedUtc is null && !copyMode)
        {
            return attributes;
        }

        SftpRawSession raw = connection.Raw;
        if (copyMode)
        {
            attributes.SetPermissions(OctalDigits(replacedMode));
            if (modifiedUtc is { } both)
            {
                attributes.LastWriteTimeUtc = ToUnixRange(both).UtcDateTime;
            }

            try
            {
                await Blocking.RunAsync(() => raw.SetStat(path, attributes), cancellationToken).ConfigureAwait(false);
                return attributes;
            }
            catch (Renci.SshNet.Common.SftpException exception)
            {
                // The server would not take the permission bits; the time alone is still required.
                SftpLog.RequestFailed(_logger, "setstat permissions", path, exception);
                attributes = await raw.LStatAsync(path, cancellationToken).ConfigureAwait(false);
                if (modifiedUtc is null)
                {
                    return attributes;
                }
            }
        }

        attributes.LastWriteTimeUtc = ToUnixRange(modifiedUtc!.Value).UtcDateTime;
        await Blocking.RunAsync(() => raw.SetStat(path, attributes), cancellationToken).ConfigureAwait(false);
        return attributes;
    }

    /// <summary>
    /// Puts a finished temporary file in place. Without replacement the plain rename of SFTP version 3 is used,
    /// which never replaces anything; with replacement the posix-rename extension replaces atomically, and
    /// without it the old file is first renamed aside and removed only after the new one is in place.
    /// </summary>
    private async Task RenameIntoPlaceAsync(SftpConnection connection, ConnectedState state, string from, string to, bool overwrite, ItemId target, CancellationToken cancellationToken)
    {
        SftpRawSession raw = connection.Raw;
        if (!overwrite)
        {
            try
            {
                await raw.RenameAsync(from, to, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (!SftpErrors.IsConnectionLoss(exception) && exception is not OperationCanceledException)
            {
                if (await TryLStatAsync(connection, to, cancellationToken).ConfigureAwait(false) is not null)
                {
                    throw new StorageException(StorageErrorKind.AlreadyExists, "The target name was taken while the upload ran.", exception) { ItemId = target };
                }

                throw;
            }
        }

        if (state.PosixRename)
        {
            try
            {
                await Blocking.RunAsync(() => raw.PosixRename(from, to), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is NotSupportedException || SftpErrors.StatusOf(exception) == StatusCode.OperationUnsupported)
            {
                state.PosixRename = false;
                SftpLog.ExtensionUnavailable(_logger, Extensions.PosixRename, exception);
            }
        }

        string? aside = null;
        if (await TryLStatAsync(connection, to, cancellationToken).ConfigureAwait(false) is not null)
        {
            aside = RemotePath.Child(RemotePath.Parent(to), RemotePath.TemporaryName("old"));
            await raw.RenameAsync(to, aside, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await raw.RenameAsync(from, to, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (aside is not null)
        {
            await RestoreAsideAsync(connection, aside, to).ConfigureAwait(false);
            throw;
        }

        if (aside is not null)
        {
            await RemoveQuietlyAsync(connection, aside).ConfigureAwait(false);
        }
    }

    private async Task RestoreAsideAsync(SftpConnection connection, string aside, string original)
    {
        using var limit = new CancellationTokenSource(SftpDefaults.CleanupTimeout);
        try
        {
            await connection.Raw.RenameAsync(aside, original, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SftpLog.CleanupFailed(_logger, SftpErrors.Map(exception, "Restoring a file").Kind);
            SftpLog.CleanupFailedPath(_logger, aside, exception);
        }
    }

    /// <summary>Closes and removes a temporary file after a failed or cancelled transfer, within a time limit of its own.</summary>
    private async Task DiscardTemporaryAsync(SftpConnection connection, byte[]? handle, string path)
    {
        if (handle is not null)
        {
            await CloseQuietlyAsync(connection, handle).ConfigureAwait(false);
        }

        await RemoveQuietlyAsync(connection, path).ConfigureAwait(false);
    }

    private async Task RemoveQuietlyAsync(SftpConnection connection, string path)
    {
        if (!connection.IsUsable)
        {
            SftpLog.CleanupFailed(_logger, StorageErrorKind.Offline);
            SftpLog.CleanupFailedPath(_logger, path, new StorageException(StorageErrorKind.Offline, "The connection was lost."));
            return;
        }

        using var limit = new CancellationTokenSource(SftpDefaults.CleanupTimeout);
        try
        {
            await connection.Raw.RemoveAsync(path, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.IsNotFound(exception))
        {
            // Already gone.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SftpLog.CleanupFailed(_logger, SftpErrors.Map(exception, "Removing a temporary file").Kind);
            SftpLog.CleanupFailedPath(_logger, path, exception);
        }
    }

    /// <summary>Clamps a time into the range SFTP version 3 can carry (unsigned seconds since 1970) and drops the fraction.</summary>
    internal static DateTimeOffset ToUnixRange(DateTimeOffset time)
    {
        long seconds = Math.Clamp(time.ToUnixTimeSeconds(), 0, uint.MaxValue);
        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    /// <summary>The permission bits as the three octal digits the client library's setter takes, for example 644.</summary>
    private static short OctalDigits(int mode) =>
        (short)((((mode >> 6) & 7) * 100) + (((mode >> 3) & 7) * 10) + (mode & 7));
}
