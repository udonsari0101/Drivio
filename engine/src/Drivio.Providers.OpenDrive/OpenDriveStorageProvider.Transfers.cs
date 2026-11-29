using System.Net;
using Microsoft.Extensions.Logging;
using Drivio.Core.Storage;
using Drivio.Providers.OpenDrive.Api;
using Drivio.Providers.OpenDrive.Http;

namespace Drivio.Providers.OpenDrive;

internal sealed partial class OpenDriveStorageProvider
{
    /// <inheritdoc />
    /// <remarks>
    /// <c>download/file.json</c> with a <c>Range</c> header. A server that ignores the range and sends the
    /// whole file is read past the offset; a range that starts at or after the end gives an empty stream. The
    /// service has no version precondition: <see cref="ReadOptions.IfVersion"/> is left to the caller.
    /// </remarks>
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The length is negative.");
        }

        string fileId = OpenDriveIds.Parse(file) switch
        {
            (OpenDriveItemType.File, string id) => id,
            (OpenDriveItemType.Folder, _) => throw StorageException.WrongItemType(file, ItemKind.File),
            _ => throw StorageException.NotFound(file),
        };

        return await OpenContentAsync(api, file, fileId, offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The documented sequence (API guide 12): <c>create_file</c> (or the existing file for a replacement),
    /// <c>open_file_upload</c>, chunks of at most 12 MiB in order, <c>close_file_upload</c> with the MD5 of the
    /// content, then the modification time through <c>file/filesettings.json</c> when one is given. A new file
    /// whose upload fails or is cancelled is removed again. When the caller supplies the MD5 of the content and
    /// the service already has a file with that digest and size, the upload completes without sending data.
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
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length is not { } size)
        {
            throw StorageException.NotSupported("an upload of unknown length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size);
        string? expectedMd5 = ExpectedMd5(options);
        using OpenDriveUpload upload = await StartUploadAsync(api, target, size, options, expectedMd5, cancellationToken).ConfigureAwait(false);
        try
        {
            var tracker = new TransferProgress(progress, _clock);
            if (upload.HashOnly)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    OpenDriveLog.UploadDeduplicated(_logger, upload.Item.Value);
                }
            }
            else if (size > 0)
            {
                await upload.WriteAsync(content, size, tracker, 0, cancellationToken).ConfigureAwait(false);
            }

            OdFile file = await upload.CloseAsync(expectedMd5, cancellationToken).ConfigureAwait(false);
            StorageItem item = await FinishUploadAsync(file, upload.Parent, options, cancellationToken).ConfigureAwait(false);
            tracker.Set(size);
            tracker.Flush();
            return item;
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException or IOException)
        {
            await upload.DiscardAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength, UploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        OpenDriveApi api = Api;
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (totalLength is not { } size)
        {
            throw StorageException.NotSupported("an upload session of unknown length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size);
        OpenDriveUpload upload = await StartUploadAsync(api, target, size, options, expectedMd5: null, cancellationToken).ConfigureAwait(false);
        return new OpenDriveUploadSession(this, upload, options);
    }

    /// <summary>
    /// Turns the closed upload into the item the caller gets: sets the modification time when one was asked for
    /// (the close itself records the time of the upload).
    /// </summary>
    internal async Task<StorageItem> FinishUploadAsync(OdFile file, ItemId? parent, UploadOptions options, CancellationToken cancellationToken)
    {
        if (options.ModifiedUtc is { } modified && file.Modified != modified.ToUnixTimeSeconds())
        {
            file = await Api.SetFileModifiedAsync(file.Id, modified, OpenDriveIds.File(file.Id), cancellationToken).ConfigureAwait(false);
        }

        return OpenDriveMapper.File(file, parent);
    }

    // ------------------------------------------------------------------------------------------------------

    private async Task<Stream> OpenContentAsync(OpenDriveApi api, ItemId file, string fileId, long offset, long? length, CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            // Nothing to read; the file must still exist.
            if (await api.FileInfoAsync(fileId, file, cancellationToken).ConfigureAwait(false) is not { Trashed: not > 0 })
            {
                throw StorageException.NotFound(file);
            }

            return Stream.Null;
        }

        HttpResponseMessage response = await api.DownloadAsync(fileId, offset, length, file, cancellationToken).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                response.Dispose();
                return Stream.Null;
            }

            long skip = 0;
            if (offset > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                // The range was ignored: the body starts at byte 0.
                skip = offset;
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    OpenDriveLog.RangeIgnored(_logger, file.Value);
                }
            }
            else if (response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange is { HasRange: true, From: { } from } && from != offset)
            {
                throw new StorageException(StorageErrorKind.Unknown, "Downloading a file: the service answered another range than the one asked for.") { ItemId = file };
            }

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new TimedReadStream(response, body, api.Client.RequestTimeout, skip, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates (or finds) the file entry of an upload and opens the upload. The conflict rule of a new child is
    /// applied here: fail on a taken name, keep both under a free name, or upload into the existing file.
    /// </summary>
    private async Task<OpenDriveUpload> StartUploadAsync(OpenDriveApi api, UploadTarget target, long size, UploadOptions options, string? expectedMd5, CancellationToken cancellationToken)
    {
        if (Info.Limits.MaxFileSize is { } limit && size > limit)
        {
            throw StorageException.TooLarge(size, limit);
        }

        string fileId;
        ItemId? parent;
        bool created;
        OdUploadTicket? ticket = null;
        if (target.Existing is { } existing)
        {
            fileId = OpenDriveIds.Parse(existing) switch
            {
                (OpenDriveItemType.File, string id) => id,
                (OpenDriveItemType.Folder, _) => throw StorageException.WrongItemType(existing, ItemKind.File),
                _ => throw StorageException.NotFound(existing),
            };
            parent = null;
            created = false;
        }
        else
        {
            ItemId folder = target.Parent!.Value;
            string name = target.Name!;
            CheckName(name);
            string folderId = RequireFolder(folder);
            parent = folder;
            (fileId, created, ticket) = await CreateEntryAsync(api, folder, folderId, name, size, expectedMd5, options.Conflict, cancellationToken).ConfigureAwait(false);
        }

        var item = OpenDriveIds.File(fileId);
        try
        {
            // A digest the service already knows makes the data unnecessary (API guide 12.3, RequireHashOnly).
            if (ticket is not { RequireHashOnly: true })
            {
                ticket = await api.OpenUploadAsync(fileId, size, expectedMd5, item, cancellationToken).ConfigureAwait(false);
            }

            if (!ticket.RequireHashOnly && ticket.TempLocation is null)
            {
                throw new StorageException(StorageErrorKind.Unknown, "Opening an upload: the service named no upload location.") { ItemId = item };
            }

            return new OpenDriveUpload(this, fileId, parent, created, size, ticket);
        }
        catch (Exception exception) when (created && exception is StorageException or OperationCanceledException)
        {
            using var orphan = new OpenDriveUpload(this, fileId, parent, created, size, new OdUploadTicket(null, false, false, 0));
            await orphan.DiscardAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(string FileId, bool Created, OdUploadTicket Ticket)> CreateEntryAsync(
        OpenDriveApi api,
        ItemId folder,
        string folderId,
        string name,
        long size,
        string? expectedMd5,
        ConflictPolicy conflict,
        CancellationToken cancellationToken)
    {
        string candidate = name;
        IEnumerator<string>? candidates = null;
        try
        {
            while (true)
            {
                try
                {
                    (OdFile file, OdUploadTicket ticket) = await api.CreateFileAsync(folderId, candidate, size, expectedMd5, openIfExists: false, folder, cancellationToken)
                        .ConfigureAwait(false);
                    return (file.Id, true, ticket);
                }
                catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
                {
                    switch (conflict)
                    {
                        case ConflictPolicy.Fail:
                            throw StorageException.AlreadyExists(folder, name, exception);

                        case ConflictPolicy.Replace:
                            (OdFolder? taken, OdFile? existing, _) = await api.ItemByNameAsync(folderId, name, folder, cancellationToken).ConfigureAwait(false);
                            if (taken is not null)
                            {
                                throw StorageException.WrongItemType(OpenDriveIds.Folder(taken.Id), ItemKind.File);
                            }

                            if (existing is not null)
                            {
                                // The new content goes into the existing file (a new version where the account keeps them).
                                return (existing.Id, false, new OdUploadTicket(null, false, false, 0));
                            }

                            throw StorageException.AlreadyExists(folder, name, exception);

                        default:
                            candidates ??= NameCandidates(name).Skip(1).GetEnumerator();
                            if (!candidates.MoveNext())
                            {
                                throw StorageException.AlreadyExists(folder, name, exception);
                            }

                            candidate = candidates.Current;
                            break;
                    }
                }
            }
        }
        finally
        {
            candidates?.Dispose();
        }
    }

    private static string? ExpectedMd5(UploadOptions options) =>
        options.ExpectedHash is { Algorithm: HashAlgorithms.Md5, Value: { Length: 32 } value } && value.All(char.IsAsciiHexDigit)
            ? value.ToLowerInvariant()
            : null;
}
