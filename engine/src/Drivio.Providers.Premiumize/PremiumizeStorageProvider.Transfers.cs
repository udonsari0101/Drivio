using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;
using Drivio.Providers.OAuth.Http;
using Drivio.Providers.Premiumize.Api;

namespace Drivio.Providers.Premiumize;

internal sealed partial class PremiumizeStorageProvider
{
    // ------------------------------------------------------------------ read

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        string fileId = FileId(file);
        string? ifVersion = options?.IfVersion;
        if (length == 0)
        {
            // Nothing to transfer; the file must still exist (and still be the pinned version).
            PremiumizeEntry current = await connection.Api.GetItemAsync(fileId, cancellationToken).ConfigureAwait(false);
            CheckVersion(file, current.Version, ifVersion);
            return new MemoryStream([], writable: false);
        }

        PremiumizeLink? link = _links.TryGet(fileId);
        bool reused = link is not null;
        if (link is not null)
        {
            CheckVersion(file, link.Version, ifVersion);
        }
        else
        {
            link = await CreateLinkAsync(connection, fileId, ifVersion, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await DownloadAsync(connection, link, file, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale) when (reused)
        {
            PremiumizeLog.StaleLink(_logger, file.Value, (int)stale.Status);
            _links.Remove(fileId);
        }
        catch (StaleLinkException stale)
        {
            _links.Remove(fileId);
            throw StaleLinkFailure(stale, file);
        }

        link = await CreateLinkAsync(connection, fileId, ifVersion, cancellationToken).ConfigureAwait(false);
        try
        {
            return await DownloadAsync(connection, link, file, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleLinkException stale)
        {
            _links.Remove(fileId);
            throw StaleLinkFailure(stale, file);
        }
    }

    /// <summary>Asks for the file's details, which carry its download link, and keeps the link for later reads.</summary>
    private async Task<PremiumizeLink> CreateLinkAsync(PremiumizeConnection connection, string fileId, string? ifVersion, CancellationToken cancellationToken)
    {
        ItemId item = PremiumizeIds.File(fileId);
        PremiumizeEntry current = await connection.Api.GetItemAsync(fileId, cancellationToken).ConfigureAwait(false);
        CheckVersion(item, current.Version, ifVersion);
        if (!Uri.TryCreate(current.Link, UriKind.Absolute, out Uri? address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            throw new StorageException(StorageErrorKind.ContentUnavailable, "Premiumize.me names no download link for the file.")
            {
                ItemId = item,
                ProviderCode = "link.missing",
            };
        }

        var link = new PremiumizeLink(address, current.Version);
        _links.Set(fileId, link);
        return link;
    }

    private static void CheckVersion(ItemId item, string? version, string? ifVersion)
    {
        if (ifVersion is not null && !string.Equals(ifVersion, version, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(item, "the file changed since the version the read was pinned to");
        }
    }

    /// <summary>Reads a range from the content server of a link, without the token.</summary>
    private async Task<Stream> DownloadAsync(PremiumizeConnection connection, PremiumizeLink link, ItemId item, long offset, long? length, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, link.Uri);
        request.Options.Set(ProviderHttpRequestOptions.Anonymous, true);
        if (offset > 0 || length is not null)
        {
            request.Headers.Range = new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null);
        }

        PremiumizeLog.Request(_logger, "download", item.Value);
        HttpResponseMessage response;
        try
        {
            response = await connection.Api.Anonymous.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (PremiumizeApi.Translate(exception, "download", null, null, cancellationToken) is { } failure)
        {
            throw failure;
        }
        finally
        {
            request.Dispose();
        }

        try
        {
            return await OpenBodyAsync(response, item, offset, length, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<Stream> OpenBodyAsync(HttpResponseMessage response, ItemId item, long offset, long? length, CancellationToken cancellationToken)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.PartialContent:
                if (response.Content.Headers.ContentRange is { From: { } from } && from != offset)
                {
                    throw new StorageException(StorageErrorKind.Transient, "The content server answered another range than the one requested.")
                    {
                        ItemId = item,
                        ProviderCode = "206",
                    };
                }

                return new DownloadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), 0, length);

            case HttpStatusCode.OK:
                if (offset > 0)
                {
                    PremiumizeLog.RangeIgnored(_logger, item.Value);
                }

                return new DownloadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), offset, length);

            case HttpStatusCode.RequestedRangeNotSatisfiable:
                // The range starts at or after the end of the file.
                response.Dispose();
                return new MemoryStream([], writable: false);

            default:
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    throw new StaleLinkException(response.StatusCode);
                }

                throw PremiumizeApi.FromHttpStatus(response, "Premiumize.me download", item, _clock);
        }
    }

    private static StorageException StaleLinkFailure(StaleLinkException stale, ItemId item) =>
        stale.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone
            ? StorageException.NotFound(item, stale)
            : StorageException.FromHttpStatus((int)stale.Status, "Premiumize.me download", null, item);

    /// <summary>The content server no longer accepts the link (expired, revoked, or the file went away).</summary>
    private sealed class StaleLinkException(HttpStatusCode status)
        : Exception(string.Create(CultureInfo.InvariantCulture, $"The download link was refused with HTTP {(int)status}."))
    {
        public HttpStatusCode Status { get; } = status;
    }

    // ------------------------------------------------------------------ upload

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The service takes one file per request: <c>folder/uploadinfo</c> hands out a single-use token and an
    /// upload address, and the file is posted there. The file lands under a hidden work name; the listing of
    /// the folder afterwards finds it (the upload's answer is not documented to name it) and tells whether the
    /// target name is taken. Then the conflict rule is applied and the file is renamed into place. A file that
    /// is replaced steps aside under a hidden name first and is deleted once its replacement carries the name.
    /// </para>
    /// <para>
    /// The service keeps neither a modification time given by the client nor a digest it could verify; the
    /// stored length is checked instead (<see cref="StorageErrorKind.Integrity"/>). Empty files are refused
    /// (<see cref="ProviderCapabilities.EmptyFiles"/> is not reported).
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
        PremiumizeConnection connection = RequireConnection();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length is not { } size)
        {
            // The upload server gets a multipart body of known length.
            throw StorageException.NotSupported("upload without a known length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (size == 0)
        {
            throw new StorageException(StorageErrorKind.NotSupported, "Premiumize.me does not keep empty files; the empty file is not uploaded.");
        }

        // Where the file goes, and which file it replaces.
        string parentId;
        string name;
        ItemId reference;
        ConflictPolicy conflict;
        if (target.Existing is { } existing)
        {
            PremiumizeEntry current = await connection.Api.GetItemAsync(FileId(existing), cancellationToken).ConfigureAwait(false);
            parentId = Normalize(connection, current.FolderId);
            name = current.Name;
            reference = existing;
            conflict = ConflictPolicy.Replace;
        }
        else
        {
            name = target.Name!;
            CheckName(name);
            parentId = Normalize(connection, FolderId(target.Parent!.Value));
            reference = target.Parent.Value;
            conflict = options.Conflict;
            if (conflict == ConflictPolicy.Fail)
            {
                // Checked before any byte is sent; checked again when the file is put in place.
                PremiumizeFolder before = await connection.Api.ListFolderAsync(parentId, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
                if (before.Find(name) is not null)
                {
                    throw StorageException.AlreadyExists(reference, name);
                }
            }
        }

        string workName = PremiumizeConstants.NewUploadName();
        PremiumizeUploadInfo info = await connection.Api.GetUploadInfoAsync(parentId, cancellationToken).ConfigureAwait(false);
        string? announcedId;
        try
        {
            announcedId = await connection.Api.UploadFileAsync(info, workName, options.ContentType, content, size, progress, reference, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or StorageException { Kind: StorageErrorKind.Timeout })
        {
            // The body may have arrived completely before the wait for the answer ended.
            await RemoveWorkFileAsync(connection, null, parentId, workName).ConfigureAwait(false);
            throw;
        }

        // From here on a file exists under the work name: it is put in place or removed again.
        PremiumizeEntry? uploaded = null;
        bool placed = false;
        try
        {
            (uploaded, PremiumizeFolder folder) = await FindUploadAsync(connection, parentId, workName, announcedId, cancellationToken).ConfigureAwait(false);
            if (uploaded.Size is { } stored && stored != size)
            {
                PremiumizeLog.UploadLengthMismatch(_logger, reference.Value, stored, size);
                throw StorageException.Integrity(
                    string.Create(CultureInfo.InvariantCulture, $"the service stored {stored} of {size} bytes"),
                    reference);
            }

            string finalName = name;
            PremiumizeEntry? replaced = null;
            if (folder.Find(name, except: uploaded.Id) is { } taken)
            {
                switch (conflict)
                {
                    case ConflictPolicy.Fail:
                        throw StorageException.AlreadyExists(reference, name);
                    case ConflictPolicy.Rename:
                        finalName = folder.FreeName(name);
                        break;
                    default:
                        if (taken.IsFolder)
                        {
                            throw StorageException.WrongItemType(PremiumizeIds.Folder(taken.Id), ItemKind.File);
                        }

                        replaced = taken;
                        break;
                }
            }

            await PlaceAsync(connection, uploaded.Id, finalName, replaced, cancellationToken).ConfigureAwait(false);
            placed = true;
            return (uploaded with { Name = finalName }).ToItem(FolderHandle(connection, parentId));
        }
        finally
        {
            if (!placed)
            {
                await RemoveWorkFileAsync(connection, uploaded?.Id, parentId, workName).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Renames an uploaded file from its work name to its final name. A file that holds the name steps aside
    /// under a hidden name first, gets its name back when the rename fails, and is deleted once the new file
    /// carries the name.
    /// </summary>
    private async Task PlaceAsync(PremiumizeConnection connection, string uploadedId, string name, PremiumizeEntry? replaced, CancellationToken cancellationToken)
    {
        if (replaced is null)
        {
            await connection.Api.RenameAsync(false, uploadedId, name, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await connection.Api.RenameAsync(false, replaced.Id, PremiumizeConstants.NewReplacedName(), cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // The old file went away in the meantime: nothing to replace.
            await connection.Api.RenameAsync(false, uploadedId, name, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await connection.Api.RenameAsync(false, uploadedId, name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is StorageException or OperationCanceledException)
        {
            await RestoreReplacedAsync(connection, replaced.Id, replaced.Name).ConfigureAwait(false);
            throw;
        }

        await DeleteReplacedAsync(connection, replaced.Id).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds an uploaded file in its folder: by the id the upload's answer named, or by its unique work name.
    /// The upload server may hand the file over a moment after it answered, so the folder is listed again a few
    /// times before the upload is given up as lost.
    /// </summary>
    private async Task<(PremiumizeEntry File, PremiumizeFolder Folder)> FindUploadAsync(
        PremiumizeConnection connection,
        string parentId,
        string workName,
        string? announcedId,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            PremiumizeFolder folder = await connection.Api.ListFolderAsync(parentId, breadcrumbs: false, cancellationToken).ConfigureAwait(false);
            PremiumizeEntry? found = (announcedId is null ? null : folder.FindId(announcedId)) ?? folder.FindExact(workName);
            if (found is { IsFolder: false })
            {
                return (found, folder);
            }

            if (attempt >= PremiumizeConstants.UploadSettleDelays.Length)
            {
                throw new StorageException(StorageErrorKind.Transient, "Premiumize.me accepted the upload, but the file does not appear in its folder.")
                {
                    ProviderCode = "upload.missing",
                };
            }

            TimeSpan delay = PremiumizeConstants.UploadSettleDelays[attempt];
            PremiumizeLog.UploadNotListedYet(_logger, PremiumizeIds.Folder(parentId).Value, delay.TotalMilliseconds);
            await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes the work file of an upload that was not put in place; failures are logged, not reported.</summary>
    private async Task RemoveWorkFileAsync(PremiumizeConnection connection, string? uploadedId, string parentId, string workName)
    {
        try
        {
            string? id = uploadedId;
            if (id is null)
            {
                // The upload may have arrived although the request failed or was cancelled while waiting for the answer.
                PremiumizeFolder folder = await connection.Api.ListFolderAsync(parentId, breadcrumbs: false, CancellationToken.None).ConfigureAwait(false);
                id = folder.FindExact(workName)?.Id;
            }

            if (id is not null)
            {
                await connection.Api.DeleteAsync(false, id, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (StorageException exception) when (exception.Kind != StorageErrorKind.NotFound)
        {
            PremiumizeLog.WorkFileCleanupFailed(_logger, exception.Kind, exception);
        }
        catch (StorageException)
        {
            // Gone already.
        }
        catch (ObjectDisposedException exception)
        {
            // The provider was disposed while the upload failed: the original failure is the one to report.
            PremiumizeLog.WorkFileCleanupFailed(_logger, StorageErrorKind.Unknown, exception);
        }
    }
}
