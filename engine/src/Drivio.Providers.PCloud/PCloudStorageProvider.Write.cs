using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Drivio.Core.Storage;

namespace Drivio.Providers.PCloud;

internal sealed partial class PCloudStorageProvider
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
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length is not { } size)
        {
            // The service does not accept a body of unknown length (chunked encoding).
            throw StorageException.NotSupported("upload without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size);
        (long parentId, string name, ItemId reference) = await ResolveDestinationAsync(api, target, cancellationToken).ConfigureAwait(false);
        ConflictPolicy conflict = target.IsReplace ? ConflictPolicy.Replace : options.Conflict;

        // POST multipart/form-data, the parameters before the file (as the method's documentation requires).
        var form = new MultipartContent("form-data", "drivio-" + Guid.NewGuid().ToString("N"))
        {
            HeaderEncodingSelector = static (_, _) => Encoding.UTF8,
        };

        AddField(form, "folderid", PCloudIds.Text(parentId));
        AddField(form, "nopartial", "1");
        if (conflict != ConflictPolicy.Replace)
        {
            // "Keep both" is the service's own rule; "fail" uses it too and undoes an upload that was renamed,
            // so that an existing file is never overwritten by a race.
            AddField(form, "renameifexists", "1");
        }

        if (options.ModifiedUtc is { } modified)
        {
            AddField(form, "mtime", PCloudJson.ToUnix(modified));
            if (options.CreatedUtc is { } created)
            {
                AddField(form, "ctime", PCloudJson.ToUnix(created));
            }
        }

        AddField(form, "timeformat", "timestamp");
        var body = new UploadBodyContent(content, size, new ProgressThrottle(progress, _clock));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"file\"; filename=\"" + QuoteName(name) + "\"");
        form.Add(body);

        using var watch = new RequestWatch(api.RequestTimeout, _clock, cancellationToken);
        body.Attach(watch);
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(api.Region.BaseUri, "uploadfile")) { Content = form };
        JsonElement answer = await api.SendAsync(
            api.Upload,
            request,
            "uploadfile",
            reference,
            conflict == ConflictPolicy.Replace ? PCloudErrorContext.Replace : PCloudErrorContext.Item,
            watch,
            body,
            cancellationToken).ConfigureAwait(false);

        PCloudEntry uploaded = ReadMetadata(answer, "uploadfile", withContents: false);
        if (conflict == ConflictPolicy.Fail && !string.Equals(uploaded.Name, name, StringComparison.Ordinal))
        {
            await UndoConflictingUploadAsync(api, uploaded.Id).ConfigureAwait(false);
            throw StorageException.AlreadyExists(PCloudIds.Folder(parentId), name);
        }

        return await VerifyAsync(api, uploaded, options.ExpectedHash, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Where an upload goes: the folder, the name, and the handle failures are reported against.</summary>
    internal async Task<(long ParentId, string Name, ItemId Reference)> ResolveDestinationAsync(PCloudApi api, UploadTarget target, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            long fileId = FileId(existing);
            PCloudEntry current = await StatAsync(api, fileId, cancellationToken).ConfigureAwait(false);
            if (current.ParentFolderId is not { } parent)
            {
                throw StorageException.NotFound(existing);
            }

            return (parent, current.Name, existing);
        }

        string name = target.Name!;
        CheckName(name);
        long parentId = FolderId(target.Parent!.Value);
        return (parentId, name, target.Parent.Value);
    }

    /// <summary>
    /// Checks the digest the caller computed against the service's: the content hash of the metadata, or the
    /// standard digests <c>checksumfile</c> reports (SHA-1 everywhere; MD5 or SHA-256 depending on the region).
    /// Algorithms the service does not report are not checked.
    /// </summary>
    internal static async Task<StorageItem> VerifyAsync(PCloudApi api, PCloudEntry uploaded, ContentHash? expected, CancellationToken cancellationToken)
    {
        if (expected is null)
        {
            return uploaded.ToItem();
        }

        if (string.Equals(expected.Algorithm, HashAlgorithms.ServiceSpecific, StringComparison.Ordinal))
        {
            return uploaded.ServiceHash is { } service && !service.Matches(expected)
                ? throw StorageException.Integrity("the content hash reported by the service does not match", uploaded.ItemId)
                : uploaded.ToItem();
        }

        if (expected.Algorithm is not (HashAlgorithms.Sha1 or HashAlgorithms.Md5 or HashAlgorithms.Sha256))
        {
            return uploaded.ToItem();
        }

        (PCloudEntry file, IReadOnlyList<ContentHash> hashes) = await ChecksumAsync(api, uploaded.Id, cancellationToken).ConfigureAwait(false);
        foreach (ContentHash hash in hashes)
        {
            if (string.Equals(hash.Algorithm, expected.Algorithm, StringComparison.Ordinal) && !hash.Matches(expected))
            {
                throw StorageException.Integrity($"the {expected.Algorithm} digest reported by the service does not match", uploaded.ItemId);
            }
        }

        return file.ToItem(hashes);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(name);
        long parentId = FolderId(parent);
        JsonElement answer = await api.CallAsync(
            "createfolder",
            new PCloudQuery().Add("folderid", parentId).Add("name", name),
            cancellationToken,
            parent).ConfigureAwait(false);
        return ReadMetadata(answer, "createfolder", withContents: false).ToItem();
    }

    /// <inheritdoc />
    public async Task<StorageItem> MoveAsync(ItemId item, ItemId newParent, string newName, MoveOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(newName);
        options ??= MoveOptions.Default;
        (bool isFolder, long id) = ParseId(item);
        long parentId = FolderId(newParent);
        if (isFolder && id == PCloudConstants.RootFolderId)
        {
            throw StorageException.AccessDenied("move the root folder", item);
        }

        return isFolder
            ? await MoveFolderAsync(api, item, id, parentId, newName, options.Conflict, cancellationToken).ConfigureAwait(false)
            : await MoveFileAsync(api, item, id, parentId, newName, options.Conflict, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StorageItem> MoveFileAsync(PCloudApi api, ItemId item, long fileId, long parentId, string newName, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        PCloudEntry current = await StatAsync(api, fileId, cancellationToken).ConfigureAwait(false);
        if (current.ParentFolderId == parentId && string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return current.ToItem();
        }

        // The service replaces an existing file at the destination atomically: the rule is applied first.
        PCloudEntry target = await ListFolderAsync(api, parentId, foldersOnly: false, withContents: true, cancellationToken).ConfigureAwait(false);
        string name = newName;
        if (Find(target, newName) is { } existing && existing.ItemId != item)
        {
            switch (conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(PCloudIds.Folder(parentId), newName);
                case ConflictPolicy.Replace when existing.IsFolder:
                    throw StorageException.WrongItemType(existing.ItemId, ItemKind.File);
                case ConflictPolicy.Rename:
                    name = FreeName(newName, target);
                    break;
            }
        }

        JsonElement answer = await api.CallAsync(
            "renamefile",
            new PCloudQuery().Add("fileid", fileId).Add("tofolderid", parentId).Add("toname", name),
            cancellationToken,
            item).ConfigureAwait(false);
        return ReadMetadata(answer, "renamefile", withContents: false).ToItem();
    }

    private static async Task<StorageItem> MoveFolderAsync(PCloudApi api, ItemId item, long folderId, long parentId, string newName, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        if (folderId == parentId)
        {
            throw StorageException.Conflict(item, "a folder cannot be moved into itself");
        }

        PCloudEntry current = await ListFolderAsync(api, folderId, foldersOnly: true, withContents: false, cancellationToken).ConfigureAwait(false);
        if (current.ParentFolderId == parentId && string.Equals(current.Name, newName, StringComparison.Ordinal))
        {
            return current.ToItem();
        }

        string name = newName;
        if (conflict == ConflictPolicy.Rename)
        {
            PCloudEntry target = await ListFolderAsync(api, parentId, foldersOnly: false, withContents: true, cancellationToken).ConfigureAwait(false);
            if (Find(target, newName) is not null)
            {
                name = FreeName(newName, target);
            }
        }

        // A name that is taken fails the move; a folder never replaces anything.
        JsonElement answer = await api.CallAsync(
            "renamefolder",
            new PCloudQuery().Add("folderid", folderId).Add("tofolderid", parentId).Add("toname", name),
            cancellationToken,
            item,
            conflict == ConflictPolicy.Replace ? PCloudErrorContext.Replace : PCloudErrorContext.Item).ConfigureAwait(false);
        return ReadMetadata(answer, "renamefolder", withContents: false).ToItem();
    }

    /// <inheritdoc />
    public async Task DeleteAsync(ItemId item, DeleteOptions? options, CancellationToken cancellationToken)
    {
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= DeleteOptions.Default;
        if (!PCloudIds.TryParse(item.Value, out bool isFolder, out long id))
        {
            // Not a handle of this provider: nothing of it exists.
            return;
        }

        if (isFolder && id == PCloudConstants.RootFolderId)
        {
            throw StorageException.AccessDenied("delete the root folder", item);
        }

        string method = isFolder ? (options.Recursive ? "deletefolderrecursive" : "deletefolder") : "deletefile";
        string parameter = isFolder ? "folderid" : "fileid";
        try
        {
            // The service's delete moves the item into the trash.
            await api.CallAsync(method, new PCloudQuery().Add(parameter, id), cancellationToken, item).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound && options.Mode != DeleteMode.Permanent)
        {
            return;
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Gone already; it may still sit in the trash, from where it is removed below.
        }

        if (options.Mode == DeleteMode.Permanent)
        {
            await ClearFromTrashAsync(api, isFolder, id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes an item from the trash for good; succeeds when it is not there.</summary>
    internal static async Task ClearFromTrashAsync(PCloudApi api, bool isFolder, long id, CancellationToken cancellationToken)
    {
        try
        {
            await api.CallAsync(
                "trash_clear",
                new PCloudQuery().Add(isFolder ? "folderid" : "fileid", id),
                cancellationToken,
                PCloudIds.For(isFolder, id)).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Not in the trash (any more).
        }
    }

    /// <summary>Deletes an item and removes it from the trash, ignoring that it is already gone.</summary>
    internal static async Task PurgeAsync(PCloudApi api, bool isFolder, long id, CancellationToken cancellationToken)
    {
        try
        {
            await api.CallAsync(
                isFolder ? "deletefolderrecursive" : "deletefile",
                new PCloudQuery().Add(isFolder ? "folderid" : "fileid", id),
                cancellationToken,
                PCloudIds.For(isFolder, id)).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // Already gone; it may still be in the trash.
        }

        await ClearFromTrashAsync(api, isFolder, id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CopyAsync(ItemId item, ItemId newParent, string newName, CopyOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(newName);
        PCloudApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        CheckName(newName);
        options ??= CopyOptions.Default;
        (bool isFolder, long id) = ParseId(item);
        long parentId = FolderId(newParent);
        return isFolder
            ? await CopyFolderAsync(api, item, id, parentId, newName, options.Conflict, cancellationToken).ConfigureAwait(false)
            : await CopyFileAsync(api, item, id, parentId, newName, options, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StorageItem> CopyFileAsync(PCloudApi api, ItemId item, long fileId, long parentId, string newName, CopyOptions options, CancellationToken cancellationToken)
    {
        string name = newName;
        for (int attempt = 0; ; attempt++)
        {
            var query = new PCloudQuery().Add("fileid", fileId).Add("tofolderid", parentId).Add("toname", name);
            if (options.Conflict != ConflictPolicy.Replace)
            {
                query.Flag("noover");
            }

            if (options.SourceRevisionId is { Length: > 0 } revision)
            {
                query.Add("revisionid", revision);
            }

            try
            {
                JsonElement answer = await api.CallAsync(
                    "copyfile",
                    query,
                    cancellationToken,
                    item,
                    options.Conflict == ConflictPolicy.Replace ? PCloudErrorContext.Replace : PCloudErrorContext.Item).ConfigureAwait(false);
                return ReadMetadata(answer, "copyfile", withContents: false).ToItem();
            }
            catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists
                && options.Conflict == ConflictPolicy.Rename && attempt < PCloudConstants.MaxRenameAttempts)
            {
                PCloudEntry target = await ListFolderAsync(api, parentId, foldersOnly: false, withContents: true, cancellationToken).ConfigureAwait(false);
                name = FreeName(newName, target);
            }
        }
    }

    private async Task<StorageItem> CopyFolderAsync(PCloudApi api, ItemId item, long folderId, long parentId, string newName, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        if (folderId == parentId)
        {
            throw StorageException.Conflict(item, "a folder cannot be copied into itself");
        }

        // The service copies a folder into a folder under its own name; the copy with a chosen name is a new
        // folder of that name that receives the source's content.
        string name = newName;
        if (conflict == ConflictPolicy.Rename)
        {
            PCloudEntry target = await ListFolderAsync(api, parentId, foldersOnly: false, withContents: true, cancellationToken).ConfigureAwait(false);
            if (Find(target, newName) is not null)
            {
                name = FreeName(newName, target);
            }
        }

        // Make sure the source exists before anything is created.
        await ListFolderAsync(api, folderId, foldersOnly: true, withContents: false, cancellationToken).ConfigureAwait(false);
        JsonElement made = await api.CallAsync(
            "createfolder",
            new PCloudQuery().Add("folderid", parentId).Add("name", name),
            cancellationToken,
            PCloudIds.Folder(parentId),
            conflict == ConflictPolicy.Replace ? PCloudErrorContext.Replace : PCloudErrorContext.Item).ConfigureAwait(false);
        PCloudEntry created = ReadMetadata(made, "createfolder", withContents: false);
        try
        {
            await api.CallAsync(
                "copyfolder",
                new PCloudQuery().Add("folderid", folderId).Add("tofolderid", created.Id).Flag("copycontentonly"),
                cancellationToken,
                item).ConfigureAwait(false);
            PCloudEntry copy = await ListFolderAsync(api, created.Id, foldersOnly: true, withContents: false, cancellationToken).ConfigureAwait(false);
            return copy.ToItem();
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            try
            {
                await PurgeAsync(api, isFolder: true, created.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (StorageException cleanup)
            {
                PCloudLog.FolderCopyRollback(_logger, cleanup);
            }

            throw;
        }
    }

    /// <summary>Removes a file that a "fail on existing name" upload stored under another name.</summary>
    private async Task UndoConflictingUploadAsync(PCloudApi api, long fileId)
    {
        try
        {
            await PurgeAsync(api, isFolder: false, fileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            PCloudLog.ConflictCleanupFailed(_logger, exception.Kind, exception);
        }
    }

    /// <summary>The child of a listed folder with exactly this name, or <c>null</c>.</summary>
    internal static PCloudEntry? Find(PCloudEntry folder, string name)
    {
        foreach (PCloudEntry entry in folder.Contents ?? [])
        {
            if (string.Equals(entry.Name, name, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>A name like the wanted one that no child of the listed folder has: "name (2).ext", "name (3).ext", ...</summary>
    internal static string FreeName(string wanted, PCloudEntry folder)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (PCloudEntry entry in folder.Contents ?? [])
        {
            taken.Add(entry.Name);
        }

        if (!taken.Contains(wanted))
        {
            return wanted;
        }

        int dot = wanted.LastIndexOf('.');
        string stem = dot > 0 ? wanted[..dot] : wanted;
        string extension = dot > 0 ? wanted[dot..] : string.Empty;
        for (int number = 2; ; number++)
        {
            string candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({number}){extension}");
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static void AddField(MultipartContent form, string name, string value)
    {
        var field = new ByteArrayContent(Encoding.UTF8.GetBytes(value));
        field.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"" + name + "\"");
        form.Add(field);
    }

    /// <summary>The name inside the quoted <c>filename</c> of the part header, escaped as browsers and common clients do.</summary>
    internal static string QuoteName(string name) =>
        name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
