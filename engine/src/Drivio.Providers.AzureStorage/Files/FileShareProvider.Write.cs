using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;
using Drivio.Core.Storage;
using Drivio.Providers.AzureStorage.Blob;
using Drivio.Providers.AzureStorage.Http;

namespace Drivio.Providers.AzureStorage.Files;

/// <summary>Where an upload to a share goes.</summary>
/// <param name="Id">The handle of the file.</param>
/// <param name="Directory">The directory it goes into.</param>
/// <param name="Name">The file name.</param>
/// <param name="Replace">Whether an existing file of that name is replaced (otherwise the final rename fails on it).</param>
internal sealed record FileTarget(ItemId Id, AzureLocation Directory, string Name, bool Replace)
{
    /// <summary>The path of the file inside the share.</summary>
    public string Path => Directory.TrimmedPath.Length == 0 ? Name : Directory.TrimmedPath + "/" + Name;
}

internal sealed partial class FileShareProvider
{
    private const string TemporaryPrefix = ".~rmt-";

    /// <inheritdoc />
    public override async Task<StorageItem> UploadAsync(
        UploadTarget target,
        Stream content,
        long? length,
        UploadOptions? options,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        ArgumentNullException.ThrowIfNull(content);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UploadOptions.Default;
        if (length > AzureConstants.MaxShareFileSize)
        {
            throw StorageException.TooLarge(length, AzureConstants.MaxShareFileSize);
        }

        FileTarget resolved = await ResolveUploadTargetAsync(client, target, options, cancellationToken).ConfigureAwait(false);
        var throttle = new ProgressThrottle(progress, Clock);
        AzureLocation temp = Paths.Locate(AzurePaths.Child(AzurePaths.ParentOf(resolved.Id)!.Value, TemporaryName(), isFolder: false));
        await CreateFileAsync(client, temp, length ?? 0, options.ContentType, options.ModifiedUtc, options.CreatedUtc, resolved.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] md5 = await WriteContentAsync(client, temp, content, length, throttle, resolved.Id, cancellationToken).ConfigureAwait(false);
            if (options.ExpectedHash is { Algorithm: HashAlgorithms.Md5 } expected && !new ContentHash(HashAlgorithms.Md5, Convert.ToHexStringLower(md5)).Matches(expected))
            {
                throw StorageException.Integrity("the content does not have the expected MD5 digest", resolved.Id);
            }

            AzureHeaders renamed = await RenameIntoPlaceAsync(client, temp, resolved, cancellationToken).ConfigureAwait(false);
            throttle.Flush();
            return new StorageItem
            {
                Id = resolved.Id,
                ParentId = AzurePaths.ParentOf(resolved.Id),
                Name = resolved.Name,
                Kind = ItemKind.File,
                Size = length ?? throttle.Total,
                ModifiedUtc = AzureValues.ParseIsoTime(renamed["x-ms-file-last-write-time"]) ?? options.ModifiedUtc?.ToUniversalTime() ?? renamed.LastModified ?? Now(),
                CreatedUtc = AzureValues.ParseIsoTime(renamed["x-ms-file-creation-time"]),
                Version = renamed.ETag,
                ContentVersion = renamed.ETag,
                MimeType = options.ContentType,
            };
        }
        catch
        {
            await CleanupAsync(token => DeleteFileAsync(client, temp, resolved.Id, token)).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public override async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        CheckId(parent, nameof(parent));
        ArgumentException.ThrowIfNullOrEmpty(name);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        if (!AzurePaths.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        Paths.CheckNewName(parent, name, isFolder: true);
        ItemId id = AzurePaths.Child(parent, name, isFolder: true);
        AzureLocation location = Paths.Locate(id);
        if (location.IsContainerRoot)
        {
            try
            {
                AzureHeaders share = await client.SendForHeadersAsync(
                    new AzureRequest(HttpMethod.Put, name).WithQuery("restype", "share"),
                    AzureOperation.CreateFolder,
                    id,
                    cancellationToken).ConfigureAwait(false);
                return StorageItem.Folder(id, name, AzurePaths.RootId, share.LastModified ?? Now()) with { Version = share.ETag };
            }
            catch (AzureRequestException exception) when (exception.ErrorCode == "ShareAlreadyExists")
            {
                throw StorageException.AlreadyExists(AzurePaths.RootId, name, exception);
            }
        }

        try
        {
            AzureHeaders headers = await client.SendForHeadersAsync(DirectoryRequest(HttpMethod.Put, location), AzureOperation.CreateFolder, id, cancellationToken).ConfigureAwait(false);
            return DirectoryItem(headers, id);
        }
        catch (AzureRequestException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(parent, name, exception);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            throw StorageException.NotFound(parent, exception);
        }
    }

    /// <inheritdoc />
    public override async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc, CancellationToken cancellationToken)
    {
        CheckId(item, nameof(item));
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        AzureLocation location = Paths.Locate(item);
        if (location.IsAccount)
        {
            throw StorageException.NotSupported("setting the times of the account");
        }

        if (modifiedUtc is null && createdUtc is null)
        {
            return await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        }

        if (location.IsFolder)
        {
            AzureRequest request = DirectoryRequest(HttpMethod.Put, location)
                .WithQuery("comp", "properties")
                .WithHeader("x-ms-file-last-write-time", modifiedUtc is { } modified ? AzureValues.FormatIsoTime(modified) : "preserve")
                .WithHeader("x-ms-file-creation-time", createdUtc is { } created ? AzureValues.FormatIsoTime(created) : "preserve");
            try
            {
                AzureHeaders headers = await client.SendForHeadersAsync(request, AzureOperation.SetTimes, item, cancellationToken).ConfigureAwait(false);
                StorageItem? current = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false);
                return (current ?? DirectoryItem(headers, item)) with
                {
                    ModifiedUtc = modifiedUtc?.ToUniversalTime() ?? current?.ModifiedUtc,
                    CreatedUtc = createdUtc?.ToUniversalTime() ?? current?.CreatedUtc,
                };
            }
            catch (AzureRequestException exception) when (exception.Status == 404)
            {
                throw StorageException.NotFound(item, exception);
            }
        }

        AzureHeaders head = await HeadFileAsync(client, location, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(item);
        AzureHeaders written = await SetFilePropertiesAsync(client, location, head, newLength: null, modifiedUtc, createdUtc, item, cancellationToken).ConfigureAwait(false);
        StorageItem file = FileItem(head, item);
        return file with
        {
            ModifiedUtc = modifiedUtc?.ToUniversalTime() ?? file.ModifiedUtc,
            CreatedUtc = createdUtc?.ToUniversalTime() ?? file.CreatedUtc,
            Version = written.ETag ?? file.Version,
            ContentVersion = written.ETag ?? file.ContentVersion,
        };
    }

    // ------------------------------------------------------------------------------------------------------
    // Writing into existing files

    /// <summary>
    /// Rewrites <paramref name="length"/> bytes of an existing file in place, starting at
    /// <paramref name="offset"/>, without sending the rest of the file (<see cref="ProviderCapabilities.RandomWrite"/>).
    /// The file grows when the range ends after its end. Not atomic: a failure may leave part of the range written.
    /// </summary>
    /// <param name="file">Handle of an existing file.</param>
    /// <param name="offset">First byte to write; not negative.</param>
    /// <param name="content">The bytes, read from the stream's current position; not disposed.</param>
    /// <param name="length">Number of bytes to write; not negative.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The file as the service reports it afterwards.</returns>
    /// <exception cref="StorageException">
    /// <see cref="StorageErrorKind.NotFound"/>, <see cref="StorageErrorKind.WrongItemType"/>,
    /// <see cref="StorageErrorKind.Integrity"/> (the content ended early), or a connection-level kind.
    /// </exception>
    public async Task<StorageItem> WriteAtAsync(ItemId file, long offset, Stream content, long length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        CheckId(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(content);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        AzureLocation location = RequireFileLocation(file);
        AzureHeaders head = await HeadFileAsync(client, location, file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
        long size = head.ContentLength ?? 0;
        if (offset + length > size)
        {
            await SetFilePropertiesAsync(client, location, head, offset + length, null, null, file, cancellationToken).ConfigureAwait(false);
        }

        var throttle = new ProgressThrottle(progress, Clock);
        await PutRangesAsync(client, location, content, offset, length, throttle, file, null, cancellationToken).ConfigureAwait(false);
        throttle.Flush();
        return await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
    }

    /// <summary>
    /// Appends bytes to the end of an existing file without sending the rest of it (<see cref="ProviderCapabilities.Append"/>).
    /// </summary>
    /// <param name="file">Handle of an existing file.</param>
    /// <param name="content">The bytes, read from the stream's current position; not disposed.</param>
    /// <param name="length">Number of bytes; <c>null</c> to read the stream to its end.</param>
    /// <param name="progress">Receives the cumulative number of bytes sent; may be <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The file as the service reports it afterwards.</returns>
    /// <exception cref="StorageException">As for <see cref="WriteAtAsync"/>.</exception>
    public async Task<StorageItem> AppendAsync(ItemId file, Stream content, long? length, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        CheckId(file, nameof(file));
        ArgumentNullException.ThrowIfNull(content);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        AzureLocation location = RequireFileLocation(file);
        AzureHeaders head = await HeadFileAsync(client, location, file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
        var throttle = new ProgressThrottle(progress, Clock);
        long size = head.ContentLength ?? 0;
        if (length is { } known)
        {
            await SetFilePropertiesAsync(client, location, head, size + known, null, null, file, cancellationToken).ConfigureAwait(false);
            await PutRangesAsync(client, location, content, size, known, throttle, file, null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await WriteGrowingAsync(client, location, head, content, size, throttle, file, null, cancellationToken).ConfigureAwait(false);
        }

        throttle.Flush();
        return await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
    }

    /// <summary>
    /// Truncates or extends an existing file to <paramref name="length"/> bytes on the service (bytes added at
    /// the end read as zeros).
    /// </summary>
    /// <param name="file">Handle of an existing file.</param>
    /// <param name="length">The new length; not negative.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The file as the service reports it afterwards.</returns>
    /// <exception cref="StorageException"><see cref="StorageErrorKind.NotFound"/>, <see cref="StorageErrorKind.WrongItemType"/>, <see cref="StorageErrorKind.TooLarge"/>, or a connection-level kind.</exception>
    public async Task<StorageItem> SetLengthAsync(ItemId file, long length, CancellationToken cancellationToken)
    {
        CheckId(file, nameof(file));
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        if (length > AzureConstants.MaxShareFileSize)
        {
            throw StorageException.TooLarge(length, AzureConstants.MaxShareFileSize);
        }

        AzureLocation location = RequireFileLocation(file);
        AzureHeaders head = await HeadFileAsync(client, location, file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
        await SetFilePropertiesAsync(client, location, head, length, null, null, file, cancellationToken).ConfigureAwait(false);
        return await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(file);
    }

    private AzureLocation RequireFileLocation(ItemId file)
    {
        AzureLocation location = Paths.Locate(file);
        if (location.IsFolder)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (location.Path.Length == 0)
        {
            throw StorageException.NotFound(file);
        }

        return location;
    }

    // ------------------------------------------------------------------------------------------------------
    // Targets

    /// <summary>Resolves where an upload goes: the parent exists, a folder does not carry the name, the conflict rule.</summary>
    internal async Task<FileTarget> ResolveUploadTargetAsync(AzureClient client, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            CheckId(existing, nameof(target));
            AzureLocation location = Paths.Locate(existing);
            if (location.IsFolder)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            if (location.Path.Length == 0 || await HeadFileItemAsync(client, location, existing, cancellationToken).ConfigureAwait(false) is null)
            {
                throw StorageException.NotFound(existing);
            }

            ItemId parentId = AzurePaths.ParentOf(existing)!.Value;
            return new FileTarget(existing, Paths.Locate(parentId), AzurePaths.NameOf(existing), Replace: true);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        CheckId(parent, nameof(target));
        if (!AzurePaths.IsFolder(parent))
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        Paths.CheckNewName(parent, name, isFolder: false);
        Task<bool> parentExists = DirectoryExistsAsync(client, parent, cancellationToken);
        Task<StorageItem?> taken = TryGetChildAsync(parent, name, cancellationToken).AsTask();
        await Task.WhenAll(parentExists, taken).ConfigureAwait(false);
        if (!await parentExists.ConfigureAwait(false))
        {
            throw StorageException.NotFound(parent);
        }

        StorageItem? existingItem = await taken.ConfigureAwait(false);
        AzureLocation directory = Paths.Locate(parent);
        switch (options.Conflict)
        {
            case ConflictPolicy.Fail:
                if (existingItem is not null)
                {
                    throw StorageException.AlreadyExists(parent, name);
                }

                return new FileTarget(AzurePaths.Child(parent, name, isFolder: false), directory, name, Replace: false);

            case ConflictPolicy.Rename:
                if (existingItem is null)
                {
                    return new FileTarget(AzurePaths.Child(parent, name, isFolder: false), directory, name, Replace: false);
                }

                string free = await FindFreeNameAsync(parent, name, isFolder: false, cancellationToken).ConfigureAwait(false);
                return new FileTarget(AzurePaths.Child(parent, free, isFolder: false), directory, free, Replace: false);

            default:
                if (existingItem is { IsFolder: true })
                {
                    throw StorageException.WrongItemType(existingItem.Id, ItemKind.File);
                }

                // The file keeps the name it has on the share when it is replaced under another spelling.
                string stored = existingItem?.Name ?? name;
                return new FileTarget(AzurePaths.Child(parent, stored, isFolder: false), directory, stored, Replace: true);
        }
    }

    /// <summary>The first "name (n)" that is not taken.</summary>
    internal async Task<string> FindFreeNameAsync(ItemId parent, string name, bool isFolder, CancellationToken cancellationToken)
    {
        foreach (string candidate in AzurePaths.AlternativeNames(name, isFolder))
        {
            Paths.CheckNewName(parent, candidate, isFolder);
            if (await TryGetChildAsync(parent, candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, name);
    }

    /// <summary>A name for the temporary file of an upload, unlikely to meet any other name.</summary>
    internal static string TemporaryName() =>
        TemporaryPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".tmp";

    // ------------------------------------------------------------------------------------------------------
    // Requests

    /// <summary>Creates (or empties) a file of the given length with its properties.</summary>
    internal static async Task<AzureHeaders> CreateFileAsync(
        AzureClient client,
        AzureLocation file,
        long length,
        string? contentType,
        DateTimeOffset? modifiedUtc,
        DateTimeOffset? createdUtc,
        ItemId item,
        CancellationToken cancellationToken)
    {
        AzureRequest request = FileRequest(HttpMethod.Put, file)
            .WithHeader("x-ms-type", "file")
            .WithHeader("x-ms-content-length", length.ToString(CultureInfo.InvariantCulture))
            .WithHeader("x-ms-content-type", contentType)
            .WithHeader("x-ms-file-last-write-time", modifiedUtc is { } modified ? AzureValues.FormatIsoTime(modified) : "now")
            .WithHeader("x-ms-file-creation-time", createdUtc is { } created ? AzureValues.FormatIsoTime(created) : "now");
        try
        {
            return await client.SendForHeadersAsync(request, AzureOperation.Upload, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            throw StorageException.NotFound(AzurePaths.ParentOf(item) ?? AzurePaths.RootId, exception);
        }
    }

    /// <summary>
    /// Writes the content into a file that was created with its final length (or with length 0 when the
    /// length is unknown, growing it as data arrives). Returns the MD5 of what was written.
    /// </summary>
    private async Task<byte[]> WriteContentAsync(AzureClient client, AzureLocation file, Stream content, long? length, ProgressThrottle progress, ItemId item, CancellationToken cancellationToken)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        if (length is { } known)
        {
            await PutRangesAsync(client, file, content, 0, known, progress, item, md5, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            AzureHeaders head = await HeadFileAsync(client, file, item, cancellationToken).ConfigureAwait(false) ?? throw StorageException.SessionExpired();
            await WriteGrowingAsync(client, file, head, content, 0, progress, item, md5, cancellationToken).ConfigureAwait(false);
        }

        return md5.GetHashAndReset();
    }

    /// <summary>
    /// Writes <paramref name="length"/> bytes from the content at <paramref name="offset"/>: the content is read
    /// in ranges of at most 4 MiB and the ranges are sent in parallel.
    /// </summary>
    internal async Task PutRangesAsync(
        AzureClient client,
        AzureLocation file,
        Stream content,
        long offset,
        long length,
        ProgressThrottle progress,
        ItemId item,
        IncrementalHash? md5,
        CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            return;
        }

        int parallel = AzureConstants.DefaultParallelParts;
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(parallel, parallel);
        var running = new List<Task>();
        Exception? firstFailure = null;
        long done = 0;
        try
        {
            while (done < length)
            {
                int want = (int)Math.Min(AzureConstants.MaxRangeSize, length - done);
                await slots.WaitAsync(failed.Token).ConfigureAwait(false);
                byte[] buffer = PartBuffers.Rent(want);
                int count;
                try
                {
                    count = await BlobStorageProvider.ReadFullAsync(content, buffer, want, failed.Token).ConfigureAwait(false);
                    if (count < want)
                    {
                        throw StorageException.Integrity($"the content ended after {done + count} of {length} bytes", item);
                    }
                }
                catch
                {
                    PartBuffers.Return(buffer);
                    slots.Release();
                    throw;
                }

                md5?.AppendData(buffer, 0, count);
                long position = offset + done;
                done += count;
                running.Add(Task.Run(
                    async () =>
                    {
                        try
                        {
                            using var body = new MemoryStream(buffer, 0, count, writable: false);
                            await PutRangeAsync(client, file, position, new UploadBody(body, count, progress), item, failed.Token).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                        {
                            Interlocked.CompareExchange(ref firstFailure, exception, null);
                            await failed.CancelAsync().ConfigureAwait(false);
                            throw;
                        }
                        finally
                        {
                            PartBuffers.Return(buffer);
                            slots.Release();
                        }
                    },
                    CancellationToken.None));
            }

            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await failed.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (Exception rangeFailure) when (rangeFailure is StorageException or OperationCanceledException or IOException)
            {
                // The first failure of a range is what the caller sees.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(Volatile.Read(ref firstFailure) ?? exception);
            throw;
        }
    }

    /// <summary>Writes the content to its end, growing the file before each range.</summary>
    private async Task WriteGrowingAsync(
        AzureClient client,
        AzureLocation file,
        AzureHeaders head,
        Stream content,
        long offset,
        ProgressThrottle progress,
        ItemId item,
        IncrementalHash? md5,
        CancellationToken cancellationToken)
    {
        byte[] buffer = PartBuffers.Rent(AzureConstants.MaxRangeSize);
        try
        {
            long position = offset;
            while (true)
            {
                int count = await BlobStorageProvider.ReadFullAsync(content, buffer, (int)AzureConstants.MaxRangeSize, cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                md5?.AppendData(buffer, 0, count);
                await SetFilePropertiesAsync(client, file, head, position + count, null, null, item, cancellationToken).ConfigureAwait(false);
                using var body = new MemoryStream(buffer, 0, count, writable: false);
                await PutRangeAsync(client, file, position, new UploadBody(body, count, progress), item, cancellationToken).ConfigureAwait(false);
                position += count;
                if (count < AzureConstants.MaxRangeSize)
                {
                    break;
                }
            }
        }
        finally
        {
            PartBuffers.Return(buffer);
        }
    }

    /// <summary>One Put Range request of at most 4 MiB; the file's modification time is kept.</summary>
    internal static async Task PutRangeAsync(AzureClient client, AzureLocation file, long offset, UploadBody body, ItemId item, CancellationToken cancellationToken)
    {
        AzureRequest request = FileRequest(HttpMethod.Put, file)
            .WithQuery("comp", "range")
            .WithRange(offset, body.Length)
            .WithHeader("x-ms-write", "update")
            .WithHeader("x-ms-file-last-write-time", "preserve");
        request.Stream = body;
        await client.SendForHeadersAsync(request, AzureOperation.WriteRange, item, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the length and/or times of a file. The service clears the content properties a request leaves
    /// out, so the ones the file has are sent again (its MD5 only when the content stays the same).
    /// </summary>
    internal static async Task<AzureHeaders> SetFilePropertiesAsync(
        AzureClient client,
        AzureLocation file,
        AzureHeaders current,
        long? newLength,
        DateTimeOffset? modifiedUtc,
        DateTimeOffset? createdUtc,
        ItemId item,
        CancellationToken cancellationToken)
    {
        AzureRequest request = FileRequest(HttpMethod.Put, file)
            .WithQuery("comp", "properties")
            .WithHeader("x-ms-content-length", newLength?.ToString(CultureInfo.InvariantCulture))
            .WithHeader("x-ms-content-type", current["Content-Type"])
            .WithHeader("x-ms-content-encoding", current["Content-Encoding"])
            .WithHeader("x-ms-content-language", current["Content-Language"])
            .WithHeader("x-ms-cache-control", current["Cache-Control"])
            .WithHeader("x-ms-content-disposition", current["Content-Disposition"])
            .WithHeader("x-ms-content-md5", newLength is null ? current["Content-MD5"] : null)
            .WithHeader("x-ms-file-last-write-time", modifiedUtc is { } modified ? AzureValues.FormatIsoTime(modified) : "preserve")
            .WithHeader("x-ms-file-creation-time", createdUtc is { } created ? AzureValues.FormatIsoTime(created) : "preserve");
        try
        {
            return await client.SendForHeadersAsync(request, newLength is null ? AzureOperation.SetTimes : AzureOperation.SetLength, item, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            throw StorageException.NotFound(item, exception);
        }
    }

    /// <summary>
    /// Renames the temporary file of an upload over its target (Rename File), replacing an existing file when
    /// the target says so.
    /// </summary>
    internal async Task<AzureHeaders> RenameIntoPlaceAsync(AzureClient client, AzureLocation temporary, FileTarget target, CancellationToken cancellationToken)
    {
        AzureLocation destination = Paths.Locate(target.Id);
        try
        {
            return await RenameAsync(client, temporary, destination, isFolder: false, replace: target.Replace, target.Id, AzureOperation.UploadComplete, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Kind == StorageErrorKind.AlreadyExists)
        {
            throw StorageException.AlreadyExists(AzurePaths.ParentOf(target.Id) ?? AzurePaths.RootId, target.Name, exception);
        }
        catch (AzureRequestException exception) when (exception.ErrorCode == "ResourceTypeMismatch")
        {
            throw StorageException.WrongItemType(AzurePaths.Child(AzurePaths.ParentOf(target.Id)!.Value, target.Name, isFolder: true), ItemKind.File);
        }
    }

    /// <summary>The Rename File / Rename Directory request inside one share.</summary>
    internal static Task<AzureHeaders> RenameAsync(
        AzureClient client,
        AzureLocation source,
        AzureLocation destination,
        bool isFolder,
        bool replace,
        ItemId item,
        AzureOperation operation,
        CancellationToken cancellationToken)
    {
        Uri sourceUri = client.BuildUri(source.Container, source.TrimmedPath);
        AzureRequest request = (isFolder ? DirectoryRequest(HttpMethod.Put, destination) : FileRequest(HttpMethod.Put, destination))
            .WithQuery("comp", "rename")
            .WithHeader("x-ms-file-rename-source", sourceUri.AbsoluteUri)
            .WithHeader("x-ms-file-rename-replace-if-exists", replace ? "true" : "false")
            .WithHeader("x-ms-source-allow-trailing-dot", "true");
        return client.SendForHeadersAsync(request, operation, item, cancellationToken);
    }

    /// <summary>Deletes a file; a file that is already gone is fine.</summary>
    internal static async Task DeleteFileAsync(AzureClient client, AzureLocation file, ItemId item, CancellationToken cancellationToken)
    {
        try
        {
            await client.SendForHeadersAsync(FileRequest(HttpMethod.Delete, file), AzureOperation.Delete, item, cancellationToken).ConfigureAwait(false);
        }
        catch (AzureRequestException exception) when (exception.Status == 404)
        {
            // Already gone.
        }
    }

    /// <inheritdoc />
    public override async Task<SpaceInfo?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        AzureClient client = RequireClient();
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<(string Share, long? QuotaGiB)> shares;
        if (Paths.FixedContainer is { } fixedShare)
        {
            AzureHeaders properties = await client.SendForHeadersAsync(
                new AzureRequest(HttpMethod.Head, fixedShare).WithQuery("restype", "share"),
                AzureOperation.Space,
                null,
                cancellationToken).ConfigureAwait(false);
            shares = [(fixedShare, AzureValues.ParseLong(properties["x-ms-share-quota"]))];
        }
        else
        {
            var all = new List<(string, long?)>();
            string? marker = null;
            do
            {
                (XDocument document, _) = await client.SendForXmlAsync(
                    new AzureRequest(HttpMethod.Get, null).WithQuery("comp", "list").WithQuery("marker", marker),
                    AzureOperation.Space,
                    null,
                    cancellationToken).ConfigureAwait(false);
                (List<ContainerEntry> entries, string? next) = AzureXml.ParseContainers(document, shares: true);
                all.AddRange(entries.Select(entry => (entry.Name, entry.QuotaGiB)));
                marker = next;
            }
            while (marker is not null);

            shares = all;
        }

        long total = 0;
        long used = 0;
        bool totalKnown = shares.Count > 0;
        object gate = new();
        await Parallel.ForEachAsync(
            shares,
            new ParallelOptions { MaxDegreeOfParallelism = AzureConstants.TreeParallelism, CancellationToken = cancellationToken },
            async (share, token) =>
            {
                (XDocument stats, _) = await client.SendForXmlAsync(
                    new AzureRequest(HttpMethod.Get, share.Share).WithQuery("restype", "share").WithQuery("comp", "stats"),
                    AzureOperation.Space,
                    null,
                    token).ConfigureAwait(false);
                long usage = AzureXml.ParseShareUsage(stats) ?? 0;
                lock (gate)
                {
                    used += usage;
                    if (share.QuotaGiB is { } quota && quota > 0)
                    {
                        total += quota << 30;
                    }
                    else
                    {
                        totalKnown = false;
                    }
                }
            }).ConfigureAwait(false);

        return totalKnown
            ? new SpaceInfo(total, used, Math.Max(0, total - used))
            : new SpaceInfo(null, used, null);
    }
}
