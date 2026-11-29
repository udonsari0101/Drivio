using System.Globalization;
using Drivio.Core.Storage;
using Drivio.Providers.SugarSync.Http;
using Drivio.Providers.SugarSync.Xml;

namespace Drivio.Providers.SugarSync;

internal sealed partial class SugarSyncStorageProvider
{
    // ------------------------------------------------------------------------------------------ read

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        Connection connection = Require();
        SugarSyncHandle handle = SugarSyncHandle.Parse(file);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The length is negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (handle.IsFolder)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        return await OpenDataAsync(connection, handle.Path + "/data", file, offset, length, "Downloading a file", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the bytes <c>[offset, offset + length)</c> of a data resource (a file's or a version's) with a
    /// byte range. A server that ignores the range answers with the whole content, of which the bytes before
    /// the offset are skipped; a range that starts at or after the end gives an empty stream.
    /// </summary>
    internal static async Task<Stream> OpenDataAsync(
        Connection connection,
        string dataPath,
        ItemId item,
        long offset,
        long? length,
        string operation,
        CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            return DownloadStream.Empty();
        }

        bool ranged = offset > 0 || length is not null;
        string? range = !ranged
            ? null
            : length is { } count
                ? string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-{offset + count - 1}")
                : string.Create(CultureInfo.InvariantCulture, $"bytes={offset}-");
        HttpResponseMessage response = await connection.Client.SendAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Get,
                Uri = connection.Endpoints.Resolve(dataPath),
                Operation = operation,
                Item = item,
                Accept = [416],
                Completion = HttpCompletionOption.ResponseHeadersRead,
                Configure = range is null ? null : message => message.Headers.TryAddWithoutValidation("Range", range),
            },
            cancellationToken).ConfigureAwait(false);
        try
        {
            if ((int)response.StatusCode == 416)
            {
                response.Dispose();
                return DownloadStream.Empty();
            }

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            long skip = ranged && (int)response.StatusCode != 206 ? offset : 0;
            return new DownloadStream(response, body, skip, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------------------------------ upload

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
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The length is negative.");
        }

        Connection connection = Require();
        options ??= UploadOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        var throttle = progress is null ? null : new ProgressThrottle(progress, _clock);

        if (target.Existing is { } existing)
        {
            SugarSyncHandle file = SugarSyncHandle.Parse(existing);
            if (file.IsFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            if (file.Mode == ShareMode.ReadOnly)
            {
                throw StorageException.ReadOnly("the file belongs to a share that may only be read");
            }

            await PutDataAsync(connection, file, file.Path + "/data", new UploadSource(content, length, throttle), cancellationToken).ConfigureAwait(false);
            return await FetchItemAsync(connection, file, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existing);
        }

        ItemId parentId = target.Parent!.Value;
        string name = target.Name!;
        SugarSyncHandle parent = SugarSyncHandle.Parse(parentId);
        CheckName(name);
        if (parent.IsFile)
        {
            throw StorageException.WrongItemType(parentId, ItemKind.Folder);
        }

        if (parent.IsRoot)
        {
            throw StorageException.AccessDenied("files cannot be stored at the top level, only in a sync folder", parentId);
        }

        if (parent.Mode == ShareMode.ReadOnly)
        {
            throw StorageException.ReadOnly("the folder belongs to a share that may only be read");
        }

        (IReadOnlyList<StorageItem> siblings, IReadOnlyList<StorageItem> taken) =
            await FindTakenAsync(connection, parent, name, null, cancellationToken).ConfigureAwait(false);
        if (taken.Count > 0)
        {
            switch (options.Conflict)
            {
                case ConflictPolicy.Fail:
                    throw StorageException.AlreadyExists(parentId, name);
                case ConflictPolicy.Rename:
                    name = SugarSyncMapper.FreeName(name, siblings.Select(sibling => sibling.Name), parentId);
                    break;
                default:
                    StorageItem current = PickByName(taken, name)!;
                    if (current.IsFolder)
                    {
                        throw StorageException.WrongItemType(current.Id, ItemKind.File);
                    }

                    SugarSyncHandle replaced = SugarSyncHandle.Parse(current.Id);
                    await PutDataAsync(connection, replaced, replaced.Path + "/data", new UploadSource(content, length, throttle), cancellationToken).ConfigureAwait(false);
                    return await FetchItemAsync(connection, replaced, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                        ?? throw StorageException.NotFound(current.Id);
            }
        }

        return await CreateFileWithDataAsync(
            connection,
            parent,
            name,
            options.ContentType ?? SugarSyncMapper.MediaType(name),
            new UploadSource(content, length, throttle),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a new file the way the service requires - an empty file first, then its data - and removes the
    /// empty file again when the data could not be stored, so that no partial file stays under the name.
    /// </summary>
    internal async Task<StorageItem> CreateFileWithDataAsync(
        Connection connection,
        SugarSyncHandle parent,
        string name,
        string mediaType,
        UploadSource source,
        CancellationToken cancellationToken)
    {
        const string Operation = "Creating a file";
        SugarSyncHandle file;
        using (HttpResponseMessage response = await connection.Client.SendAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Post,
                Uri = connection.Endpoints.Resolve(parent.Path),
                Operation = Operation,
                Item = parent.ToItemId(),
                ErrorContext = SugarSyncErrorContext.Name,
                ReadOnlyShare = parent.Mode == ShareMode.ReadOnly,
                Content = SugarSyncClient.Xml(SugarSyncXml.CreateFile(name, mediaType)),
            },
            cancellationToken).ConfigureAwait(false))
        {
            file = parent.WithPath(connection.Client.CreatedPath(response, Operation));
        }

        try
        {
            await PutDataAsync(connection, file, file.Path + "/data", source, cancellationToken).ConfigureAwait(false);
            StorageItem created = await FetchItemAsync(connection, file, includeTrashed: false, cancellationToken).ConfigureAwait(false)
                ?? throw new StorageException(StorageErrorKind.Transient, "The file was stored but cannot be read yet.") { ItemId = file.ToItemId() };
            connection.Children.Added(parent.Path, created);
            return created;
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException or IOException or InvalidOperationException)
        {
            await RemoveAfterFailedUploadAsync(connection, file).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Uploads the data of a file (or of the file a version belongs to); every upload adds a version.</summary>
    internal static async Task PutDataAsync(Connection connection, SugarSyncHandle file, string dataPath, UploadSource source, CancellationToken cancellationToken)
    {
        await connection.Client.SendAndCloseAsync(
            new SugarSyncRequest
            {
                Method = HttpMethod.Put,
                Uri = connection.Endpoints.Resolve(dataPath),
                Operation = "Uploading the data of a file",
                Item = file.ToItemId(),
                ErrorContext = SugarSyncErrorContext.Content,
                ReadOnlyShare = file.Mode == ShareMode.ReadOnly,
                Upload = source,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RemoveAfterFailedUploadAsync(Connection connection, SugarSyncHandle file)
    {
        using var cleanup = new CancellationTokenSource(SugarSyncConstants.CleanupTimeout, _clock);
        try
        {
            await DeleteResourceAsync(connection, file, cleanup.Token).ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            SugarSyncLog.UploadCleanupFailed(_logger, exception.Kind);
        }
        catch (OperationCanceledException)
        {
            SugarSyncLog.UploadCleanupFailed(_logger, StorageErrorKind.Timeout);
        }
    }
}
