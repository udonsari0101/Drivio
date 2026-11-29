using FluentFTP;
using FluentFTP.Exceptions;
using Drivio.Core.Storage;

namespace Drivio.Providers.Ftp;

internal sealed partial class FtpStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath parentPath = RelativePath(parent);
        ArgumentException.ThrowIfNullOrEmpty(name);
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        ValidateNewName(state, name, Info);
        StoragePath relative = parentPath.Child(name);
        return await WithConnectionAsync(
            "Creating a folder",
            async (lease, token) =>
            {
                StoragePath path = ServerPath(state, relative);
                FtpReply reply = await lease.Client.Execute("MKD " + Command(path), token).ConfigureAwait(false);
                if (!reply.Success)
                {
                    if (await StatAsync(lease, state, relative, token).ConfigureAwait(false) is not null)
                    {
                        throw StorageException.AlreadyExists(parent, name);
                    }

                    StorageItem? folder = await StatAsync(lease, state, parentPath, token).ConfigureAwait(false);
                    throw folder switch
                    {
                        null => StorageException.NotFound(parent),
                        { IsFolder: false } => StorageException.WrongItemType(parent, ItemKind.Folder),
                        _ => FtpErrors.FromReply(reply, "Creating a folder", FtpErrors.KindOf(FtpErrors.ParseCode(reply.Code), reply.Message) is StorageErrorKind.NotFound ? StorageErrorKind.AccessDenied : null),
                    };
                }

                StorageItem? created = await StatAsync(lease, state, relative, token).ConfigureAwait(false);
                return created is { IsFolder: true }
                    ? created with { Name = name }
                    : StorageItem.Folder(relative.ToItemId(), name, parentPath.ToItemId());
            },
            cancellationToken,
            idempotent: false).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath source = RelativePath(item);
        StoragePath destinationParent = RelativePath(newParent);
        ArgumentException.ThrowIfNullOrEmpty(newName);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        ConnectedState state = RequireConnected();
        ValidateNewName(state, newName, Info);
        if (source.IsRoot)
        {
            throw StorageException.AccessDenied("moving the root of the drive", item);
        }

        return await WithConnectionAsync(
            "Moving an item",
            async (lease, token) =>
            {
                StorageItem current = await StatAsync(lease, state, source, token).ConfigureAwait(false)
                    ?? throw StorageException.NotFound(item);
                StoragePath destination = destinationParent.Child(newName);
                if (destination.Equals(source))
                {
                    return current;
                }

                if (current.IsFolder && source.IsAncestorOrSelf(destinationParent))
                {
                    throw StorageException.Conflict(item, "a folder cannot be moved into itself");
                }

                StorageItem? folder = await StatAsync(lease, state, destinationParent, token).ConfigureAwait(false);
                if (folder is null)
                {
                    throw StorageException.NotFound(newParent);
                }

                if (!folder.IsFolder)
                {
                    throw StorageException.WrongItemType(newParent, ItemKind.Folder);
                }

                bool sameItem = !state.Features.CaseSensitive && destination.Equals(source, StringComparison.OrdinalIgnoreCase);
                bool replace = false;
                StorageItem? taken = sameItem ? null : await StatAsync(lease, state, destination, token).ConfigureAwait(false);
                if (taken is not null)
                {
                    switch (options.Conflict)
                    {
                        case ConflictPolicy.Fail:
                            throw StorageException.AlreadyExists(newParent, newName);
                        case ConflictPolicy.Replace:
                            if (taken.IsFolder || current.IsFolder)
                            {
                                throw StorageException.WrongItemType(taken.Id, current.IsFolder ? ItemKind.Folder : ItemKind.File);
                            }

                            replace = true;
                            break;
                        default:
                            destination = await FreeNameAsync(lease, state, destinationParent, newName, token).ConfigureAwait(false);
                            break;
                    }
                }

                try
                {
                    await RenameOverAsync(lease, ServerPath(state, source), ServerPath(state, destination), replace, token).ConfigureAwait(false);
                }
                catch (FtpCommandException refused)
                {
                    if (await StatAsync(lease, state, source, token).ConfigureAwait(false) is null)
                    {
                        throw StorageException.NotFound(item, refused);
                    }

                    throw FtpErrors.Map(refused, "Moving an item");
                }

                StorageItem? moved = await StatAsync(lease, state, destination, token).ConfigureAwait(false);
                return (moved ?? current with { Id = destination.ToItemId(), ParentId = destinationParent.ToItemId() }) with { Name = destination.Name };
            },
            cancellationToken,
            idempotent: false).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath relative = RelativePath(item);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        ConnectedState state = RequireConnected();
        if (options.Mode == DeleteMode.Trash)
        {
            throw StorageException.NotSupported("deleting into a trash (FTP servers have none)");
        }

        if (relative.IsRoot)
        {
            throw StorageException.AccessDenied("deleting the root of the drive", item);
        }

        await WithConnectionAsync(
            "Deleting an item",
            async (lease, token) =>
            {
                StorageItem? current = await StatAsync(lease, state, relative, token).ConfigureAwait(false);
                if (current is null)
                {
                    return true;
                }

                StoragePath path = ServerPath(state, relative);
                if (!current.IsFolder)
                {
                    await DeleteFileAsync(lease, state, relative, path, token).ConfigureAwait(false);
                    return true;
                }

                if (options.Recursive)
                {
                    await DeleteTreeAsync(lease, state, path, token).ConfigureAwait(false);
                    return true;
                }

                await LeaveFolderAsync(lease, path, token).ConfigureAwait(false);
                FtpReply reply = await lease.Client.Execute("RMD " + Command(path), token).ConfigureAwait(false);
                if (!reply.Success)
                {
                    List<FtpListItem>? children = await TryListAsync(lease, state, path, token).ConfigureAwait(false);
                    if (children is null)
                    {
                        if (await StatAsync(lease, state, relative, token).ConfigureAwait(false) is null)
                        {
                            return true;
                        }
                    }
                    else if (children.Count > 0)
                    {
                        throw StorageException.NotEmpty(item);
                    }

                    throw FtpErrors.FromReply(reply, "Deleting a folder", StorageErrorKind.AccessDenied);
                }

                return true;
            },
            cancellationToken,
            idempotent: false).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        StoragePath relative = RelativePath(item);
        cancellationToken.ThrowIfCancellationRequested();
        ConnectedState state = RequireConnected();
        bool setModified = modifiedUtc is not null && state.Features.CanSetModifiedTime;
        bool setCreated = createdUtc is not null && state.Features.CanSetCreatedTime;
        if ((modifiedUtc is not null || createdUtc is not null) && !setModified && !setCreated)
        {
            throw StorageException.NotSupported("setting times (the server offers neither MFMT, MFCT nor SITE UTIME)");
        }

        return await WithConnectionAsync(
            "Setting times",
            async (lease, token) =>
            {
                if (await StatAsync(lease, state, relative, token).ConfigureAwait(false) is null)
                {
                    throw StorageException.NotFound(item);
                }

                StoragePath path = ServerPath(state, relative);
                if (setModified)
                {
                    await SetModifiedAsync(lease, state, path, modifiedUtc!.Value, token).ConfigureAwait(false);
                }

                if (setCreated)
                {
                    await SetCreatedAsync(lease, path, createdUtc!.Value, token).ConfigureAwait(false);
                }

                return await StatAsync(lease, state, relative, token).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
            },
            cancellationToken,
            idempotent: true).ConfigureAwait(false);
    }

    /// <summary>Sets the modification time: <c>MFMT</c>, else <c>SITE UTIME</c>, else the two-argument <c>MDTM</c>.</summary>
    private static async Task SetModifiedAsync(FtpLease lease, ConnectedState state, StoragePath path, DateTimeOffset value, CancellationToken cancellationToken)
    {
        string time = FtpServerFeatures.FormatTimeValue(value);
        FtpReply reply;
        if (state.Features.Mfmt)
        {
            reply = await lease.Client.Execute($"MFMT {time} {Command(path)}", cancellationToken).ConfigureAwait(false);
        }
        else if (state.Features.SiteUtime)
        {
            reply = await lease.Client.Execute($"SITE UTIME {Command(path)} {time} {time} {time} UTC", cancellationToken).ConfigureAwait(false);
            if (!reply.Success && FtpErrors.ParseCode(reply.Code) is 500 or 501 or 504)
            {
                reply = await lease.Client.Execute($"SITE UTIME {time} {Command(path)}", cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            reply = await lease.Client.Execute($"MDTM {time} {Command(path)}", cancellationToken).ConfigureAwait(false);
        }

        if (!reply.Success)
        {
            throw FtpErrors.FromReply(reply, "Setting the modification time");
        }
    }

    /// <summary>Sets the creation time with <c>MFCT</c>.</summary>
    private static async Task SetCreatedAsync(FtpLease lease, StoragePath path, DateTimeOffset value, CancellationToken cancellationToken)
    {
        FtpReply reply = await lease.Client.Execute($"MFCT {FtpServerFeatures.FormatTimeValue(value)} {Command(path)}", cancellationToken).ConfigureAwait(false);
        if (!reply.Success)
        {
            throw FtpErrors.FromReply(reply, "Setting the creation time");
        }
    }

    private async Task DeleteFileAsync(FtpLease lease, ConnectedState state, StoragePath relative, StoragePath path, CancellationToken cancellationToken)
    {
        FtpReply reply = await lease.Client.Execute("DELE " + Command(path), cancellationToken).ConfigureAwait(false);
        if (!reply.Success && await StatAsync(lease, state, relative, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw FtpErrors.FromReply(reply, "Deleting a file", FtpErrors.KindOf(FtpErrors.ParseCode(reply.Code), reply.Message) is StorageErrorKind.NotFound ? StorageErrorKind.AccessDenied : null);
        }
    }

    /// <summary>
    /// Deletes a folder with everything below it, depth first. Symbolic links are removed themselves, never
    /// followed: a link to a folder elsewhere does not lose that folder's content.
    /// </summary>
    private async Task DeleteTreeAsync(FtpLease lease, ConnectedState state, StoragePath path, CancellationToken cancellationToken)
    {
        List<FtpListItem>? children = await TryListAsync(lease, state, path, cancellationToken).ConfigureAwait(false);
        foreach (FtpListItem child in children ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            StoragePath childPath = path.Child(child.Name);
            if (child.Type == FtpObjectType.Directory)
            {
                // Some machine listings show a link to a folder as a folder. DELE removes such a link and
                // never a real folder, so it is tried first: the content behind a link is never touched.
                FtpReply unlink = await lease.Client.Execute("DELE " + Command(childPath), cancellationToken).ConfigureAwait(false);
                if (!unlink.Success)
                {
                    await DeleteTreeAsync(lease, state, childPath, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            FtpReply dele = await lease.Client.Execute("DELE " + Command(childPath), cancellationToken).ConfigureAwait(false);
            if (!dele.Success && child.Type == FtpObjectType.Link)
            {
                // Some servers remove a link to a folder only with RMD.
                dele = await lease.Client.Execute("RMD " + Command(childPath), cancellationToken).ConfigureAwait(false);
            }

            if (!dele.Success)
            {
                throw FtpErrors.FromReply(dele, "Deleting a file", FtpErrors.KindOf(FtpErrors.ParseCode(dele.Code), dele.Message) is StorageErrorKind.NotFound ? StorageErrorKind.AccessDenied : null);
            }
        }

        await LeaveFolderAsync(lease, path, cancellationToken).ConfigureAwait(false);
        FtpReply reply = await lease.Client.Execute("RMD " + Command(path), cancellationToken).ConfigureAwait(false);
        if (!reply.Success)
        {
            FtpReply exists = await lease.Client.Execute("CWD " + Command(path), cancellationToken).ConfigureAwait(false);
            if (exists.Success)
            {
                throw FtpErrors.FromReply(reply, "Deleting a folder", StorageErrorKind.AccessDenied);
            }
        }
    }

    /// <summary>
    /// Changes the session's working folder to the parent of <paramref name="path"/>, so that the folder can
    /// be removed or renamed: servers on Windows refuse that for the folder a session is in.
    /// </summary>
    private static async Task LeaveFolderAsync(FtpLease lease, StoragePath path, CancellationToken cancellationToken)
    {
        FtpReply reply = await lease.Client.Execute("CWD " + Command(path.Parent), cancellationToken).ConfigureAwait(false);
        if (!reply.Success)
        {
            await lease.Client.Execute("CWD /", cancellationToken).ConfigureAwait(false);
        }
    }
}