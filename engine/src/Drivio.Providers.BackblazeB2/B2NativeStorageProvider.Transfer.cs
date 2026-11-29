using System.Globalization;
using System.Net;
using Drivio.Core.Storage;

namespace Drivio.Providers.BackblazeB2;

internal sealed partial class B2NativeStorageProvider
{
    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
        }

        if (length == 0)
        {
            return Stream.Null;
        }

        StorageItem item = await TryGetItemAsync(file, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(file);
        if (item.Kind != ItemKind.File)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (options?.IfVersion is { } wanted && !string.Equals(item.Version, wanted, StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Conflict, "The file changed before it could be read.");
        }

        if (item.Size is { } size && offset >= size)
        {
            return Stream.Null;
        }

        return await OpenVersionAsync(item.Version ?? throw StorageException.NotFound(file), offset, length,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Stream> OpenVersionAsync(string fileId, long offset, long? length, CancellationToken cancellationToken)
    {
        Uri address = new(Client.Session.DownloadUrl.AbsoluteUri.TrimEnd('/')
            + "/b2api/v4/b2_download_file_by_id?fileId=" + Uri.EscapeDataString(fileId));
        HttpResponseMessage response = await Client.DownloadAsync(address, offset, length, cancellationToken).ConfigureAwait(false);
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new B2ResponseStream(response, body, response.StatusCode == HttpStatusCode.OK ? offset : 0, length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<StorageItem> UploadAsync(UploadTarget target, Stream content, long? length,
        UploadOptions? options, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        EnsureWritable();
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        target.Validate();
        if (length is not { } bytes)
        {
            throw StorageException.NotSupported("B2 Native uploads require a known content length.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes > MaxSimpleSize)
        {
            throw StorageException.TooLarge(bytes, MaxSimpleSize);
        }

        options ??= UploadOptions.Default;
        ItemId destination = await ResolveTargetAsync(target, options, cancellationToken).ConfigureAwait(false);
        return await UploadKeyAsync(destination, content, bytes, options, progress, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<StorageItem> UploadKeyAsync(ItemId destination, Stream content, long length,
        UploadOptions options, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        EnsureWritable();
        string? expectedSha1 = null;
        if (options.ExpectedHash is { Algorithm: HashAlgorithms.Sha1 } expected)
        {
            if (expected.Value.Length != 40 || !expected.Value.All(Uri.IsHexDigit))
            {
                throw StorageException.Integrity("the expected SHA1 is not 40 hexadecimal digits", destination);
            }

            expectedSha1 = expected.Value.ToLowerInvariant();
        }

        B2UploadAddress address = await Client.CallAsync<B2UploadAddress>("b2_get_upload_url",
            new { bucketId = BucketId }, cancellationToken).ConfigureAwait(false);
        B2File created = await Client.UploadAsync<B2File>(address, content, length, Key(destination),
            options.ContentType ?? "b2/x-auto", options.ModifiedUtc, null, expectedSha1, progress, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(created.FileName, Key(destination), StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorKind.Integrity, "The B2 upload response named a different file.");
        }

        return destination.Value.EndsWith("/", StringComparison.Ordinal)
            ? FolderItem(destination, created.ModifiedUtc)
            : FileItem(created);
    }

    /// <inheritdoc />
    public async Task<StorageItem> CreateFolderAsync(ItemId parent, string name, CancellationToken cancellationToken)
    {
        EnsureWritable();
        StorageItem container = await TryGetItemAsync(parent, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(parent);
        if (!container.IsFolder)
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        ItemId id = Child(parent, name, folder: true);
        if (await TryGetChildAsync(parent, name, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw StorageException.AlreadyExists(parent, name);
        }

        return await UploadKeyAsync(id, Stream.Null, 0, new UploadOptions(), null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StorageItem> SetTimesAsync(ItemId item, DateTimeOffset? modifiedUtc, DateTimeOffset? createdUtc,
        CancellationToken cancellationToken)
    {
        if (modifiedUtc is null)
        {
            if (createdUtc is not null)
            {
                throw StorageException.NotSupported("setting the creation time");
            }

            return await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(item);
        }

        EnsureWritable();
        if (item == RootId)
        {
            throw StorageException.NotSupported("setting the time of the root folder");
        }

        StorageItem existing = await TryGetItemAsync(item, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (existing.IsFolder)
        {
            return await UploadKeyAsync(item, Stream.Null, 0,
                new UploadOptions { ModifiedUtc = modifiedUtc }, null, cancellationToken).ConfigureAwait(false);
        }

        B2File source = await FindExactAsync(Key(item), cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(item);
        if (source.FileId is null)
        {
            throw StorageException.NotFound(item);
        }

        Dictionary<string, string> fileInfo = source.FileInfo is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(source.FileInfo, StringComparer.Ordinal);
        fileInfo["src_last_modified_millis"] = modifiedUtc.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        B2File changed = await CopyFileAsync(source, source.FileName!, cancellationToken, fileInfo).ConfigureAwait(false);
        return FileItem(changed);
    }

    private async Task<ItemId> ResolveTargetAsync(UploadTarget target, UploadOptions options,
        CancellationToken cancellationToken)
    {
        if (target.Existing is { } existing)
        {
            StorageItem item = await TryGetItemAsync(existing, cancellationToken).ConfigureAwait(false)
                ?? throw StorageException.NotFound(existing);
            if (item.Kind != ItemKind.File)
            {
                throw StorageException.WrongItemType(existing, ItemKind.File);
            }

            if (options.IfVersion is { } version && !string.Equals(item.Version, version, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorKind.Conflict, "The file changed before the upload.");
            }

            return existing;
        }

        ItemId parent = target.Parent!.Value;
        StorageItem folder = await TryGetItemAsync(parent, cancellationToken).ConfigureAwait(false)
            ?? throw StorageException.NotFound(parent);
        if (folder.Kind != ItemKind.Folder)
        {
            throw StorageException.WrongItemType(parent, ItemKind.Folder);
        }

        ItemId candidate = Child(parent, target.Name!);
        StorageItem? occupied = await TryGetChildAsync(parent, target.Name!, cancellationToken).ConfigureAwait(false);
        if (occupied is null)
        {
            return candidate;
        }

        if (occupied.IsFolder)
        {
            throw StorageException.AlreadyExists(parent, target.Name!);
        }

        if (options.Conflict == ConflictPolicy.Replace)
        {
            return candidate;
        }

        if (options.Conflict == ConflictPolicy.Fail)
        {
            throw StorageException.AlreadyExists(parent, target.Name!);
        }

        for (int suffix = 2; suffix < 10_000; suffix++)
        {
            candidate = Child(parent, target.Name + " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")");
            if (await TryGetItemAsync(candidate, cancellationToken).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        throw StorageException.AlreadyExists(parent, target.Name!);
    }

    /// <inheritdoc />
    public async Task<IUploadSession> BeginUploadAsync(UploadTarget target, long? totalLength,
        UploadOptions? options, CancellationToken cancellationToken)
    {
        EnsureWritable();
        ArgumentNullException.ThrowIfNull(target);
        target.Validate();
        if (totalLength is not { } length || length <= 5_000_000)
        {
            throw StorageException.NotSupported("A native large-file session needs a known length above 5 MB.");
        }

        if (length > 10_000_000_000_000)
        {
            throw StorageException.TooLarge(length, 10_000_000_000_000);
        }

        options ??= UploadOptions.Default;
        ItemId destination = await ResolveTargetAsync(target, options, cancellationToken).ConfigureAwait(false);
        long minimum = Math.Max(5_000_000, Client.Session.MinimumPartSize);
        if (length <= minimum)
        {
            throw StorageException.NotSupported("The native large-file size must exceed its minimum part size.");
        }

        long enoughForPartLimit = (length + 9_999) / 10_000;
        long partSize = Math.Min(Math.Clamp(Math.Max(Client.Session.RecommendedPartSize, enoughForPartLimit), minimum, MaxPartSize), length - 1);
        B2File started = await Client.CallAsync<B2File>("b2_start_large_file", new
        {
            bucketId = BucketId,
            fileName = Key(destination),
            contentType = options.ContentType ?? "b2/x-auto",
            fileInfo = options.ModifiedUtc is { } modified
                ? new Dictionary<string, string> { ["src_last_modified_millis"] = modified.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) }
                : new Dictionary<string, string>(),
        }, cancellationToken).ConfigureAwait(false);
        return new B2NativeUploadSession(this, destination, started.FileId
            ?? throw new StorageException(StorageErrorKind.NotSupported, "The B2 large-file start response had no file ID."),
            length, partSize);
    }
}
