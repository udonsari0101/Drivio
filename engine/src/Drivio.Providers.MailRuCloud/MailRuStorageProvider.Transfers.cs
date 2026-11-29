using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Drivio.Core.Storage;
using Drivio.Providers.MailRuCloud.Api;

namespace Drivio.Providers.MailRuCloud;

internal sealed partial class MailRuStorageProvider
{
    /// <summary>
    /// From this size on, content that can be read twice is first offered to the service by its digest: content
    /// the service already holds (from any account) is then added without being sent. Smaller content is sent at
    /// once; the extra request would cost more than it can save.
    /// </summary>
    internal const long AddByDigestThreshold = 1L << 20;

    /// <inheritdoc />
    public async Task<Stream> OpenReadAsync(ItemId file, long offset, long? length, ReadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        (MailRuApi api, _) = Enter(cancellationToken);
        string path = MailRuPath.FromId(file, nameof(file));
        if (path == MailRuPath.Root)
        {
            throw StorageException.WrongItemType(file, ItemKind.File);
        }

        if (length == 0)
        {
            return MailRuReadStream.Empty();
        }

        RangeHeaderValue? range = offset > 0 || length is not null
            ? new RangeHeaderValue(offset, length is { } count ? offset + count - 1 : null)
            : null;
        HttpResponseMessage response = await api.DownloadAsync(path, range, cancellationToken).ConfigureAwait(false);
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                    return new MailRuReadStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), length);

                case HttpStatusCode.OK:
                {
                    Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    if (offset > 0)
                    {
                        NoteRangeIgnored();
                        if (!await MailRuReadStream.SkipAsync(body, offset, cancellationToken).ConfigureAwait(false))
                        {
                            await body.DisposeAsync().ConfigureAwait(false);
                            response.Dispose();
                            return MailRuReadStream.Empty();
                        }
                    }

                    return new MailRuReadStream(response, body, length);
                }

                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    // The read starts at or after the end of the file.
                    response.Dispose();
                    return MailRuReadStream.Empty();
            }

            MailRuError error = await MailRuErrors.ReadAsync(response, cancellationToken).ConfigureAwait(false);
            TimeSpan? retryAfter = MailRuErrors.RetryAfter(response, _clock);
            response.Dispose();
            if (error.Status is 404 or 400 or 410)
            {
                StorageItem? item = await StatAsync(api, path, cancellationToken).ConfigureAwait(false);
                throw item switch
                {
                    null => StorageException.NotFound(file),
                    { IsFolder: true } => StorageException.WrongItemType(file, ItemKind.File),
                    _ => MailRuErrors.ToException(error, "get", file, retryAfter),
                };
            }

            throw MailRuErrors.ToException(error, "get", file, retryAfter);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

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
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must not be negative.");
        }

        (MailRuApi api, Connection connection) = Enter(cancellationToken);
        options ??= UploadOptions.Default;
        if (length is not { } size)
        {
            throw StorageException.NotSupported("uploading to Mail.ru Cloud without a known length");
        }

        if (connection.MaxFileSize is { } limit && size > limit)
        {
            throw StorageException.TooLarge(size, limit);
        }

        (string path, ItemId parent, string name, string conflict) = await ResolveTargetAsync(api, target, options, cancellationToken).ConfigureAwait(false);

        string? added = null;
        string digest;
        if (size <= MailRuHash.Size)
        {
            // Content this small is its own digest: nothing has to be sent.
            byte[] bytes = new byte[size];
            await ReadExactlyAsync(content, bytes, cancellationToken).ConfigureAwait(false);
            digest = MailRuHash.Compute(bytes);
            progress?.Report(size);
        }
        else
        {
            string? known = null;
            if (content.CanSeek && size >= AddByDigestThreshold)
            {
                known = await MailRuHash.ComputeAsync(content, size, cancellationToken).ConfigureAwait(false)
                    ?? throw ShortContent(size);
                CheckExpected(options, known);
                added = await TryAddAsync(api, path, parent, name, known, size, conflict, byDigestOnly: true, cancellationToken).ConfigureAwait(false);
                if (added is not null)
                {
                    MailRuLog.AddedByHash(_logger, path);
                    progress?.Report(size);
                }
            }

            if (added is null)
            {
                using var body = new MailRuUploadContent(content, size, progress);
                digest = await api.UploadAsync(body, path, cancellationToken).ConfigureAwait(false);
                if (body.Digest is { } sent && !string.Equals(sent, digest, StringComparison.OrdinalIgnoreCase))
                {
                    throw StorageException.Integrity("the digest the upload server computed differs from the content that was sent");
                }
            }
            else
            {
                digest = known!;
            }
        }

        if (added is null)
        {
            CheckExpected(options, digest);
            added = await TryAddAsync(api, path, parent, name, digest, size, conflict, byDigestOnly: false, cancellationToken).ConfigureAwait(false);
        }

        return await StatAsync(api, added!, cancellationToken).ConfigureAwait(false)
            ?? new StorageItem
            {
                Id = MailRuPath.ToId(added!),
                ParentId = parent,
                Name = MailRuPath.Name(added!),
                Kind = ItemKind.File,
                Size = size,
                Version = string.Create(CultureInfo.InvariantCulture, $"{digest.ToLowerInvariant()}:{size}"),
                Hashes = [new ContentHash(HashAlgorithms.ServiceSpecific, digest.ToLowerInvariant())],
                WebUrl = api.Endpoints.WebAddress(added!),
            };
    }

    /// <summary>
    /// Where an upload goes and under which conflict rule: replacing an existing file (which must exist and be a
    /// file) or a new child of an existing folder.
    /// </summary>
    private async Task<(string Path, ItemId Parent, string Name, string Conflict)> ResolveTargetAsync(
        MailRuApi api, UploadTarget target, UploadOptions options, CancellationToken cancellationToken)
    {
        if (target.IsReplace)
        {
            ItemId id = target.Existing!.Value;
            string path = MailRuPath.FromId(id, nameof(target));
            StorageItem existing = await StatAsync(api, path, cancellationToken).ConfigureAwait(false) ?? throw StorageException.NotFound(id);
            if (!existing.IsFile)
            {
                throw StorageException.WrongItemType(id, ItemKind.File);
            }

            string parentPath = MailRuPath.Parent(path)!;
            return (path, MailRuPath.ToId(parentPath), MailRuPath.Name(path), MailRuApi.ConflictRewrite);
        }

        ItemId parent = target.Parent!.Value;
        string name = target.Name!;
        CheckName(name);
        string folder = MailRuPath.FromId(parent, nameof(target));
        await RequireFolderAsync(api, folder, parent, cancellationToken).ConfigureAwait(false);
        string conflict = options.Conflict switch
        {
            ConflictPolicy.Fail => MailRuApi.ConflictStrict,
            ConflictPolicy.Rename => MailRuApi.ConflictRename,
            _ => MailRuApi.ConflictRewrite,
        };
        return (MailRuPath.Combine(folder, name), parent, name, conflict);
    }

    /// <summary>
    /// Adds the file by its digest. With <paramref name="byDigestOnly"/> an unknown digest gives <c>null</c> (the
    /// content has to be sent); otherwise it is an integrity failure (the server lost what was just sent).
    /// </summary>
    /// <returns>The path the file was stored under.</returns>
    private async Task<string?> TryAddAsync(
        MailRuApi api, string path, ItemId parent, string name, string digest, long size, string conflict, bool byDigestOnly, CancellationToken cancellationToken)
    {
        using MailRuResult result = await api.AddFileAsync(path, digest, size, conflict, cancellationToken).ConfigureAwait(false);
        if (result.Ok)
        {
            return MailRuPath.Normalize(await MailRuApi.ReadBodyTextAsync(result.Response!, "file/add", cancellationToken).ConfigureAwait(false)) ?? path;
        }

        if (result.Error.IsUnknownHash)
        {
            return byDigestOnly ? null : throw StorageException.Integrity("Mail.ru Cloud does not know the content that was just uploaded");
        }

        if (result.Error.Code == "exists")
        {
            // A folder in the way of a replacing upload is reported as "exists" as well.
            StorageItem? existing = conflict == MailRuApi.ConflictRewrite ? await StatAsync(api, path, cancellationToken).ConfigureAwait(false) : null;
            throw existing is { IsFolder: true }
                ? StorageException.WrongItemType(existing.Id, ItemKind.File)
                : StorageException.AlreadyExists(parent, name);
        }

        throw result.IsNotFound ? StorageException.NotFound(parent) : result.ToException("file/add", parent);
    }

    private static void CheckExpected(UploadOptions options, string digest)
    {
        if (options.ExpectedHash is { Algorithm: HashAlgorithms.ServiceSpecific } expected
            && !expected.Matches(new ContentHash(HashAlgorithms.ServiceSpecific, digest.ToLowerInvariant())))
        {
            throw StorageException.Integrity("the content does not match the digest the caller expected");
        }
    }

    private static async Task ReadExactlyAsync(Stream content, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await content.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw ShortContent(buffer.Length, total);
            }

            total += read;
        }
    }

    private static StorageException ShortContent(long announced, long? read = null) =>
        new(StorageErrorKind.Integrity, read is { } got
            ? string.Create(CultureInfo.InvariantCulture, $"The content ended after {got} of the announced {announced} bytes.")
            : string.Create(CultureInfo.InvariantCulture, $"The content ended before the announced {announced} bytes."));
}
