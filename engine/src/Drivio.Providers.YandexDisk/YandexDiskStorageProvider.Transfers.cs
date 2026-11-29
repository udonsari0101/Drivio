using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;
using Drivio.Providers.YandexDisk.Api;
using Drivio.Providers.YandexDisk.Http;

namespace Drivio.Providers.YandexDisk;

internal sealed partial class YandexDiskStorageProvider
{
    /// <summary>How often the provider looks for an accepted upload that came without an operation id.</summary>
    private const int MaxAcceptedUploadChecks = 30;

    // ------------------------------------------------------------------------------------------ download

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        Enter(cancellationToken);
        string path = YandexPath.FromId(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        options ??= ReadOptions.Default;
        if (path == YandexPath.DiskRoot)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (length == 0)
        {
            return Stream.Null;
        }

        YandexDiskApi api = Api;
        for (int attempt = 0; ; attempt++)
        {
            DownloadLink link = await GetDownloadLinkAsync(path, file, options.IfVersion, cancellationToken).ConfigureAwait(false);
            if (link.Size is { } size && offset >= size)
            {
                return Stream.Null;
            }

            long? last = length is { } count ? offset + count - 1 : null;
            if (link.Size is { } known && last >= known)
            {
                last = known - 1;
            }

            bool ranged = offset > 0 || last is not null;
            var request = new HttpRequestMessage(HttpMethod.Get, link.Address);
            HttpResponseMessage response;
            try
            {
                if (ranged)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, last);
                }

                response = await api.SendDownloadAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                request.Dispose();
            }

            try
            {
                int status = (int)response.StatusCode;
                if (status == (int)HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // The read starts at or after the end of the file.
                    response.Dispose();
                    return Stream.Null;
                }

                if (status is 403 or 404 or 410 && attempt == 0)
                {
                    // The address expired or the file changed under it: one more time with a new address.
                    YandexDiskLog.DownloadLinkExpired(_logger, path, status);
                    response.Dispose();
                    _links.Drop(path, link);
                    continue;
                }

                if (status is not (200 or 206))
                {
                    throw await api.FailureAsync(response, YandexOperationKind.Download, file, cancellationToken).ConfigureAwait(false);
                }

                long skip = 0;
                if (status == 206)
                {
                    if (response.Content.Headers.ContentRange is { From: { } from } && from != offset)
                    {
                        if (from > offset)
                        {
                            throw StorageException.Transient("The server returned another range than the one asked for.");
                        }

                        skip = offset - from;
                    }
                }
                else if (ranged)
                {
                    if (Interlocked.Exchange(ref _rangeIgnoredLogged, 1) == 0)
                    {
                        YandexDiskLog.RangeIgnored(_logger);
                    }

                    skip = offset;
                }

                Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new RangeReadStream(response, body, skip, last is { } end ? end - offset + 1 : null);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// The download address of a file: reused within its short lifetime when the caller's expected version (if
    /// any) is the one it was issued for, otherwise asked for again.
    /// </summary>
    private async Task<DownloadLink> GetDownloadLinkAsync(string path, ItemId file, string? ifVersion, CancellationToken cancellationToken)
    {
        DownloadLink link = await _links.GetAsync(path, () => FetchDownloadLinkAsync(path, file), cancellationToken).ConfigureAwait(false);
        if (ifVersion is null || link.Version is null || string.Equals(link.Version, ifVersion, StringComparison.Ordinal))
        {
            return link;
        }

        // The cached address may be older than what the caller knows: ask the service before calling it a conflict.
        _links.Drop(path, link);
        link = await _links.GetAsync(path, () => FetchDownloadLinkAsync(path, file), cancellationToken).ConfigureAwait(false);
        if (link.Version is not null && !string.Equals(link.Version, ifVersion, StringComparison.Ordinal))
        {
            throw StorageException.Conflict(file, "its version no longer matches");
        }

        return link;
    }

    /// <summary>Asks for the file's state and its download address at the same time.</summary>
    private async Task<DownloadLink> FetchDownloadLinkAsync(string path, ItemId file)
    {
        YandexDiskApi api = Api;
        CancellationToken lifetime = _lifetime.Token;
        Task<YandexResource?> stat = StatResourceAsync(path, ItemFields, lifetime);
        Task<YandexLink> address = api.GetJsonAsync(
            HttpMethod.Get,
            api.Endpoint("resources/download", ("path", path)),
            YandexJsonContext.Default.YandexLink,
            YandexOperationKind.DownloadLink,
            file,
            lifetime);
        try
        {
            await Task.WhenAll(stat, address).ConfigureAwait(false);
        }
        catch (Exception) when (stat.IsCompletedSuccessfully && (stat.Result is null || stat.Result.IsFolder))
        {
            // The state decides below; the address request's failure is a consequence of it.
            _ = address.Exception;
        }

        YandexResource resource = stat.Result ?? throw StorageException.NotFound(file);
        if (resource.IsFolder)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        StorageItem item = ToItem(resource, YandexOperationKind.Stat);
        Uri download = YandexDiskApi.LinkAddress(address.Result, YandexOperationKind.DownloadLink, "GET");
        return new DownloadLink(download, item.Size, item.Version, _links.NewExpiry());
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
        Enter(cancellationToken);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        options ??= UploadOptions.Default;
        if (length is not { } total)
        {
            throw StorageException.NotSupported("an upload of unknown length");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(total, nameof(length));
        if (Info.Limits.MaxFileSize is { } maximum && total > maximum)
        {
            throw StorageException.TooLarge(total, maximum);
        }

        string path;
        YandexLink link;
        if (target.Existing is { } existing)
        {
            path = YandexPath.FromId(existing, nameof(target));
            YandexResource current = await StatResourceAsync(path, "type", cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existing);
            if (current.IsFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            link = await GetUploadLinkAsync(path, overwrite: true, existing, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ItemId parentId = target.Parent!.Value;
            string parent = YandexPath.FromId(parentId, nameof(target));
            string name = target.Name!;
            CheckName(name, parent);
            path = YandexPath.Child(parent, name);
            (path, link) = await NewChildUploadLinkAsync(parentId, parent, name, options.Conflict, cancellationToken).ConfigureAwait(false);
        }

        YandexDiskLog.UploadStarted(_logger, path, total, target.IsReplace || options.Conflict == ConflictPolicy.Replace);
        _links.Invalidate(path);
        try
        {
            await PutAsync(link, path, content, total, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _links.Invalidate(path);
        }

        StorageItem item = await StatAfterChangeAsync(path, YandexOperationKind.Upload, cancellationToken).ConfigureAwait(false);
        if (options.ExpectedHash is { } expected
            && expected.Algorithm is HashAlgorithms.Md5 or HashAlgorithms.Sha256
            && item.GetHash(expected.Algorithm) is { } stored
            && !stored.Matches(expected))
        {
            throw StorageException.Integrity($"the stored {expected.Algorithm} digest differs from the expected one", item.Id);
        }

        return item;
    }

    /// <summary>The upload address of a new child with the conflict rule applied.</summary>
    private async Task<(string Path, YandexLink Link)> NewChildUploadLinkAsync(ItemId parentId, string parent, string name, ConflictPolicy conflict, CancellationToken cancellationToken)
    {
        string path = YandexPath.Child(parent, name);
        try
        {
            return (path, await GetUploadLinkAsync(path, overwrite: false, parentId, cancellationToken).ConfigureAwait(false));
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict == ConflictPolicy.Replace)
        {
            YandexResource? existing = await StatResourceAsync(path, "type", cancellationToken).ConfigureAwait(false);
            if (existing?.IsFolder == true)
            {
                throw StorageException.WrongItemType(new ItemId(path), ItemKind.File);
            }

            return (path, await GetUploadLinkAsync(path, overwrite: existing is not null, parentId, cancellationToken).ConfigureAwait(false));
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists && conflict == ConflictPolicy.Rename)
        {
            foreach (string candidate in YandexPath.NumberedNames(name, isFolder: false, _options.MaxRenameAttempts))
            {
                if (Names.Check(candidate) != NameProblem.None)
                {
                    continue;
                }

                string candidatePath = YandexPath.Child(parent, candidate);
                try
                {
                    return (candidatePath, await GetUploadLinkAsync(candidatePath, overwrite: false, parentId, cancellationToken).ConfigureAwait(false));
                }
                catch (StorageException taken) when (taken.Kind == StorageErrorKind.AlreadyExists)
                {
                    // Taken as well: the next number.
                }
            }

            throw StorageException.AlreadyExists(parentId, name, exception);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(parentId, name, exception);
        }
    }

    /// <summary>Asks for an upload address (the first step of an upload).</summary>
    private async Task<YandexLink> GetUploadLinkAsync(string path, bool overwrite, ItemId item, CancellationToken cancellationToken)
    {
        YandexDiskApi api = Api;
        try
        {
            return await api.GetJsonAsync(
                HttpMethod.Get,
                api.Endpoint("resources/upload", ("path", path), ("overwrite", YandexQuery.Bool(overwrite))),
                YandexJsonContext.Default.YandexLink,
                YandexOperationKind.UploadLink,
                item,
                cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException exception) when (exception.Kind == StorageErrorKind.NotFound)
        {
            // The folder the file goes into is missing.
            throw StorageException.NotFound(new ItemId(YandexPath.Parent(path)), exception);
        }
    }

    /// <summary>
    /// Sends the content to the upload address (the second step) and waits until the service put the file
    /// into the disk.
    /// </summary>
    private async Task PutAsync(YandexLink link, string path, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        YandexDiskApi api = Api;
        Uri address = YandexDiskApi.LinkAddress(link, YandexOperationKind.UploadLink, "PUT");
        int status;
        using (var body = new UploadBody(content, length, progress))
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, address) { Content = body };
            HttpResponseMessage response;
            try
            {
                // The shared pipeline restarts its time limit with every chunk of the body and reports a stall as a time-out.
                response = await api.SendUploadAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && body.Failure is { } failure)
            {
                throw new StorageException(failure.Kind, failure.Message, exception) { ItemId = new ItemId(path) };
            }

            using (response)
            {
                status = (int)response.StatusCode;
                if (status is not (200 or 201 or 202))
                {
                    throw await api.FailureAsync(response, YandexOperationKind.Upload, new ItemId(path), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (status != (int)HttpStatusCode.Accepted)
        {
            return;
        }

        // Received, not yet in the disk: wait for the operation that moves it there.
        YandexDiskLog.UploadAccepted(_logger, path);
        if (link.OperationId is { Length: > 0 } operationId)
        {
            await api.WaitForOperationAsync(
                api.OperationEndpoint(operationId),
                YandexOperationKind.Upload,
                new ItemId(path),
                async token => await StatResourceAsync(path, "type", token).ConfigureAwait(false) is not null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        TimeSpan delay = _options.OperationPollInitialDelay;
        for (int check = 0; check < MaxAcceptedUploadChecks; check++)
        {
            if (await StatResourceAsync(path, "type", cancellationToken).ConfigureAwait(false) is not null)
            {
                return;
            }

            await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.OperationPollMaxDelay.Ticks));
        }

        throw new StorageException(StorageErrorKind.Transient, "The upload was accepted, but the file did not appear in the disk.")
        {
            ItemId = new ItemId(path),
        };
    }
}
