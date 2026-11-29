using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;
using Drivio.Providers.Koofr.Api;

namespace Drivio.Providers.Koofr;

internal sealed partial class KoofrStorageProvider
{
    // ------------------------------------------------------------------------------------------ read

    /// <inheritdoc />
    /// <remarks>
    /// One <c>files/get</c> request of the content API with a <c>Range</c> header. A range that starts at or after
    /// the end (HTTP 416) is an empty stream; a server that ignores the range is read by skipping. The service
    /// has no version precondition on reads: <see cref="ReadOptions.IfVersion"/> is left to the caller.
    /// </remarks>
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        KoofrHandle handle = Resolve(file, connection, nameof(file));
        if (handle.IsVirtualRoot || handle.IsMountRoot)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (length == 0)
        {
            return new MemoryStream([], writable: false);
        }

        RangeHeaderValue? range = offset == 0 && length is null
            ? null
            : new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
        HttpResponseMessage response = await api.DownloadAsync(handle.MountId!, handle.Path, range, cancellationToken).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // The range starts at or after the end of the file.
                response.Dispose();
                return new MemoryStream([], writable: false);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await ClassifyItemFailureAsync(api, response, "files/get", handle, ItemKind.File, cancellationToken).ConfigureAwait(false);
            }

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent && offset > 0)
            {
                NoteRangeIgnored();
                if (!await KoofrReadStream.SkipAsync(body, offset, cancellationToken).ConfigureAwait(false))
                {
                    await body.DisposeAsync().ConfigureAwait(false);
                    response.Dispose();
                    return new MemoryStream([], writable: false);
                }
            }

            return new KoofrReadStream(response, body, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------------------------------ upload

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// One <c>files/put</c> request of the content API with the content as the part <c>file</c> of a
    /// <c>multipart/form-data</c> body of known length. The conflict rule maps onto the service's own switches:
    /// replace is <c>overwrite=true&amp;autorename=false</c>, keep both is <c>autorename=true</c> (the service
    /// picks the new name and reports it), fail is <c>autorename=false</c> after a check that the name is free
    /// (a 409 or a renamed result still ends as <see cref="StorageErrorKind.AlreadyExists"/>). The modification
    /// time goes along as <c>modified</c> (Unix milliseconds).
    /// </para>
    /// <para>
    /// The service stores a file only when the whole body arrived, so a cancelled or broken upload leaves
    /// nothing under the name. An upload of unknown length is refused: the API takes no chunked bodies.
    /// </para>
    /// </remarks>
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
        (KoofrApi api, Connection connection) = Enter(cancellationToken);
        options ??= UploadOptions.Default;
        if (length is null)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Koofr uploads need the length of the content in advance.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(length.Value, nameof(length));

        KoofrHandle folder;
        string name;
        ConflictPolicy policy;
        if (target.Existing is { } existingId)
        {
            KoofrHandle existing = Resolve(existingId, connection, nameof(target));
            if (existing.IsVirtualRoot || existing.IsMountRoot)
            {
                throw StorageException.WrongItemType(existingId, ItemKind.File);
            }

            StorageItem current = await StatAsync(api, connection, existing, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existingId);
            if (!current.IsFile)
            {
                throw StorageException.WrongItemType(existingId, ItemKind.File);
            }

            folder = existing.Parent;
            name = current.Name;
            policy = ConflictPolicy.Replace;
        }
        else
        {
            ItemId parentId = target.Parent!.Value;
            folder = Resolve(parentId, connection, nameof(target));
            name = target.Name!;
            if (folder.IsVirtualRoot)
            {
                throw StorageException.AccessDenied("store a file next to the Koofr places", parentId);
            }

            CheckName(name);
            policy = options.Conflict;
            StorageItem? taken = await StatAsync(api, connection, folder.Child(name), cancellationToken).ConfigureAwait(false);
            if (taken is not null)
            {
                if (policy == ConflictPolicy.Fail)
                {
                    throw StorageException.AlreadyExists(parentId, name);
                }

                if (policy == ConflictPolicy.Replace)
                {
                    if (!taken.IsFile)
                    {
                        throw StorageException.WrongItemType(taken.Id, ItemKind.File);
                    }

                    // The store matches names without regard to case: the file keeps its stored spelling.
                    name = taken.Name;
                }
            }
        }

        KoofrPlace place = await RequirePlaceAsync(api, folder, cancellationToken).ConfigureAwait(false);
        EnsureWritable(place);

        var query = new List<(string Key, string? Value)>(3);
        switch (policy)
        {
            case ConflictPolicy.Replace:
                query.Add(("overwrite", "true"));
                query.Add(("autorename", "false"));
                break;
            case ConflictPolicy.Rename:
                query.Add(("autorename", "true"));
                break;
            default:
                query.Add(("autorename", "false"));
                break;
        }

        if (options.ModifiedUtc is { } modified)
        {
            query.Add(("modified", KoofrApi.Milliseconds(modified)));
        }

        ItemId folderId = folder.ToItemId();
        using var body = new KoofrUploadContent(content, length.Value, options.ContentType, progress);
        using HttpResponseMessage response = await api.UploadAsync(folder.MountId!, folder.Path, name, query, body, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await UploadFailureAsync(api, response, folder, name, policy, body.CanResend, cancellationToken).ConfigureAwait(false);
        }

        KoofrFile stored = await KoofrApi.ReadJsonAsync(response, KoofrJson.Default.KoofrFile, "files/put", cancellationToken).ConfigureAwait(false);
        stored.Type ??= "file";
        string storedName = StoragePath.IsValidSegment(stored.Name) ? stored.Name : name;
        KoofrHandle result = folder.Child(storedName);
        if (policy != ConflictPolicy.Rename && !string.Equals(storedName, name, StringComparison.OrdinalIgnoreCase))
        {
            // The name was taken between the check and the upload and the service kept both anyway.
            KoofrLog.UnexpectedRename(_logger);
            await RemoveLeftoverAsync(api, result, cancellationToken).ConfigureAwait(false);
            throw policy == ConflictPolicy.Fail
                ? StorageException.AlreadyExists(folderId, name)
                : StorageException.Conflict(folder.Child(name).ToItemId(), "the file could not be replaced");
        }

        return ToItem(result, stored, place);
    }

    private async Task<StorageException> UploadFailureAsync(
        KoofrApi api,
        HttpResponseMessage response,
        KoofrHandle folder,
        string name,
        ConflictPolicy policy,
        bool couldResend,
        CancellationToken cancellationToken)
    {
        ItemId folderId = folder.ToItemId();
        int status = (int)response.StatusCode;
        if (status == 401 && !couldResend)
        {
            return await TokenRejectedAsync("files/put", folderId, cancellationToken).ConfigureAwait(false);
        }

        StorageException failure = await api.FailureAsync(response, "files/put", folderId, cancellationToken).ConfigureAwait(false);
        if (status == 409 || failure.Kind == StorageErrorKind.AlreadyExists)
        {
            // The service's overwrite filter refused: the name is taken (fail) or the file changed (replace).
            return policy == ConflictPolicy.Fail
                ? StorageException.AlreadyExists(folderId, name, failure)
                : StorageException.Conflict(folder.Child(name).ToItemId(), "the service refused to replace the file", failure);
        }

        if (status is 404 or 410)
        {
            return StorageException.NotFound(folderId, failure);
        }

        if (status == 400 && failure.Kind == StorageErrorKind.Unknown)
        {
            KoofrFile? parent = folder.IsMountRoot
                ? new KoofrFile { Type = "dir" }
                : await api.GetInfoAsync(folder.MountId!, folder.Path, cancellationToken).ConfigureAwait(false);
            if (parent is null)
            {
                return StorageException.NotFound(folderId, failure);
            }

            if (!IsFolder(parent))
            {
                return StorageException.WrongItemType(folderId, ItemKind.Folder);
            }
        }

        return failure;
    }
}
