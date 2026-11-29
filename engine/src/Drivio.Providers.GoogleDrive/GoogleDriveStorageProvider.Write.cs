using System.Globalization;
using System.Net.Http.Headers;
using Drivio.Core.Storage;

namespace Drivio.Providers.GoogleDrive;

/// <summary>Where an upload goes, decided before any byte is sent.</summary>
/// <param name="ExistingId">The file whose content is replaced; <c>null</c> for a new file.</param>
/// <param name="ParentId">The Drive id of the folder of a new file.</param>
/// <param name="ResultParent">The handle the uploaded item reports as its parent.</param>
/// <param name="MimeType">The media type the content is sent with.</param>
/// <param name="Metadata">The metadata sent with the content.</param>
/// <param name="ExpectedHash">The digest the caller expects the stored content to have.</param>
internal sealed record DriveUploadPlan(
    string? ExistingId,
    string? ParentId,
    ItemId? ResultParent,
    string MimeType,
    DriveFileWrite Metadata,
    ContentHash? ExpectedHash);

internal sealed partial class GoogleDriveStorageProvider
{
    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritable();
        if (length is not { } total)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Uploads to Google Drive need the length of the content in advance.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(length));
        if (total > Info.Limits.MaxFileSize)
        {
            throw StorageException.TooLarge(total, Info.Limits.MaxFileSize);
        }

        options ??= UploadOptions.Default;
        DriveUploadPlan plan = await PlanUploadAsync(target, options, cancellationToken).ConfigureAwait(false);
        DriveFile uploaded = total <= DriveLimits.SimpleUploadLimit
            ? await SendMultipartAsync(plan, content, total, progress, cancellationToken).ConfigureAwait(false)
            : await SendInSessionAsync(plan, content, total, progress, cancellationToken).ConfigureAwait(false);
        return await FinishUploadAsync(plan, uploaded, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritable();
        if (totalLength is not { } total)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Upload sessions to Google Drive need the length of the content in advance.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(totalLength));
        if (total > Info.Limits.MaxFileSize)
        {
            throw StorageException.TooLarge(total, Info.Limits.MaxFileSize);
        }

        DriveUploadPlan plan = await PlanUploadAsync(target, options ?? UploadOptions.Default, cancellationToken).ConfigureAwait(false);
        return await StartSessionAsync(plan, total, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IUploadSession?> ResumeUploadAsync(string resumeToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resumeToken);
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        return await GoogleDriveUploadSession.ResumeAsync(this, resumeToken, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritable();
        DriveHandle folder = WritableFolder(parent);
        CheckName(name);
        if ((await FindChildrenAsync(folder, name, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        var body = new DriveFileWrite { Name = name, MimeType = DriveMimeTypes.Folder, Parents = [folder.ContentId] };
        DriveFile created = await Api.SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Post,
                Uri = Api.Api("files", new DriveQueryString().Add("supportsAllDrives", true).Add("fields", DriveFields.File)),
                Operation = "Creating a folder",
                Content = () => DriveApi.Json(body, DriveJsonContext.Default.DriveFileWrite),
                FileIds = [folder.ContentId],
                Item = parent,
            },
            DriveJsonContext.Default.DriveFile,
            cancellationToken).ConfigureAwait(false);
        Api.Remember(created);
        return Map(created, parent);
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= MoveOptions.Default;
        EnsureWritable();
        DriveHandle source = DriveHandle.Parse(item);
        if (source.IsVirtual || item == connection.Root.Id)
        {
            throw StorageException.AccessDenied("move the root of the drive", item);
        }

        DriveHandle destination = WritableFolder(newParent);
        CheckName(newName);
        DriveFile file = await Api.TryGetFileAsync(source.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (file.IsTrashed)
        {
            throw StorageException.NotFound(item);
        }

        if (IsSharedDriveRoot(file))
        {
            throw StorageException.AccessDenied("move a shared drive", item);
        }

        List<string> currentParents = file.Parents ?? [];
        bool sameFolder = currentParents.Contains(destination.ContentId, StringComparer.Ordinal);
        if (sameFolder && string.Equals(file.Name, newName, StringComparison.Ordinal))
        {
            return await ItemOfAsync(file, newParent, cancellationToken).ConfigureAwait(false);
        }

        if (!sameFolder && (file.IsFolder || (file.IsShortcut && file.ShortcutDetails?.TargetMimeType == DriveMimeTypes.Folder))
            && await IsSameOrBelowAsync(destination.ContentId, source.ContentId, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself or below itself");
        }

        string name = newName;
        List<DriveFile> taken = [.. (await FindChildrenAsync(destination, newName, cancellationToken).ConfigureAwait(false))
            .Where(candidate => !string.Equals(candidate.Id, file.Id, StringComparison.Ordinal))];
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Rename:
                    name = await UniqueNameAsync(destination, newName, isFolder: file.IsFolder, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    if (file.IsFolder || taken.Exists(candidate => candidate.IsFolder))
                    {
                        throw StorageException.WrongItemType(taken.Exists(candidate => candidate.IsFolder) ? newParent : item, ItemKind.File);
                    }

                    // No server-side replace: the item that is in the way goes to the trash first.
                    foreach (DriveFile victim in taken)
                    {
                        await TrashAsync(victim.Id!, cancellationToken).ConfigureAwait(false);
                    }

                    break;
            }
        }

        string? add = sameFolder ? null : destination.ContentId;
        string? remove = sameFolder || currentParents.Count == 0 ? null : string.Join(',', currentParents);
        DriveFile moved = await Api.UpdateFileAsync(
            file.Id!,
            new DriveFileWrite { Name = string.Equals(file.Name, name, StringComparison.Ordinal) ? null : name },
            add,
            remove,
            sameFolder ? "Renaming an item" : "Moving an item",
            cancellationToken).ConfigureAwait(false);
        return await ItemOfAsync(moved, newParent, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        DriveConnection connection = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        EnsureWritable();
        if (!DriveHandle.TryParse(item, out DriveHandle handle))
        {
            return;
        }

        if (handle.IsVirtual || item == connection.Root.Id)
        {
            throw StorageException.AccessDenied("delete the root of the drive", item);
        }

        DriveFile? file = await Api.TryGetFileAsync(handle.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false);
        if (file is null)
        {
            MarkDeleted(handle.FileId);
            return;
        }

        if (IsSharedDriveRoot(file))
        {
            throw StorageException.AccessDenied("delete a shared drive", item);
        }

        if (file.IsTrashed)
        {
            MarkDeleted(handle.FileId);
            if (options.Mode == DeleteMode.Permanent)
            {
                await Api.DeleteFileAsync(file.Id!, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (file.IsFolder && !options.Recursive && await HasChildrenAsync(file.Id!, cancellationToken).ConfigureAwait(false))
        {
            throw StorageException.NotEmpty(item);
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            await Api.DeleteFileAsync(file.Id!, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await TrashAsync(file.Id!, cancellationToken).ConfigureAwait(false);
        }

        MarkDeleted(handle.FileId);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CopyOptions.Default;
        EnsureWritable();
        DriveHandle source = DriveHandle.Parse(item);
        if (source.IsVirtual)
        {
            throw StorageException.NotSupported("copying a folder on the server");
        }

        DriveHandle destination = WritableFolder(newParent);
        CheckName(newName);
        DriveFile file = await Api.TryGetFileAsync(source.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        if (file.IsTrashed || IsDeleted(source.FileId))
        {
            throw StorageException.NotFound(item);
        }

        if (file.IsFolder)
        {
            throw StorageException.NotSupported("copying a folder on the server");
        }

        string name = newName;
        List<DriveFile> taken = await FindChildrenAsync(destination, newName, cancellationToken).ConfigureAwait(false);
        string? replace = null;
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(newParent, newName);
                case ConflictPolicy.Rename:
                    name = await UniqueNameAsync(destination, newName, isFolder: false, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    if (taken.Exists(candidate => candidate.IsFolder))
                    {
                        throw StorageException.WrongItemType(newParent, ItemKind.File);
                    }

                    replace = PickMostRecent(taken)!.Id;
                    break;
            }
        }

        if (options.SourceRevisionId is { Length: > 0 } revisionId && !DriveMimeTypes.IsNativeDocument(file.MimeType))
        {
            // Drive copies the current content only: an earlier version is copied through a download.
            return await CopyRevisionAsync(source, item, revisionId, newParent, name, replace, cancellationToken).ConfigureAwait(false);
        }

        if (replace is not null)
        {
            await TrashAsync(replace, cancellationToken).ConfigureAwait(false);
        }

        var body = new DriveFileWrite { Name = name, Parents = [destination.ContentId] };
        DriveFile copy = await Api.SendJsonAsync(
            new DriveRequest
            {
                Method = HttpMethod.Post,
                Uri = Api.Api("files/" + file.Id + "/copy", new DriveQueryString().Add("supportsAllDrives", true).Add("fields", DriveFields.File)),
                Operation = "Copying an item",
                Content = () => DriveApi.Json(body, DriveJsonContext.Default.DriveFileWrite),
                FileIds = [file.Id!, destination.ContentId],
                Item = item,
            },
            DriveJsonContext.Default.DriveFile,
            cancellationToken).ConfigureAwait(false);
        Api.Remember(copy);
        return Map(copy, newParent);
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        _ = Connection;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritable();
        if (modifiedUtc is not { } modified)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Google Drive keeps the creation time it assigned; only the modification time can be set.") { ItemId = item };
        }

        DriveHandle handle = DriveHandle.Parse(item);
        if (handle.IsVirtual)
        {
            throw StorageException.AccessDenied("change the times of the root of the drive", item);
        }

        if (IsDeleted(handle.FileId))
        {
            throw StorageException.NotFound(item);
        }

        DriveFile updated = await Api.UpdateFileAsync(
            handle.ContentId,
            new DriveFileWrite { ModifiedTime = DriveFileWrite.FormatTime(modified) },
            null,
            null,
            "Setting the modification time",
            cancellationToken).ConfigureAwait(false);
        if (handle.Kind == DriveHandleKind.Shortcut)
        {
            DriveFile? shortcut = await Api.TryGetFileAsync(handle.FileId, DriveFields.File, cancellationToken).ConfigureAwait(false);
            if (shortcut is not null)
            {
                return DriveItemMapper.ToShortcutItem(shortcut, updated, null, Exports);
            }
        }

        return Map(updated);
    }

    // ------------------------------------------------------------------------------------------ uploads

    /// <summary>Decides where an upload goes: the existing file, a new file, or a new file under another name.</summary>
    internal async Task<DriveUploadPlan> PlanUploadAsync(UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        string? modified = options.ModifiedUtc is { } time ? DriveFileWrite.FormatTime(time) : null;
        if (target.Existing is { } existing)
        {
            DriveHandle handle = DriveHandle.Parse(existing);
            if (handle.IsVirtual)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            DriveFile file = await Api.TryGetFileAsync(handle.ContentId, DriveFields.File, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(existing);
            if (file.IsTrashed || IsDeleted(handle.FileId))
            {
                throw StorageException.NotFound(existing);
            }

            if (file.IsFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            if (DriveMimeTypes.IsNativeDocument(file.MimeType))
            {
                throw new StorageException(StorageErrorKind.NotSupported, "The content of a native document cannot be replaced by an upload.") { ItemId = existing };
            }

            ItemId? parent = file.Parents is { Count: > 0 } parents && DriveHandle.IsValidFileId(parents[0]) ? DriveHandle.ForFile(parents[0]) : null;
            return new DriveUploadPlan(
                file.Id,
                null,
                parent,
                options.ContentType ?? file.MimeType ?? DriveMimeMap.MimeTypeOf(file.Name ?? string.Empty),
                new DriveFileWrite { ModifiedTime = modified },
                options.ExpectedHash);
        }

        ItemId parentId = target.Parent!.Value;
        string name = target.Name!;
        DriveHandle folder = WritableFolder(parentId);
        CheckName(name);
        List<DriveFile> taken = await FindChildrenAsync(folder, name, cancellationToken).ConfigureAwait(false);
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(parentId, name);
                case ConflictPolicy.Rename:
                    name = await UniqueNameAsync(folder, name, isFolder: false, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    DriveFile current = PickMostRecent(taken)!;
                    if (current.IsFolder || (current.IsShortcut && current.ShortcutDetails?.TargetMimeType == DriveMimeTypes.Folder))
                    {
                        throw StorageException.WrongItemType(DriveItemMapper.HandleOf(current), ItemKind.File);
                    }

                    if (DriveMimeTypes.IsNativeDocument(current.MimeType) || (current.IsShortcut && DriveMimeTypes.IsNativeDocument(current.ShortcutDetails?.TargetMimeType)))
                    {
                        throw new StorageException(StorageErrorKind.NotSupported, "A native document of this name is in the way; it cannot be replaced by an upload.");
                    }

                    string existingId = current.IsShortcut && current.ShortcutDetails?.TargetId is { } targetId ? targetId : current.Id!;
                    return new DriveUploadPlan(
                        existingId,
                        null,
                        parentId,
                        options.ContentType ?? DriveMimeMap.MimeTypeOf(name),
                        new DriveFileWrite { ModifiedTime = modified },
                        options.ExpectedHash);
            }
        }

        return new DriveUploadPlan(
            null,
            folder.ContentId,
            parentId,
            options.ContentType ?? DriveMimeMap.MimeTypeOf(name),
            new DriveFileWrite { Name = name, Parents = [folder.ContentId], ModifiedTime = modified },
            options.ExpectedHash);
    }

    /// <summary>Opens a resumable session for a plan (the session address comes back in <c>Location</c>).</summary>
    internal async Task<GoogleDriveUploadSession> StartSessionAsync(DriveUploadPlan plan, long length, CancellationToken cancellationToken)
    {
        var query = new DriveQueryString().Add("uploadType", "resumable").Add("supportsAllDrives", true).Add("fields", DriveFields.File);
        string? addressed = plan.ExistingId ?? plan.ParentId;
        using HttpResponseMessage response = await Api.SendAsync(
            new DriveRequest
            {
                Method = plan.ExistingId is null ? HttpMethod.Post : HttpMethod.Patch,
                Uri = plan.ExistingId is null ? Api.Upload("files", query) : Api.Upload("files/" + plan.ExistingId, query),
                Operation = "Starting an upload session",
                Content = () => DriveApi.Json(plan.Metadata, DriveJsonContext.Default.DriveFileWrite),
                Configure = message =>
                {
                    message.Headers.TryAddWithoutValidation("X-Upload-Content-Type", plan.MimeType);
                    message.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString(CultureInfo.InvariantCulture));
                },
                FileIds = addressed is null ? [] : [addressed],
                Item = plan.ExistingId is null ? plan.ResultParent : DriveHandle.ForFile(plan.ExistingId),
                Idempotent = true,
            },
            cancellationToken).ConfigureAwait(false);

        Uri? location = response.Headers.Location;
        if (location is null || !location.IsAbsoluteUri || !GoogleDriveUploadSession.IsUploadAddress(Endpoints, location))
        {
            throw new StorageException(StorageErrorKind.Transient, "Drive did not return a usable upload session address.");
        }

        GoogleDriveLog.SessionStarted(Logger, length);
        return new GoogleDriveUploadSession(this, location, length, plan, Context.Clock.GetUtcNow(), committed: 0);
    }

    /// <summary>Checks the stored content against the caller's digest and maps the uploaded file.</summary>
    internal async Task<StorageItem> FinishUploadAsync(DriveUploadPlan plan, DriveFile uploaded, CancellationToken cancellationToken)
    {
        Api.Remember(uploaded);
        MarkAlive(uploaded.Id!);
        if (plan.ExpectedHash is { } expected)
        {
            string? actual = expected.Algorithm switch
            {
                HashAlgorithms.Md5 => uploaded.Md5Checksum,
                HashAlgorithms.Sha1 => uploaded.Sha1Checksum,
                HashAlgorithms.Sha256 => uploaded.Sha256Checksum,
                _ => null,
            };

            if (actual is not null && !expected.Matches(new ContentHash(expected.Algorithm, actual.ToLowerInvariant())))
            {
                GoogleDriveLog.DigestMismatch(Logger, expected.Algorithm);
                if (plan.ExistingId is null)
                {
                    try
                    {
                        // A new file with the wrong content is removed again; replaced content stays as the newest version.
                        await Api.DeleteFileAsync(uploaded.Id!, cancellationToken).ConfigureAwait(false);
                        MarkDeleted(uploaded.Id!);
                    }
                    catch (StorageException exception)
                    {
                        GoogleDriveLog.DigestCleanupFailed(Logger, exception);
                    }
                }

                throw StorageException.Integrity($"the stored content does not match the expected {expected.Algorithm} digest", DriveHandle.ForFile(uploaded.Id!));
            }
        }

        return Map(uploaded, plan.ResultParent);
    }

    /// <summary>A multipart upload: metadata and content in one request (bodies of up to 5 MB).</summary>
    private async Task<DriveFile> SendMultipartAsync(DriveUploadPlan plan, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var query = new DriveQueryString().Add("uploadType", "multipart").Add("supportsAllDrives", true).Add("fields", DriveFields.File);
        bool rewindable = content.CanSeek;
        long start = rewindable ? content.Position : 0;
        string? addressed = plan.ExistingId ?? plan.ParentId;
        try
        {
            return await Api.SendJsonAsync(
                new DriveRequest
                {
                    Method = plan.ExistingId is null ? HttpMethod.Post : HttpMethod.Patch,
                    Uri = plan.ExistingId is null ? Api.Upload("files", query) : Api.Upload("files/" + plan.ExistingId, query),
                    Operation = "Uploading a file",
                    Content = () =>
                    {
                        if (rewindable)
                        {
                            content.Position = start;
                        }

                        var multipart = new MultipartContent("related", "drivio_" + Guid.NewGuid().ToString("N"));
                        multipart.Add(DriveApi.Json(plan.Metadata, DriveJsonContext.Default.DriveFileWrite));
                        var media = new StreamContent(new UploadSourceStream(content, length, progress, 0, Context.Clock), 81920);
                        media.Headers.ContentType = new MediaTypeHeaderValue(plan.MimeType);
                        media.Headers.ContentLength = length;
                        multipart.Add(media);
                        return multipart;
                    },
                    FileIds = addressed is null ? [] : [addressed],
                    Item = plan.ExistingId is null ? plan.ResultParent : DriveHandle.ForFile(plan.ExistingId),
                    Resendable = rewindable,
                },
                DriveJsonContext.Default.DriveFile,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && TransferFailures.FindTooShort(exception) is { } tooShort)
        {
            throw TransferFailures.TooShort(tooShort);
        }
    }

    /// <summary>A body above the multipart limit, sent through a resumable session in chunks.</summary>
    private async Task<DriveFile> SendInSessionAsync(DriveUploadPlan plan, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        GoogleDriveUploadSession session = await StartSessionAsync(plan, length, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            bool done = false;
            try
            {
                long chunk = Info.Limits.ClampPartSize(Endpoints.PreferredChunkSize);
                foreach (UploadPart part in UploadPlan.Create(length, chunk))
                {
                    await session.SendPartAsync(part.Offset, content, part.Length, part.IsLast, progress, part.Offset, cancellationToken).ConfigureAwait(false);
                }

                DriveFile result = await session.CompleteRawAsync(cancellationToken).ConfigureAwait(false);
                done = true;
                return result;
            }
            finally
            {
                if (!done)
                {
                    // Nothing becomes visible before the last chunk; the session is discarded as far as the service lets it.
                    await session.AbortQuietlyAsync().ConfigureAwait(false);
                }
            }
        }
    }

    // ------------------------------------------------------------------------------------------ helpers

    /// <summary>A folder new items may be created in; the synthetic roots refuse.</summary>
    private DriveHandle WritableFolder(ItemId folder)
    {
        DriveHandle handle = DriveHandle.Parse(folder);
        if (handle.IsVirtual)
        {
            throw StorageException.AccessDenied(
                handle.Kind == DriveHandleKind.SharedDrivesRoot ? "create items beside the shared drives" : "create items in the shared-with-me view",
                folder);
        }

        if (IsDeleted(handle.FileId))
        {
            throw StorageException.NotFound(folder);
        }

        return handle;
    }

    /// <summary>Fails as read-only when the drive's credentials only allow reading.</summary>
    internal void EnsureWritable()
    {
        if (!Info.Can(ProviderCapabilities.Write))
        {
            throw StorageException.ReadOnly("the drive was signed in with read-only permission");
        }
    }

    private void CheckName(string name)
    {
        NameProblem problem = Info.Names.Check(name);
        if (problem != NameProblem.None)
        {
            throw StorageException.InvalidName(name, problem.ToString());
        }
    }

    private static bool IsSharedDriveRoot(DriveFile file) =>
        file.DriveId is not null && string.Equals(file.Id, file.DriveId, StringComparison.Ordinal);

    /// <summary>The item of a resource after a change, resolved through a shortcut when it is one.</summary>
    private async Task<StorageItem> ItemOfAsync(DriveFile file, ItemId parent, CancellationToken cancellationToken) =>
        file.IsShortcut ? await ResolveShortcutAsync(file, parent, cancellationToken).ConfigureAwait(false) : Map(file, parent);

    /// <summary>Moves an item to the trash.</summary>
    internal async Task TrashAsync(string fileId, CancellationToken cancellationToken)
    {
        await Api.UpdateFileAsync(fileId, new DriveFileWrite { Trashed = true }, null, null, "Moving an item to the trash", cancellationToken).ConfigureAwait(false);
        MarkDeleted(fileId);
    }

    private async Task<bool> HasChildrenAsync(string folderId, CancellationToken cancellationToken)
    {
        DriveFileList list = await Api.ListFilesAsync(
            DriveSearch.And(DriveSearch.InParents(folderId), DriveSearch.NotTrashed),
            folderId,
            null,
            1,
            null,
            "files(id)",
            cancellationToken).ConfigureAwait(false);
        return list.Files is { Count: > 0 };
    }

    /// <summary>Whether <paramref name="folderId"/> is <paramref name="ancestorId"/> or lies below it.</summary>
    private async Task<bool> IsSameOrBelowAsync(string folderId, string ancestorId, CancellationToken cancellationToken)
    {
        string? current = folderId;
        for (int depth = 0; current is not null && depth < DriveLimits.MaxAncestorDepth; depth++)
        {
            if (string.Equals(current, ancestorId, StringComparison.Ordinal))
            {
                return true;
            }

            DriveFile? folder = await Api.TryGetFileAsync(current, DriveFields.Parents, cancellationToken).ConfigureAwait(false);
            current = folder?.Parents is { Count: > 0 } parents ? parents[0] : null;
        }

        return false;
    }

    /// <summary>"name (2).ext", "name (3).ext", ... - the first that is free in the folder.</summary>
    internal async Task<string> UniqueNameAsync(DriveHandle folder, string name, bool isFolder, CancellationToken cancellationToken)
    {
        string extension = isFolder ? string.Empty : Path.GetExtension(name);
        if (extension.Length == name.Length)
        {
            extension = string.Empty;
        }

        string stem = name[..^extension.Length];
        for (int number = 2; number < 10_000; number++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
            if ((await FindChildrenAsync(folder, candidate, cancellationToken).ConfigureAwait(false)).Count == 0)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(DriveHandle.ForFile(folder.ContentId), name);
    }

    private async Task<StorageItem> CopyRevisionAsync(
        DriveHandle source,
        ItemId item,
        string revisionId,
        ItemId newParent,
        string name,
        string? replace,
        CancellationToken cancellationToken)
    {
        DriveRevision revision = await _revisions.GetRevisionAsync(source.ContentId, item, revisionId, cancellationToken).ConfigureAwait(false);
        long length = revision.Size ?? throw new StorageException(StorageErrorKind.NotSupported, "The version has no content of its own.") { ItemId = item };
        Stream content = await _revisions.OpenRevisionReadAsync(item, revisionId, 0, null, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            UploadTarget target = replace is null ? UploadTarget.NewChild(newParent, name) : UploadTarget.Replace(DriveHandle.ForFile(replace));
            return await UploadAsync(target, content, length, new UploadOptions { Conflict = ConflictPolicy.Fail, ModifiedUtc = revision.ModifiedTime }, null, cancellationToken).ConfigureAwait(false);
        }
    }
}
