using Drivio.Core.Storage;
using Drivio.Providers.Sftp.Internal;
using Renci.SshNet.Sftp;
using OpenFlags = Drivio.Providers.Sftp.Internal.SftpRawSession.OpenFlags;

namespace Drivio.Providers.Sftp;

public sealed partial class SftpStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentNullException.ThrowIfNull(name);
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(name);
        string parentPath = RemotePath.ToServer(state.Root, parent);
        string path = RemotePath.Child(parentPath, name);
        ItemId id = ChildId(parent, name);
        return await RunAsync(
            "Creating a folder",
            id,
            idempotent: false,
            async (lease, ct) =>
            {
                SftpConnection connection = lease.Connection;
                await RequireFolderAsync(connection, state, parentPath, parent, ct).ConfigureAwait(false);
                if (await TryLStatAsync(connection, path, ct).ConfigureAwait(false) is not null)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                try
                {
                    await connection.Raw.MakeDirectoryAsync(path, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (!SftpErrors.IsConnectionLoss(exception) && exception is not OperationCanceledException)
                {
                    if (await TryLStatAsync(connection, path, ct).ConfigureAwait(false) is not null)
                    {
                        throw new StorageException(StorageErrorKind.AlreadyExists, "The name was taken while the folder was being created.", exception) { ItemId = parent };
                    }

                    throw;
                }

                return await StatAsync(connection, state, id, ct).ConfigureAwait(false) ?? throw StorageException.NotFound(id);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One SFTP rename moves files and folders alike. Replacing an existing file uses the posix-rename
    /// extension, or renames the existing file aside and removes it once the move succeeded. A move the server
    /// cannot do as a rename (across file systems) runs as an <c>mv</c> command where the server allows
    /// commands. A symbolic link is moved as a link.
    /// </remarks>
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentNullException.ThrowIfNull(newName);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        if (item.ToPath().IsRoot)
        {
            throw StorageException.AccessDenied("moving the root folder", item);
        }

        CheckName(newName);
        string source = RemotePath.ToServer(state.Root, item);
        string parentPath = RemotePath.ToServer(state.Root, newParent);
        return await RunAsync(
            "Moving an item",
            item,
            idempotent: false,
            async (lease, ct) =>
            {
                SftpConnection connection = lease.Connection;
                SftpFileAttributes sourceAttributes = await TryLStatAsync(connection, source, ct).ConfigureAwait(false)
                    ?? throw StorageException.NotFound(item);
                string name = newName;
                string target = RemotePath.Child(parentPath, name);
                if (string.Equals(source, target, StringComparison.Ordinal))
                {
                    return await StatAsync(connection, state, item, ct).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
                }

                bool sourceIsFolder = sourceAttributes.IsDirectory;
                if (sourceIsFolder && target.StartsWith(source + "/", StringComparison.Ordinal))
                {
                    throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
                }

                await RequireFolderAsync(connection, state, parentPath, newParent, ct).ConfigureAwait(false);
                bool caseOnly = !state.CaseSensitive && string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
                SftpFileAttributes? existing = caseOnly ? null : await TryLStatAsync(connection, target, ct).ConfigureAwait(false);
                bool overwrite = false;
                if (existing is not null)
                {
                    switch (options.Conflict)
                    {
                        case ConflictPolicy.Fail:
                            throw StorageException.AlreadyExists(newParent, name);
                        case ConflictPolicy.Rename:
                            name = await FindFreeNameAsync(connection, parentPath, name, sourceIsFolder, newParent, ct).ConfigureAwait(false);
                            target = RemotePath.Child(parentPath, name);
                            break;
                        default:
                            if (sourceIsFolder || existing.IsDirectory)
                            {
                                throw StorageException.WrongItemType(ChildId(newParent, name), sourceIsFolder ? ItemKind.File : ItemKind.Folder);
                            }

                            overwrite = true;
                            break;
                    }
                }

                try
                {
                    await RenameIntoPlaceAsync(connection, state, source, target, overwrite, item, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (!SftpErrors.IsConnectionLoss(exception) && exception is not OperationCanceledException and not StorageException
                    && SftpErrors.StatusOf(exception) is StatusCode.Failure or StatusCode.OperationUnsupported
                    && !string.Equals(RemotePath.Parent(source), parentPath, StringComparison.Ordinal))
                {
                    // A rename across file systems fails on the server; the shell's mv copies across them.
                    CommandResult? moved = await state.Commands.RunAsync(
                        "mv -- " + SftpCommandRunner.Quote(source) + " " + SftpCommandRunner.Quote(target),
                        "move",
                        ct).ConfigureAwait(false);
                    if (moved is not { Succeeded: true })
                    {
                        throw;
                    }
                }

                ItemId movedId = ChildId(newParent, name);
                return await StatAsync(connection, state, movedId, ct).ConfigureAwait(false) ?? throw StorageException.NotFound(movedId);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// SFTP has no trash and no recursive delete: <see cref="DeleteMode.Trash"/> is refused, and a recursive
    /// delete removes the tree entry by entry. A symbolic link is removed as a link, also inside a tree; the
    /// recursion never follows a link into the folder it points to.
    /// </remarks>
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (item.ToPath().IsRoot)
        {
            throw StorageException.AccessDenied("deleting the root folder", item);
        }

        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("deleting to the trash (SFTP servers have no trash)");
        }

        string path = RemotePath.ToServer(state.Root, item);
        _ = await RunAsync(
            "Deleting an item",
            item,
            idempotent: true,
            async (lease, ct) =>
            {
                SftpConnection connection = lease.Connection;
                SftpFileAttributes? attributes = await TryLStatAsync(connection, path, ct).ConfigureAwait(false);
                if (attributes is null)
                {
                    return true;
                }

                if (!attributes.IsDirectory)
                {
                    await RemoveEntryAsync(connection, path, ct).ConfigureAwait(false);
                    return true;
                }

                if (options.Recursive)
                {
                    await DeleteTreeAsync(connection, path, ct).ConfigureAwait(false);
                    return true;
                }

                try
                {
                    await connection.Raw.RemoveDirectoryAsync(path, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (!SftpErrors.IsConnectionLoss(exception) && exception is not OperationCanceledException)
                {
                    if (SftpErrors.IsNotFound(exception))
                    {
                        return true;
                    }

                    if (await HasEntriesAsync(connection, path, ct).ConfigureAwait(false))
                    {
                        throw new StorageException(StorageErrorKind.NotEmpty, "The folder is not empty.", exception) { ItemId = item };
                    }

                    throw;
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs <c>cp</c> (with <c>-R</c> for folders) on the server when the account may run commands there; the
    /// copy is made under a temporary name and renamed into place. Otherwise, or when the command fails, the
    /// provider copies through this computer. A recursive copy through this computer copies the content of
    /// linked files and skips linked folders.
    /// </remarks>
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        ArgumentNullException.ThrowIfNull(newName);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        CheckName(newName);
        string source = RemotePath.ToServer(state.Root, item);
        string parentPath = RemotePath.ToServer(state.Root, newParent);
        SftpLease lease = await AcquireAsync(state, "Copying an item", cancellationToken).ConfigureAwait(false);
        try
        {
            SftpConnection connection = lease.Connection;
            SftpFileAttributes sourceAttributes = await TryLStatAsync(connection, source, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
            if (sourceAttributes.IsSymbolicLink)
            {
                ResolvedLink link = await ResolveLinkAsync(connection, state, source, cancellationToken).ConfigureAwait(false)
                    ?? throw new StorageException(StorageErrorKind.NotFound, "The symbolic link points to nothing.") { ItemId = item };
                sourceAttributes = link.Attributes;
            }

            bool folder = sourceAttributes.IsDirectory;
            string name = newName;
            string target = RemotePath.Child(parentPath, name);
            if (folder && (string.Equals(target, source, StringComparison.Ordinal) || target.StartsWith(source + "/", StringComparison.Ordinal)))
            {
                throw StorageException.Conflict(item, "a folder cannot be copied into itself or below itself");
            }

            await RequireFolderAsync(connection, state, parentPath, newParent, cancellationToken).ConfigureAwait(false);
            bool overwrite = false;
            if (await TryLStatAsync(connection, target, cancellationToken).ConfigureAwait(false) is { } existing)
            {
                switch (options.Conflict)
                {
                    case ConflictPolicy.Fail:
                        throw StorageException.AlreadyExists(newParent, name);
                    case ConflictPolicy.Rename:
                        name = await FindFreeNameAsync(connection, parentPath, name, folder, newParent, cancellationToken).ConfigureAwait(false);
                        target = RemotePath.Child(parentPath, name);
                        break;
                    default:
                        if (folder || existing.IsDirectory)
                        {
                            throw StorageException.WrongItemType(ChildId(newParent, name), folder ? ItemKind.File : ItemKind.Folder);
                        }

                        overwrite = true;
                        break;
                }
            }

            string temporary = RemotePath.Child(parentPath, RemotePath.TemporaryName("copy"));
            bool committed = false;
            try
            {
                bool copied = await CopyOnServerAsync(connection, state, source, temporary, folder, cancellationToken).ConfigureAwait(false);
                if (!copied)
                {
                    if (folder)
                    {
                        await CopyTreeAsync(connection, source, temporary, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await CopyFileAsync(connection, source, temporary, cancellationToken).ConfigureAwait(false);
                    }
                }

                await RenameIntoPlaceAsync(connection, state, temporary, target, overwrite, ChildId(newParent, name), cancellationToken).ConfigureAwait(false);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    await DiscardCopyAsync(connection, temporary).ConfigureAwait(false);
                }
            }

            ItemId copyId = ChildId(newParent, name);
            return await StatAsync(connection, state, copyId, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(copyId);
        }
        catch (SourceStreamException failure)
        {
            // Here the "source" is the server's own file being read for the copy.
            if (SftpErrors.IsConnectionLoss(failure.InnerException!))
            {
                lease.MarkBroken();
            }

            throw SftpErrors.Map(failure.InnerException!, "Copying an item", item);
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

            throw SftpErrors.Map(exception, "Copying an item", item);
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The modification time is set with SSH_FXP_SETSTAT at whole-second resolution (the access time is kept);
    /// SFTP version 3 has no creation time, so <paramref name="createdUtc"/> alone is refused.
    /// </remarks>
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        ConnectedState state = RequireState();
        cancellationToken.ThrowIfCancellationRequested();
        if (modifiedUtc is null && createdUtc is not null)
        {
            throw StorageException.NotSupported("setting the creation time (SFTP version 3 keeps none)");
        }

        string path = RemotePath.ToServer(state.Root, item);
        return await RunAsync(
            "Setting the modification time",
            item,
            idempotent: true,
            async (lease, ct) =>
            {
                SftpConnection connection = lease.Connection;
                SftpFileAttributes attributes = await TryLStatAsync(connection, path, ct).ConfigureAwait(false)
                    ?? throw StorageException.NotFound(item);
                if (modifiedUtc is { } time)
                {
                    if (attributes.IsSymbolicLink)
                    {
                        attributes = (await ResolveLinkAsync(connection, state, path, ct).ConfigureAwait(false))?.Attributes
                            ?? throw new StorageException(StorageErrorKind.NotFound, "The symbolic link points to nothing.") { ItemId = item };
                    }

                    attributes.LastWriteTimeUtc = ToUnixRange(time).UtcDateTime;
                    SftpRawSession raw = connection.Raw;
                    await Blocking.RunAsync(() => raw.SetStat(path, attributes), ct).ConfigureAwait(false);
                }

                return await StatAsync(connection, state, item, ct).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            },
            cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------ helpers

    private async Task RequireFolderAsync(SftpConnection connection, ConnectedState state, string path, ItemId folder, CancellationToken cancellationToken)
    {
        SftpFileAttributes attributes = await TryLStatAsync(connection, path, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(folder);
        if (attributes.IsSymbolicLink)
        {
            attributes = (await ResolveLinkAsync(connection, state, path, cancellationToken).ConfigureAwait(false))?.Attributes
                ?? throw StorageException.NotFound(folder);
        }

        if (!attributes.IsDirectory)
        {
            throw StorageException.WrongItemType(folder, ItemKind.Folder);
        }
    }

    /// <summary>Removes a file, link or special file; something already gone counts as removed.</summary>
    private static async Task RemoveEntryAsync(SftpConnection connection, string path, CancellationToken cancellationToken)
    {
        try
        {
            await connection.Raw.RemoveAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.IsNotFound(exception))
        {
            // Removed concurrently: the goal is reached.
        }
    }

    private static async Task<bool> HasEntriesAsync(SftpConnection connection, string path, CancellationToken cancellationToken)
    {
        byte[] handle = await connection.Raw.OpenDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                KeyValuePair<string, SftpFileAttributes>[] batch = await connection.Raw.ReadDirectoryAsync(handle, cancellationToken).ConfigureAwait(false);
                if (batch.Length == 0)
                {
                    return false;
                }

                if (batch.Any(static entry => entry.Key is not "." and not ".."))
                {
                    return true;
                }
            }
        }
        finally
        {
            await connection.Raw.CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The entries of a folder (without "." and ".."), read completely.</summary>
    private static async Task<List<KeyValuePair<string, SftpFileAttributes>>> ReadAllEntriesAsync(SftpConnection connection, string path, CancellationToken cancellationToken)
    {
        var entries = new List<KeyValuePair<string, SftpFileAttributes>>();
        byte[] handle = await connection.Raw.OpenDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                KeyValuePair<string, SftpFileAttributes>[] batch = await connection.Raw.ReadDirectoryAsync(handle, cancellationToken).ConfigureAwait(false);
                if (batch.Length == 0)
                {
                    return entries;
                }

                foreach (KeyValuePair<string, SftpFileAttributes> entry in batch)
                {
                    if (entry.Key is not "." and not ".." && entry.Key.Length > 0 && !entry.Key.Contains('/', StringComparison.Ordinal))
                    {
                        entries.Add(entry);
                    }
                }
            }
        }
        finally
        {
            await connection.Raw.CloseAsync(handle, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes a folder with everything below it; links are removed as links and never followed.</summary>
    private static async Task DeleteTreeAsync(SftpConnection connection, string path, CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, SftpFileAttributes>> entries;
        try
        {
            entries = await ReadAllEntriesAsync(connection, path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.IsNotFound(exception))
        {
            return;
        }

        var files = new List<string>();
        foreach (KeyValuePair<string, SftpFileAttributes> entry in entries)
        {
            string child = RemotePath.Child(path, entry.Key);
            if (entry.Value.IsDirectory && !entry.Value.IsSymbolicLink)
            {
                await DeleteTreeAsync(connection, child, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                files.Add(child);
            }
        }

        await Parallel.ForEachAsync(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = SftpDefaults.TreeParallelism, CancellationToken = cancellationToken },
            async (file, ct) => await RemoveEntryAsync(connection, file, ct).ConfigureAwait(false)).ConfigureAwait(false);

        try
        {
            await connection.Raw.RemoveDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SftpErrors.IsNotFound(exception))
        {
            // Removed concurrently: the goal is reached.
        }
    }

    /// <summary>Copies on the server with <c>cp</c>; <c>false</c> when the server cannot (the caller copies itself).</summary>
    private async Task<bool> CopyOnServerAsync(SftpConnection connection, ConnectedState state, string source, string target, bool folder, CancellationToken cancellationToken)
    {
        if (!state.Commands.IsAvailable)
        {
            return false;
        }

        string command = (folder ? "cp -R -- " : "cp -- ") + SftpCommandRunner.Quote(source) + " " + SftpCommandRunner.Quote(target);
        CommandResult? result = await state.Commands.RunAsync(command, "copy", cancellationToken).ConfigureAwait(false);
        if (result is { Succeeded: true })
        {
            if (await TryLStatAsync(connection, target, cancellationToken).ConfigureAwait(false) is not null)
            {
                return true;
            }

            // A success that left nothing behind: the server does not really run the command.
            state.Commands.MarkUnavailable("a copy command reported success but made no copy");
            return false;
        }

        if (result is not null)
        {
            // The command ran and failed (permissions, space, a file the server could not read): whatever it
            // left behind goes, and the copy through this computer reports the precise failure.
            await DiscardCopyAsync(connection, target).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Copies a file through this computer: its content is read and written with requests in flight.</summary>
    private async Task CopyFileAsync(SftpConnection connection, string source, string target, CancellationToken cancellationToken)
    {
        SftpFileStream input = await connection.Client.OpenAsync(source, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
        await using (input.ConfigureAwait(false))
        {
            byte[] handle = await connection.Raw.OpenAsync(target, OpenFlags.Write | OpenFlags.Create | OpenFlags.Exclusive, cancellationToken).ConfigureAwait(false);
            try
            {
                await SftpWriter.WriteAsync(connection.Raw, handle, 0, input, null, null, _clock, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await CloseQuietlyAsync(connection, handle).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Copies a folder through this computer. Files and links to files are copied by content; links to folders,
    /// and pipes, sockets and devices are skipped, so that the copy cannot loop.
    /// </summary>
    private async Task CopyTreeAsync(SftpConnection connection, string source, string target, CancellationToken cancellationToken)
    {
        await connection.Raw.MakeDirectoryAsync(target, cancellationToken).ConfigureAwait(false);
        List<KeyValuePair<string, SftpFileAttributes>> entries = await ReadAllEntriesAsync(connection, source, cancellationToken).ConfigureAwait(false);
        var files = new List<(string From, string To)>();
        foreach (KeyValuePair<string, SftpFileAttributes> entry in entries)
        {
            string from = RemotePath.Child(source, entry.Key);
            string to = RemotePath.Child(target, entry.Key);
            SftpFileAttributes attributes = entry.Value;
            if (attributes.IsSymbolicLink)
            {
                try
                {
                    attributes = (await connection.Client.GetAsync(from, cancellationToken).ConfigureAwait(false)).Attributes;
                }
                catch (Exception exception) when (SftpErrors.StatusOf(exception) is not null)
                {
                    SftpLog.LinkUnresolved(_logger, from, exception);
                    continue;
                }

                if (!attributes.IsRegularFile)
                {
                    continue;
                }
            }

            if (attributes.IsDirectory)
            {
                await CopyTreeAsync(connection, from, to, cancellationToken).ConfigureAwait(false);
            }
            else if (attributes.IsRegularFile)
            {
                files.Add((from, to));
            }
        }

        await Parallel.ForEachAsync(
            files,
            new ParallelOptions { MaxDegreeOfParallelism = SftpDefaults.TreeParallelism, CancellationToken = cancellationToken },
            async (pair, ct) => await CopyFileAsync(connection, pair.From, pair.To, ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>Removes what a failed copy left under its temporary name, file or folder, within a time limit of its own.</summary>
    private async Task DiscardCopyAsync(SftpConnection connection, string path)
    {
        if (!connection.IsUsable)
        {
            SftpLog.CleanupFailed(_logger, StorageErrorKind.Offline);
            return;
        }

        using var limit = new CancellationTokenSource(SftpDefaults.CleanupTimeout);
        try
        {
            SftpFileAttributes? attributes = await TryLStatAsync(connection, path, limit.Token).ConfigureAwait(false);
            if (attributes is null)
            {
                return;
            }

            if (attributes.IsDirectory)
            {
                await DeleteTreeAsync(connection, path, limit.Token).ConfigureAwait(false);
            }
            else
            {
                await RemoveEntryAsync(connection, path, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SftpLog.CleanupFailed(_logger, SftpErrors.Map(exception, "Removing an unfinished copy").Kind);
            SftpLog.CleanupFailedPath(_logger, path, exception);
        }
    }
}
